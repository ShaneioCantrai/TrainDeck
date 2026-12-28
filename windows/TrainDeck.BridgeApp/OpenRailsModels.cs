using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrainDeck.BridgeApp;

internal enum OpenRailsAvailability
{
    Unavailable,
    Loading,
    Ready
}

internal sealed record OpenRailsCabControl(
    string TypeName,
    double MinValue,
    double MaxValue,
    double RangeFraction)
{
    public double CurrentValue => MinValue + (MaxValue - MinValue) * RangeFraction;
}

internal sealed record OpenRailsHudInfo(
    string SimulatorVersion,
    string PlayerCarId,
    string Cab);

internal sealed record OpenRailsDeckIdentity(
    string SimulatorId,
    string SimulatorVersion,
    string VehicleKey,
    string DeckKey,
    string VehicleLabel,
    string Cab,
    string ControlSchemaHash)
{
    public static OpenRailsDeckIdentity? Create(
        OpenRailsHudInfo hud,
        IReadOnlyList<OpenRailsCabControl> controls)
    {
        if (controls.Count == 0)
        {
            return null;
        }

        var canonical = string.Join("\n", controls
            .Select(control => string.Join("|", [
                control.TypeName.Trim().ToUpperInvariant(),
                control.MinValue.ToString("R", CultureInfo.InvariantCulture),
                control.MaxValue.ToString("R", CultureInfo.InvariantCulture)
            ]))
            .OrderBy(value => value, StringComparer.Ordinal));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))
            .ToLowerInvariant();
        var vehicleKey = $"openrails.vehicle.{hash}";
        var label = string.IsNullOrWhiteSpace(hud.PlayerCarId)
            ? $"Open Rails cab {hash[..8]}"
            : hud.PlayerCarId.Trim();
        return new OpenRailsDeckIdentity(
            "openrails",
            hud.SimulatorVersion.Trim(),
            vehicleKey,
            vehicleKey,
            label,
            hud.Cab.Trim(),
            hash);
    }
}

internal sealed record OpenRailsControlBinding(
    string TypeName,
    int ControlIndex,
    double SourceMin,
    double SourceMax,
    double TargetMin,
    double TargetMax)
{
    public double Map(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "Control value must be finite.");
        }

        var clamped = Math.Clamp(value, SourceMin, SourceMax);
        if (SourceMax <= SourceMin)
        {
            return TargetMin;
        }

        var fraction = (clamped - SourceMin) / (SourceMax - SourceMin);
        return TargetMin + fraction * (TargetMax - TargetMin);
    }
}

internal sealed class OpenRailsCapabilities
{
    private static readonly (string Command, string[] Types)[] AxisCandidates =
    [
        ("reverser", ["DIRECTION"]),
        ("throttle", ["THROTTLE", "REGULATOR"]),
        ("train_brake", ["TRAIN_BRAKE"]),
        ("independent_brake", ["ENGINE_BRAKE"]),
        ("dynamic_brake", ["DYNAMIC_BRAKE"])
    ];

    private static readonly (string Command, string[] Types)[] ButtonCandidates =
    [
        ("horn", ["HORN", "WHISTLE"]),
        ("bell", ["BELL"]),
        ("sander", ["SANDERS", "SANDING"]),
        ("wipers", ["WIPERS"]),
        ("headlights", ["FRONT_HLIGHT"]),
        ("cab_light", ["ORTS_CABLIGHT"]),
        ("door_left", ["ORTS_LEFTDOOR", "LEFTDOOR"]),
        ("door_right", ["ORTS_RIGHTDOOR", "RIGHTDOOR"]),
        ("pantograph", ["PANTOGRAPH"]),
        ("master_key", ["ORTS_MASTER_KEY"]),
        ("emergency_brake", ["EMERGENCY_BRAKE"]),
        ("engine_start_stop", ["ORTS_PLAYER_DIESEL_ENGINE"])
    ];

    private OpenRailsCapabilities(
        IReadOnlyDictionary<string, OpenRailsControlBinding> axes,
        IReadOnlyDictionary<string, OpenRailsControlBinding> buttons)
    {
        Axes = axes;
        Buttons = buttons;
    }

    public IReadOnlyDictionary<string, OpenRailsControlBinding> Axes { get; }
    public IReadOnlyDictionary<string, OpenRailsControlBinding> Buttons { get; }

