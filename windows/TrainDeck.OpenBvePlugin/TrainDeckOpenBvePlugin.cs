using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using OpenBveApi.FileSystem;
using OpenBveApi.Interface;
using OpenBveApi.Runtime;
using TrainDeck.OpenBve;
using Command = OpenBveApi.Interface.Translations.Command;

namespace TrainDeck.OpenBvePlugin;

public sealed class TrainDeckOpenBvePlugin : IInputDevice, ITrainInputDevice
{
    private const int MaximumDirectNotch = 64;
    private readonly Dictionary<string, InputControl> buttonControls = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, InputControl> heldButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<InputControl> axisReleases = new();
    private OpenBvePipeServer? server;
    private int maxPowerNotch = 8;
    private int maxBrakeNotch = 8;
    private int lastPowerNotch = int.MinValue;
    private int lastBrakeNotch = int.MinValue;
    private int lastReverser = int.MinValue;
    private long lastSequence;
    private long nextTelemetryTimestamp;
    private long nextIdentityProbeTimestamp;
    private int doorState;
    private int signalAspect;
    private double signalDistance;
    private string deckKey = "";
    private string profileName = "";

    public event EventHandler<InputEventArgs>? KeyDown;
    public event EventHandler<InputEventArgs>? KeyUp;
    public InputControl[] Controls { get; private set; } = Array.Empty<InputControl>();

    public bool Load(FileSystem fileSystem)
    {
        PluginLog.Write("Plugin Load called.");
        BuildControls();
        server = new OpenBvePipeServer();
        server.Start();
        return true;
    }

    public void Unload()
    {
        PluginLog.Write("Plugin Unload called.");
        ReleaseAll();
        server?.Dispose();
        server = null;
    }

