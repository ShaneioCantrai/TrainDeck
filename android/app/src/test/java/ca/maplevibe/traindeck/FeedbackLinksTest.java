package ca.maplevibe.traindeck;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

import java.net.URI;

public class FeedbackLinksTest {
    @Test
    public void mailtoIsAValidUriWithReadableText() {
        String mailto = FeedbackLinks.mailto("0.3.0");
        String decoded = URI.create(mailto).getSchemeSpecificPart();

        assertTrue(mailto.startsWith("mailto:traindeck@maplevibe.ca?subject=TrainDeck%20idea&body="));
        assertFalse(mailto.contains("+"));
        assertTrue(decoded.endsWith("TrainDeck tablet app 0.3.0"));
        assertTrue(decoded.contains("do?\r\n\r\n"));
    }

    @Test
    public void versionTextCannotAddMailFields() {
        String mailto = FeedbackLinks.mailto("1&cc=x@example.com");

        assertFalse(mailto.contains("&cc="));
    }

    @Test
    public void featureRequestOpensTheTemplate() {
        URI uri = URI.create(FeedbackLinks.FEATURE_REQUEST_URL);

        assertEquals("github.com", uri.getHost());
        assertEquals("template=feature_request.yml", uri.getQuery());
    }
}
