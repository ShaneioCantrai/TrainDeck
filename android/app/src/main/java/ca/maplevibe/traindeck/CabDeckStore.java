package ca.maplevibe.traindeck;

import android.content.SharedPreferences;

import org.json.JSONException;
import org.json.JSONObject;

import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.Locale;

/** Durable, cab-scoped deck storage layered over the original global deck preference. */
public final class CabDeckStore {
    private static final String CAB_PREFIX = "deck_profile_cab_v1_";
    private static final String ACTIVE_CAB = "deck_profile_active_cab_v1";
    private static final int MAX_DECK_KEY_LENGTH = 512;
    private static final int MAX_METADATA_LENGTH = 512;
    private static final int MAX_DISPLAY_LENGTH = 96;

    private final SharedPreferences prefs;
    private final DeckProfile template;

    public CabDeckStore(SharedPreferences prefs, DeckProfile legacyTemplate) {
        this.prefs = prefs;
        // The original deck_profile_v1 remains untouched and is the safe seed for every new cab.
        this.template = (legacyTemplate == null ? DeckProfile.load(prefs) : legacyTemplate).copy();
    }

    /** Loads the last selected cab deck, or the legacy global deck when no valid cab was saved. */
    public LoadedDeck loadInitial() {
        String digest = prefs.getString(ACTIVE_CAB, "");
        LoadedDeck loaded = loadByDigest(digest);
        if (loaded != null) {
            return loaded;
        }
        return new LoadedDeck(null, template.copy(), false);
    }

    /** Loads an existing cab deck or seeds a new independent deck from the preserved template. */
    public LoadedDeck loadOrCreate(Identity identity) {
        return loadOrCreate(identity, null);
    }

    /**
     * Loads an existing cab deck or seeds it from an explicit migration source. The explicit
     * source is used only for a newly seen cab; later new cabs still use the preserved template.
     */
    public LoadedDeck loadOrCreate(Identity identity, DeckProfile migrationSource) {
        if (identity == null) {
            return null;
        }

        String digest = digest(identity.deckKey);
        LoadedDeck loaded = loadByDigest(digest);
        if (loaded != null && identity.deckKey.equals(loaded.identity.deckKey)) {
            // Refresh bounded display metadata while preserving the cab's deck exactly.
            save(identity, loaded.profile);
            return new LoadedDeck(identity, loaded.profile, false);
        }

        DeckProfile seeded = (migrationSource == null ? template : migrationSource).copy();
        save(identity, seeded);
        return new LoadedDeck(identity, seeded, true);
    }

    public void save(Identity identity, DeckProfile profile) {
        if (identity == null || profile == null) {
            return;
        }

        String profileJson = profile.toJson();
        if (profileJson == null) {
            return;
        }

        String digest = digest(identity.deckKey);
        try {
            JSONObject root = new JSONObject();
            root.put("version", 1);
            root.put("deckKey", identity.deckKey);
            root.put("actorClass", identity.actorClass);
            root.put("cab", identity.cab);
            root.put("profileId", identity.profileId);
            root.put("profileName", identity.profileName);
            root.put("profile", new JSONObject(profileJson));
            prefs.edit()
                    .putString(CAB_PREFIX + digest, root.toString())
                    .putString(ACTIVE_CAB, digest)
                    .apply();
        } catch (JSONException ignored) {
            // Keep the in-memory deck active; a later edit/switch can retry persistence.
        }
    }

    private LoadedDeck loadByDigest(String digest) {
        if (digest == null || !digest.matches("[0-9a-f]{64}")) {
            return null;
        }

        String raw = prefs.getString(CAB_PREFIX + digest, null);
        if (raw == null || raw.isEmpty()) {
            return null;
        }

        try {
            JSONObject root = new JSONObject(raw);
            Identity identity = Identity.fromValues(
                    root.optString("deckKey", ""),
                    root.optString("actorClass", ""),
                    root.optString("cab", ""),
                    root.optString("profileId", ""),
                    root.optString("profileName", ""));
            JSONObject profileObject = root.optJSONObject("profile");
            DeckProfile profile = profileObject == null ? null : DeckProfile.fromJson(profileObject.toString());
            if (identity == null || profile == null || !digest.equals(digest(identity.deckKey))) {
                return null;
            }
            return new LoadedDeck(identity, profile, false);
        } catch (JSONException | ClassCastException ignored) {
            return null;
        }
    }