    public void Config(IWin32Window owner)
    {
        MessageBox.Show(
            owner,
            "TrainDeck listens on the current-user local pipe '" + OpenBveWireProtocol.PipeName + "'.\n\n" +
            "Connect and select openBVE from the TrainDeck Bridge. No plugin settings are stored here.",
            "TrainDeck openBVE Input",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    public void SetMaxNotch(int powerNotch, int brakeNotch)
    {
        maxPowerNotch = Math.Max(0, Math.Min(MaximumDirectNotch, powerNotch));
        maxBrakeNotch = Math.Max(0, Math.Min(MaximumDirectNotch, brakeNotch));
        SendStatus(powerNotch > MaximumDirectNotch || brakeNotch > MaximumDirectNotch
            ? "Train notch count exceeds the TrainDeck direct-notch safety limit"
            : "Train controls ready");
    }

    public void SetVehicleSpecs(VehicleSpecs specs)
    {
        maxPowerNotch = Math.Max(0, Math.Min(MaximumDirectNotch, specs.PowerNotches));
        maxBrakeNotch = Math.Max(0, Math.Min(MaximumDirectNotch, specs.BrakeNotches));
        RefreshTrainIdentity(true);
        SendStatus("Vehicle specs received");
    }

    public void OnUpdateFrame()
    {
        foreach (InputControl control in axisReleases)
        {
            RaiseKeyUp(control);
        }
        axisReleases.Clear();

        int processed = 0;
        while (processed++ < 256 && server != null && server.TryRead(out var message))
        {
            ProcessMessage(message);
        }
    }

    public void SetElapseData(ElapseData data)
    {
        long now = Stopwatch.GetTimestamp();
        if (now >= nextIdentityProbeTimestamp)
        {
            nextIdentityProbeTimestamp = now + Stopwatch.Frequency;
            RefreshTrainIdentity(false);
        }
        if (now < nextTelemetryTimestamp || server?.IsConnected != true)
        {
            return;
        }
        nextTelemetryTimestamp = now + Stopwatch.Frequency / 10;
        server.Send(new OpenBveWireMessage
        {
            Type = "telemetry",
            DeckKey = deckKey,
            ProfileName = profileName,
            SpeedKmh = data.Vehicle.Speed.KilometersPerHour,
            PositionM = data.Vehicle.Location,
            PowerNotch = data.Handles.PowerNotch,
            BrakeNotch = data.Handles.BrakeNotch,
            Reverser = data.Handles.Reverser,
            MaxPowerNotch = maxPowerNotch,
            MaxBrakeNotch = maxBrakeNotch,
            Doors = doorState,
            SignalAspect = signalAspect,
            SignalDistanceM = signalDistance
        });
    }

    public void DoorChange(DoorStates oldState, DoorStates newState) => doorState = (int)newState;

    public void SetSignal(SignalData[] data)
    {
        if (data == null || data.Length == 0)
        {
            return;
        }
        signalAspect = data[0].Aspect;
        signalDistance = data[0].Distance;
    }

    public void SetBeacon(BeaconData data)
    {
    }

    private void ProcessMessage(OpenBveWireMessage message)
    {
        if (message.Sequence > 0 && message.Sequence <= lastSequence)
        {
            return;
        }
        if (message.Sequence > 0)
        {
            lastSequence = message.Sequence;
        }

        switch ((message.Type ?? "").Trim().ToLowerInvariant())
        {
            case "connected":
                lastSequence = 0;
                ReleaseAll();
                break;
            case "axis":
                if (message.Value.HasValue)
                {
                    ApplyAxis(message.Control, message.Value.Value);
                }
                break;
            case "button":
                ApplyButton(message.Control, message.State);
                break;
            case "neutralize":
                ReleaseAll();
                break;
            case "ping":
                SendStatus("pong");
                break;
        }
    }

    private void ApplyAxis(string controlName, double value)
    {
        string control = (controlName ?? "").Trim().ToLowerInvariant();
        if (control == "power" || control == "throttle")
        {
            int notch = OpenBveControlMath.ToNotch(value, maxPowerNotch);
            if (notch != lastPowerNotch)
            {
                Pulse(CreateControl(Command.PowerAnyNotch, notch));
                lastPowerNotch = notch;
            }
        }
        else if (control == "brake" || control == "train_brake")
        {
            int notch = OpenBveControlMath.ToNotch(value, maxBrakeNotch);
            if (notch != lastBrakeNotch)
            {
                Pulse(CreateControl(Command.BrakeAnyNotch, notch));
                lastBrakeNotch = notch;
            }
        }
        else if (control == "reverser")
        {
            int position = OpenBveControlMath.ToReverser(value);
            if (position != lastReverser)
            {
                Pulse(CreateControl(Command.ReverserAnyPosition, position));
                lastReverser = position;
            }
        }
    }

    private void ApplyButton(string controlName, string stateName)
    {
        string name = (controlName ?? "").Trim();
        if (!buttonControls.TryGetValue(name, out InputControl control))
        {
            return;
        }

        bool down = string.Equals(stateName, "down", StringComparison.OrdinalIgnoreCase);
        bool up = string.Equals(stateName, "up", StringComparison.OrdinalIgnoreCase);
        if (down && !heldButtons.ContainsKey(name))
        {
            heldButtons[name] = control;
            RaiseKeyDown(control);
        }
        else if (up && heldButtons.Remove(name))
        {
            RaiseKeyUp(control);
        }
    }

    private void Pulse(InputControl control)
    {
        RaiseKeyDown(control);
        axisReleases.Add(control);
    }

    private void ReleaseAll()
    {
        foreach (InputControl control in axisReleases)
        {
            RaiseKeyUp(control);
        }
        axisReleases.Clear();
        foreach (InputControl control in heldButtons.Values)
        {
            RaiseKeyUp(control);
        }
        heldButtons.Clear();
        lastPowerNotch = int.MinValue;
        lastBrakeNotch = int.MinValue;
        lastReverser = int.MinValue;
    }

    private void BuildControls()
    {
        buttonControls.Clear();
        AddButton("horn", Command.HornPrimary);
        AddButton("horn_primary", Command.HornPrimary);
        AddButton("horn_secondary", Command.HornSecondary);
        AddButton("horn_music", Command.HornMusic);
        AddButton("door_left", Command.DoorsLeft);
        AddButton("door_close_left", Command.DoorsLeft);
        AddButton("door_right", Command.DoorsRight);
        AddButton("door_close_right", Command.DoorsRight);
        AddButton("headlights", Command.Headlights);
        AddButton("wipers", Command.WiperSpeedUp);
        AddButton("wiper_up", Command.WiperSpeedUp);
        AddButton("wiper_down", Command.WiperSpeedDown);
        AddButton("sander", Command.Sanders);
        AddButton("engine_start", Command.EngineStart);
        AddButton("engine_stop", Command.EngineStop);
        AddButton("pantograph_up", Command.RaisePantograph);
        AddButton("pantograph_down", Command.LowerPantograph);
        AddButton("mcb_close", Command.MainBreaker);
        AddButton("mcb_open", Command.MainBreaker);
        AddButton("afb", Command.DeviceConstSpeed);
#pragma warning disable CS0618 // Installed API 1.5.5 has no function-specific AWS/PZB/SIFA commands.
        AddButton("alerter", Command.SecurityS);
        AddButton("aws_reset", Command.SecurityS);
        AddButton("sifa_reset", Command.SecurityS);
        AddButton("pzb_ack", Command.SecurityA1);
        AddButton("pzb_free", Command.SecurityA2);
        AddButton("pzb_override", Command.SecurityB1);
#pragma warning restore CS0618
        AddButton("parking_brake", Command.HoldBrake);
        AddButton("emergency_brake", Command.BrakeEmergency);
        AddButton("pause", Command.MiscPause);
        AddButton("map", Command.RouteInformation);
        AddButton("camera_1", Command.CameraInterior);
        AddButton("camera_2", Command.CameraExterior);
        AddButton("camera_3", Command.CameraTrack);

        var all = new List<InputControl>();
        for (int i = 0; i <= MaximumDirectNotch; i++) all.Add(CreateControl(Command.PowerAnyNotch, i));
        for (int i = 0; i <= MaximumDirectNotch; i++) all.Add(CreateControl(Command.BrakeAnyNotch, i));
        all.Add(CreateControl(Command.BrakeEmergency));
        all.Add(CreateControl(Command.ReverserAnyPosition, -1));
        all.Add(CreateControl(Command.ReverserAnyPosition, 0));
        all.Add(CreateControl(Command.ReverserAnyPosition, 1));
        all.AddRange(buttonControls.Values);
        Controls = all.ToArray();
    }

    private void AddButton(string name, Command command, int option = 0)
        => buttonControls[name] = CreateControl(command, option);

    private static InputControl CreateControl(Command command, int option = 0)
        => new() { Command = command, Option = option };

    private void RaiseKeyDown(InputControl control) => KeyDown?.Invoke(this, new InputEventArgs(control));
    private void RaiseKeyUp(InputControl control) => KeyUp?.Invoke(this, new InputEventArgs(control));

    private void SendStatus(string text)
    {
        server?.Send(new OpenBveWireMessage
        {
            Type = "status",
            DeckKey = deckKey,
            ProfileName = profileName,
            MaxPowerNotch = maxPowerNotch,
            MaxBrakeNotch = maxBrakeNotch,
            Message = text
        });
    }

    private void RefreshTrainIdentity(bool reportUnavailable)
    {
        if (!OpenBveTrainIdentity.TryRead(out string nextDeckKey, out string nextProfileName))
        {
            bool hadIdentity = !string.IsNullOrEmpty(deckKey);
            deckKey = "";
            profileName = "";
            if (hadIdentity)
            {
                ReleaseAll();
            }
            if (hadIdentity || reportUnavailable)
            {
                SendStatus("Loaded train identity unavailable; deck identity withheld");
            }
            return;
        }

        if (string.Equals(deckKey, nextDeckKey, StringComparison.Ordinal)
            && string.Equals(profileName, nextProfileName, StringComparison.Ordinal))
        {
            return;
        }

        ReleaseAll();
        deckKey = nextDeckKey;
        profileName = nextProfileName;
        SendStatus("Loaded train identity detected");
    }
}

internal static class PluginLog
{
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "TrainDeck",
        "openbve-plugin.log");

    public static void Write(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}