    public static OpenRailsCapabilities Build(IReadOnlyList<OpenRailsCabControl> controls)
    {
        var byType = controls
            .GroupBy(control => control.TypeName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var axes = new Dictionary<string, OpenRailsControlBinding>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in AxisCandidates)
        {
            var control = Find(byType, candidate.Types);
            if (control is null)
            {
                continue;
            }

            axes[candidate.Command] = candidate.Command == "reverser"
                ? new OpenRailsControlBinding(control.TypeName, 0, -1, 1, -1, 1)
                : new OpenRailsControlBinding(control.TypeName, 0, 0, 1, 0, 1);
        }

        var buttons = new Dictionary<string, OpenRailsControlBinding>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in ButtonCandidates)
        {
            var control = Find(byType, candidate.Types);
            if (control is null || control.MaxValue <= control.MinValue)
            {
                continue;
            }

            buttons[candidate.Command] = new OpenRailsControlBinding(
                control.TypeName,
                0,
                0,
                1,
                control.MinValue,
                control.MaxValue);
        }

        return new OpenRailsCapabilities(axes, buttons);
    }

    private static OpenRailsCabControl? Find(
        IReadOnlyDictionary<string, OpenRailsCabControl> controls,
        IEnumerable<string> candidates)
    {
        foreach (var candidate in candidates)
        {
            if (controls.TryGetValue(candidate, out var control))
            {
                return control;
            }
        }

        return null;
    }
}

internal sealed record OpenRailsTelemetry(
    double? SpeedKmh,
    double? SpeedMph,
    double? SpeedLimitKmh,
    double? NextSpeedLimitKmh,
    double? NextSpeedLimitDistanceM,
    double? GradientPercent,
    string Direction,
    string CabOrientation);

internal sealed record OpenRailsSnapshot(
    OpenRailsAvailability Availability,
    string Status,
    OpenRailsHudInfo? Hud = null,
    OpenRailsDeckIdentity? Identity = null,
    OpenRailsCapabilities? Capabilities = null,
    OpenRailsTelemetry? Telemetry = null)
{
    public static OpenRailsSnapshot Unavailable(string status)
        => new(OpenRailsAvailability.Unavailable, status);

    public static OpenRailsSnapshot Loading(string status, OpenRailsHudInfo? hud = null)
        => new(OpenRailsAvailability.Loading, status, hud);
}

internal sealed record OpenRailsWriteResult(bool Sent, string Status)
{
    public static OpenRailsWriteResult Rejected(string status) => new(false, status);
    public static OpenRailsWriteResult Success(string status) => new(true, status);
}

internal static partial class OpenRailsProtocol
{
    private const int MaxControls = 2048;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static IReadOnlyList<OpenRailsCabControl> ParseCabControls(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Open Rails cab controls must be a JSON array.");
        }

        if (document.RootElement.GetArrayLength() > MaxControls)
        {
            throw new InvalidDataException($"Open Rails returned more than {MaxControls} cab controls.");
        }

