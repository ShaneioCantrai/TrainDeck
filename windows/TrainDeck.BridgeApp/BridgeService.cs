using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Globalization;
using System.Security.Cryptography;
using TrainDeck.OpenBve;

namespace TrainDeck.BridgeApp;

internal sealed class BridgeService : IDisposable
{
    private static readonly TimeSpan DeckNeutralizeDelay = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan TelemetryInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaxAssistTelemetryAge = TimeSpan.FromSeconds(2);
    private const double SpeedHoldNeutral = 0.5;
    private const double SpeedHoldDeadbandKmh = 1.0;
    private const double SpeedHoldMinTargetKmh = 0.0;
    private const double SpeedHoldMaxTargetKmh = 250.0;
    private const double SpeedHoldPowerMax = 1.0;
    private const double SpeedHoldFeatherHoldKmh = 0.2;
    private const double SpeedHoldFeatherWindowKmh = 4.0;
    private const double SpeedHoldFullPowerErrorKmh = 8.0;
    private const double AutoPilotLimitBufferKmh = 1.0;
    private const double AutoPilotBrakeDecelMps2 = 0.62;
    private const double AutoPilotReactionSeconds = 2.0;
    private const double AutoPilotBrakeMarginMeters = 25.0;
    private const double AutoPilotStopSignalBufferMeters = 15.0;
    private const double AutoPilotUpcomingLimitHoldWindowKmh = 3.0;
    private const double ScenarioResetStoppedSpeedKmh = 2.0;
    private const double ScenarioResetSuddenSpeedDropKmh = 8.0;
    private const double ScenarioResetLimitDistanceJumpMeters = 400.0;
    private static readonly TimeSpan ScenarioResetCooldown = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DeckSessionTimeout = TimeSpan.FromSeconds(15);
    private static readonly PairedCommand[] PairedCommands =
    [
        new("door_left", "door_left", "door_close_left"),
        new("door_right", "door_right", "door_close_right"),
        new("afb", "afb_on", "afb_off")
    ];

    private readonly KeyboardProfile profile;
    private readonly Dictionary<string, AxisLog> axisLogState = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> pairedCommandNextAlternate = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<IPEndPoint> deckRemotes = [];
    private readonly Dictionary<IPEndPoint, DeckSession> deckSessions = [];
    private readonly Dictionary<string, string> pairedDeviceSecrets = new(StringComparer.Ordinal);
    private readonly object deckRemotesSync = new();
    private readonly TswAxisMapper axisMapper;
    private readonly TswHttpApiClient tswApi;
    private readonly OpenRailsClient openRails;
    private readonly OpenBveInputClient openBve;
    private readonly GameStreamServer gameStream;
    private readonly object simulatorSync = new();
    private readonly SemaphoreSlim simulatorGate = new(1, 1);
    private TrainSimulator activeSimulator;
    private OpenBveWireMessage? openBveState;
    private DateTimeOffset lastOpenRailsProbeAt = DateTimeOffset.MinValue;
    private DateTimeOffset lastOpenBveConnectAt = DateTimeOffset.MinValue;
    private bool openBveConnectWaitingLogged;
    private string lastPublishedDeckKey = "";
    private string simulatorStatus = "No simulator ready";
    private bool lastAutoTargetActive;
    private bool deckNeutralizedSinceApiLost;
    private bool autoAxisSuppressedUntilApiReadyLogged;
    private bool speedHoldArmed;
    private bool speedHoldAutoPilot;
    private double speedHoldTargetKmh = 80;
    private double speedHoldCruiseTargetKmh = 80;
    private double speedHoldOutput = SpeedHoldNeutral;
    private string speedHoldMode = "off";
    private string speedHoldLastLog = "";
    private double? lastTelemetrySpeedKmh;
    private DateTimeOffset? lastTelemetrySpeedAt;
    private long lastTelemetryGeneration = -1;
    private long speedHoldGeneration = -1;
    private TswSpeedLimitTelemetry? lastTelemetrySpeedLimit;
    private TswSpeedLimitTelemetry? lastTelemetryNextSpeedLimit;
    private string? lastTelemetrySignalAspect;
    private double? lastTelemetrySignalDistanceMeters;
    private double? previousTelemetrySpeedKmh;
    private TswSpeedLimitTelemetry? previousTelemetrySpeedLimit;
    private DateTimeOffset lastScenarioResetDetectedAt = DateTimeOffset.MinValue;
    private StreamWriter? runRecordingWriter;
    private string? runRecordingPath;
    private DateTimeOffset? runRecordingStartedAt;
    private DateTimeOffset? runRecordingPreviousAt;
    private double? runRecordingPreviousSpeedKmh;
    private CancellationTokenSource? pendingDeckNeutralizeCts;
    private CancellationTokenSource? cts;
    private UdpClient? udp;
    private string pairingCode = "";
    private string pairingStatePath = "";

    public BridgeService(KeyboardProfile profile)
    {
        this.profile = profile;
        axisMapper = new TswAxisMapper(message => LogInfo(message));
        tswApi = new TswHttpApiClient(message => LogInfo(message));
        openRails = new OpenRailsClient();
        openBve = new OpenBveInputClient();
        gameStream = new GameStreamServer(message => LogInfo(message));
        LoadPairingState();
        tswApi.StatusChanged += OnApiStatusChanged;
        openBve.MessageReceived += OnOpenBveMessage;
        openBve.ConnectionChanged += OnOpenBveConnectionChanged;
    }

    public event EventHandler<BridgeLogEventArgs>? Log;
    public event EventHandler<BridgeStatusEventArgs>? StatusChanged;
    public event EventHandler<TswHttpApiStatusEventArgs>? ApiStatusChanged;
    public event EventHandler<SimulatorStatusEventArgs>? SimulatorStatusChanged;
    public event EventHandler<RunRecordingStatusEventArgs>? RunRecordingStatusChanged;

    private bool keyboardEnabled;

    public bool KeyboardEnabled
    {
        get => keyboardEnabled;
        set
        {
            if (keyboardEnabled == value)
            {
                return;
            }

            keyboardEnabled = value;
            axisMapper.Reset();
            LogInfo(value
                ? "TSW axis mapper armed; next lever packet will sync without sending keys."
                : "TSW axis mapper disarmed and reset.");
        }
    }
    public bool IsRunning => udp is not null;
    public int Port { get; private set; }
    public int GameStreamPort => Port + 1;
    public string PairingCode => pairingCode;
    public IPEndPoint? LastRemote { get; private set; }
    public bool AutoArmTrainSimWorld { get; set; } = true;
    public bool IsRunRecording => runRecordingWriter is not null;
    public string? CurrentRunRecordingPath => runRecordingPath;

    public Task<string> ProbeApiAsync() => tswApi.ProbeNowAsync();

    public async Task<string> ProbeSimulatorsAsync()
    {
        var tswTask = tswApi.ProbeNowAsync();
        var railsTask = openRails.ProbeAsync();
        var openBveTask = EnsureOpenBveConnectedAsync(CancellationToken.None);
        await Task.WhenAll(tswTask, railsTask, openBveTask);
        await ReevaluateActiveSimulatorAsync();
        var rails = await railsTask;
        return $"TSW: {await tswTask} | Open Rails: {rails.Status} | openBVE: {(openBve.IsConnected ? OpenBveStatusText() : "plugin not connected")}";
    }

    public async Task<string> SnapshotCabAsync()
    {
        var result = await tswApi.SnapshotCabAsync();
        await SendDeckCapabilitiesAsync();
        return result;
    }

    public string ToggleRunRecording(string reason)
    {
        if (runRecordingWriter is null)
        {
            StartRunRecording();
            return $"Run recording started: {runRecordingPath}";
        }

        var path = runRecordingPath;
        StopRunRecording(reason);
        return $"Run recording stopped ({reason}): {path}";
    }

    public async Task DisconnectDeckAsync(string reason)
    {
        var remote = LastRemote;
        if (remote is not null)
        {
            await SendDeckCommandAsync("disconnect", reason);
        }

        CancelDeckNeutralize();
        List<string> streamTokens;
        lock (deckRemotesSync)
        {
            streamTokens = deckSessions.Values.Select(session => session.StreamToken).ToList();
            deckRemotes.Clear();
            deckSessions.Clear();
        }
        foreach (var token in streamTokens)
        {
            gameStream.RevokeCapabilityToken(token);
        }

        LastRemote = null;
        axisMapper.Reset();
        pairedCommandNextAlternate.Clear();
        deckNeutralizedSinceApiLost = false;
        DisarmSpeedHold("decks released");
        LogInfo(remote is null
            ? $"Deck disconnect requested ({reason}); no deck was connected."
            : $"Disconnected deck at {remote.Address} ({reason}).");
        StatusChanged?.Invoke(this, new BridgeStatusEventArgs(IsRunning, Port, LastRemote));
    }

