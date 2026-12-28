package ca.maplevibe.traindeck;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import android.content.SharedPreferences;

import org.junit.Test;

import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.Map;
import java.util.Set;

public final class CabDeckStoreTest {
    @Test
    public void cabDecksAreIndependentAndLegacyTemplateIsPreserved() {
        MemoryPreferences prefs = new MemoryPreferences();
        DeckProfile legacy = DeckProfile.fromJson("{\"version\":2,\"activePage\":2,\"pages\":["
                + "{\"label\":\"Driver\",\"buttons\":[{\"label\":\"My Horn\",\"command\":\"horn\"}]}]}" );
        assertNotNull(legacy);
        legacy.save(prefs);
        String legacyJson = prefs.getString("deck_profile_v1", "");

        CabDeckStore store = new CabDeckStore(prefs, DeckProfile.load(prefs));
        CabDeckStore.Identity class802 = identity("/TS2Prototype/802/BP_Class802", "Class 802");
        CabDeckStore.Identity class375 = identity("/TS2Prototype/375/BP_Class375", "Class 375");

        CabDeckStore.LoadedDeck first802 = store.loadOrCreate(class802);
        assertTrue(first802.created);
        assertEquals("My Horn", first802.profile.pages.get(0).buttons.get(0).label);
        first802.profile.pages.get(0).buttons.get(0).label = "802 Horn";
        first802.profile.activePage = 1;
        store.save(class802, first802.profile);

        CabDeckStore.LoadedDeck first375 = store.loadOrCreate(class375);
        assertTrue(first375.created);
        assertEquals("My Horn", first375.profile.pages.get(0).buttons.get(0).label);
        assertNotEquals("802 Horn", first375.profile.pages.get(0).buttons.get(0).label);

        CabDeckStore.LoadedDeck restored802 = store.loadOrCreate(class802);
        assertFalse(restored802.created);
        assertEquals("802 Horn", restored802.profile.pages.get(0).buttons.get(0).label);
        assertEquals(1, restored802.profile.activePage);
        assertEquals(4, restored802.profile.pageCount());
        assertEquals(legacyJson, prefs.getString("deck_profile_v1", ""));
    }

    @Test
    public void lastCabDeckReturnsAfterRestart() {
        MemoryPreferences prefs = new MemoryPreferences();
        DeckProfile legacy = DeckProfile.fromJson("{\"buttons\":[{\"label\":\"Legacy Horn\",\"command\":\"horn\"}]}" );
        CabDeckStore firstStore = new CabDeckStore(prefs, legacy);
        CabDeckStore.Identity identity = identity("actor:class-66", "Class 66");
        CabDeckStore.LoadedDeck selected = firstStore.loadOrCreate(identity);
        selected.profile.pages.get(3).buttons.get(0).label = "Freight Power";
        selected.profile.activePage = 3;
        firstStore.save(identity, selected.profile);

        CabDeckStore restarted = new CabDeckStore(prefs, legacy);
        CabDeckStore.LoadedDeck initial = restarted.loadInitial();
        assertNotNull(initial.identity);
        assertEquals(identity.deckKey, initial.identity.deckKey);
        assertEquals(3, initial.profile.activePage);
        assertEquals("Freight Power", initial.profile.pages.get(3).buttons.get(0).label);
    }

    @Test
    public void firstCabMigrationIncludesEditsMadeWhileIdentityWasUnknown() {
        MemoryPreferences prefs = new MemoryPreferences();
        DeckProfile legacy = DeckProfile.fromJson("{\"buttons\":[{\"label\":\"Before\",\"command\":\"horn\"}]}" );
        CabDeckStore store = new CabDeckStore(prefs, legacy);
        legacy.pages.get(0).buttons.get(0).label = "Edited while loading";

        CabDeckStore.LoadedDeck migrated = store.loadOrCreate(
                identity("actor:loading-finished", "Loaded cab"), legacy);

        assertTrue(migrated.created);
        assertEquals("Edited while loading", migrated.profile.pages.get(0).buttons.get(0).label);
    }

    @Test
    public void invalidAndOversizedKeysAreRejected() {
        assertNull(CabDeckStore.Identity.fromValues("", "", "", "", ""));
        assertNull(CabDeckStore.Identity.fromValues("actor\nother", "", "", "", ""));
        assertNull(CabDeckStore.Identity.fromValues(String.join("", Collections.nCopies(513, "x")), "", "", "", ""));
        assertNotNull(CabDeckStore.Identity.fromValues("  actor:802  ", "", "", "", ""));
        assertEquals("actor:802", CabDeckStore.Identity.fromValues("  actor:802  ", "", "", "", "").deckKey);
    }