        var controls = new List<OpenRailsCabControl>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("Open Rails returned an invalid cab control entry.");
            }

            var typeName = ReadString(item, "TypeName")?.Trim().ToUpperInvariant() ?? "";
            var min = ReadDouble(item, "MinValue");
            var max = ReadDouble(item, "MaxValue");
            var fraction = ReadDouble(item, "RangeFraction");
            if (!ControlTypePattern().IsMatch(typeName)
                || min is null || max is null || fraction is null
                || !double.IsFinite(min.Value) || !double.IsFinite(max.Value) || !double.IsFinite(fraction.Value)
                || max < min)
            {
                throw new InvalidDataException("Open Rails returned an invalid cab control entry.");
            }

            controls.Add(new OpenRailsCabControl(
                typeName,
                min.Value,
                max.Value,
                Math.Clamp(fraction.Value, 0, 1)));
        }

        return controls;
    }

    public static OpenRailsHudInfo? ParseHud(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !TryGetProperty(document.RootElement, "commonTable", out var common)
            || !TryGetProperty(document.RootElement, "extraTable", out var extra))
        {
            return null;
        }

        var commonTable = ParseHudTable(common);
        var extraTable = ParseHudTable(extra);
        if (commonTable is null || extraTable is null)
        {
            return null;
        }

        var version = commonTable.Cell(0, 2);
        var player = extraTable.Cell(3, 0);
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(player))
        {
            return null;
        }

        var playerText = StripColorCode(player).Trim();
        var cab = "";
        var match = CabSuffixPattern().Match(playerText);
        if (match.Success)
        {
            cab = match.Groups[1].Value.ToUpperInvariant() == "R" ? "rear" : "front";
            playerText = playerText[..match.Index].TrimEnd();
        }

        return new OpenRailsHudInfo(StripColorCode(version).Trim(), playerText, cab);
    }

    public static OpenRailsTelemetry? ParseTrackMonitor(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var rows = document.RootElement.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object)
            .ToArray();
        if (rows.Length < 8)
        {
            return null;
        }

        var speedText = ReadString(rows[0], "TrackCol") ?? "";
        var metric = !speedText.Contains("mph", StringComparison.OrdinalIgnoreCase);
        var speedKmh = ParseSpeedKmh(speedText, metric);
        var limitKmh = ParseSpeedKmh(ReadString(rows[2], "TrackCol"), metric);
        var gradient = ParseNumber(ReadString(rows[4], "TrackCol"));
        var direction = StripColorCode(ReadString(rows[6], "TrackCol") ?? "").Trim();
        var cab = StripColorCode(ReadString(rows[7], "TrackCol") ?? "").Trim();

        double? nextLimit = null;
        double? nextDistance = null;
        foreach (var row in rows.Skip(8))
        {
            var candidateLimit = ParseSpeedKmh(ReadString(row, "LimitCol"), metric);
            var candidateDistance = ParseDistanceMeters(ReadString(row, "DistCol"));
            if (candidateLimit is not null && candidateDistance is > 0)
            {
                nextLimit = candidateLimit;
                nextDistance = candidateDistance;
                break;
            }
        }

        return new OpenRailsTelemetry(
            speedKmh,
            speedKmh / 1.609344,
            limitKmh,
            nextLimit,
            nextDistance,
            gradient,
            direction,
            cab);
    }

    public static string DecodeUtf8(byte[] bytes) => StrictUtf8.GetString(bytes);

    private static HudTable? ParseHudTable(JsonElement element)
    {
        var rows = ReadInt(element, "nRows");
        var columns = ReadInt(element, "nCols");
        if (rows is null || columns is null
            || rows <= 0 || columns <= 0 || rows > 512 || columns > 64
            || !TryGetProperty(element, "values", out var values)
            || values.ValueKind != JsonValueKind.Array
            || values.GetArrayLength() < rows * columns)
        {
            return null;
        }

        return new HudTable(rows.Value, columns.Value, values.EnumerateArray()
            .Select(value => value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "")
            .ToArray());
    }

    private static double? ParseSpeedKmh(string? text, bool metricDefault)
    {
        var number = ParseNumber(text);
        if (number is null)
        {
            return null;
        }

        if (text?.Contains("km/h", StringComparison.OrdinalIgnoreCase) == true)
        {
            return number;
        }
        if (text?.Contains("mph", StringComparison.OrdinalIgnoreCase) == true)
        {
            return number * 1.609344;
        }

        return metricDefault ? number : number * 1.609344;
    }

    private static double? ParseDistanceMeters(string? text)
    {
        var number = ParseNumber(text);
        if (number is null)
        {
            return null;
        }

        var value = number.Value;
        if (text?.Contains("km", StringComparison.OrdinalIgnoreCase) == true)
        {
            return value * 1000;
        }
        if (text?.Contains("mi", StringComparison.OrdinalIgnoreCase) == true)
        {
            return value * 1609.344;
        }
        if (text?.Contains("yd", StringComparison.OrdinalIgnoreCase) == true)
        {
            return value * 0.9144;
        }
        if (text?.Contains("ft", StringComparison.OrdinalIgnoreCase) == true)
        {
            return value * 0.3048;
        }

        return value;
    }

    private static double? ParseNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var match = NumberPattern().Match(StripColorCode(text));
        return match.Success
            && double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value)
                ? value
                : null;
    }

    private static string StripColorCode(string value)
        => ColorCodePattern().Replace(value, "");

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            value = default;
            return false;
        }

        if (element.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? ReadString(JsonElement element, string name)
        => TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double? ReadDouble(JsonElement element, string name)
        => TryGetProperty(element, name, out var value) && value.TryGetDouble(out var number)
            ? number
            : null;

    private static int? ReadInt(JsonElement element, string name)
        => TryGetProperty(element, name, out var value) && value.TryGetInt32(out var number)
            ? number
            : null;

    private sealed record HudTable(int Rows, int Columns, string[] Values)
    {
        public string Cell(int row, int column)
            => row >= 0 && row < Rows && column >= 0 && column < Columns
                ? Values[row * Columns + column]
                : "";
    }

    [GeneratedRegex("^[A-Z0-9_]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex ControlTypePattern();

    [GeneratedRegex(@"\s+([FR])\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CabSuffixPattern();

    [GeneratedRegex(@"[-+]?\d+(?:\.\d+)?", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"[!?%$]{3}\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ColorCodePattern();
}
