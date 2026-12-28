using System.Text.Json;
using TrainDeck.BridgeApp;
using Xunit;

namespace TrainDeck.Tests;

public sealed class TswInternalsTests
{
    [Fact]
    public void ParseApiInfo_ReadsOfficialMetaEnvelopeAndFlatFallback()
    {
        using var official = JsonDocument.Parse("""
        { "Meta": { "GameName": "Train Sim World 6", "GameBuildNumber": 698, "APIVersion": 1, "GameInstanceID": "abc" } }
        """);
        Assert.Equal(
            new TswHttpApiInfo("Train Sim World 6", "698", "1", "abc"),
            TswHttpApiClient.ParseApiInfo(official.RootElement));

        using var flat = JsonDocument.Parse("""
        { "Game": "TSW Legacy", "Build": "42", "ApiVersion": "1", "InstanceID": "legacy" }
        """);
        Assert.Equal(
            new TswHttpApiInfo("TSW Legacy", "42", "1", "legacy"),
            TswHttpApiClient.ParseApiInfo(flat.RootElement));
    }

    [Fact]
    public void ParseCapabilityNodes_MergesNodesAndEndpointsAndSupportsValuesEnvelope()
    {
        using var document = JsonDocument.Parse("""
        {
          "Values": {
            "Nodes": [
              { "Name": "Throttle", "Type": "Input", "Writable": false },
              { "Path": "Brake", "NodeType": "Control", "Writable": true }
            ],
            "Endpoints": [
              { "Node": "Throttle", "Type": "Endpoint", "Writable": true },
              { "Name": "Doors", "Writable": false },
              { "Name": "", "Writable": true }
            ]
          }
        }
        """);

        var nodes = TswHttpApiClient.ParseCapabilityNodes(document.RootElement);

        Assert.Equal(3, nodes.Count);
        Assert.Equal(new TswHttpApiNode("Throttle", "Input", true), nodes.Single(n => n.Name == "Throttle"));
        Assert.Equal(new TswHttpApiNode("Brake", "Control", true), nodes.Single(n => n.Name == "Brake"));
        Assert.Equal(new TswHttpApiNode("Doors", "Endpoint", false), nodes.Single(n => n.Name == "Doors"));
    }

    [Fact]
    public void ParseCapabilityNodes_UsesTopLevelArraysAndIgnoresInvalidEntries()
    {
        using var document = JsonDocument.Parse("""
        {
          "Nodes": [
            { "Name": "A", "Writable": true },
            { "Path": "B", "Type": "Sensor" },
            { "Name": " " },
            7
          ],
          "Endpoints": [
            { "Name": "A", "Writable": false }
          ]
        }
        """);

        var nodes = TswHttpApiClient.ParseCapabilityNodes(document.RootElement);

        Assert.Equal(2, nodes.Count);
        Assert.Equal(new TswHttpApiNode("A", "Endpoint", true), nodes.Single(n => n.Name == "A"));
        Assert.Equal(new TswHttpApiNode("B", "Sensor", false), nodes.Single(n => n.Name == "B"));
    }

    [Fact]
    public void MakeCapabilityKey_IsStableAndPreservesAllContextFields()
    {
        Assert.Equal("Class 375|TSW6.1|instance-7|front+back",
            TswHttpApiClient.MakeCapabilityKey("Class 375", "TSW6.1", "instance-7", "front+back"));
    }

