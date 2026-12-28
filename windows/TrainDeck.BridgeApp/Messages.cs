using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TrainDeck.BridgeApp;

internal sealed class TrainDeckMessage
{
    [JsonPropertyName("app")]
    public string? App { get; set; }

    [JsonPropertyName("version")]
    public int Version { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("device")]
    public string? Device { get; set; }

    [JsonPropertyName("command")]
    public string? Command { get; set; }

    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("control")]
    public string? Control { get; set; }

    [JsonPropertyName("value")]
    public double? Value { get; set; }

    [JsonPropertyName("action")]
    public string? Action { get; set; }

    [JsonPropertyName("dx")]
    public double? DeltaX { get; set; }

    [JsonPropertyName("dy")]
    public double? DeltaY { get; set; }

    [JsonPropertyName("at")]
    public long At { get; set; }

    [JsonPropertyName("seq")]
    public long Sequence { get; set; }

    [JsonPropertyName("session")]
    public string? Session { get; set; }

    [JsonPropertyName("auth")]
    public string? Auth { get; set; }

    [JsonPropertyName("pairingCode")]
    public string? PairingCode { get; set; }
}

internal sealed class TrainDeckBridgeMessage
{
    [JsonPropertyName("app")]
    public string App { get; set; } = "TrainDeck";

    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "";

    [JsonPropertyName("axes")]
    public List<string> Axes { get; set; } = [];

    [JsonPropertyName("axisOptions")]
    public Dictionary<string, List<TrainDeckAxisOption>> AxisOptions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("buttons")]
    public List<string> Buttons { get; set; } = [];

    [JsonPropertyName("actorClass")]
    public string ActorClass { get; set; } = "";

    [JsonPropertyName("simulatorId")]
    public string SimulatorId { get; set; } = "";

    [JsonPropertyName("simulatorName")]
    public string SimulatorName { get; set; } = "";

    [JsonPropertyName("vehicleId")]
    public string VehicleId { get; set; } = "";

    [JsonPropertyName("vehicleName")]
    public string VehicleName { get; set; } = "";

    [JsonPropertyName("cab")]
    public string Cab { get; set; } = "";

    [JsonPropertyName("deckKey")]
    public string DeckKey { get; set; } = "";

    [JsonPropertyName("profileId")]
    public string ProfileId { get; set; } = "";

    [JsonPropertyName("profileName")]
    public string ProfileName { get; set; } = "";

    [JsonPropertyName("gameStreamUrl")]
    public string GameStreamUrl { get; set; } = "";

    [JsonPropertyName("speedKmh")]
    public double? SpeedKmh { get; set; }

    [JsonPropertyName("speedMph")]
    public double? SpeedMph { get; set; }

    [JsonPropertyName("speedLimitKmh")]
    public double? SpeedLimitKmh { get; set; }

    [JsonPropertyName("speedLimitDistanceM")]
    public double? SpeedLimitDistanceM { get; set; }

    [JsonPropertyName("nextSpeedLimitKmh")]
    public double? NextSpeedLimitKmh { get; set; }

    [JsonPropertyName("nextSpeedLimitDistanceM")]
    public double? NextSpeedLimitDistanceM { get; set; }

    [JsonPropertyName("speedHoldArmed")]
    public bool SpeedHoldArmed { get; set; }

    [JsonPropertyName("speedHoldAutoPilot")]
    public bool SpeedHoldAutoPilot { get; set; }

    [JsonPropertyName("speedHoldTargetKmh")]
    public double? SpeedHoldTargetKmh { get; set; }

    [JsonPropertyName("speedHoldOutput")]
    public double? SpeedHoldOutput { get; set; }

    [JsonPropertyName("speedHoldMode")]
    public string SpeedHoldMode { get; set; } = "";

    [JsonPropertyName("runRecording")]
    public bool RunRecording { get; set; }

    [JsonPropertyName("runRecordingElapsedSeconds")]
    public double? RunRecordingElapsedSeconds { get; set; }

    [JsonPropertyName("at")]
    public long At { get; set; }

    [JsonPropertyName("device")]
    public string Device { get; set; } = "";

    [JsonPropertyName("seq")]
    public long Sequence { get; set; }

    [JsonPropertyName("session")]
    public string Session { get; set; } = "";

    [JsonPropertyName("auth")]
    public string Auth { get; set; } = "";

    [JsonPropertyName("secret")]
    public string Secret { get; set; } = "";

    [JsonPropertyName("streamToken")]
    public string StreamToken { get; set; } = "";

    [JsonPropertyName("streamExpiresAt")]
    public long StreamExpiresAt { get; set; }

    [JsonPropertyName("pairingCode")]
    public string PairingCode { get; set; } = "";
}

internal sealed class TrainDeckBridgeEnvelope
{
    [JsonPropertyName("app")]
    public string App { get; set; } = "TrainDeck";

    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("device")]
    public string Device { get; set; } = "";

    [JsonPropertyName("session")]
    public string Session { get; set; } = "";

    [JsonPropertyName("seq")]
    public long Sequence { get; set; }

    [JsonPropertyName("payload")]
    public string Payload { get; set; } = "";

    [JsonPropertyName("auth")]
    public string Auth { get; set; } = "";
}

internal sealed record TrainDeckAxisOption(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("value")] double Value,
    [property: JsonPropertyName("danger")] bool Danger = false);

internal static class JsonOptions
{
    public static readonly JsonSerializerOptions Default = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public static readonly JsonSerializerOptions Pretty = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };
}

internal static class TrainDeckWireAuth
{
    public static string ComputeInbound(TrainDeckMessage message, string secret)
        => Compute(secret, string.Join("\n", [
            message.App ?? "",
            message.Version.ToString(CultureInfo.InvariantCulture),
            message.Type ?? "",
            message.Device ?? "",
            message.Session ?? "",
            message.Sequence.ToString(CultureInfo.InvariantCulture),
            message.Command ?? "",
            message.Label ?? "",
            message.State ?? "",
            message.Control ?? "",
            Number(message.Value),
            message.Action ?? "",
            Number(message.DeltaX),
            Number(message.DeltaY),
            message.At.ToString(CultureInfo.InvariantCulture)
        ]));

    public static string ComputeOutbound(TrainDeckBridgeEnvelope message, string secret)
        => Compute(secret, string.Join("\n", [
            message.App ?? "",
            message.Version.ToString(CultureInfo.InvariantCulture),
            message.Type ?? "",
            message.Device ?? "",
            message.Session ?? "",
            message.Sequence.ToString(CultureInfo.InvariantCulture),
            message.Payload ?? ""
        ]));

    private static string Number(double? value)
        => value is { } number && double.IsFinite(number)
            ? number.ToString("R", CultureInfo.InvariantCulture)
            : "";

    private static string Compute(string secret, string canonical)
    {
        using var hmac = new HMACSHA256(Convert.FromBase64String(secret));
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical)));
    }

    public static bool FixedTimeEquals(string? expected, string? actual)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(actual))
        {
            return false;
        }

        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromBase64String(expected), Convert.FromBase64String(actual));
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