    @Test
    public void digestIsStableAndDistinct() {
        assertEquals(64, CabDeckStore.digest("actor:802").length());
        assertEquals(CabDeckStore.digest("actor:802"), CabDeckStore.digest("actor:802"));
        assertNotEquals(CabDeckStore.digest("actor:802"), CabDeckStore.digest("actor:375"));
    }

    @Test
    public void identityMetadataDetectsCabOrProfileChangesWithoutChangingDeckKey() {
        CabDeckStore.Identity front = CabDeckStore.Identity.fromValues(
                "actor:802", "BP_Class802", "front", "class_802", "Class 802");
        CabDeckStore.Identity same = CabDeckStore.Identity.fromValues(
                "actor:802", "BP_Class802", "front", "class_802", "Class 802");
        CabDeckStore.Identity back = CabDeckStore.Identity.fromValues(
                "actor:802", "BP_Class802", "back", "class_802", "Class 802");
        CabDeckStore.Identity remapped = CabDeckStore.Identity.fromValues(
                "actor:802", "BP_Class802", "front", "generic_tsw", "Generic TSW");

        assertNotNull(front);
        assertTrue(front.hasSameMetadata(same));
        assertFalse(front.hasSameMetadata(back));
        assertFalse(front.hasSameMetadata(remapped));
    }

    private static CabDeckStore.Identity identity(String key, String name) {
        CabDeckStore.Identity identity = CabDeckStore.Identity.fromValues(key, key, "front", "default", name);
        assertNotNull(identity);
        return identity;
    }

    private static final class MemoryPreferences implements SharedPreferences {
        private final Map<String, Object> values = new HashMap<>();

        @Override public Map<String, ?> getAll() { return new HashMap<>(values); }
        @Override public String getString(String key, String defValue) {
            Object value = values.get(key);
            return value instanceof String ? (String) value : defValue;
        }
        @SuppressWarnings("unchecked")
        @Override public Set<String> getStringSet(String key, Set<String> defValues) {
            Object value = values.get(key);
            return value instanceof Set ? new HashSet<>((Set<String>) value) : defValues;
        }
        @Override public int getInt(String key, int defValue) { return number(key, defValue).intValue(); }
        @Override public long getLong(String key, long defValue) { return number(key, defValue).longValue(); }
        @Override public float getFloat(String key, float defValue) { return number(key, defValue).floatValue(); }
        @Override public boolean getBoolean(String key, boolean defValue) {
            Object value = values.get(key);
            return value instanceof Boolean ? (Boolean) value : defValue;
        }
        @Override public boolean contains(String key) { return values.containsKey(key); }
        @Override public Editor edit() { return new MemoryEditor(); }
        @Override public void registerOnSharedPreferenceChangeListener(OnSharedPreferenceChangeListener listener) { }
        @Override public void unregisterOnSharedPreferenceChangeListener(OnSharedPreferenceChangeListener listener) { }

        private Number number(String key, Number fallback) {
            Object value = values.get(key);
            return value instanceof Number ? (Number) value : fallback;
        }

        private final class MemoryEditor implements Editor {
            private final Map<String, Object> pending = new HashMap<>();
            private final Set<String> removals = new HashSet<>();
            private boolean clear;

            @Override public Editor putString(String key, String value) { pending.put(key, value); return this; }
            @Override public Editor putStringSet(String key, Set<String> values) {
                pending.put(key, values == null ? null : new HashSet<>(values)); return this;
            }
            @Override public Editor putInt(String key, int value) { pending.put(key, value); return this; }
            @Override public Editor putLong(String key, long value) { pending.put(key, value); return this; }
            @Override public Editor putFloat(String key, float value) { pending.put(key, value); return this; }
            @Override public Editor putBoolean(String key, boolean value) { pending.put(key, value); return this; }
            @Override public Editor remove(String key) { removals.add(key); return this; }
            @Override public Editor clear() { clear = true; return this; }
            @Override public boolean commit() { apply(); return true; }
            @Override public void apply() {
                if (clear) values.clear();
                for (String key : removals) values.remove(key);
                for (Map.Entry<String, Object> entry : pending.entrySet()) {
                    if (entry.getValue() == null) values.remove(entry.getKey());
                    else values.put(entry.getKey(), entry.getValue());
                }
            }
        }
    }
}
