using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TrainDeck.BridgeApp;

internal sealed class OpenRailsClient : IDisposable
{
    public static readonly Uri DefaultBaseUri = new("http://127.0.0.1:2150/");
    public static readonly TimeSpan MinimumProbeInterval = TimeSpan.FromMilliseconds(500);
    private const int MaxResponseBytes = 1024 * 1024;
    private readonly HttpClient http;
    private readonly SemaphoreSlim probeGate = new(1, 1);
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly object snapshotSync = new();
    private OpenRailsSnapshot currentSnapshot = OpenRailsSnapshot.Unavailable("not checked");
    private long lastProbeTimestamp;
    private bool disposed;

    public OpenRailsClient(
        Uri? baseUri = null,
        HttpMessageHandler? handler = null,
        TimeSpan? timeout = null)
    {
        BaseUri = ValidateBaseUri(baseUri ?? DefaultBaseUri);
        http = handler is null
            ? new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromSeconds(5),
                ConnectTimeout = TimeSpan.FromMilliseconds(700)
            })
            : new HttpClient(handler, disposeHandler: false);
        http.BaseAddress = BaseUri;
        http.Timeout = timeout ?? TimeSpan.FromMilliseconds(1500);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public Uri BaseUri { get; }

    public OpenRailsSnapshot CurrentSnapshot
    {
        get
        {
            lock (snapshotSync)
            {
                return currentSnapshot;
            }
        }
    }

    public async Task<OpenRailsSnapshot> ProbeAsync(CancellationToken token = default)
    {
        ThrowIfDisposed();
        await probeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var now = Stopwatch.GetTimestamp();
            if (lastProbeTimestamp != 0
                && Stopwatch.GetElapsedTime(lastProbeTimestamp, now) < MinimumProbeInterval)
            {
                return CurrentSnapshot;
            }
            lastProbeTimestamp = now;

            string hudJson;
            string controlsJson;
            try
            {
                hudJson = await GetJsonAsync("API/HUD/1", token).ConfigureAwait(false);
                controlsJson = await GetJsonAsync("API/CABCONTROLS", token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransportFailure(ex, token))
            {
                return SetSnapshot(OpenRailsSnapshot.Unavailable(DescribeTransportFailure(ex)));
            }

            OpenRailsHudInfo? hud;
            IReadOnlyList<OpenRailsCabControl> controls;
            try
            {
                hud = OpenRailsProtocol.ParseHud(hudJson);
                controls = OpenRailsProtocol.ParseCabControls(controlsJson);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or DecoderFallbackException)
            {
                return SetSnapshot(OpenRailsSnapshot.Loading($"Open Rails API data is not ready: {ex.Message}"));
            }

            if (hud is null)
            {
                return SetSnapshot(OpenRailsSnapshot.Loading("Open Rails is loading; no player locomotive is available."));
            }
            if (controls.Count == 0)
            {
                return SetSnapshot(OpenRailsSnapshot.Loading(
                    "Open Rails is loading; the active cab has no controls yet.", hud));
            }

            var identity = OpenRailsDeckIdentity.Create(hud, controls);
            var capabilities = OpenRailsCapabilities.Build(controls);
            if (identity is null || capabilities.Axes.Count == 0)
            {
                return SetSnapshot(OpenRailsSnapshot.Loading(
                    "Open Rails has not exposed a drivable cab control set yet.", hud));
            }

            OpenRailsTelemetry? telemetry = null;
            try
            {
                var telemetryJson = await GetJsonAsync("API/TRACKMONITORDISPLAY", token).ConfigureAwait(false);
                try
                {
                    telemetry = OpenRailsProtocol.ParseTrackMonitor(telemetryJson);
                }
                catch (JsonException)
                {
                    // Cab control readiness is authoritative. Telemetry may lag by a frame while loading.
                }
            }
            catch (Exception ex) when (IsTransportFailure(ex, token))
            {
                return SetSnapshot(OpenRailsSnapshot.Unavailable(DescribeTransportFailure(ex)));
            }

            var status = $"ready: {identity.VehicleLabel}"
                + (string.IsNullOrWhiteSpace(identity.Cab) ? "" : $" | cab: {identity.Cab}")
                + $" | Open Rails {identity.SimulatorVersion} | deck: {identity.DeckKey}";
            return SetSnapshot(new OpenRailsSnapshot(
                OpenRailsAvailability.Ready,
                status,
                hud,
                identity,
                capabilities,
                telemetry));
        }
        finally
        {
            probeGate.Release();
        }
    }

    public Task<OpenRailsWriteResult> SetAxisAsync(
        string control,
        double value,
        CancellationToken token = default)
    {
        if (!double.IsFinite(value))
        {
            return Task.FromResult(OpenRailsWriteResult.Rejected("Axis value must be finite."));
        }

        var snapshot = CurrentSnapshot;
        if (snapshot.Availability != OpenRailsAvailability.Ready
            || snapshot.Capabilities is null
            || snapshot.Identity is null)
        {
            return Task.FromResult(OpenRailsWriteResult.Rejected("Open Rails cab is not ready."));
        }
        if (!snapshot.Capabilities.Axes.TryGetValue(control, out var binding))
        {
            return Task.FromResult(OpenRailsWriteResult.Rejected($"Open Rails axis is not available: {control}."));
        }

        return SendControlAsync(binding, binding.Map(value), snapshot.Identity.DeckKey, token);
    }

    public Task<OpenRailsWriteResult> SetButtonAsync(
        string command,
        bool pressed,
        CancellationToken token = default)
    {
        var snapshot = CurrentSnapshot;
        if (snapshot.Availability != OpenRailsAvailability.Ready
            || snapshot.Capabilities is null
            || snapshot.Identity is null)
        {
            return Task.FromResult(OpenRailsWriteResult.Rejected("Open Rails cab is not ready."));
        }
        if (!snapshot.Capabilities.Buttons.TryGetValue(command, out var binding))
        {
            return Task.FromResult(OpenRailsWriteResult.Rejected($"Open Rails button is not available: {command}."));
        }

        return SendControlAsync(binding, binding.Map(pressed ? 1 : 0), snapshot.Identity.DeckKey, token);
    }

    private async Task<OpenRailsWriteResult> SendControlAsync(
        OpenRailsControlBinding binding,
        double value,
        string expectedDeckKey,
        CancellationToken token)
    {
        ThrowIfDisposed();
        await writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = CurrentSnapshot;
            if (current.Availability != OpenRailsAvailability.Ready
                || current.Identity is null
                || !string.Equals(current.Identity.DeckKey, expectedDeckKey, StringComparison.Ordinal))
            {
                return OpenRailsWriteResult.Rejected("Open Rails cab changed before the control write was sent.");
            }

            var body = JsonSerializer.Serialize(new[]
            {
                new OpenRailsControlWrite(binding.TypeName, binding.ControlIndex, value)
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, "API/CABCONTROLS")
            {
                Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json"))
            };
            try
            {
                using var response = await http.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                return OpenRailsWriteResult.Success(
                    $"Open Rails {binding.TypeName}[{binding.ControlIndex}] <- {value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}");
            }
            catch (Exception ex) when (IsTransportFailure(ex, token))
            {
                SetSnapshot(OpenRailsSnapshot.Unavailable(DescribeTransportFailure(ex)));
                return OpenRailsWriteResult.Rejected($"Open Rails control write failed: {DescribeTransportFailure(ex)}");
            }
        }
        finally
        {
            writeGate.Release();
        }
    }

    private async Task<string> GetJsonAsync(string relativePath, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, relativePath);
        using var response = await http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaxResponseBytes)
        {
            throw new InvalidDataException("Open Rails API response exceeded the 1 MiB safety limit.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new InvalidDataException("Open Rails API response exceeded the 1 MiB safety limit.");
            }

            buffer.Write(chunk, 0, read);
        }

        return OpenRailsProtocol.DecodeUtf8(buffer.ToArray());
    }

    private OpenRailsSnapshot SetSnapshot(OpenRailsSnapshot snapshot)
    {
        lock (snapshotSync)
        {
            currentSnapshot = snapshot;
        }
        return snapshot;
    }

    internal static Uri ValidateBaseUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || uri.AbsolutePath != "/"
            || uri.Port is <= 0 or > 65535
            || !IsLoopbackHost(uri.Host))
        {
            throw new ArgumentException(
                "Open Rails API address must be an HTTP loopback origin such as http://127.0.0.1:2150/.",
                nameof(uri));
        }

        return uri;
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
    }

    private static bool IsTransportFailure(Exception ex, CancellationToken callerToken)
        => ex is HttpRequestException or InvalidDataException or DecoderFallbackException
            || ex is TaskCanceledException && !callerToken.IsCancellationRequested;

    private static string DescribeTransportFailure(Exception ex)
    {
        if (ex is TaskCanceledException)
        {
            return "Open Rails API timed out.";
        }
        if (ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound })
        {
            return "Open Rails API endpoint was not found; version 1.6 or newer is required.";
        }

        return $"Open Rails API unavailable: {ex.Message}";
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        http.Dispose();
        probeGate.Dispose();
        writeGate.Dispose();
    }

    private sealed record OpenRailsControlWrite(
        [property: JsonPropertyName("TypeName")] string TypeName,
        [property: JsonPropertyName("ControlIndex")] int ControlIndex,
        [property: JsonPropertyName("Value")] double Value);
}
