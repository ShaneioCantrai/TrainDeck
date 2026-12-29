package ca.maplevibe.traindeck;

import android.annotation.SuppressLint;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.ActivityNotFoundException;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.net.Uri;
import android.os.Bundle;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.text.InputType;
import android.view.View;
import android.view.Window;
import android.view.WindowManager;
import android.window.OnBackInvokedDispatcher;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.Toast;

import org.json.JSONObject;

import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;

public class MainActivity extends Activity implements TrainDeckView.Callback {
    private static final String PREFS = "TrainDeckPrefs";
    private static final String PREF_HOST = "bridge_host";
    private static final String PREF_PORT = "bridge_port";
    private static final String PREF_DEVICE_ID = "device_id";
    private static final String PREF_PAIRING_CODE = "pairing_code";
    private static final String PREF_SECRET = "bridge_secret";
    private static final String PREF_SESSION = "bridge_session";
    private static final int DEFAULT_PORT = 47331;

    private SharedPreferences prefs;
    private DeckProfile profile;
    private CabDeckStore cabDeckStore;
    private CabDeckStore.Identity currentDeckIdentity;
    private TrainDeckView deckView;
    private UdpDeckClient udp;
    private GameStreamClient gameStreamClient;
    private final Handler heartbeatHandler = new Handler(Looper.getMainLooper());
    private final Runnable helloHeartbeat = new Runnable() {
        @Override
        public void run() {
            sendHello();
            heartbeatHandler.postDelayed(this, 2000L);
        }
    };
    private String host;
    private int port;
    private String gameStreamUrl = "";
    private boolean gameViewEnabled = false;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        requestWindowFeature(Window.FEATURE_NO_TITLE);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        hideSystemUi();

        prefs = getSharedPreferences(PREFS, MODE_PRIVATE);
        host = prefs.getString(PREF_HOST, "");
        port = prefs.getInt(PREF_PORT, DEFAULT_PORT);
        String deviceId = prefs.getString(PREF_DEVICE_ID, "");
        if (deviceId == null || deviceId.trim().isEmpty()) {
            deviceId = java.util.UUID.randomUUID().toString();
            prefs.edit().putString(PREF_DEVICE_ID, deviceId).apply();
        }
        String pairingCode = prefs.getString(PREF_PAIRING_CODE, "");
        String secret = prefs.getString(PREF_SECRET, "");
        String session = prefs.getString(PREF_SESSION, "");
        DeckProfile legacyProfile = DeckProfile.load(prefs);
        cabDeckStore = new CabDeckStore(prefs, legacyProfile);
        CabDeckStore.LoadedDeck initialDeck = cabDeckStore.loadInitial();
        profile = initialDeck.profile;
        currentDeckIdentity = initialDeck.identity;
        udp = new UdpDeckClient(host, port, deviceId, pairingCode, secret, session);
        udp.setListener(this::handleBridgeMessage);
        gameStreamClient = new GameStreamClient(bitmap ->
                runOnUiThread(() -> deckView.setGameFrame(bitmap)));

