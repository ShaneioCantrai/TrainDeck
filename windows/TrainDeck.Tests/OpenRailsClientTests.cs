using System.Net;
using System.Text;
using System.Text.Json;
using TrainDeck.BridgeApp;
using Xunit;

namespace TrainDeck.Tests;

public sealed class OpenRailsClientTests
{
    private const string ControlsJson = """
    [
      { "TypeName": "DIRECTION", "MinValue": -1, "MaxValue": 1, "RangeFraction": 0.5 },
      { "TypeName": "THROTTLE", "MinValue": 0, "MaxValue": 1, "RangeFraction": 0 },
      { "TypeName": "TRAIN_BRAKE", "MinValue": 0, "MaxValue": 1, "RangeFraction": 0 },
      { "TypeName": "HORN", "MinValue": 0, "MaxValue": 1, "RangeFraction": 0 }
    ]
    """;

    private const string TrackJson = """
    [
      { "FirstCol":"Speed", "TrackCol":"45 mph" },
      { "FirstCol":"Projected", "TrackCol":"45 mph" },
      { "FirstCol":"Limit", "TrackCol":"60" },
      { "FirstCol":"Sprtr", "TrackCol":" " },
      { "FirstCol":"Gradient", "TrackCol":"0.4%" },
      { "FirstCol":"Sprtr", "TrackCol":" " },
      { "FirstCol":"Direction", "TrackCol":"Forward" },
      { "FirstCol":"Cab ORIEN", "TrackCol":"Forward" }
    ]
    """;

    [Theory]
    [InlineData("https://127.0.0.1:2150/")]
    [InlineData("http://192.168.1.50:2150/")]
    [InlineData("http://example.com:2150/")]
    [InlineData("http://127.0.0.1:2150/API/")]
    [InlineData("http://user:pass@127.0.0.1:2150/")]
    public void Constructor_RejectsNonLoopbackOrNonOriginAddresses(string value)
    {
        Assert.Throws<ArgumentException>(() => new OpenRailsClient(new Uri(value)));
    }

