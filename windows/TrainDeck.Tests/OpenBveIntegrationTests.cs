using TrainDeck.OpenBve;
using Xunit;

namespace TrainDeck.Tests;

public sealed class OpenBveIntegrationTests
{
    [Theory]
    [InlineData(0.0, 8, 0)]
    [InlineData(0.49, 8, 4)]
    [InlineData(0.5, 8, 4)]
    [InlineData(1.0, 8, 8)]
    [InlineData(2.0, 8, 8)]
    [InlineData(-1.0, 8, 0)]
    public void NormalizedAxisMapsToBoundedDirectNotch(double input, int maximum, int expected)
        => Assert.Equal(expected, OpenBveControlMath.ToNotch(input, maximum));

    [Theory]
    [InlineData(-1.0, -1)]
    [InlineData(-0.34, -1)]
    [InlineData(-0.33, 0)]
    [InlineData(0.0, 0)]
    [InlineData(0.33, 0)]
    [InlineData(0.34, 1)]
    [InlineData(1.0, 1)]
    public void ReverserUsesStableDeadZone(double input, int expected)
        => Assert.Equal(expected, OpenBveControlMath.ToReverser(input));

    [Fact]
    public void WireMessageRoundTripsAllIntegrationFields()
    {
        var original = new OpenBveWireMessage
        {
            Type = "telemetry",
            Sequence = 42,
            DeckKey = "openbve.train.toronto-tr",
            ProfileName = "Toronto Rocket",
            SpeedKmh = 61.25,
            PositionM = 1234.5,
            PowerNotch = 3,
            BrakeNotch = 0,
            Reverser = 1,
            MaxPowerNotch = 5,
            MaxBrakeNotch = 8,
            Doors = 0,
            SignalAspect = 2,
            SignalDistanceM = 450
        };

        string encoded = OpenBveWireProtocol.Serialize(original);

        Assert.True(OpenBveWireProtocol.TryDeserialize(encoded, out var decoded));
        Assert.Equal(original.Type, decoded.Type);
        Assert.Equal(original.Sequence, decoded.Sequence);
        Assert.Equal(original.DeckKey, decoded.DeckKey);
        Assert.Equal(original.ProfileName, decoded.ProfileName);
        Assert.Equal(original.SpeedKmh, decoded.SpeedKmh);
        Assert.Equal(original.PositionM, decoded.PositionM);
        Assert.Equal(original.PowerNotch, decoded.PowerNotch);
        Assert.Equal(original.SignalDistanceM, decoded.SignalDistanceM);
    }

    [Fact]
    public void WireParserRejectsMalformedWrongVersionAndOversizedMessages()
    {
        Assert.False(OpenBveWireProtocol.TryDeserialize("not json", out _));
        Assert.False(OpenBveWireProtocol.TryDeserialize("{\"version\":2,\"type\":\"axis\"}", out _));
        Assert.False(OpenBveWireProtocol.TryDeserialize(new string('x', OpenBveWireProtocol.MaxMessageChars + 1), out _));
    }

    [Fact]
    public void ContextIdentityRejectsControlsAndOversizeInsteadOfTruncating()
    {
        Assert.Equal("train.802", OpenBveControlMath.SafeIdentity("  train.802  "));
        Assert.Equal("", OpenBveControlMath.SafeIdentity("train\n802"));
        Assert.Equal("", OpenBveControlMath.SafeIdentity(new string('x', 513)));
    }

    [Fact]
    public void CanonicalTrainPathProducesStableCaseInsensitiveIdentity()
    {
        Assert.True(OpenBveControlMath.TryCreateTrainIdentity(
            @"C:\OpenBVE\Train\Toronto Rocket\", out string firstKey, out string firstName));
        Assert.True(OpenBveControlMath.TryCreateTrainIdentity(
            @"c:\openbve\train\TORONTO ROCKET", out string secondKey, out string secondName));

        Assert.Equal(firstKey, secondKey);
        Assert.StartsWith("openbve.train.", firstKey);
        Assert.Equal(78, firstKey.Length);
        Assert.Equal("Toronto Rocket", firstName);
        Assert.Equal("TORONTO ROCKET", secondName);
        Assert.False(OpenBveControlMath.TryCreateTrainIdentity("relative/train", out _, out _));
    }
}