        deckView = new TrainDeckView(this);
        deckView.setCallback(this);
        deckView.setProfile(profile);
        deckView.setDeckStatus(currentDeckIdentity == null
                ? "Default deck"
                : "Last: " + currentDeckIdentity.statusLabel());
        deckView.setTarget(host, port);
        setContentView(deckView);
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            getOnBackInvokedDispatcher().registerOnBackInvokedCallback(
                    OnBackInvokedDispatcher.PRIORITY_DEFAULT,
                    this::handlePredictiveBack);
        }
    }

    @Override
    protected void onResume() {
        super.onResume();
        heartbeatHandler.removeCallbacks(helloHeartbeat);
        helloHeartbeat.run();
        if (gameViewEnabled) {
            startGameStream();
        }
    }

    @Override
    protected void onPause() {
        heartbeatHandler.removeCallbacks(helloHeartbeat);
        if (deckView != null) deckView.markTelemetryUnavailable();
        stopGameStream();
        super.onPause();
    }

    @Override
    public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);
        if (hasFocus) {
            hideSystemUi();
        }
    }

    @Override
    protected void onDestroy() {
        super.onDestroy();
        if (udp != null) {
            udp.close();
        }
        stopGameStream();
    }

    @Override
    @SuppressLint("GestureBackNavigation")
    public void onBackPressed() {
        if (closeTransientDeckMode()) {
            return;
        }

        super.onBackPressed();
    }

    private void handlePredictiveBack() {
        if (!closeTransientDeckMode()) {
            finishAfterTransition();
        }
    }

    private boolean closeTransientDeckMode() {
        if (deckView != null && deckView.isRearrangeMode()) {
            deckView.setRearrangeMode(false);
            return true;
        }
        return false;
    }

    @Override
    public void onButtonDown(int index, DeckProfile.ButtonDef button) {
        sendButton(button, "down");
    }

    @Override
    public void onButtonUp(int index, DeckProfile.ButtonDef button) {
        sendButton(button, "up");
    }

    @Override
    public void onAxisChanged(String control, float value) {
        try {
            JSONObject payload = base("axis");
            payload.put("control", control);
            payload.put("value", Double.parseDouble(String.format(Locale.US, "%.4f", value)));
            udp.send(payload);
        } catch (Exception ignored) {
        }
    }

    @Override
    public void onPointerMoved(float dx, float dy) {
        try {
            JSONObject payload = base("pointer");
            payload.put("action", "move");
            payload.put("dx", Double.parseDouble(String.format(Locale.US, "%.2f", dx)));
            payload.put("dy", Double.parseDouble(String.format(Locale.US, "%.2f", dy)));
            udp.send(payload);
        } catch (Exception ignored) {
        }
    }

    @Override
    public void onPointerScrolled(float dy) {
        try {
            JSONObject payload = base("pointer");
            payload.put("action", "scroll");
            payload.put("dy", Double.parseDouble(String.format(Locale.US, "%.2f", dy)));
            udp.send(payload);
        } catch (Exception ignored) {
        }
    }

    @Override
    public void onEditButton(int index, DeckProfile.ButtonDef button) {
        showButtonEditor(index, button);
    }

    @Override
    public void onDeckPageSelected(int page) {
        profile.activePage = page;
        saveActiveDeck();
    }

    @Override
    public void onDeckRearranged() {
        saveActiveDeck();
    }

    @Override
    public void onSettingsRequested() {
        showTargetEditor();
    }

    @Override
    public void onMenuRequested() {
        showAppMenu();
    }

    @Override
    public void onGameViewToggled(boolean enabled) {
        gameViewEnabled = enabled;
        if (enabled) {
            startGameStream();
        } else {
            stopGameStream();
        }
    }

    private void showAppMenu() {
        new AlertDialog.Builder(this)
                .setTitle("TrainDeck")
                .setItems(new CharSequence[]{"Options", "Rearrange Deck", "Got an idea?", "Quit"}, (dialog, which) -> {
                    if (which == 0) {
                        showTargetEditor();
                    } else if (which == 1) {
                        deckView.setRearrangeMode(true);
                    } else if (which == 2) {
                        showFeedbackDialog();
                    } else if (which == 3) {
                        finishAndRemoveTask();
                    }
                })
                .setNegativeButton("Cancel", null)
                .setOnDismissListener(dialog -> hideSystemUi())
                .show();
    }

    private void showFeedbackDialog() {
        new AlertDialog.Builder(this)
                .setTitle("Got an idea?")
                .setMessage("Tell me about a feature, a locomotive or an improvement you'd like to see.\n\n"
                        + "GitHub needs a free account. Or email " + FeedbackLinks.EMAIL + ".")
                .setPositiveButton("Open GitHub", (dialog, which) -> openFeedbackLink(
                        new Intent(Intent.ACTION_VIEW, Uri.parse(FeedbackLinks.FEATURE_REQUEST_URL)),
                        "No web browser found. Please email " + FeedbackLinks.EMAIL))
                .setNeutralButton("Send email", (dialog, which) -> openFeedbackLink(
                        new Intent(Intent.ACTION_SENDTO, Uri.parse(FeedbackLinks.mailto(appVersion()))),
                        "No email app found. Please write to " + FeedbackLinks.EMAIL))
                .setNegativeButton("Cancel", null)
                .setOnDismissListener(dialog -> hideSystemUi())
                .show();
    }

    private void openFeedbackLink(Intent intent, String notFoundMessage) {
        try {
            startActivity(intent);
        } catch (ActivityNotFoundException ex) {
            Toast.makeText(this, notFoundMessage, Toast.LENGTH_LONG).show();
        }
    }

    private String appVersion() {
        try {
            return getPackageManager().getPackageInfo(getPackageName(), 0).versionName;
        } catch (PackageManager.NameNotFoundException ex) {
            return "unknown version";
        }
    }

    private void showButtonEditor(int index, DeckProfile.ButtonDef button) {
        LinearLayout form = new LinearLayout(this);
        form.setOrientation(LinearLayout.VERTICAL);
        int pad = (int) (20 * getResources().getDisplayMetrics().density);
        form.setPadding(pad, pad / 2, pad, 0);

        EditText label = new EditText(this);
        label.setHint("Deck label");
        label.setSingleLine(true);
        label.setText(button.label);
        form.addView(label);

        EditText command = new EditText(this);
        command.setHint("Command id, e.g. horn");
        command.setSingleLine(true);
        command.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS);
        command.setText(button.command);
        form.addView(command);

        new AlertDialog.Builder(this)
                .setTitle("Edit Button " + (index + 1))
                .setView(form)
                .setNegativeButton("Cancel", null)
                .setPositiveButton("Save", (dialog, which) -> {
                    button.label = label.getText().toString().trim();
                    button.command = command.getText().toString().trim();
                    if (button.label.isEmpty()) {
                        button.label = "Button " + (index + 1);
                    }
                    if (button.command.isEmpty()) {
                        button.command = "button_" + (index + 1);
                    }
                    saveActiveDeck();
                    deckView.invalidate();
                })
                .show();
    }

    private void showTargetEditor() {
        LinearLayout form = new LinearLayout(this);
        form.setOrientation(LinearLayout.VERTICAL);
        int pad = (int) (20 * getResources().getDisplayMetrics().density);
        form.setPadding(pad, pad / 2, pad, 0);

        EditText hostInput = new EditText(this);
        hostInput.setHint("Windows bridge host");
        hostInput.setSingleLine(true);
        hostInput.setText(host);
        form.addView(hostInput);

        EditText portInput = new EditText(this);
        portInput.setHint("UDP port");
        portInput.setSingleLine(true);
        portInput.setInputType(InputType.TYPE_CLASS_NUMBER);
        portInput.setText(String.valueOf(port));
        form.addView(portInput);

        EditText pairingInput = new EditText(this);
        pairingInput.setHint("Bridge pairing code (shown in bridge window)");
        pairingInput.setSingleLine(true);
        pairingInput.setInputType(InputType.TYPE_CLASS_NUMBER);
        pairingInput.setText(prefs.getString(PREF_PAIRING_CODE, ""));
        form.addView(pairingInput);

        new AlertDialog.Builder(this)
                .setTitle("TrainDeck Bridge")
                .setView(form)
                .setNegativeButton("Cancel", null)
                .setPositiveButton("Save", (dialog, which) -> {
                    host = hostInput.getText().toString().trim();
                    try {
                        port = Integer.parseInt(portInput.getText().toString().trim());
                    } catch (NumberFormatException ex) {
                        port = DEFAULT_PORT;
                    }
                    prefs.edit().putString(PREF_HOST, host).putInt(PREF_PORT, port).apply();
                    String pairingCode = pairingInput.getText().toString().trim();
                    prefs.edit().putString(PREF_PAIRING_CODE, pairingCode).apply();
                    udp.setPairingCode(pairingCode);
                    udp.setTarget(host, port);
                    deckView.setTarget(host, port);
                    gameStreamUrl = "";
                    deckView.setGameFrame(null);
                    if (gameViewEnabled) {
                        startGameStream();
                    }
                    sendHello();
                })
                .show();
    }

    private void sendButton(DeckProfile.ButtonDef button, String state) {
        try {
            JSONObject payload = base("button");
            payload.put("command", button.command);
            payload.put("label", button.label);
            payload.put("state", state);
            udp.send(payload);
        } catch (Exception ignored) {
        }
    }

    private void sendHello() {
        try {
            JSONObject payload = base("hello");
            payload.put("device", android.os.Build.MODEL);
            udp.send(payload);
        } catch (Exception ignored) {
        }
    }

    private void handleBridgeMessage(JSONObject message) {
        if (!"TrainDeck".equalsIgnoreCase(message.optString("app"))) {
            return;
        }

        String type = message.optString("type");
        if ("pair".equalsIgnoreCase(type)) {
            String pairedSecret = message.optString("secret", "");
            String pairedSession = message.optString("session", "");
            if (!pairedSecret.isEmpty() && !pairedSession.isEmpty()) {
                prefs.edit().putString(PREF_SECRET, pairedSecret).putString(PREF_SESSION, pairedSession).apply();
                udp.setCredentials(pairedSecret, pairedSession);
                sendHello();
            }
        } else if ("session".equalsIgnoreCase(type)) {
            String refreshedSession = message.optString("session", "");
            if (!refreshedSession.isEmpty()) {
                prefs.edit().putString(PREF_SESSION, refreshedSession).apply();
                udp.setCredentials(prefs.getString(PREF_SECRET, ""), refreshedSession);
            }
        } else if ("reset_axes".equalsIgnoreCase(type)) {
            String reason = message.optString("reason");
            runOnUiThread(() -> deckView.resetAxesFromBridge(reason));
        } else if ("disconnect".equalsIgnoreCase(type)) {
            runOnUiThread(this::disconnectFromBridge);
        } else if ("capabilities".equalsIgnoreCase(type)) {
            Set<String> axes = readStringSet(message.optJSONArray("axes"));
            Set<String> buttons = readStringSet(message.optJSONArray("buttons"));
            Map<String, List<TrainDeckView.AxisOption>> axisOptions = readAxisOptions(message.optJSONObject("axisOptions"));
            CabDeckStore.Identity identity = CabDeckStore.Identity.fromMessage(message);
            gameStreamUrl = message.optString("gameStreamUrl", "");
            runOnUiThread(() -> {
                switchDeckIfNeeded(identity);
                deckView.setCapabilities(axes, buttons, axisOptions);
                if (gameViewEnabled) {
                    startGameStream();
                }
            });
        } else if ("telemetry".equalsIgnoreCase(type)) {
            double speedKmh = message.optDouble("speedKmh", Double.NaN);
            double speedLimitKmh = message.optDouble("speedLimitKmh", Double.NaN);
            double speedLimitDistanceM = message.optDouble("speedLimitDistanceM", Double.NaN);
            double nextSpeedLimitKmh = message.optDouble("nextSpeedLimitKmh", Double.NaN);
            double nextSpeedLimitDistanceM = message.optDouble("nextSpeedLimitDistanceM", Double.NaN);
            boolean speedHoldArmed = message.optBoolean("speedHoldArmed", false);
            boolean speedHoldAutoPilot = message.optBoolean("speedHoldAutoPilot", false);
            double speedHoldTargetKmh = message.optDouble("speedHoldTargetKmh", Double.NaN);
            double speedHoldOutput = message.optDouble("speedHoldOutput", Double.NaN);
            String speedHoldMode = message.optString("speedHoldMode", "off");
            boolean runRecording = message.optBoolean("runRecording", false);
            double runRecordingElapsedSeconds = message.optDouble("runRecordingElapsedSeconds", Double.NaN);
            if (!Double.isNaN(speedKmh)) {
                runOnUiThread(() -> deckView.setTelemetry(
                        (float) speedKmh,
                        Double.isNaN(speedLimitKmh) ? Float.NaN : (float) speedLimitKmh,
                        Double.isNaN(speedLimitDistanceM) ? Float.NaN : (float) speedLimitDistanceM,
                        Double.isNaN(nextSpeedLimitKmh) ? Float.NaN : (float) nextSpeedLimitKmh,
                        Double.isNaN(nextSpeedLimitDistanceM) ? Float.NaN : (float) nextSpeedLimitDistanceM,
                        speedHoldArmed,
                        speedHoldAutoPilot,
                        Double.isNaN(speedHoldTargetKmh) ? Float.NaN : (float) speedHoldTargetKmh,
                        Double.isNaN(speedHoldOutput) ? Float.NaN : (float) speedHoldOutput,
                        speedHoldMode,
                        runRecording,
                        Double.isNaN(runRecordingElapsedSeconds) ? Float.NaN : (float) runRecordingElapsedSeconds));
            }
        }
    }

    private void disconnectFromBridge() {
        host = "";
        prefs.edit().putString(PREF_HOST, host).putInt(PREF_PORT, port).apply();
        udp.setTarget(host, port);
        gameStreamUrl = "";
        gameViewEnabled = false;
        stopGameStream();
        deckView.setTarget(host, port);
        deckView.setDeckStatus(currentDeckIdentity == null
                ? "Default deck retained"
                : currentDeckIdentity.statusLabel() + " retained");
    }

    private void switchDeckIfNeeded(CabDeckStore.Identity identity) {
        // Missing/invalid identity means loading, disconnected, or an older bridge. Keep the deck intact.
        if (identity == null) {
            return;
        }

        if (currentDeckIdentity != null && currentDeckIdentity.deckKey.equals(identity.deckKey)) {
            boolean metadataChanged = !currentDeckIdentity.hasSameMetadata(identity);
            currentDeckIdentity = identity;
            // Capabilities arrive on every heartbeat. Persist only a real metadata change,
            // rather than rewriting the full cab deck every two seconds.
            if (metadataChanged) {
                cabDeckStore.save(identity, profile);
            }
            deckView.setDeckStatus(identity.statusLabel());
            return;
        }

        boolean migratingLegacyDeck = currentDeckIdentity == null;
        saveActiveDeck();
        CabDeckStore.LoadedDeck next = cabDeckStore.loadOrCreate(
                identity, migratingLegacyDeck ? profile : null);
        if (next == null) {
            return;
        }

        // Release held keys/pointer gestures against the old profile before replacing it.
        deckView.prepareForDeckSwitch();
        profile = next.profile;
        currentDeckIdentity = next.identity;
        deckView.setProfile(profile);
        deckView.setDeckStatus(identity.statusLabel());
    }

    private void saveActiveDeck() {
        if (currentDeckIdentity == null) {
            // Until the first valid bridge identity arrives, preserve the legacy global behavior exactly.
            profile.save(prefs);
        } else {
            cabDeckStore.save(currentDeckIdentity, profile);
        }
    }

    private static Map<String, List<TrainDeckView.AxisOption>> readAxisOptions(JSONObject object) {
        Map<String, List<TrainDeckView.AxisOption>> values = new HashMap<>();
        if (object == null) {
            return values;
        }

        java.util.Iterator<String> keys = object.keys();
        while (keys.hasNext()) {
            String control = keys.next();
            org.json.JSONArray array = object.optJSONArray(control);
            if (array == null) {
                continue;
            }

            List<TrainDeckView.AxisOption> options = new ArrayList<>();
            for (int i = 0; i < array.length(); i++) {
                JSONObject item = array.optJSONObject(i);
                if (item == null) {
                    continue;
                }

                String label = item.optString("label", "");
                if (label.isEmpty()) {
                    continue;
                }

                options.add(new TrainDeckView.AxisOption(
                        label,
                        (float) item.optDouble("value", 0),
                        item.optBoolean("danger", false)));
            }

            if (!options.isEmpty()) {
                values.put(control, options);
            }
        }

        return values;
    }

    private static Set<String> readStringSet(org.json.JSONArray array) {
        Set<String> values = new HashSet<>();
        if (array == null) {
            return values;
        }

        for (int i = 0; i < array.length(); i++) {
            String value = array.optString(i, "");
            if (!value.isEmpty()) {
                values.add(value);
            }
        }
        return values;
    }

    private JSONObject base(String type) throws Exception {
        JSONObject payload = new JSONObject();
        payload.put("app", "TrainDeck");
        payload.put("version", 1);
        payload.put("type", type);
        payload.put("at", SystemClock.elapsedRealtime());
        return payload;
    }

    private void startGameStream() {
        String url = gameStreamUrl == null || gameStreamUrl.trim().isEmpty()
                ? defaultGameStreamUrl()
                : gameStreamUrl.trim();
        deckView.setGameFrame(null);
        gameStreamClient.start(url);
    }

    private void stopGameStream() {
        if (gameStreamClient != null) {
            gameStreamClient.stop();
        }
        if (deckView != null) {
            deckView.setGameFrame(null);
        }
    }

    private String defaultGameStreamUrl() {
        if (host == null || host.trim().isEmpty()) {
            return "";
        }

        return "http://" + host.trim() + ":" + (port + 1) + "/stream.mjpg";
    }

    private void hideSystemUi() {
        getWindow().getDecorView().setSystemUiVisibility(
                View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
                        | View.SYSTEM_UI_FLAG_FULLSCREEN
                        | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                        | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN
                        | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION
                        | View.SYSTEM_UI_FLAG_LAYOUT_STABLE
        );
    }
}
