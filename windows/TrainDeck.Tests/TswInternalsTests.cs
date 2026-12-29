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
    [InlineData(7, "TrainSimWorld7")]
    [InlineData(6, "TrainSimWorld6")]
    [InlineData(5, "TrainSimWorld5")]
    [InlineData(null, "TrainSimWorld7")]
    public void OrderApiKeyRoots_PrefersTheRunningGame(int? runningVersion, string expectedFirst)
    {
        var roots = TswHttpApiClient.OrderApiKeyRoots(@"C:\Users\Tester\Documents", runningVersion);
        Assert.Equal(expectedFirst, Path.GetFileName(roots[0]));
        Assert.Equal(6, roots.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(roots, path => Path.GetFileName(path) == "TrainSimWorld7EGS");
    }

    [Fact]
    public void OrderApiKeyRoots_PrefersEpicForTheRunningVersion()
    {
        var roots = TswHttpApiClient.OrderApiKeyRoots(@"C:\Users\Tester\Documents", 7, true);
        Assert.Equal("TrainSimWorld7EGS", Path.GetFileName(roots[0]));
        Assert.Equal("TrainSimWorld7", Path.GetFileName(roots[1]));
    }

    [Theory]
    [InlineData(@"D:\SteamLibrary\steamapps\common\Train Sim World 7\WindowsNoEditor\TrainSimWorld.exe", 7, false)]
    [InlineData(@"C:\Program Files\Epic Games\TrainSimWorld7EGS\TrainSimWorld-Win64-Shipping.exe", 7, true)]
    [InlineData(@"D:\steamapps\common\Train Sim World® 6\TrainSimWorld.exe", 6, false)]
    [InlineData(@"D:\Games\Train Sim World 5\TrainSimWorld.exe", 5, null)]
    [InlineData(@"D:\Games\TrainSimWorld.exe", null, null)]
    public void ParseGameIdentity_RecognizesGameAndStore(string path, int? version, bool? epic)
    {
        Assert.Equal((version, epic), TswHttpApiClient.ParseGameIdentity(path));
    }

    [Fact]
    public void ResolveApiKey_RefusesConflictingKeysAndNeverOverwrites()
    {
        var parent = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var steam = Path.Combine(parent, "TrainSimWorld7");
        var epic = Path.Combine(parent, "TrainSimWorld7EGS");
        try
        {
            foreach (var root in new[] { steam, epic })
                Directory.CreateDirectory(Path.Combine(root, "Saved", "Config"));
            var first = Path.Combine(steam, "Saved", "Config", "CommAPIKey.txt");
            var second = Path.Combine(epic, "Saved", "Config", "CommAPIKey.txt");
            File.WriteAllText(first, "steam-test");
            File.WriteAllText(second, "epic-test");
            Assert.Null(TswHttpApiClient.ResolveApiKey([steam, epic], true));
            Assert.Equal("steam-test", TswHttpApiClient.ResolveApiKey([steam], true));
            Assert.Equal("epic-test", TswHttpApiClient.ResolveApiKey([epic], true));
            File.WriteAllText(first, "PLACEHOLDER");
            Assert.Null(TswHttpApiClient.ResolveApiKey([steam], true));
            Assert.Equal("PLACEHOLDER", File.ReadAllText(first));
        }
        finally { Directory.Delete(parent, true); }
    }

    [Fact]
    public void ResolveApiKey_OnlyCreatesForOneExistingAuthorizedRoot()
    {
        var parent = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var root = Path.Combine(parent, "TrainSimWorld7");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Saved"));
            Assert.Null(TswHttpApiClient.ResolveApiKey([root], false));
            Assert.False(File.Exists(Path.Combine(root, "Saved", "Config", "CommAPIKey.txt")));
            var key = TswHttpApiClient.ResolveApiKey([root], true);
            Assert.NotNull(key);
            Assert.Equal(key, File.ReadAllText(Path.Combine(root, "Saved", "Config", "CommAPIKey.txt")));
            Assert.Equal(key, TswHttpApiClient.ResolveApiKey([root], true));
        }
        finally { Directory.Delete(parent, true); }
    }

    [Fact]
    public void SelectInstalledVersion_UsesRunningVersionOrHighestInstalled()
    {
        Assert.Equal(7, TswSteamLauncher.SelectInstalledVersion([5, 6, 7], null));
        Assert.Equal(6, TswSteamLauncher.SelectInstalledVersion([5, 6, 7], 6));
        Assert.Null(TswSteamLauncher.SelectInstalledVersion([5, 6], 7));
        Assert.Null(TswSteamLauncher.SelectInstalledVersion([], null));
        Assert.Equal(5, TswSteamLauncher.SelectInstalledVersion([5], null));
    }

    [Fact]
    public void AddHttpApiOption_ModifiesOnlyChosenGameAndIsIdempotent()
    {
        var config = """
            "apps"
            {
                "3656800"
                {
                    "LastPlayed" "10"
                    "Playtime" "20"
                    "LaunchOptions" "-DX12"
                }
                "4678800"
                {
                    "LastPlayed" "10"
                    "Playtime" "20"
                    "LaunchOptions" "-windowed -foo=\"{test}\""
                }
            }
            """;
        var changed = TswSteamLauncher.AddHttpApiOption(config, "4678800");
        Assert.NotNull(changed);
        Assert.Contains("\"LaunchOptions\" \"-DX12\"", changed);
        Assert.Contains("-foo=\\\"{test}\\\" -HTTPAPI", changed);
        Assert.Equal(changed, TswSteamLauncher.AddHttpApiOption(changed, "4678800"));
        Assert.Null(TswSteamLauncher.AddHttpApiOption(config, "2967990"));
    }

    [Fact]
    public void AddHttpApiOption_InsertsMissingFieldWithoutChangingOtherOptions()
    {
        var config = "\t\"4678800\"\r\n\t{\r\n\t\t\"LastPlayed\" \"1\"\r\n\t\t\"Playtime\" \"2\"\r\n\t}\r\n";
        var changed = TswSteamLauncher.AddHttpApiOption(config, "4678800");
        Assert.NotNull(changed);
        Assert.Contains("\t\t\"LaunchOptions\"\t\t\"-HTTPAPI\"\r\n", changed);
        Assert.Equal(changed, TswSteamLauncher.AddHttpApiOption(changed, "4678800"));
    }

    [Theory]
    [InlineData("{\"Result\":\"Success\"}", false)]
    [InlineData("{\"Values\":{}}", false)]
    [InlineData("{\"Result\":\"Error\"}", true)]
    [InlineData("{\"Result\":\"FAILED\"}", true)]
    [InlineData("{\"Result\":false}", true)]
    public void ValidateApiResult_RejectsExplicitFailureEvenOnHttpSuccess(string json, bool reject)
    {
        using var doc = JsonDocument.Parse(json);
        if (reject) Assert.Throws<InvalidOperationException>(() => TswHttpApiClient.ValidateApiResult(doc.RootElement));
        else TswHttpApiClient.ValidateApiResult(doc.RootElement);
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

    [Fact]
    public void AssistTelemetry_RejectsMissingStaleAndFutureSamples()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.False(BridgeService.HasFreshAssistTelemetry(null, now));
        Assert.True(BridgeService.HasFreshAssistTelemetry(now.AddSeconds(-1), now));
        Assert.False(BridgeService.HasFreshAssistTelemetry(now.AddSeconds(-3), now));
        Assert.False(BridgeService.HasFreshAssistTelemetry(now.AddSeconds(1), now));
    }

    [Fact]
    public void QueuedWritesCarryTheirObservedCabGeneration()
    {
        var axis = TswQueuedWrite.ForAxis(new TswHttpApiAxisCommand("throttle", []), NewCompletion(), 42);
        var button = TswQueuedWrite.ForButton(new TswHttpApiButtonCommand("horn", []), NewCompletion(), 43);
        Assert.Equal(42L, axis.Generation);
        Assert.Equal(43L, button.Generation);
    }

    private static TaskCompletionSource<object?> NewCompletion()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
