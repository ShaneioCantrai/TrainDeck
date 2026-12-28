namespace TrainDeck.BridgeApp;

/// <summary>
/// Where "Got an idea?" sends people. Keep in step with FeedbackLinks.java in the tablet app.
/// </summary>
internal static class FeedbackLinks
{
    public const string Email = "traindeck@maplevibe.ca";
    public const string FeatureRequestUrl =
        "https://github.com/ShaneioCantrai/TrainDeck/issues/new?template=feature_request.yml";

    public static string Mailto(string version)
    {
        var body = "What would you like TrainDeck to do?\r\n\r\n\r\n"
            + "Which simulator or locomotive is it for?\r\n\r\n\r\n"
            + $"TrainDeck Bridge {version}";
        return $"mailto:{Email}?subject={Uri.EscapeDataString("TrainDeck idea")}&body={Uri.EscapeDataString(body)}";
    }
}
