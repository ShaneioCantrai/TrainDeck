package ca.maplevibe.traindeck;

import java.io.UnsupportedEncodingException;
import java.net.URLEncoder;

/** Where "Got an idea?" sends people. Keep in step with FeedbackLinks.cs in the Windows bridge. */
final class FeedbackLinks {
    static final String EMAIL = "traindeck@maplevibe.ca";
    static final String FEATURE_REQUEST_URL =
            "https://github.com/ShaneioCantrai/TrainDeck/issues/new?template=feature_request.yml";

    private FeedbackLinks() {
    }

    static String mailto(String version) {
        String body = "What would you like TrainDeck to do?\r\n\r\n\r\n"
                + "Which simulator or locomotive is it for?\r\n\r\n\r\n"
                + "TrainDeck tablet app " + version;
        return "mailto:" + EMAIL + "?subject=" + encode("TrainDeck idea") + "&body=" + encode(body);
    }

    private static String encode(String text) {
        try {
            // Mail apps show a literal "+" where URLEncoder uses it for a space.
            return URLEncoder.encode(text, "UTF-8").replace("+", "%20");
        } catch (UnsupportedEncodingException ex) {
            throw new IllegalStateException(ex);
        }
    }
}
