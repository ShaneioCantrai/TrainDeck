using TrainDeck.BridgeApp;
using Xunit;

namespace TrainDeck.Tests;

public sealed class OpenRailsParsingTests
{
    [Fact]
    public void CabControls_ParseOfficialShapeAndClampOnlyLiveFraction()
    {
        var controls = OpenRailsProtocol.ParseCabControls("""
        [
          { "TypeName": "THROTTLE", "MinValue": 0, "MaxValue": 1, "RangeFraction": 0.25 },
          { "TypeName": "DIRECTION", "MinValue": -1, "MaxValue": 1, "RangeFraction": 1.2 }
        ]
        """);

        Assert.Equal(2, controls.Count);
        Assert.Equal(0.25, controls[0].CurrentValue);
        Assert.Equal(1, controls[1].RangeFraction);
        Assert.Equal(1, controls[1].CurrentValue);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[{\"TypeName\":\"bad type\",\"MinValue\":0,\"MaxValue\":1,\"RangeFraction\":0}]")]
    [InlineData("[{\"TypeName\":\"THROTTLE\",\"MinValue\":2,\"MaxValue\":1,\"RangeFraction\":0}]")]
    public void CabControls_RejectMalformedOrUnsafeShapes(string json)
    {
        Assert.ThrowsAny<Exception>(() => OpenRailsProtocol.ParseCabControls(json));
    }

    [Fact]
    public void Hud_UsesStableTablePositionsAndSeparatesScenarioCarFromCab()
    {
        var hud = OpenRailsProtocol.ParseHud(HudJson("1.6.1", "0 - 42 R"));

        Assert.NotNull(hud);
        Assert.Equal("1.6.1", hud.SimulatorVersion);
        Assert.Equal("0 - 42", hud.PlayerCarId);
        Assert.Equal("rear", hud.Cab);
    }

    [Fact]
    public void DeckIdentity_IsStableAcrossOrderLiveValuesVersionScenarioAndCab()
    {
        var first = OpenRailsDeckIdentity.Create(
            new OpenRailsHudInfo("1.6.1", "0 - 42", "front"),
            OpenRailsProtocol.ParseCabControls("""
            [
              { "TypeName": "THROTTLE", "MinValue": 0, "MaxValue": 1, "RangeFraction": 0.1 },
              { "TypeName": "TRAIN_BRAKE", "MinValue": 0, "MaxValue": 1, "RangeFraction": 0.9 }
            ]
            """))!;
        var second = OpenRailsDeckIdentity.Create(
            new OpenRailsHudInfo("1.7", "0 - 999", "rear"),
            OpenRailsProtocol.ParseCabControls("""
            [
              { "TypeName": "train_brake", "MinValue": 0, "MaxValue": 1, "RangeFraction": 0.2 },
              { "TypeName": "throttle", "MinValue": 0, "MaxValue": 1, "RangeFraction": 0.8 }
            ]
            """))!;
        var differentCabSchema = OpenRailsDeckIdentity.Create(
            new OpenRailsHudInfo("1.6.1", "0 - 42", "front"),
            OpenRailsProtocol.ParseCabControls("""
            [{ "TypeName": "REGULATOR", "MinValue": 0, "MaxValue": 1, "RangeFraction": 0.1 }]
            """))!;

        Assert.Equal(first.DeckKey, second.DeckKey);
        Assert.NotEqual(first.DeckKey, differentCabSchema.DeckKey);
        Assert.Matches("^openrails\\.vehicle\\.[a-f0-9]{64}$", first.DeckKey);
        Assert.Equal("0 - 42", first.VehicleLabel);
    }

    [Fact]
    public void Capabilities_MapOnlyControlsActuallyExposedByTheCab()
    {
        var controls = OpenRailsProtocol.ParseCabControls("""
        [
          { "TypeName": "DIRECTION", "MinValue": -1, "MaxValue": 1, "RangeFraction": 0.5 },
          { "TypeName": "REGULATOR", "MinValue": 0, "MaxValue": 1, "RangeFraction": 0 },
          { "TypeName": "TRAIN_BRAKE", "MinValue": 0, "MaxValue": 1, "RangeFraction": 0 },
          { "TypeName": "HORN", "MinValue": 0, "MaxValue": 1, "RangeFraction": 0 },
          { "TypeName": "ORTS_LEFTDOOR", "MinValue": 0, "MaxValue": 1, "RangeFraction": 0 }
        ]
        """);

        var capabilities = OpenRailsCapabilities.Build(controls);

        Assert.Equal("DIRECTION", capabilities.Axes["reverser"].TypeName);
        Assert.Equal(-1, capabilities.Axes["reverser"].Map(-5));
        Assert.Equal(1, capabilities.Axes["reverser"].Map(5));
        Assert.Equal("REGULATOR", capabilities.Axes["throttle"].TypeName);
        Assert.Equal(0.4, capabilities.Axes["throttle"].Map(0.4));
        Assert.True(capabilities.Axes.ContainsKey("train_brake"));
        Assert.False(capabilities.Axes.ContainsKey("dynamic_brake"));
        Assert.Equal("HORN", capabilities.Buttons["horn"].TypeName);
        Assert.Equal("ORTS_LEFTDOOR", capabilities.Buttons["door_left"].TypeName);
        Assert.False(capabilities.Buttons.ContainsKey("door_right"));
    }

    [Fact]
    public void TrackMonitor_ParsesPositionalMetricTelemetryAndUpcomingLimit()
    {
        var telemetry = OpenRailsProtocol.ParseTrackMonitor("""
        [
          { "FirstCol":"Speed", "TrackCol":"72.5 km/h!??" },
          { "FirstCol":"Projected", "TrackCol":"75 km/h" },
          { "FirstCol":"Limit", "TrackCol":"80" },
          { "FirstCol":"Sprtr", "TrackCol":" " },
          { "FirstCol":"Gradient", "TrackCol":"-1.2%" },
          { "FirstCol":"Sprtr", "TrackCol":" " },
          { "FirstCol":"Direction", "TrackCol":"Forward" },
          { "FirstCol":"Cab ORIEN", "TrackCol":"Backward" },
          { "FirstCol":"", "LimitCol":"40", "DistCol":"1.5 km" }
        ]
        """);

        Assert.NotNull(telemetry);
        Assert.Equal(72.5, telemetry.SpeedKmh);
        Assert.Equal(45.049, telemetry.SpeedMph!.Value, 3);
        Assert.Equal(80, telemetry.SpeedLimitKmh);
        Assert.Equal(40, telemetry.NextSpeedLimitKmh);
        Assert.Equal(1500, telemetry.NextSpeedLimitDistanceM);
        Assert.Equal(-1.2, telemetry.GradientPercent);
        Assert.Equal("Forward", telemetry.Direction);
        Assert.Equal("Backward", telemetry.CabOrientation);
    }

    internal static string HudJson(string version = "1.6.1", string player = "0 - 42 F")
    {
        var extra = Enumerable.Repeat("", 4 * 13).ToArray();
        extra[3 * 13] = player;
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            nTables = 2,
            commonTable = new { nRows = 1, nCols = 3, values = new[] { "Version", "", version } },
            extraTable = new { nRows = 4, nCols = 13, values = extra }
        });
    }
}