    [Fact]
    public async Task Probe_UsesOfficialCaseSensitivePathsAndPublishesReadyIdentity()
    {
        var requests = new List<(HttpMethod Method, string Path)>();
        var handler = new DelegateHandler(request =>
        {
            requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            return Task.FromResult(request.RequestUri.AbsolutePath switch
            {
                "/API/HUD/1" => JsonResponse(OpenRailsParsingTests.HudJson()),
                "/API/CABCONTROLS" => JsonResponse(ControlsJson),
                "/API/TRACKMONITORDISPLAY" => JsonResponse(TrackJson),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });
        using var client = new OpenRailsClient(handler: handler);

        var snapshot = await client.ProbeAsync();

        Assert.Equal(OpenRailsAvailability.Ready, snapshot.Availability);
        Assert.NotNull(snapshot.Identity);
        Assert.Equal("openrails", snapshot.Identity.SimulatorId);
        Assert.Equal("front", snapshot.Identity.Cab);
        Assert.Equal(3, requests.Count);
        Assert.Equal((HttpMethod.Get, "/API/HUD/1"), requests[0]);
        Assert.Equal((HttpMethod.Get, "/API/CABCONTROLS"), requests[1]);
        Assert.Equal((HttpMethod.Get, "/API/TRACKMONITORDISPLAY"), requests[2]);
        Assert.Equal(72.42048, snapshot.Telemetry!.SpeedKmh);
    }

    [Fact]
    public async Task Probe_CoalescesCallsToTheOfficialTwoHertzLimit()
    {
        var gets = 0;
        var handler = new DelegateHandler(request =>
        {
            gets++;
            return Task.FromResult(request.RequestUri!.AbsolutePath switch
            {
                "/API/HUD/1" => JsonResponse(OpenRailsParsingTests.HudJson()),
                "/API/CABCONTROLS" => JsonResponse(ControlsJson),
                "/API/TRACKMONITORDISPLAY" => JsonResponse(TrackJson),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });
        using var client = new OpenRailsClient(handler: handler);

        var first = await client.ProbeAsync();
        var second = await client.ProbeAsync();

        Assert.Same(first, second);
        Assert.Equal(3, gets);
    }

    [Fact]
    public async Task Probe_ReportsUnavailableWithoutPublishingStaleIdentity()
    {
        var handler = new DelegateHandler(_ => throw new HttpRequestException("connection refused"));
        using var client = new OpenRailsClient(handler: handler);

        var snapshot = await client.ProbeAsync();

        Assert.Equal(OpenRailsAvailability.Unavailable, snapshot.Availability);
        Assert.Null(snapshot.Identity);
        Assert.Null(snapshot.Capabilities);
    }

    [Fact]
    public async Task Probe_HoldsIdentityWhileSimulatorIsLoading()
    {
        var handler = new DelegateHandler(request => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/API/HUD/1"
                ? JsonResponse(OpenRailsParsingTests.HudJson())
                : JsonResponse("[]")));
        using var client = new OpenRailsClient(handler: handler);

        var snapshot = await client.ProbeAsync();

        Assert.Equal(OpenRailsAvailability.Loading, snapshot.Availability);
        Assert.Null(snapshot.Identity);
        Assert.Null(snapshot.Capabilities);
        Assert.NotNull(snapshot.Hud);
    }

    [Fact]
    public async Task Probe_DoesNotPublishReadyWhenTelemetryTransportDrops()
    {
        var handler = new DelegateHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/API/HUD/1" => Task.FromResult(JsonResponse(OpenRailsParsingTests.HudJson())),
            "/API/CABCONTROLS" => Task.FromResult(JsonResponse(ControlsJson)),
            _ => throw new HttpRequestException("connection dropped")
        });
        using var client = new OpenRailsClient(handler: handler);

        var snapshot = await client.ProbeAsync();

        Assert.Equal(OpenRailsAvailability.Unavailable, snapshot.Availability);
        Assert.Null(snapshot.Identity);
    }

    [Fact]
    public async Task Probe_RejectsOversizedHttpResponsesBeforeParsing()
    {
        var oversized = new ByteArrayContent(new byte[1024 * 1024 + 1]);
        var handler = new DelegateHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = oversized
        }));
        using var client = new OpenRailsClient(handler: handler);

        var snapshot = await client.ProbeAsync();

        Assert.Equal(OpenRailsAvailability.Unavailable, snapshot.Availability);
        Assert.Contains("1 MiB", snapshot.Status);
    }

    [Fact]
    public async Task AxisWrite_IsAbsoluteClampedAndUsesOfficialPostShape()
    {
        string? postBody = null;
        var handler = ReadyHandler(async request =>
        {
            postBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var client = new OpenRailsClient(handler: handler);
        await client.ProbeAsync();

        var result = await client.SetAxisAsync("throttle", 5);

        Assert.True(result.Sent);
        using var json = JsonDocument.Parse(postBody!);
        var write = json.RootElement[0];
        Assert.Equal("THROTTLE", write.GetProperty("TypeName").GetString());
        Assert.Equal(0, write.GetProperty("ControlIndex").GetInt32());
        Assert.Equal(1, write.GetProperty("Value").GetDouble());
    }

    [Fact]
    public async Task FailedWrite_IsNotRetriedAndInvalidatesTheCabContext()
    {
        var posts = 0;
        var handler = ReadyHandler(_ =>
        {
            posts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });
        using var client = new OpenRailsClient(handler: handler);
        await client.ProbeAsync();

        var result = await client.SetButtonAsync("horn", true);

        Assert.False(result.Sent);
        Assert.Equal(1, posts);
        Assert.Equal(OpenRailsAvailability.Unavailable, client.CurrentSnapshot.Availability);
        Assert.Null(client.CurrentSnapshot.Identity);
    }

    [Fact]
    public async Task WritesAreRejectedUntilAConcreteCabHasBeenProbed()
    {
        var requests = 0;
        var handler = new DelegateHandler(_ =>
        {
            requests++;
            return Task.FromResult(JsonResponse("[]"));
        });
        using var client = new OpenRailsClient(handler: handler);

        var result = await client.SetAxisAsync("throttle", 0.5);

        Assert.False(result.Sent);
        Assert.Equal(0, requests);
    }

    private static DelegateHandler ReadyHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> onPost)
    {
        return new DelegateHandler(request => request.Method == HttpMethod.Post
            ? onPost(request)
            : Task.FromResult(request.RequestUri!.AbsolutePath switch
            {
                "/API/HUD/1" => JsonResponse(OpenRailsParsingTests.HudJson()),
                "/API/CABCONTROLS" => JsonResponse(ControlsJson),
                "/API/TRACKMONITORDISPLAY" => JsonResponse(TrackJson),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            }));
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8)
        };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        return response;
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => send(request);
    }
}