    [Fact]
    public void DeckIdentity_IsActorSpecificEvenWhenProfilesAreShared()
    {
        var class375Front = TswDeckIdentity.Create(
            "RVM_Class375_C", "front", "generic_tsw", "Generic TSW combined master")!;
        var class375Back = TswDeckIdentity.Create(
            "RVM_Class375_C", "back", "class_375", "Class 375")!;
        var class802 = TswDeckIdentity.Create(
            "RVM_Class802_C", "front", "generic_tsw", "Generic TSW combined master")!;

        Assert.Equal("RVM_Class375_C", class375Front.ActorClass);
        Assert.Equal("front", class375Front.Cab);
        Assert.Equal("generic_tsw", class375Front.ProfileId);
        Assert.Equal("Generic TSW combined master", class375Front.ProfileName);
        Assert.Equal(class375Front.DeckKey, class375Back.DeckKey);
        Assert.NotEqual(class375Front.DeckKey, class802.DeckKey);
        Assert.Matches("^tsw\\.actor\\.[a-f0-9]{64}$", class375Front.DeckKey);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void DeckIdentity_WithholdsUnknownActor(string? actorClass)
    {
        Assert.Null(TswDeckIdentity.Create(actorClass, "front", "generic_tsw", "Generic"));
    }

    [Fact]
    public void CapabilitiesPayload_UsesDocumentedCabIdentityFieldNames()
    {
        var payload = new TrainDeckBridgeMessage
        {
            Type = "capabilities",
            ActorClass = "RVM_Class375_C",
            Cab = "front",
            DeckKey = "tsw.actor.example",
            ProfileId = "class_375",
            ProfileName = "Class 375"
        };

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(payload, JsonOptions.Default));
        var root = json.RootElement;
        Assert.Equal("RVM_Class375_C", root.GetProperty("actorClass").GetString());
        Assert.Equal("front", root.GetProperty("cab").GetString());
        Assert.Equal("tsw.actor.example", root.GetProperty("deckKey").GetString());
        Assert.Equal("class_375", root.GetProperty("profileId").GetString());
        Assert.Equal("Class 375", root.GetProperty("profileName").GetString());
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("none", false)]
    [InlineData("not available", false)]
    [InlineData("PLACEHOLDER", false)]
    [InlineData("abc123", true)]
    [InlineData("a b", false)]
    public void IsUsableApiKey_RejectsBlankSentinelWhitespaceAndAcceptsNormalKey(string key, bool expected)
    {
        Assert.Equal(expected, TswHttpApiClient.IsUsableApiKey(key));
    }

    [Fact]
    public void IsUsableApiKey_RejectsKeyLongerThanConfiguredLimit()
    {
        Assert.False(TswHttpApiClient.IsUsableApiKey(new string('x', 257)));
        Assert.True(TswHttpApiClient.IsUsableApiKey(new string('x', 256)));
    }

    [Theory]
    [InlineData(6, "TrainSimWorld6")]
    [InlineData(5, "TrainSimWorld5")]
    [InlineData(null, "TrainSimWorld6")]
    public void OrderApiKeyRoots_PrefersTheRunningGame(int? runningVersion, string expectedFirst)
    {
        var roots = TswHttpApiClient.OrderApiKeyRoots("C:\\Users\\Tester\\Documents", runningVersion);

        Assert.Equal(expectedFirst, Path.GetFileName(roots[0]));
        Assert.Equal(2, roots.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void QueuedAxisWrite_MergesLatestPerControlAndCompletesAllWaiters()
    {
        var firstCompletion = NewCompletion();
        var secondCompletion = NewCompletion();
        var queued = TswQueuedWrite.ForAxis(
            new TswHttpApiAxisCommand("throttle", [new("Throttle", 0.1), new("Brake", 0.4)]),
            firstCompletion);

        queued.MergeAxis(
            new TswHttpApiAxisCommand("throttle", [new("Throttle", 0.9), new("Reverser", -1)]),
            secondCompletion);

        Assert.Equal(3, queued.Axis!.Outputs.Count);
        Assert.Equal(0.9, queued.Axis.Outputs.Single(x => x.ControlName == "Throttle").Value);
        Assert.Equal(0.4, queued.Axis.Outputs.Single(x => x.ControlName == "Brake").Value);
        Assert.Equal(-1, queued.Axis.Outputs.Single(x => x.ControlName == "Reverser").Value);

        queued.Complete();
        Assert.True(firstCompletion.Task.IsCompletedSuccessfully);
        Assert.True(secondCompletion.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public void QueuedWrite_CancelAndFailurePropagateToAllMergedWaiters()
    {
        var first = NewCompletion();
        var second = NewCompletion();
        var queued = TswQueuedWrite.ForAxis(
            new TswHttpApiAxisCommand("throttle", [new("Throttle", 0.1)]), first);
        queued.MergeAxis(new TswHttpApiAxisCommand("throttle", [new("Throttle", 0.2)]), second);

        queued.Cancel();
        Assert.True(first.Task.IsCanceled);
        Assert.True(second.Task.IsCanceled);

        var failed = NewCompletion();
        var failedQueued = TswQueuedWrite.ForButton(
            new TswHttpApiButtonCommand("horn", []), failed);
        var exception = new InvalidOperationException("transport failed");
        failedQueued.Fail(exception);

        Assert.True(failed.Task.IsFaulted);
        Assert.Same(exception, failed.Task.Exception!.InnerException);
    }

    private static TaskCompletionSource<object?> NewCompletion()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