    public async Task StartAsync(int port)
    {
        if (IsRunning)
        {
            return;
        }

        if (port < 1024 || port > 65534)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "TrainDeck UDP port must leave room for the authenticated game stream port.");
        }

        Port = port;
        cts = new CancellationTokenSource();
        udp = new UdpClient(port);
        LogInfo($"Listening on UDP {port}.");
        LogInfo($"Tablet pairing code: {pairingCode} (enter this once in the TrainDeck tablet settings). Paired devices are authenticated thereafter.");
        try
        {
            gameStream.Start(GameStreamPort);
        }
        catch (Exception ex)
        {
            LogWarn($"Game view stream unavailable on TCP {GameStreamPort}: {ex.Message}");
        }
        StatusChanged?.Invoke(this, new BridgeStatusEventArgs(true, port, LastRemote));
        tswApi.Start();
        lastOpenRailsProbeAt = DateTimeOffset.MinValue;
        lastOpenBveConnectAt = DateTimeOffset.MinValue;
        _ = Task.Run(() => ReceiveLoopAsync(cts.Token));
        _ = Task.Run(() => TelemetryLoopAsync(cts.Token));
    }

    public void Stop()
    {
        cts?.Cancel();
        udp?.Dispose();
        udp = null;
        gameStream.Stop();
        cts?.Dispose();
        cts = null;
        CancelDeckNeutralize();
        StopRunRecording("bridge stopped");
        tswApi.Stop();
        try
        {
            openBve.DisconnectAsync().GetAwaiter().GetResult();
        }
        catch
        {
        }
        lock (simulatorSync)
        {
            activeSimulator = TrainSimulator.None;
            openBveState = null;
            lastPublishedDeckKey = "";
        }
        lock (deckRemotesSync)
        {
            deckRemotes.Clear();
            deckSessions.Clear();
        }
        LogInfo("Bridge stopped.");
        StatusChanged?.Invoke(this, new BridgeStatusEventArgs(false, Port, LastRemote));
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && udp is not null)
        {
            UdpReceiveResult result;
            try
            {
                result = await udp.ReceiveAsync(token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                LogWarn($"Receive warning: {ex.Message}");
                continue;
            }
            catch (Exception ex)
            {
                LogError($"Receive error: {ex.Message}");
                continue;
            }

            if (result.Buffer.Length > 4096)
            {
                LogWarn($"Ignored oversized packet from {result.RemoteEndPoint}.");
                continue;
            }

            var text = Encoding.UTF8.GetString(result.Buffer);
            HandleDatagram(text, result.RemoteEndPoint);
        }
    }

    private void HandleDatagram(string text, IPEndPoint remote)
    {
        TrainDeckMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<TrainDeckMessage>(text, JsonOptions.Default);
        }
        catch (JsonException)
        {
            LogWarn($"Ignored malformed packet from {remote}.");
            return;
        }

        if (message is null
            || message.Version != 1
            || !string.Equals(message.App, "TrainDeck", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ExpireDeckSessions();
        if (string.Equals(message.Type, "hello", StringComparison.OrdinalIgnoreCase))
        {
            HandleHello(message, remote);
            return;
        }

        DeckSession? session;
        lock (deckRemotesSync)
        {
            deckSessions.TryGetValue(remote, out session);
        }

        if (session is null
            || !string.Equals(session.Device, message.Device, StringComparison.Ordinal)
            || !string.Equals(session.Session, message.Session, StringComparison.Ordinal)
            || message.Sequence <= session.LastInboundSequence
            || !TrainDeckWireAuth.FixedTimeEquals(
                TrainDeckWireAuth.ComputeInbound(message, session.Secret), message.Auth))
        {
            LogWarn($"Ignored unauthenticated, stale, or replayed packet from {remote}.");
            return;
        }

        session.LastInboundSequence = message.Sequence;
        session.LastSeen = DateTimeOffset.UtcNow;
        LastRemote = remote;
        switch (message.Type)
        {
            case "button":
                HandleButton(message);
                break;
            case "axis":
                HandleAxis(message);
                break;
            case "pointer":
                HandlePointer(message);
                break;
        }
    }

    private void HandleHello(TrainDeckMessage message, IPEndPoint remote)
    {
        if (string.IsNullOrWhiteSpace(message.Device))
        {
            LogWarn($"Rejected tablet hello without a device id from {remote}.");
            return;
        }

        var device = message.Device.Trim();
        var paired = pairedDeviceSecrets.TryGetValue(device, out var secret);
        var authenticated = paired && TrainDeckWireAuth.FixedTimeEquals(
            TrainDeckWireAuth.ComputeInbound(message, secret!), message.Auth);
        var pairingRequested = !authenticated
            && !string.IsNullOrWhiteSpace(message.PairingCode)
            && string.Equals(message.PairingCode.Trim(), pairingCode, StringComparison.Ordinal);

        if (!authenticated && !pairingRequested)
        {
            LogWarn($"Tablet {device} needs pairing. Enter the pairing code shown in the bridge log, then reconnect.");
            return;
        }

        if (!authenticated)
        {
            secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            pairedDeviceSecrets[device] = secret;
            SavePairingState();
            LogInfo($"Paired tablet {device} at {remote.Address}.");
        }

        DeckSession? session = null;
        var replayedHello = false;
        lock (deckRemotesSync)
        {
            if (!pairingRequested
                && deckSessions.TryGetValue(remote, out var current)
                && string.Equals(current.Device, device, StringComparison.Ordinal)
                && string.Equals(current.Session, message.Session, StringComparison.Ordinal))
            {
                if (message.Sequence > current.LastInboundSequence)
                {
                    session = current;
                }
                else
                {
                    replayedHello = true;
                }
            }
        }
        if (replayedHello)
        {
            LogWarn($"Ignored replayed tablet hello from {remote}.");
            return;
        }
        if (session is null)
        {
            session = CreateDeckSession(device, secret!, remote);
        }
        else
        {
            session.LastInboundSequence = message.Sequence;
        }
        session.LastSeen = DateTimeOffset.UtcNow;
        session.StreamExpiresAt = gameStream.RefreshCapabilityToken(session.StreamToken);
        _ = SendSessionMessageAsync(session, pairingRequested ? "pair" : "session");
        var endpointChanged = LastRemote is null || !LastRemote.Equals(remote);
        LastRemote = remote;
        if (endpointChanged)
        {
            StatusChanged?.Invoke(this, new BridgeStatusEventArgs(IsRunning, Port, LastRemote));
            LogInfo($"Tablet connected: {device} at {remote.Address}.");
            if (CurrentActiveSimulator() == TrainSimulator.None)
            {
                ScheduleDeckNeutralize("no simulator cab is ready");
            }
        }
        _ = SendDeckCapabilitiesAsync();
    }

    private DeckSession CreateDeckSession(string device, string secret, IPEndPoint remote)
    {
        lock (deckRemotesSync)
        {
            foreach (var old in deckSessions.Where(item => string.Equals(item.Value.Device, device, StringComparison.Ordinal)).Select(item => item.Key).ToList())
            {
                gameStream.RevokeCapabilityToken(deckSessions[old].StreamToken);
                deckSessions.Remove(old);
                deckRemotes.Remove(old);
            }

            var session = new DeckSession
            {
                Device = device,
                Secret = secret,
                Session = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).TrimEnd('='),
                StreamToken = gameStream.CreateCapabilityToken(),
                LastSeen = DateTimeOffset.UtcNow,
                Remote = remote
            };
            deckSessions[remote] = session;
            deckRemotes.Add(remote);
            return session;
        }
    }

    private void HandleButton(TrainDeckMessage message)
    {
        var state = message.State ?? "";
        var command = message.Command ?? "";
        var label = message.Label ?? command;

        var simulator = CurrentActiveSimulator();
        if (simulator == TrainSimulator.TrainSimWorld && HandleRunRecorderButton(command, state))
        {
            return;
        }

        if (simulator == TrainSimulator.TrainSimWorld && HandleSpeedHoldButton(command, state))
        {
            return;
        }

        if (TryHandleMouseButton(command, state, label))
        {
            return;
        }

        if (simulator == TrainSimulator.OpenRails && TryHandleOpenRailsButton(command, state, label))
        {
            return;
        }

        if (simulator == TrainSimulator.OpenBve && IsOpenBveButton(command))
        {
            _ = SendOpenBveButtonAsync(command, state, label);
            return;
        }

        var mapped = profile.Buttons.TryGetValue(command, out var binding);
        var handledByApi = simulator == TrainSimulator.TrainSimWorld && tswApi.IsReady && IsButtonHandledByApi(command);
        var target = handledByApi ? "api" : mapped ? binding!.Key : "unmapped";

        LogInfo($"button {state,-4} {command,-18} ({label}) -> {target}");

        if (handledByApi)
        {
            if (string.Equals(state, "down", StringComparison.OrdinalIgnoreCase)
                && tswApi.TryMapButton(ResolveApiButtonCommand(command), out var apiCommand))
            {
                _ = tswApi.SendButtonAsync(apiCommand);
                var controls = string.Join(", ", apiCommand.Steps.Select(step => step.ControlName));
                LogInfo($"api    button {command,-12} -> {apiCommand.SourceCommand}: {controls}");
            }

            return;
        }

        if (!mapped)
        {
            return;
        }

        if (IsUnassignedKey(binding!.Key))
        {
            LogInfo($"send   {binding.Key,-18} skipped; command is not assigned in the keyboard profile.");
            return;
        }

        var focused = EnsureKeyboardTargetForButton();
        if (!focused)
        {
            LogWarn($"send   {binding!.Key,-18} skipped; active simulator could not be focused. foreground={ForegroundAppDetector.DescribeForeground()}");
            return;
        }

        if (string.Equals(state, "down", StringComparison.OrdinalIgnoreCase))
        {
            KeyboardOutput.KeyDown(binding!.Key);
        }
        else if (string.Equals(state, "up", StringComparison.OrdinalIgnoreCase))
        {
            KeyboardOutput.KeyUp(binding!.Key);
        }

        LogInfo($"send   {binding!.Key,-18} focused={focused} foreground={ForegroundAppDetector.DescribeForeground()} {KeyboardOutput.LastSummary}");
    }

    private bool IsButtonHandledByApi(string command)
    {
        var pair = FindPairedCommand(command);
        if (pair is not null && string.Equals(command, pair.ToggleCommand, StringComparison.OrdinalIgnoreCase))
        {
            return tswApi.IsButtonMapped(pair.PrimaryCommand) || tswApi.IsButtonMapped(pair.AlternateCommand);
        }

        if (tswApi.IsButtonMapped(command))
        {
            return true;
        }

        return false;
    }

    private bool TryHandleOpenRailsButton(string command, string state, string label)
    {
        var capabilities = openRails.CurrentSnapshot.Capabilities;
        if (capabilities is null || !capabilities.Buttons.ContainsKey(command))
        {
            return false;
        }

        var pressed = string.Equals(state, "down", StringComparison.OrdinalIgnoreCase);
        if (!pressed && !string.Equals(state, "up", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        _ = SendOpenRailsButtonAsync(command, pressed, label);
        return true;
    }

    private async Task SendOpenRailsButtonAsync(string command, bool pressed, string label)
    {
        var result = await openRails.SetButtonAsync(command, pressed);
        LogInfo($"Open Rails button {(pressed ? "down" : "up"),-4} {command,-18} ({label}) -> {result.Status}");
    }

    private async Task SendOpenBveButtonAsync(string command, string state, string label)
    {
        try
        {
            var down = string.Equals(state, "down", StringComparison.OrdinalIgnoreCase);
            if (!down && !string.Equals(state, "up", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            await openBve.SendButtonAsync(command, down);
            LogInfo($"openBVE button {state,-4} {command,-18} ({label})");
        }
        catch (Exception ex)
        {
            LogWarn($"openBVE button {command} failed: {ex.Message}");
        }
    }

    private static bool IsOpenBveButton(string command)
        => OpenBveButtons.Contains(command, StringComparer.OrdinalIgnoreCase);

    private static readonly string[] OpenBveButtons =
    [
        "horn", "horn_primary", "horn_secondary", "horn_music", "door_left", "door_close_left",
        "door_right", "door_close_right", "headlights", "wipers", "wiper_up", "wiper_down",
        "sander", "engine_start", "engine_stop", "pantograph_up", "pantograph_down", "mcb_close",
        "mcb_open", "afb", "alerter", "aws_reset", "sifa_reset", "pzb_ack", "pzb_free",
        "pzb_override", "parking_brake", "emergency_brake", "pause", "map", "camera_1", "camera_2", "camera_3"
    ];

    private bool HandleSpeedHoldButton(string command, string state)
    {
        if (!command.StartsWith("td_speed_hold_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(state, "down", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        switch (command.ToLowerInvariant())
        {
            case "td_speed_hold_toggle":
                if (speedHoldArmed && !speedHoldAutoPilot)
                {
                    DisarmSpeedHold("tablet");
                }
                else
                {
                    ArmSpeedHold(lastTelemetrySpeedKmh ?? speedHoldCruiseTargetKmh, "tablet");
                }
                break;
            case "td_speed_hold_auto_pilot":
                if (speedHoldArmed && speedHoldAutoPilot)
                {
                    DisarmSpeedHold("auto pilot");
                }
                else
                {
                    ArmSpeedHold(lastTelemetrySpeedKmh ?? speedHoldCruiseTargetKmh, "auto pilot", autoPilot: true);
                }
                break;
            case "td_speed_hold_set_current":
                if (lastTelemetrySpeedKmh is { } current)
                {
                    SetSpeedHoldTarget(current, "current speed");
                }
                break;
            case "td_speed_hold_set_limit":
                if (lastTelemetrySpeedLimit is { } currentLimit)
                {
                    SetSpeedHoldTarget(currentLimit.NextSpeedLimitKmh, "speed limit");
                }
                break;
            case "td_speed_hold_set_next":
                if (lastTelemetryNextSpeedLimit is { } nextLimit)
                {
                    SetSpeedHoldTarget(nextLimit.NextSpeedLimitKmh, "next speed limit");
                }
                break;
            case "td_speed_hold_minus_5":
                NudgeSpeedHoldTarget(-5);
                break;
            case "td_speed_hold_minus_1":
                NudgeSpeedHoldTarget(-1);
                break;
            case "td_speed_hold_plus_1":
                NudgeSpeedHoldTarget(1);
                break;
            case "td_speed_hold_plus_5":
                NudgeSpeedHoldTarget(5);
                break;
        }

        return true;
    }

    private bool HandleRunRecorderButton(string command, string state)
    {
        if (!string.Equals(command, "td_run_record_toggle", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(state, "down", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        ToggleRunRecording("tablet");

        return true;
    }

    private void StartRunRecording()
    {
        var runDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TrainDeck",
            "runs");
        Directory.CreateDirectory(runDir);

        runRecordingPath = Path.Combine(runDir, $"traindeck-run-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        runRecordingWriter = new StreamWriter(runRecordingPath, append: false, Encoding.UTF8);
        runRecordingStartedAt = DateTimeOffset.UtcNow;
        runRecordingPreviousAt = null;
        runRecordingPreviousSpeedKmh = null;
        runRecordingWriter.WriteLine(string.Join(",",
        [
            "timestampUtc",
            "elapsedSeconds",
            "speedKmh",
            "accelerationMps2",
            "speedLimitKmh",
            "nextSpeedLimitKmh",
            "nextSpeedLimitDistanceM",
            "gradient",
            "signalAspect",
            "signalDistanceM",
            "powerHandleInput",
            "powerHandleNormalized",
            "reverser",
            "emergencyBrake",
            "dra",
            "brakeHold",
            "doorReleaseLeft",
            "doorReleaseRight",
            "tpwsBrakeDemand",
            "tdHoldArmed",
            "tdAutoPilot",
            "tdTargetKmh",
            "tdOutput",
            "tdMode"
        ]));
        runRecordingWriter.Flush();
        RunRecordingStatusChanged?.Invoke(this, new RunRecordingStatusEventArgs(true, runRecordingPath, TimeSpan.Zero));
        LogInfo($"Run recording started: {runRecordingPath}");
    }

    private void StopRunRecording(string reason)
    {
        if (runRecordingWriter is null)
        {
            return;
        }

        var path = runRecordingPath;
        runRecordingWriter.Dispose();
        runRecordingWriter = null;
        runRecordingPath = null;
        runRecordingStartedAt = null;
        runRecordingPreviousAt = null;
        runRecordingPreviousSpeedKmh = null;
        RunRecordingStatusChanged?.Invoke(this, new RunRecordingStatusEventArgs(false, path, null));
        LogInfo($"Run recording stopped ({reason}): {path}");
    }

    private void ArmSpeedHold(double targetKmh, string reason)
        => ArmSpeedHold(targetKmh, reason, autoPilot: false);

    private void ArmSpeedHold(double targetKmh, string reason, bool autoPilot)
    {
        if (CurrentActiveSimulator() != TrainSimulator.TrainSimWorld || !tswApi.IsReady || !tswApi.HasActiveActor
            || !tswApi.IsAxisMapped("throttle") || lastTelemetryGeneration != tswApi.CabGeneration
            || !HasFreshAssistTelemetry(lastTelemetrySpeedAt, DateTimeOffset.UtcNow))
        {
            LogWarn("TD Speed Hold skipped; current TSW cab, throttle capability and fresh speed telemetry are required.");
            return;
        }

        var requestedTarget = ClampSpeedHoldTarget(targetKmh);
        speedHoldCruiseTargetKmh = autoPilot ? SpeedHoldMaxTargetKmh : requestedTarget;
        speedHoldTargetKmh = autoPilot ? CalculateAutoPilotTargetKmh(requestedTarget) : speedHoldCruiseTargetKmh;
        speedHoldAutoPilot = autoPilot;
        speedHoldGeneration = lastTelemetryGeneration;
        speedHoldArmed = true;
        speedHoldMode = autoPilot ? "auto" : "armed";
        speedHoldOutput = SpeedHoldNeutral;
        LogSpeedHold($"{(autoPilot ? "auto pilot armed" : "armed")} at {speedHoldTargetKmh:0} km/h ({reason})");
    }

    private void DisarmSpeedHold(string reason, bool neutralize = true)
    {
        if (!speedHoldArmed && string.Equals(speedHoldMode, "off", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        speedHoldArmed = false;
        speedHoldAutoPilot = false;
        speedHoldMode = "off";
        speedHoldOutput = SpeedHoldNeutral;
        LogSpeedHold($"disarmed ({reason})");
        if (neutralize && speedHoldGeneration == tswApi.CabGeneration
            && tswApi.IsReady && tswApi.HasActiveActor && tswApi.IsAxisMapped("throttle"))
        {
            _ = SendSpeedHoldAxisAsync(SpeedHoldNeutral);
        }
    }

    private void SetSpeedHoldTarget(double targetKmh, string reason)
    {
        speedHoldCruiseTargetKmh = ClampSpeedHoldTarget(targetKmh);
        speedHoldTargetKmh = speedHoldCruiseTargetKmh;
        speedHoldAutoPilot = false;
        if (!speedHoldArmed)
        {
            ArmSpeedHold(speedHoldTargetKmh, reason);
            return;
        }

        LogSpeedHold($"target {speedHoldTargetKmh:0} km/h ({reason})");
    }

    private void NudgeSpeedHoldTarget(double deltaKmh)
    {
        var keepAutoPilot = speedHoldAutoPilot;
        speedHoldCruiseTargetKmh = ClampSpeedHoldTarget(speedHoldCruiseTargetKmh + deltaKmh);
        speedHoldTargetKmh = speedHoldCruiseTargetKmh;
        if (!speedHoldArmed)
        {
            ArmSpeedHold(speedHoldCruiseTargetKmh, deltaKmh > 0 ? $"+{deltaKmh:0}" : $"{deltaKmh:0}", autoPilot: keepAutoPilot);
            return;
        }

        speedHoldAutoPilot = keepAutoPilot;
        LogSpeedHold($"target {speedHoldCruiseTargetKmh:0} km/h ({(deltaKmh > 0 ? $"+{deltaKmh:0}" : $"{deltaKmh:0}")})");
    }

    private async Task UpdateSpeedHoldAsync(double currentSpeedKmh)
    {
        if (!speedHoldArmed)
        {
            speedHoldMode = "off";
            speedHoldOutput = SpeedHoldNeutral;
            return;
        }

        if (!tswApi.IsReady || !tswApi.HasActiveActor || !tswApi.IsAxisMapped("throttle")
            || speedHoldGeneration != tswApi.CabGeneration
            || !HasFreshAssistTelemetry(lastTelemetrySpeedAt, DateTimeOffset.UtcNow))
        {
            DisarmSpeedHold("cab or fresh speed telemetry unavailable; take manual control", neutralize: false);
            return;
        }

        if (speedHoldAutoPilot)
        {
            speedHoldTargetKmh = CalculateAutoPilotTargetKmh(currentSpeedKmh);
        }

        var error = speedHoldTargetKmh - currentSpeedKmh;
        var (output, mode) = CalculateSpeedHoldOutput(error);

        output = Math.Clamp(output, 0.08, SpeedHoldPowerMax);
        speedHoldMode = speedHoldAutoPilot ? $"auto-{mode}" : mode;
        speedHoldOutput = output;
        await SendSpeedHoldAxisAsync(output);

        var summary = $"{speedHoldMode}:{speedHoldTargetKmh:0}:{currentSpeedKmh:0}:{output:0.000}";
        if (!string.Equals(summary, speedHoldLastLog, StringComparison.OrdinalIgnoreCase))
        {
            speedHoldLastLog = summary;
            LogInfo($"TD Hold {speedHoldMode,-10} target={speedHoldTargetKmh:0} km/h speed={currentSpeedKmh:0.0} km/h throttle={output:0.000}");
        }
    }

    internal static bool HasFreshAssistTelemetry(DateTimeOffset? sampleAt, DateTimeOffset now)
        => sampleAt is not null && now >= sampleAt.Value && now - sampleAt.Value <= MaxAssistTelemetryAge;

    private double CalculateAutoPilotTargetKmh(double currentSpeedKmh)
    {
        var target = lastTelemetrySpeedLimit is null
            ? Math.Min(speedHoldCruiseTargetKmh, ClampSpeedHoldTarget(currentSpeedKmh))
            : speedHoldCruiseTargetKmh;

        if (lastTelemetrySpeedLimit is { } currentLimit)
        {
            target = Math.Min(target, ClampSpeedHoldTarget(currentLimit.NextSpeedLimitKmh - AutoPilotLimitBufferKmh));
        }

        if (lastTelemetryNextSpeedLimit is { } nextLimit)
        {
            var nextTargetKmh = ClampSpeedHoldTarget(nextLimit.NextSpeedLimitKmh - AutoPilotLimitBufferKmh);
            if (nextTargetKmh < target)
            {
                target = currentSpeedKmh >= nextTargetKmh - AutoPilotUpcomingLimitHoldWindowKmh
                    ? Math.Min(target, nextTargetKmh)
                    : ApplyBrakeCurveTarget(target, currentSpeedKmh, nextTargetKmh, nextLimit.DistanceMeters);
            }
        }

        if (IsStopSignal(lastTelemetrySignalAspect)
            && lastTelemetrySignalDistanceMeters is { } signalDistanceMeters
            && signalDistanceMeters > 0)
        {
            target = signalDistanceMeters <= AutoPilotStopSignalBufferMeters
                ? 0
                : ApplyStopSignalCurveTarget(target, currentSpeedKmh, signalDistanceMeters - AutoPilotStopSignalBufferMeters);
        }

        return ClampSpeedHoldTarget(target);
    }

    private static (double Output, string Mode) CalculateSpeedHoldOutput(double errorKmh)
    {
        if (errorKmh < -SpeedHoldDeadbandKmh)
        {
            var overspeed = Math.Min(25, Math.Abs(errorKmh) - SpeedHoldDeadbandKmh);
            return (SpeedHoldNeutral - Math.Min(0.42, 0.06 + overspeed * 0.024), "brake");
        }

        if (errorKmh <= SpeedHoldFeatherHoldKmh)
        {
            return (SpeedHoldNeutral, "hold");
        }

        if (errorKmh < SpeedHoldDeadbandKmh)
        {
            return (Lerp(SpeedHoldNeutral, 0.60, (errorKmh - SpeedHoldFeatherHoldKmh) / (SpeedHoldDeadbandKmh - SpeedHoldFeatherHoldKmh)), "feather");
        }

        if (errorKmh <= 2.0)
        {
            return (Lerp(0.60, 0.75, (errorKmh - SpeedHoldDeadbandKmh) / 1.0), "feather");
        }

        if (errorKmh <= SpeedHoldFeatherWindowKmh)
        {
            return (Lerp(0.75, 0.875, (errorKmh - 2.0) / (SpeedHoldFeatherWindowKmh - 2.0)), "feather");
        }

        if (errorKmh <= SpeedHoldFullPowerErrorKmh)
        {
            return (Lerp(0.875, SpeedHoldPowerMax, (errorKmh - SpeedHoldFeatherWindowKmh) / (SpeedHoldFullPowerErrorKmh - SpeedHoldFeatherWindowKmh)), "power");
        }

        return (SpeedHoldPowerMax, "power");
    }

    private static double ApplyBrakeCurveTarget(double currentTargetKmh, double currentSpeedKmh, double requiredTargetKmh, double distanceMeters)
    {
        var curveTargetKmh = BrakeCurveTargetKmh(currentSpeedKmh, requiredTargetKmh, distanceMeters);
        return Math.Min(currentTargetKmh, Math.Max(requiredTargetKmh, curveTargetKmh));
    }

    private static double ApplyStopSignalCurveTarget(double currentTargetKmh, double currentSpeedKmh, double distanceMeters)
    {
        var curveTargetKmh = BrakeCurveTargetKmh(currentSpeedKmh, 0, distanceMeters);
        return Math.Min(currentTargetKmh, Math.Min(currentSpeedKmh, Math.Max(0, curveTargetKmh)));
    }

    private static double BrakeCurveTargetKmh(double currentSpeedKmh, double targetSpeedKmh, double distanceMeters)
    {
        var currentMps = Math.Max(0, currentSpeedKmh / 3.6);
        var targetMps = Math.Max(0, targetSpeedKmh / 3.6);
        if (currentMps <= targetMps || distanceMeters <= AutoPilotBrakeMarginMeters)
        {
            return targetSpeedKmh;
        }

        var usableMeters = distanceMeters - (currentMps * AutoPilotReactionSeconds) - AutoPilotBrakeMarginMeters;
        if (usableMeters <= 0)
        {
            return targetSpeedKmh;
        }

        var curveMps = Math.Sqrt((targetMps * targetMps) + (2 * AutoPilotBrakeDecelMps2 * usableMeters));
        return Math.Max(targetSpeedKmh, curveMps * 3.6);
    }

    private static double Lerp(double start, double end, double amount)
    {
        return start + (end - start) * Math.Clamp(amount, 0, 1);
    }

    private static bool IsStopSignal(string? signalAspect)
    {
        return string.Equals(signalAspect, "Stop", StringComparison.OrdinalIgnoreCase);
    }

    private async Task SendSpeedHoldAxisAsync(double value)
    {
        if (tswApi.TryMapAxis("throttle", value, out var command, force: true))
        {
            await tswApi.SendAxisAsync(command);
        }
    }

    private static double ClampSpeedHoldTarget(double targetKmh)
    {
        if (!double.IsFinite(targetKmh))
        {
            return 80;
        }

        return Math.Round(Math.Clamp(targetKmh, SpeedHoldMinTargetKmh, SpeedHoldMaxTargetKmh));
    }

    private void LogSpeedHold(string message)
    {
        speedHoldLastLog = "";
        LogInfo($"TD Hold {message}");
    }

    private static bool IsSpeedHoldManualOverride(string? control)
    {
        return string.Equals(control, "throttle", StringComparison.OrdinalIgnoreCase)
            || string.Equals(control, "dynamic_brake", StringComparison.OrdinalIgnoreCase)
            || string.Equals(control, "train_brake", StringComparison.OrdinalIgnoreCase)
            || string.Equals(control, "independent_brake", StringComparison.OrdinalIgnoreCase)
            || string.Equals(control, "afb", StringComparison.OrdinalIgnoreCase);
    }

    private string ResolveApiButtonCommand(string command)
    {
        var pair = FindPairedCommand(command);
        if (pair is null)
        {
            return command;
        }

        if (string.Equals(command, pair.ToggleCommand, StringComparison.OrdinalIgnoreCase))
        {
            return TogglePairedCommand(pair);
        }

        UpdatePairAfterExplicitCommand(pair, command);
        return command;
    }

    private string TogglePairedCommand(PairedCommand pair)
    {
        var nextAlternate = pairedCommandNextAlternate.TryGetValue(pair.ToggleCommand, out var stored) && stored;
        var preferred = nextAlternate ? pair.AlternateCommand : pair.PrimaryCommand;
        var fallback = nextAlternate ? pair.PrimaryCommand : pair.AlternateCommand;
        var resolved = tswApi.IsButtonMapped(preferred) || !tswApi.IsButtonMapped(fallback)
            ? preferred
            : fallback;
        UpdatePairAfterExplicitCommand(pair, resolved);
        return resolved;
    }

    private void UpdatePairAfterExplicitCommand(PairedCommand pair, string command)
    {
        pairedCommandNextAlternate[pair.ToggleCommand] =
            string.Equals(command, pair.PrimaryCommand, StringComparison.OrdinalIgnoreCase);
    }

    private static PairedCommand? FindPairedCommand(string command)
    {
        return PairedCommands.FirstOrDefault(pair =>
            string.Equals(command, pair.ToggleCommand, StringComparison.OrdinalIgnoreCase)
            || string.Equals(command, pair.PrimaryCommand, StringComparison.OrdinalIgnoreCase)
            || string.Equals(command, pair.AlternateCommand, StringComparison.OrdinalIgnoreCase));
    }

    private bool TryHandleMouseButton(string command, string state, string label)
    {
        var button = command.ToLowerInvariant() switch
        {
            "mouse_left" => "left",
            "mouse_right" => "right",
            "mouse_middle" => "middle",
            _ => ""
        };

        if (button.Length == 0)
        {
            return false;
        }

        var focused = EnsureKeyboardTargetForButton();
        if (!focused)
        {
            LogWarn($"mouse  {state,-4} {command,-18} ({label}) skipped; active simulator could not be focused. foreground={ForegroundAppDetector.DescribeForeground()}");
            return true;
        }

        if (string.Equals(state, "down", StringComparison.OrdinalIgnoreCase))
        {
            KeyboardOutput.MouseButtonDown(button);
        }
        else if (string.Equals(state, "up", StringComparison.OrdinalIgnoreCase))
        {
            KeyboardOutput.MouseButtonUp(button);
        }

        LogInfo($"mouse  {state,-4} {command,-18} ({label}) focused={focused} foreground={ForegroundAppDetector.DescribeForeground()} {KeyboardOutput.LastSummary}");
        return true;
    }

    private bool EnsureKeyboardTargetForButton()
    {
        var simulator = CurrentActiveSimulator();
        if (simulator is TrainSimulator.OpenRails or TrainSimulator.OpenBve)
        {
            return (KeyboardEnabled || AutoArmTrainSimWorld)
                && (ForegroundAppDetector.IsForeground(simulator) || ForegroundAppDetector.Focus(simulator));
        }

        if (KeyboardEnabled)
        {
            return ForegroundAppDetector.IsTrainSimWorldForeground()
                || ForegroundAppDetector.FocusTrainSimWorld();
        }

        if (!AutoArmTrainSimWorld)
        {
            return false;
        }

        var active = ForegroundAppDetector.IsTrainSimWorldForeground();
        if (!active)
        {
            active = ForegroundAppDetector.FocusTrainSimWorld();
        }

        if (active != lastAutoTargetActive)
        {
            lastAutoTargetActive = active;
            axisMapper.Reset();
            LogInfo(active
                ? "Auto-armed: Train Sim World is foreground. Next lever packet syncs without sending keys."
                : "Auto-disarmed: Train Sim World is not foreground.");
        }

        return active;
    }

    private void HandleAxis(TrainDeckMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Control) || message.Value is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var value = message.Value.Value;
        var simulator = CurrentActiveSimulator();
        if (simulator == TrainSimulator.OpenRails)
        {
            _ = SendOpenRailsAxisAsync(message.Control, value);
            LogAxis(message.Control, value, now);
            return;
        }
        if (simulator == TrainSimulator.OpenBve)
        {
            if (IsOpenBveAxis(message.Control))
            {
                _ = SendOpenBveAxisAsync(message.Control, value);
                LogAxis(message.Control, value, now);
            }
            else
            {
                LogWarn($"openBVE ignored unsupported axis {message.Control}.");
            }

            return;
        }

        if (speedHoldArmed && IsSpeedHoldManualOverride(message.Control))
        {
            DisarmSpeedHold($"manual {message.Control}", neutralize: false);
        }

        var handledByApi = simulator == TrainSimulator.TrainSimWorld && !KeyboardEnabled && tswApi.IsReady && tswApi.IsAxisMapped(message.Control);
        if (handledByApi && tswApi.TryMapAxis(message.Control, value, out var apiCommand))
        {
            _ = tswApi.SendAxisAsync(apiCommand);
            var values = string.Join(", ", apiCommand.Outputs.Select(output => $"{output.ControlName}={output.Value:0.000}"));
            LogInfo($"api    axis {message.Control,-12} -> {values}");
        }

        if (!handledByApi && ShouldSendKeyboardAxis())
        {
            var focused = ForegroundAppDetector.FocusTrainSimWorld();
            KeyboardOutput.ClearLastSummary();
            axisMapper.HandleAxis(message.Control, value);
            if (KeyboardOutput.LastSummary != "No key sent yet.")
            {
                LogInfo($"send   axis {message.Control,-12} focusTsw={focused} foreground={ForegroundAppDetector.DescribeForeground()} {KeyboardOutput.LastSummary}");
            }
        }

        LogAxis(message.Control, value, now);
    }

    private void LogAxis(string control, double value, DateTimeOffset now)
    {
        if (!axisLogState.TryGetValue(control, out var previous)
            || Math.Abs(previous.Value - value) >= 0.025
            || now - previous.At > TimeSpan.FromSeconds(1))
        {
            axisLogState[control] = new AxisLog(value, now);
            LogInfo($"axis   {control,-18} {value,7:0.000}");
        }
    }

    private async Task SendOpenRailsAxisAsync(string control, double value)
    {
        var result = await openRails.SetAxisAsync(control, value);
        if (!result.Sent)
        {
            LogWarn(result.Status);
        }
    }

    private async Task SendOpenBveAxisAsync(string control, double value)
    {
        try
        {
            await openBve.SendAxisAsync(control, value);
        }
        catch (Exception ex)
        {
            LogWarn($"openBVE axis {control} failed: {ex.Message}");
        }
    }

    private static bool IsOpenBveAxis(string control)
        => control.Equals("reverser", StringComparison.OrdinalIgnoreCase)
            || control.Equals("throttle", StringComparison.OrdinalIgnoreCase)
            || control.Equals("power", StringComparison.OrdinalIgnoreCase)
            || control.Equals("train_brake", StringComparison.OrdinalIgnoreCase)
            || control.Equals("brake", StringComparison.OrdinalIgnoreCase);

    private void HandlePointer(TrainDeckMessage message)
    {
        if (string.Equals(message.Action, "scroll", StringComparison.OrdinalIgnoreCase))
        {
            HandlePointerScroll(message);
            return;
        }

        var dx = message.DeltaX ?? 0;
        var dy = message.DeltaY ?? 0;
        if (Math.Abs(dx) < 0.1 && Math.Abs(dy) < 0.1)
        {
            return;
        }

        var focused = EnsureKeyboardTargetForButton();
        if (!focused)
        {
            LogWarn($"pointer move skipped; active simulator could not be focused. foreground={ForegroundAppDetector.DescribeForeground()}");
            return;
        }

        var moveX = (int)Math.Round(Math.Max(-80, Math.Min(80, dx)));
        var moveY = (int)Math.Round(Math.Max(-80, Math.Min(80, dy)));
        KeyboardOutput.MouseMove(moveX, moveY);
        LogInfo($"pointer move {moveX,4},{moveY,4} focused={focused} foreground={ForegroundAppDetector.DescribeForeground()} {KeyboardOutput.LastSummary}");
    }

    private void HandlePointerScroll(TrainDeckMessage message)
    {
        var dy = message.DeltaY ?? 0;
        if (Math.Abs(dy) < 0.5)
        {
            return;
        }

        var focused = EnsureKeyboardTargetForButton();
        if (!focused)
        {
            LogWarn($"pointer scroll skipped; active simulator could not be focused. foreground={ForegroundAppDetector.DescribeForeground()}");
            return;
        }

        var wheel = (int)Math.Round(Math.Max(-8, Math.Min(8, -dy)) * 120);
        KeyboardOutput.MouseWheel(wheel);
        LogInfo($"pointer scroll {wheel,5} focused={focused} foreground={ForegroundAppDetector.DescribeForeground()} {KeyboardOutput.LastSummary}");
    }

    private void LogInfo(string message) => Log?.Invoke(this, new BridgeLogEventArgs("INFO", message));
    private void LogWarn(string message) => Log?.Invoke(this, new BridgeLogEventArgs("WARN", message));
    private void LogError(string message) => Log?.Invoke(this, new BridgeLogEventArgs("ERROR", message));

    private static bool IsUnassignedKey(string key)
    {
        return string.IsNullOrWhiteSpace(key)
            || string.Equals(key, "Unassigned", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "None", StringComparison.OrdinalIgnoreCase);
    }

    private bool ShouldSendKeyboardAxis()
    {
        if (KeyboardEnabled)
        {
            return true;
        }

        if (!AutoArmTrainSimWorld)
        {
            return false;
        }

        if (!tswApi.IsReady)
        {
            if (!autoAxisSuppressedUntilApiReadyLogged)
            {
                autoAxisSuppressedUntilApiReadyLogged = true;
                axisMapper.Reset();
                LogInfo("Auto-arm axis output waiting for TSW HTTP API. Use explicit keyboard output to force key-based lever fallback.");
            }

            return false;
        }

        var active = ForegroundAppDetector.IsTrainSimWorldForeground();
        if (active != lastAutoTargetActive)
        {
            lastAutoTargetActive = active;
            axisMapper.Reset();
            LogInfo(active
                ? "Auto-armed: Train Sim World is foreground. Next lever packet syncs without sending keys."
                : "Auto-disarmed: Train Sim World is not foreground.");
        }

        return active;
    }

    public void Dispose()
    {
        Stop();
        tswApi.Dispose();
        openRails.Dispose();
        openBve.DisposeAsync().AsTask().GetAwaiter().GetResult();
        gameStream.Dispose();
    }

    private void OnApiStatusChanged(object? sender, TswHttpApiStatusEventArgs e)
    {
        ApiStatusChanged?.Invoke(this, e);
        _ = ReevaluateActiveSimulatorAsync();

        if (e.Ready)
        {
            if (speedHoldArmed && speedHoldGeneration != tswApi.CabGeneration)
                DisarmSpeedHold("cab or game instance changed; take manual control", neutralize: false);
            autoAxisSuppressedUntilApiReadyLogged = false;
            deckNeutralizedSinceApiLost = false;
            pairedCommandNextAlternate.Clear();
            CancelDeckNeutralize();
            return;
        }

        if (LastRemote is null || CurrentActiveSimulator() != TrainSimulator.TrainSimWorld)
        {
            axisMapper.Reset();
            DisarmSpeedHold(e.Status);
            return;
        }

        DisarmSpeedHold(e.Status);
        if (deckNeutralizedSinceApiLost)
        {
            return;
        }

        ScheduleDeckNeutralize(e.Status);
    }

    private void ScheduleDeckNeutralize(string reason)
    {
        if (LastRemote is null || deckNeutralizedSinceApiLost)
        {
            return;
        }

        CancelDeckNeutralize();
        pendingDeckNeutralizeCts = new CancellationTokenSource();
        var token = pendingDeckNeutralizeCts.Token;
        _ = Task.Run(() => NeutralizeDeckAfterDelayAsync(reason, token), token);
    }

    private async Task NeutralizeDeckAfterDelayAsync(string reason, CancellationToken token)
    {
        try
        {
            await Task.Delay(DeckNeutralizeDelay, token);
            while (!token.IsCancellationRequested && CurrentActiveSimulator() == TrainSimulator.None)
            {
                var tswRunning = ForegroundAppDetector.IsTrainSimWorldRunning();
                if (!tswRunning || ForegroundAppDetector.IsTrainSimWorldForeground())
                {
                    deckNeutralizedSinceApiLost = true;
                    axisMapper.Reset();
                    await SendDeckCommandAsync("reset_axes", reason);
                    return;
                }

                LogInfo($"tablet reset held; TSW is backgrounded. foreground={ForegroundAppDetector.DescribeForeground()}");
                await Task.Delay(TimeSpan.FromSeconds(3), token);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CancelDeckNeutralize()
    {
        pendingDeckNeutralizeCts?.Cancel();
        pendingDeckNeutralizeCts?.Dispose();
        pendingDeckNeutralizeCts = null;
    }

    private async Task TelemetryLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TelemetryInterval, token);
                var now = DateTimeOffset.UtcNow;
                if (now - lastOpenRailsProbeAt >= TimeSpan.FromSeconds(2))
                {
                    lastOpenRailsProbeAt = now;
                    await openRails.ProbeAsync(token);
                }
                if (!openBve.IsConnected && now - lastOpenBveConnectAt >= TimeSpan.FromSeconds(2))
                {
                    lastOpenBveConnectAt = now;
                    await EnsureOpenBveConnectedAsync(token);
                }
                await ReevaluateActiveSimulatorAsync();
                await SendDeckTelemetryAsync(token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!HasFreshAssistTelemetry(lastTelemetrySpeedAt, DateTimeOffset.UtcNow))
                    DisarmSpeedHold("telemetry monitor interrupted; take manual control", neutralize: false);
                LogWarn($"Simulator monitor error: {ex.Message}");
            }
        }
    }

    private async Task SendDeckTelemetryAsync(CancellationToken token)
    {
        ExpireDeckSessions();
        if (udp is null)
        {
            return;
        }

        var simulator = CurrentActiveSimulator();
        if (simulator == TrainSimulator.OpenRails)
        {
            await SendOpenRailsTelemetryAsync(token);
            return;
        }
        if (simulator == TrainSimulator.OpenBve)
        {
            await SendOpenBveTelemetryAsync(token);
            return;
        }
        if (simulator != TrainSimulator.TrainSimWorld || !tswApi.IsReady)
        {
            return;
        }

        var observedGeneration = tswApi.CabGeneration;
        var speedTask = tswApi.TryGetSpeedKmhAsync(token);
        var driverAidTask = tswApi.TryGetDriverAidTelemetryAsync(token);
        await Task.WhenAll(speedTask, driverAidTask);
        var speedKmh = await speedTask;
        if (speedKmh is null || !double.IsFinite(speedKmh.Value) || speedKmh.Value < 0
            || observedGeneration != tswApi.CabGeneration || !tswApi.HasActiveActor)
        {
            lastTelemetrySpeedAt = null;
            lastTelemetrySpeedKmh = null;
            lastTelemetrySpeedLimit = null;
            lastTelemetryNextSpeedLimit = null;
            lastTelemetrySignalAspect = null;
            lastTelemetrySignalDistanceMeters = null;
            DisarmSpeedHold("speed telemetry unavailable; take manual control", neutralize: false);
            return;
        }

        var driverAid = await driverAidTask;
        var speedLimit = driverAid?.Current;
        var nextSpeedLimit = driverAid?.Next;
        await DetectScenarioRestartAsync(speedKmh.Value, nextSpeedLimit ?? speedLimit);
        lastTelemetrySpeedKmh = speedKmh.Value;
        lastTelemetrySpeedAt = DateTimeOffset.UtcNow;
        lastTelemetryGeneration = observedGeneration;
        lastTelemetrySpeedLimit = speedLimit;
        lastTelemetryNextSpeedLimit = nextSpeedLimit;
        lastTelemetrySignalAspect = driverAid?.SignalAspect;
        lastTelemetrySignalDistanceMeters = driverAid?.SignalDistanceMeters;
        previousTelemetrySpeedKmh = speedKmh.Value;
        previousTelemetrySpeedLimit = nextSpeedLimit ?? speedLimit;
        if (speedHoldAutoPilot && speedLimit is null)
            DisarmSpeedHold("current speed limit unavailable; take manual control");
        await UpdateSpeedHoldAsync(speedKmh.Value);
        await WriteRunRecordingSampleAsync(DateTimeOffset.UtcNow, speedKmh.Value, driverAid, token);
        var recordingElapsed = runRecordingStartedAt is { } startedAt
            ? DateTimeOffset.UtcNow - startedAt
            : (TimeSpan?)null;
        var payload = new TrainDeckBridgeMessage
        {
            Type = "telemetry",
            SpeedKmh = speedKmh.Value,
            SpeedMph = speedKmh.Value * 0.621371,
            SpeedLimitKmh = speedLimit?.NextSpeedLimitKmh,
            SpeedLimitDistanceM = speedLimit?.DistanceMeters,
            NextSpeedLimitKmh = nextSpeedLimit?.NextSpeedLimitKmh,
            NextSpeedLimitDistanceM = nextSpeedLimit?.DistanceMeters,
            SpeedHoldArmed = speedHoldArmed,
            SpeedHoldAutoPilot = speedHoldAutoPilot,
            SpeedHoldTargetKmh = speedHoldArmed ? speedHoldTargetKmh : null,
            SpeedHoldOutput = speedHoldArmed ? speedHoldOutput : null,
            SpeedHoldMode = speedHoldMode,
            RunRecording = runRecordingWriter is not null,
            RunRecordingElapsedSeconds = recordingElapsed?.TotalSeconds,
            At = Environment.TickCount64
        };
        if (runRecordingWriter is not null)
        {
            RunRecordingStatusChanged?.Invoke(this, new RunRecordingStatusEventArgs(true, runRecordingPath, recordingElapsed));
        }

        try
        {
            foreach (var remote in DeckRemoteSnapshot())
            {
                DeckSession? session;
                lock (deckRemotesSync)
                {
                    deckSessions.TryGetValue(remote, out session);
                }
                if (session is null)
                {
                    continue;
                }

                await SendAuthenticatedAsync(session, payload, token);
            }
        }
        catch
        {
        }
    }

    private async Task SendOpenRailsTelemetryAsync(CancellationToken token)
    {
        var telemetry = openRails.CurrentSnapshot.Telemetry;
        if (telemetry?.SpeedKmh is null)
        {
            return;
        }
        await SendTelemetryPayloadAsync(new TrainDeckBridgeMessage
        {
            Type = "telemetry",
            SpeedKmh = telemetry.SpeedKmh,
            SpeedMph = telemetry.SpeedMph,
            SpeedLimitKmh = telemetry.SpeedLimitKmh,
            NextSpeedLimitKmh = telemetry.NextSpeedLimitKmh,
            NextSpeedLimitDistanceM = telemetry.NextSpeedLimitDistanceM,
            At = Environment.TickCount64
        }, token);
    }

    private async Task SendOpenBveTelemetryAsync(CancellationToken token)
    {
        var telemetry = CurrentOpenBveState();
        if (telemetry?.SpeedKmh is null)
        {
            return;
        }
        await SendTelemetryPayloadAsync(new TrainDeckBridgeMessage
        {
            Type = "telemetry",
            SpeedKmh = telemetry.SpeedKmh,
            SpeedMph = telemetry.SpeedKmh * 0.621371,
            At = Environment.TickCount64
        }, token);
    }

    private async Task SendTelemetryPayloadAsync(TrainDeckBridgeMessage payload, CancellationToken token)
    {
        foreach (var remote in DeckRemoteSnapshot())
        {
            DeckSession? session;
            lock (deckRemotesSync)
            {
                deckSessions.TryGetValue(remote, out session);
            }
            if (session is null)
            {
                continue;
            }
            try
            {
                await SendAuthenticatedAsync(session, payload, token);
            }
            catch (Exception ex)
            {
                LogWarn($"Simulator telemetry send failed: {ex.Message}");
            }
        }
    }

    private async Task WriteRunRecordingSampleAsync(
        DateTimeOffset at,
        double speedKmh,
        TswDriverAidTelemetry? driverAid,
        CancellationToken token)
    {
        if (runRecordingWriter is null || runRecordingStartedAt is not { } startedAt)
        {
            return;
        }

        var cab = await tswApi.TryGetCabTraceTelemetryAsync(token);
        var elapsed = (at - startedAt).TotalSeconds;
        double? accelerationMps2 = null;
        if (runRecordingPreviousAt is { } previousAt
            && runRecordingPreviousSpeedKmh is { } previousSpeed
            && (at - previousAt).TotalSeconds > 0)
        {
            accelerationMps2 = ((speedKmh - previousSpeed) / 3.6) / (at - previousAt).TotalSeconds;
        }

        runRecordingPreviousAt = at;
        runRecordingPreviousSpeedKmh = speedKmh;

        runRecordingWriter.WriteLine(CsvRow(
            at.ToString("O", CultureInfo.InvariantCulture),
            elapsed,
            speedKmh,
            accelerationMps2,
            driverAid?.Current?.NextSpeedLimitKmh,
            driverAid?.Next?.NextSpeedLimitKmh,
            driverAid?.Next?.DistanceMeters,
            driverAid?.Gradient,
            driverAid?.SignalAspect,
            driverAid?.SignalDistanceMeters,
            cab?.PowerHandleInput,
            cab?.PowerHandleNormalized,
            cab?.Reverser,
            cab?.EmergencyBrake,
            cab?.Dra,
            cab?.BrakeHold,
            cab?.DoorReleaseLeft,
            cab?.DoorReleaseRight,
            cab?.TpwsBrakeDemand,
            speedHoldArmed,
            speedHoldAutoPilot,
            speedHoldArmed ? speedHoldTargetKmh : null,
            speedHoldArmed ? speedHoldOutput : null,
            speedHoldMode));
        await runRecordingWriter.FlushAsync(token);
    }

    private static string CsvRow(params object?[] values)
        => string.Join(",", values.Select(CsvValue));

    private static string CsvValue(object? value)
    {
        return value switch
        {
            null => "",
            double d when double.IsFinite(d) => d.ToString("0.###", CultureInfo.InvariantCulture),
            float f when float.IsFinite(f) => f.ToString("0.###", CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            _ => QuoteCsv(value.ToString() ?? "")
        };
    }

    private static string QuoteCsv(string value)
    {
        return value.IndexOfAny([',', '"', '\r', '\n']) < 0
            ? value
            : $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private async Task DetectScenarioRestartAsync(double speedKmh, TswSpeedLimitTelemetry? speedLimit)
    {
        if (LastRemote is null || DateTimeOffset.UtcNow - lastScenarioResetDetectedAt < ScenarioResetCooldown)
        {
            return;
        }

        var stoppedAfterSuddenDrop = previousTelemetrySpeedKmh is { } previousSpeed
            && previousSpeed - speedKmh >= ScenarioResetSuddenSpeedDropKmh
            && speedKmh <= ScenarioResetStoppedSpeedKmh;

        var nextLimitJumpedBack = speedLimit is { } currentLimit
            && previousTelemetrySpeedLimit is { } previousLimit
            && currentLimit.DistanceMeters - previousLimit.DistanceMeters >= ScenarioResetLimitDistanceJumpMeters
            && speedKmh <= ScenarioResetStoppedSpeedKmh;

        if (!stoppedAfterSuddenDrop && !nextLimitJumpedBack)
        {
            return;
        }

        lastScenarioResetDetectedAt = DateTimeOffset.UtcNow;
        axisMapper.Reset();
        pairedCommandNextAlternate.Clear();
        DisarmSpeedHold("scenario restarted");
        await SendDeckCommandAsync("reset_axes", "scenario restarted");
        LogInfo("Scenario restart detected; TrainDeck tablet state reset.");
    }

    private List<IPEndPoint> DeckRemoteSnapshot()
    {
        lock (deckRemotesSync)
        {
            return deckRemotes.ToList();
        }
    }

    private void OnOpenBveMessage(OpenBveWireMessage message)
    {
        lock (simulatorSync)
        {
            openBveState = message;
        }
        _ = ReevaluateActiveSimulatorAsync();
    }

    private void OnOpenBveConnectionChanged(bool connected)
    {
        if (!connected)
        {
            lock (simulatorSync)
            {
                openBveState = null;
            }
        }
        _ = ReevaluateActiveSimulatorAsync();
    }

    private TrainSimulator CurrentActiveSimulator()
    {
        lock (simulatorSync)
        {
            return activeSimulator;
        }
    }

    private string OpenBveStatusText()
    {
        lock (simulatorSync)
        {
            return openBveState?.Message is { Length: > 0 } message
                ? message
                : openBveState?.DeckKey is { Length: > 0 }
                    ? $"ready: {openBveState.ProfileName}"
                    : "plugin connected; train identity pending";
        }
    }

    private async Task EnsureOpenBveConnectedAsync(CancellationToken token)
    {
        if (openBve.IsConnected || !ForegroundAppDetector.IsRunning(TrainSimulator.OpenBve))
        {
            return;
        }

        var connected = await openBve.ConnectAsync(TimeSpan.FromMilliseconds(350), token);
        if (connected)
        {
            openBveConnectWaitingLogged = false;
            LogInfo("openBVE TrainDeck input plugin connected.");
        }
        else if (!openBveConnectWaitingLogged)
        {
            openBveConnectWaitingLogged = true;
            LogInfo("openBVE detected; waiting for the enabled TrainDeck input plugin.");
        }
    }

    private bool IsSimulatorReady(TrainSimulator simulator) => simulator switch
    {
        TrainSimulator.TrainSimWorld => tswApi.IsReady && tswApi.CurrentDeckIdentity is not null,
        TrainSimulator.OpenRails => openRails.CurrentSnapshot is { Availability: OpenRailsAvailability.Ready, Identity: not null },
        TrainSimulator.OpenBve => openBve.IsConnected && CurrentOpenBveState()?.DeckKey is { Length: > 0 },
        _ => false
    };

    private OpenBveWireMessage? CurrentOpenBveState()
    {
        lock (simulatorSync)
        {
            return openBveState;
        }
    }

    private string CurrentSimulatorDeckKey(TrainSimulator simulator) => simulator switch
    {
        TrainSimulator.TrainSimWorld => tswApi.CurrentDeckIdentity?.DeckKey ?? "",
        TrainSimulator.OpenRails => openRails.CurrentSnapshot.Identity?.DeckKey ?? "",
        TrainSimulator.OpenBve => CurrentOpenBveState()?.DeckKey ?? "",
        _ => ""
    };

    private string CurrentSimulatorContextKey(TrainSimulator simulator) => simulator switch
    {
        TrainSimulator.TrainSimWorld when tswApi.CurrentDeckIdentity is { } identity
            => $"{identity.DeckKey}|{identity.Cab}|{identity.ProfileId}",
        TrainSimulator.OpenRails when openRails.CurrentSnapshot.Identity is { } identity
            => $"{identity.DeckKey}|{identity.Cab}|{identity.ControlSchemaHash}",
        TrainSimulator.OpenBve when CurrentOpenBveState() is { } state
            => $"{state.DeckKey}|{state.ProfileName}|{state.MaxPowerNotch}|{state.MaxBrakeNotch}",
        _ => ""
    };

    internal static TrainSimulator SelectActiveSimulator(
        TrainSimulator current,
        TrainSimulator foreground,
        IReadOnlyCollection<TrainSimulator> ready)
    {
        if (foreground != TrainSimulator.None && ready.Contains(foreground))
        {
            return foreground;
        }

        if (current != TrainSimulator.None && ready.Contains(current))
        {
            return current;
        }

        return ready.Count == 1 ? ready.First() : TrainSimulator.None;
    }

    private async Task ReevaluateActiveSimulatorAsync()
    {
        await simulatorGate.WaitAsync();
        try
        {
            var current = CurrentActiveSimulator();
            var foreground = ForegroundAppDetector.ForegroundSimulator();
            var ready = new[] { TrainSimulator.TrainSimWorld, TrainSimulator.OpenRails, TrainSimulator.OpenBve }
                .Where(IsSimulatorReady)
                .ToArray();
            var next = SelectActiveSimulator(current, foreground, ready);

            if (next != current)
            {
                if (current == TrainSimulator.OpenBve && openBve.IsConnected)
                {
                    try { await openBve.NeutralizeAsync(); } catch { }
                }

                lock (simulatorSync)
                {
                    activeSimulator = next;
                    lastPublishedDeckKey = "";
                }
                axisMapper.Reset();
                pairedCommandNextAlternate.Clear();
                if (next != TrainSimulator.TrainSimWorld)
                {
                    lastTelemetrySpeedAt = null;
                    lastTelemetrySpeedKmh = null;
                    DisarmSpeedHold("active simulator changed", neutralize: false);
                }
                CancelDeckNeutralize();
                LogInfo(next == TrainSimulator.None
                    ? "No simulator has a concrete cab identity; retaining the tablet's current deck."
                    : $"Active simulator -> {ForegroundAppDetector.DisplayName(next)} ({CurrentSimulatorDeckKey(next)}).");
                if (next != TrainSimulator.None)
                {
                    await SendDeckCommandAsync("reset_axes", "active simulator changed");
                }
            }

            var status = next == TrainSimulator.None
                ? $"No simulator ready | TSW: {tswApi.StatusText} | Open Rails: {openRails.CurrentSnapshot.Status} | openBVE: {(openBve.IsConnected ? OpenBveStatusText() : "plugin not connected")}"
                : $"Active: {ForegroundAppDetector.DisplayName(next)} | TSW: {(tswApi.IsReady ? "ready" : "waiting")} | Open Rails: {openRails.CurrentSnapshot.Availability} | openBVE: {(openBve.IsConnected ? "connected" : "waiting")}";
            if (!string.Equals(status, simulatorStatus, StringComparison.Ordinal))
            {
                simulatorStatus = status;
                SimulatorStatusChanged?.Invoke(this, new SimulatorStatusEventArgs(next, next != TrainSimulator.None, status));
            }

            var contextKey = CurrentSimulatorContextKey(next);
            if (next != TrainSimulator.None && contextKey.Length > 0 && !string.Equals(contextKey, lastPublishedDeckKey, StringComparison.Ordinal))
            {
                await SendDeckCapabilitiesAsync();
            }
        }
        finally
        {
            simulatorGate.Release();
        }
    }

    private static TrainDeckBridgeEnvelope PrepareOutbound(TrainDeckBridgeMessage payload, DeckSession session)
    {
        payload.Device = session.Device;
        payload.Session = session.Session;
        payload.Sequence = ++session.LastOutboundSequence;
        payload.Auth = "";
        var inner = JsonSerializer.Serialize(payload, JsonOptions.Default);
        var envelope = new TrainDeckBridgeEnvelope
        {
            Type = payload.Type,
            Device = session.Device,
            Session = session.Session,
            Sequence = payload.Sequence,
            Payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(inner))
        };
        envelope.Auth = TrainDeckWireAuth.ComputeOutbound(envelope, session.Secret);
        return envelope;
    }

    private async Task SendAuthenticatedAsync(
        DeckSession session,
        TrainDeckBridgeMessage payload,
        CancellationToken token = default)
    {
        await session.SendGate.WaitAsync(token);
        try
        {
            var currentUdp = udp;
            if (currentUdp is null)
            {
                return;
            }

            var envelope = PrepareOutbound(payload, session);
            var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, JsonOptions.Default));
            await currentUdp.SendAsync(body, body.Length, session.Remote);
        }
        finally
        {
            session.SendGate.Release();
        }
    }

    private void LoadPairingState()
    {
        pairingStatePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TrainDeck", "pairing.dat");
        try
        {
            if (File.Exists(pairingStatePath))
            {
                var protectedBytes = Convert.FromBase64String(File.ReadAllText(pairingStatePath));
                var json = Encoding.UTF8.GetString(ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser));
                var state = JsonSerializer.Deserialize<PairingState>(json, JsonOptions.Default);
                pairingCode = state?.PairingCode ?? "";
                if (state?.Devices is not null)
                {
                    foreach (var item in state.Devices.Where(item => !string.IsNullOrWhiteSpace(item.Key) && !string.IsNullOrWhiteSpace(item.Value)))
                    {
                        pairedDeviceSecrets[item.Key] = item.Value;
                    }
                }
            }
        }
        catch
        {
            pairedDeviceSecrets.Clear();
            pairingCode = "";
        }

        if (string.IsNullOrWhiteSpace(pairingCode))
        {
            pairingCode = RandomNumberGenerator.GetInt32(10000000, 100000000).ToString(CultureInfo.InvariantCulture);
            SavePairingState();
        }
    }

    private void SavePairingState()
    {
        try
        {
            var directory = Path.GetDirectoryName(pairingStatePath)!;
            Directory.CreateDirectory(directory);
            var json = JsonSerializer.Serialize(new PairingState
            {
                PairingCode = pairingCode,
                Devices = pairedDeviceSecrets
            }, JsonOptions.Default);
            var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), null, DataProtectionScope.CurrentUser);
            File.WriteAllText(pairingStatePath, Convert.ToBase64String(protectedBytes));
        }
        catch (Exception ex)
        {
            LogWarn($"Could not persist tablet pairing state: {ex.Message}");
        }
    }

    private sealed class PairingState
    {
        public string PairingCode { get; set; } = "";
        public Dictionary<string, string> Devices { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class DeckSession
    {
        public string Device { get; init; } = "";
        public string Secret { get; init; } = "";
        public string Session { get; init; } = "";
        public string StreamToken { get; init; } = "";
        public long StreamExpiresAt { get; set; }
        public long LastInboundSequence { get; set; }
        public long LastOutboundSequence { get; set; }
        public DateTimeOffset LastSeen { get; set; }
        public IPEndPoint Remote { get; init; } = new(IPAddress.None, 0);
        public SemaphoreSlim SendGate { get; } = new(1, 1);
    }

    private async Task SendDeckCommandAsync(string type, string reason)
    {
        if (udp is null || LastRemote is null)
        {
            return;
        }

        DeckSession? session;
        lock (deckRemotesSync)
        {
            deckSessions.TryGetValue(LastRemote, out session);
        }
        if (session is null)
        {
            return;
        }

        var payload = new TrainDeckBridgeMessage
        {
            Type = type,
            Device = session.Device,
            Session = session.Session,
            Reason = reason,
            At = Environment.TickCount64
        };

        try
        {
            await SendAuthenticatedAsync(session, payload);
            LogInfo($"tablet command {type} -> {session.Remote.Address} ({reason})");
        }
        catch (Exception ex)
        {
            LogWarn($"tablet command {type} failed: {ex.Message}");
        }
    }

    private async Task SendDeckCapabilitiesAsync()
    {
        if (udp is null || LastRemote is null)
        {
            return;
        }

        var simulator = CurrentActiveSimulator();
        var axes = new List<string>();
        var buttons = new List<string>();
        var axisOptions = new Dictionary<string, List<TrainDeckAxisOption>>(StringComparer.OrdinalIgnoreCase);
        var simulatorId = "";
        var simulatorName = "";
        var vehicleId = "";
        var vehicleName = "";
        var actorClass = "";
        var cab = "";
        var deckKey = "";
        var profileId = "";
        var profileName = "";

        if (simulator == TrainSimulator.TrainSimWorld && tswApi.CurrentDeckIdentity is { } tswIdentity)
        {
            simulatorId = "tsw";
            simulatorName = "Train Sim World";
            vehicleId = actorClass = tswIdentity.ActorClass;
            vehicleName = tswIdentity.ProfileName;
            cab = tswIdentity.Cab;
            deckKey = tswIdentity.DeckKey;
            profileId = tswIdentity.ProfileId;
            profileName = tswIdentity.ProfileName;
            axes = new[] { "reverser", "throttle", "dynamic_brake", "train_brake", "independent_brake", "afb" }
                .Where(tswApi.IsAxisMapped).ToList();
            buttons = new[]
            {
                "door_left", "door_right", "door_close_left", "door_close_right", "afb", "afb_on", "afb_off",
                "power_change_ctrl", "power_change_dc", "wipers", "tail_lights", "marker_lights", "reverser_key"
            }
                .Where(IsButtonHandledByApi)
                .Concat([
                    "td_speed_hold_toggle", "td_speed_hold_auto_pilot", "td_speed_hold_set_current",
                    "td_speed_hold_set_limit", "td_speed_hold_set_next", "td_speed_hold_minus_5",
                    "td_speed_hold_minus_1", "td_speed_hold_plus_1", "td_speed_hold_plus_5", "td_run_record_toggle"
                ])
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            axisOptions = tswApi.GetAxisOptions();
        }
        else if (simulator == TrainSimulator.OpenRails
            && openRails.CurrentSnapshot is { Identity: { } railsIdentity, Capabilities: { } railsCapabilities })
        {
            simulatorId = "openrails";
            simulatorName = "Open Rails";
            vehicleId = actorClass = railsIdentity.VehicleKey;
            vehicleName = railsIdentity.VehicleLabel;
            cab = railsIdentity.Cab;
            deckKey = railsIdentity.DeckKey;
            profileId = "openrails_native_v1";
            profileName = railsIdentity.VehicleLabel;
            axes = railsCapabilities.Axes.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToList();
            buttons = railsCapabilities.Buttons.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToList();
        }
        else if (simulator == TrainSimulator.OpenBve && CurrentOpenBveState() is { DeckKey: { Length: > 0 } } bve)
        {
            simulatorId = "openbve";
            simulatorName = "openBVE";
            vehicleId = actorClass = bve.DeckKey;
            vehicleName = bve.ProfileName;
            deckKey = bve.DeckKey;
            profileId = "openbve_native_v1";
            profileName = bve.ProfileName;
            axes = ["reverser", "throttle", "train_brake"];
            buttons = OpenBveButtons.ToList();
        }

        if (deckKey.Length == 0)
        {
            LogInfo("tablet capabilities held; active simulator identity is unavailable.");
            return;
        }

        DeckSession? session;
        lock (deckRemotesSync)
        {
            deckSessions.TryGetValue(LastRemote, out session);
        }
        if (session is null)
        {
            return;
        }

        session.StreamExpiresAt = gameStream.RefreshCapabilityToken(session.StreamToken);
        var payload = new TrainDeckBridgeMessage
        {
            Type = "capabilities",
            Device = session.Device,
            Session = session.Session,
            Axes = axes,
            AxisOptions = axisOptions,
            Buttons = buttons,
            ActorClass = actorClass,
            SimulatorId = simulatorId,
            SimulatorName = simulatorName,
            VehicleId = vehicleId,
            VehicleName = vehicleName,
            Cab = cab,
            DeckKey = deckKey,
            ProfileId = profileId,
            ProfileName = profileName,
            GameStreamUrl = simulator == TrainSimulator.TrainSimWorld && gameStream.IsRunning
                ? $"http://{GetLanAddressForRemote(LastRemote.Address)}:{GameStreamPort}/stream.mjpg?token={Uri.EscapeDataString(session.StreamToken)}"
                : "",
            StreamToken = session.StreamToken,
            StreamExpiresAt = session.StreamExpiresAt,
            At = Environment.TickCount64
        };

        try
        {
            await SendAuthenticatedAsync(session, payload);
            lock (simulatorSync)
            {
                if (activeSimulator == simulator)
                {
                    lastPublishedDeckKey = CurrentSimulatorContextKey(simulator);
                }
            }
            LogInfo($"tablet capabilities -> {session.Remote.Address} simulator={simulatorId} vehicle={vehicleName} cab={cab} deck={deckKey} profile={profileName} ({profileId}) axes=[{string.Join(",", axes)}] buttons=[{string.Join(",", buttons)}]");
        }
        catch (Exception ex)
        {
            LogWarn($"tablet capabilities failed: {ex.Message}");
        }
    }

    private void ExpireDeckSessions()
    {
        List<(IPEndPoint Remote, string StreamToken)> expired;
        lock (deckRemotesSync)
        {
            expired = deckSessions
                .Where(item => DateTimeOffset.UtcNow - item.Value.LastSeen > DeckSessionTimeout)
                .Select(item => (item.Key, item.Value.StreamToken))
                .ToList();
            foreach (var item in expired)
            {
                deckSessions.Remove(item.Remote);
                deckRemotes.Remove(item.Remote);
            }
        }

        foreach (var item in expired)
        {
            gameStream.RevokeCapabilityToken(item.StreamToken);
        }

        if (expired.Count > 0 && LastRemote is not null && expired.Any(item => item.Remote.Equals(LastRemote)))
        {
            LastRemote = null;
            axisMapper.Reset();
            DisarmSpeedHold("tablet session expired");
            ScheduleDeckNeutralize("tablet session expired");
            StatusChanged?.Invoke(this, new BridgeStatusEventArgs(IsRunning, Port, LastRemote));
            LogInfo("Tablet session expired; controls released.");
        }
    }

    private async Task SendSessionMessageAsync(DeckSession session, string type)
    {
        if (udp is null)
        {
            return;
        }

        var payload = new TrainDeckBridgeMessage
        {
            Type = type,
            Device = session.Device,
            Session = session.Session,
            StreamToken = session.StreamToken,
            StreamExpiresAt = session.StreamExpiresAt,
            Secret = type.Equals("pair", StringComparison.OrdinalIgnoreCase) ? session.Secret : "",
            PairingCode = type.Equals("pair", StringComparison.OrdinalIgnoreCase) ? pairingCode : "",
            At = Environment.TickCount64
        };
        if (!type.Equals("pair", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                await SendAuthenticatedAsync(session, payload);
            }
            catch (Exception ex)
            {
                LogWarn($"tablet {type} response failed: {ex.Message}");
            }
            return;
        }
        try
        {
            var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOptions.Default));
            await udp.SendAsync(body, body.Length, session.Remote);
        }
        catch (Exception ex)
        {
            LogWarn($"tablet {type} response failed: {ex.Message}");
        }
    }

    private static string GetLanAddressForRemote(IPAddress remoteAddress)
    {
        try
        {
            using var socket = new Socket(remoteAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(remoteAddress, 9);
            if (socket.LocalEndPoint is IPEndPoint local && !IPAddress.IsLoopback(local.Address))
            {
                return local.Address.ToString();
            }
        }
        catch
        {
        }

        return Dns.GetHostEntry(Dns.GetHostName())
            .AddressList
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
            ?.ToString()
            ?? "127.0.0.1";
    }
}

internal sealed record BridgeLogEventArgs(string Level, string Message);
internal sealed record BridgeStatusEventArgs(bool Running, int Port, IPEndPoint? LastRemote);
internal sealed record SimulatorStatusEventArgs(TrainSimulator ActiveSimulator, bool Ready, string Status);
internal sealed record RunRecordingStatusEventArgs(bool Recording, string? Path, TimeSpan? Elapsed);
internal sealed record AxisLog(double Value, DateTimeOffset At);
internal sealed record PairedCommand(string ToggleCommand, string PrimaryCommand, string AlternateCommand);
internal sealed record TswSpeedLimitsTelemetry(TswSpeedLimitTelemetry? Current, TswSpeedLimitTelemetry? Next);
internal sealed record TswDriverAidTelemetry(
    TswSpeedLimitTelemetry? Current,
    TswSpeedLimitTelemetry? Next,
    double? Gradient,
    string? SignalAspect,
    double? SignalDistanceMeters);
internal sealed record TswSpeedLimitTelemetry(double NextSpeedLimitKmh, double DistanceMeters);
internal sealed record TswCabTraceTelemetry(
    double? PowerHandleInput,
    double? PowerHandleNormalized,
    double? Reverser,
    double? EmergencyBrake,
    double? Dra,
    double? BrakeHold,
    double? DoorReleaseLeft,
    double? DoorReleaseRight,
    double? TpwsBrakeDemand);
