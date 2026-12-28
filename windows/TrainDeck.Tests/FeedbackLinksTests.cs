using TrainDeck.BridgeApp;
using Xunit;

namespace TrainDeck.Tests;

public sealed class FeedbackLinksTests
{
    [Fact]
    public void Mailto_IsAValidUriWithReadableText()
    {
        var mailto = FeedbackLinks.Mailto("0.3.0");

        Assert.True(Uri.TryCreate(mailto, UriKind.Absolute, out _));
        Assert.StartsWith("mailto:traindeck@maplevibe.ca?subject=TrainDeck%20idea&body=", mailto);
        Assert.DoesNotContain("+", mailto);
        Assert.EndsWith("TrainDeck Bridge 0.3.0", Uri.UnescapeDataString(mailto));
    }

    [Fact]
    public void Mailto_VersionTextCannotAddMailFields()
    {
        Assert.DoesNotContain("&cc=", FeedbackLinks.Mailto("1&cc=x@example.com"));
    }

    [Fact]
    public void FeatureRequestUrl_OpensTheTemplate()
    {
        var uri = new Uri(FeedbackLinks.FeatureRequestUrl);

        Assert.Equal("github.com", uri.Host);
        Assert.Equal("?template=feature_request.yml", uri.Query);
    }
}