    static String digest(String value) {
        try {
            byte[] bytes = MessageDigest.getInstance("SHA-256")
                    .digest(value.getBytes(StandardCharsets.UTF_8));
            StringBuilder result = new StringBuilder(bytes.length * 2);
            for (byte b : bytes) {
                result.append(String.format(Locale.ROOT, "%02x", b & 0xff));
            }
            return result.toString();
        } catch (Exception impossible) {
            throw new IllegalStateException("SHA-256 unavailable", impossible);
        }
    }

    public static final class Identity {
        public final String deckKey;
        public final String actorClass;
        public final String cab;
        public final String profileId;
        public final String profileName;

        private Identity(String deckKey, String actorClass, String cab, String profileId, String profileName) {
            this.deckKey = deckKey;
            this.actorClass = actorClass;
            this.cab = cab;
            this.profileId = profileId;
            this.profileName = profileName;
        }

        public static Identity fromMessage(JSONObject message) {
            if (message == null) {
                return null;
            }
            String key = message.optString("deckKey", "");
            // Tolerate an early-development alias, but never fall back to generic profileId.
            if (key.trim().isEmpty()) {
                key = message.optString("cabDeckKey", "");
            }
            return fromValues(
                    key,
                    message.optString("actorClass", ""),
                    message.optString("cab", ""),
                    message.optString("profileId", ""),
                    message.optString("profileName", ""));
        }

        static Identity fromValues(String deckKey, String actorClass, String cab,
                                   String profileId, String profileName) {
            String safeKey = validatedKey(deckKey);
            if (safeKey == null) {
                return null;
            }
            return new Identity(
                    safeKey,
                    boundedText(actorClass, MAX_METADATA_LENGTH),
                    boundedText(cab, MAX_DISPLAY_LENGTH),
                    boundedText(profileId, MAX_METADATA_LENGTH),
                    boundedText(profileName, MAX_DISPLAY_LENGTH));
        }

        public String statusLabel() {
            String name = profileName;
            if (name.isEmpty()) {
                name = actorClass;
                int slash = Math.max(name.lastIndexOf('/'), name.lastIndexOf('.'));
                if (slash >= 0 && slash + 1 < name.length()) {
                    name = name.substring(slash + 1);
                }
            }
            if (name.isEmpty()) {
                name = "Cab deck";
            }
            name = boundedText(name, 64);
            if (!cab.isEmpty()) {
                return boundedText(name + " • " + cab, MAX_DISPLAY_LENGTH);
            }
            return name;
        }

        public boolean hasSameMetadata(Identity other) {
            return other != null
                    && deckKey.equals(other.deckKey)
                    && actorClass.equals(other.actorClass)
                    && cab.equals(other.cab)
                    && profileId.equals(other.profileId)
                    && profileName.equals(other.profileName);
        }

        private static String validatedKey(String value) {
            if (value == null) {
                return null;
            }
            String trimmed = value.trim();
            if (trimmed.isEmpty() || trimmed.length() > MAX_DECK_KEY_LENGTH || hasControlCharacter(trimmed)) {
                return null;
            }
            return trimmed;
        }

        private static String boundedText(String value, int limit) {
            if (value == null) {
                return "";
            }
            StringBuilder clean = new StringBuilder(Math.min(value.length(), limit));
            String trimmed = value.trim();
            for (int i = 0; i < trimmed.length() && clean.length() < limit; i++) {
                char c = trimmed.charAt(i);
                if (!Character.isISOControl(c)) {
                    clean.append(c);
                }
            }
            return clean.toString();
        }

        private static boolean hasControlCharacter(String value) {
            for (int i = 0; i < value.length(); i++) {
                if (Character.isISOControl(value.charAt(i))) {
                    return true;
                }
            }
            return false;
        }
    }

    public static final class LoadedDeck {
        public final Identity identity;
        public final DeckProfile profile;
        public final boolean created;

        private LoadedDeck(Identity identity, DeckProfile profile, boolean created) {
            this.identity = identity;
            this.profile = profile;
            this.created = created;
        }
    }
}
