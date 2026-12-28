using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainDeck.BridgeApp;
using Xunit;

namespace TrainDeck.Tests;

public sealed class TrainDeckWireAuthTests
{
    [Fact]
    public void OutboundAuth_CoversTheEntireSignedPayload()
    {
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var envelope = new TrainDeckBridgeEnvelope
        {
            Type = "telemetry",
            Device = "tablet-1",
            Session = "session-1",
            Sequence = 7,
            Payload = Convert.ToBase64String("{\"speedKmh\":80}"u8.ToArray())
        };

        var auth = TrainDeckWireAuth.ComputeOutbound(envelope, secret);
        envelope.Payload = Convert.ToBase64String("{\"speedKmh\":120}"u8.ToArray());

        Assert.NotEqual(auth, TrainDeckWireAuth.ComputeOutbound(envelope, secret));
    }

    [Fact]
    public void OutboundAuth_CoversCabDeckIdentityFields()
    {
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var capabilities = new TrainDeckBridgeMessage
        {
            Type = "capabilities",
            ActorClass = "RVM_Class375_C",
            Cab = "front",
            DeckKey = "tsw.actor.class375",
            ProfileId = "generic_tsw",
            ProfileName = "Generic TSW combined master"
        };
        var envelope = new TrainDeckBridgeEnvelope
        {
            Type = "capabilities",
            Device = "tablet-1",
            Session = "session-1",
            Sequence = 8,
            Payload = Encode(capabilities)
        };

        var auth = TrainDeckWireAuth.ComputeOutbound(envelope, secret);
        capabilities.DeckKey = "tsw.actor.class802";
        envelope.Payload = Encode(capabilities);

        Assert.NotEqual(auth, TrainDeckWireAuth.ComputeOutbound(envelope, secret));
    }

    [Fact]
    public void InboundAuth_IsDeterministicAndChangesWhenSignedFieldsChange()
    {
        var message = new TrainDeckMessage
        {
            App = "TrainDeck",
            Version = 1,
            Type = "axis",
            Device = "tablet-1",
            Session = "session-1",
            Sequence = 42,
            Control = "throttle",
            Value = 0.5,
            At = 1234
        };
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        var auth = TrainDeckWireAuth.ComputeInbound(message, secret);
        Assert.Equal(auth, TrainDeckWireAuth.ComputeInbound(message, secret));
        Assert.True(TrainDeckWireAuth.FixedTimeEquals(auth, auth));

        message.Value = 0.6;
        var changed = TrainDeckWireAuth.ComputeInbound(message, secret);
        Assert.NotEqual(auth, changed);
        Assert.False(TrainDeckWireAuth.FixedTimeEquals(auth, changed));
    }

    [Fact]
    public void FixedTimeEquals_RejectsMissingMalformedAndWrongLengthValues()
    {
        Assert.False(TrainDeckWireAuth.FixedTimeEquals(null, "abc"));
        Assert.False(TrainDeckWireAuth.FixedTimeEquals("not-base64", "also-not-base64"));
        Assert.False(TrainDeckWireAuth.FixedTimeEquals("YQ==", "Yg=="));
    }

    [Fact]
    public void GameStreamCapability_CannotBeRefreshedAfterRevocation()
    {
        using var server = new GameStreamServer(_ => { });
        var token = server.CreateCapabilityToken();

        Assert.True(server.RefreshCapabilityToken(token) > 0);
        server.RevokeCapabilityToken(token);

        Assert.Equal(0, server.RefreshCapabilityToken(token));
    }

    private static string Encode(TrainDeckBridgeMessage payload)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOptions.Default)));
}
