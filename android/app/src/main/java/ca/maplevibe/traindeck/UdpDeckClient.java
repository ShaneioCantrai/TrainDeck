package ca.maplevibe.traindeck;

import android.util.Log;

import org.json.JSONObject;

import java.math.BigDecimal;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.security.MessageDigest;
import java.util.Base64;
import java.util.UUID;
import javax.crypto.Mac;
import javax.crypto.spec.SecretKeySpec;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class UdpDeckClient implements AutoCloseable {
    private static final String TAG = "TrainDeckUdp";

    public interface Listener {
        void onMessage(JSONObject message);
    }

    private final ExecutorService sendExecutor = Executors.newSingleThreadExecutor();
    private final ExecutorService receiveExecutor = Executors.newSingleThreadExecutor();
    private DatagramSocket socket;
    private String host;
    private int port;
    private volatile boolean closed;
    private volatile Listener listener;
    private String deviceId;
    private String pairingCode;
    private String secret;
    private String session;
    private long sendSequence;
    private long lastBridgeSequence;

    public UdpDeckClient(String host, int port) {
        this(host, port, UUID.randomUUID().toString(), "", "", "");
    }

    public UdpDeckClient(String host, int port, String deviceId, String pairingCode, String secret, String session) {
        this.host = host;
        this.port = port;
        this.deviceId = deviceId == null ? "" : deviceId;
        this.pairingCode = pairingCode == null ? "" : pairingCode;
        this.secret = secret == null ? "" : secret;
        this.session = session == null ? "" : session;
        try {
            socket = new DatagramSocket();
            startReceiver();
        } catch (Exception ignored) {
            socket = null;
        }
    }

    public void setListener(Listener listener) {
        this.listener = listener;
    }

    public void setTarget(String host, int port) {
        this.host = host;
        this.port = port;
    }

    public synchronized void setPairingCode(String pairingCode) {
        this.pairingCode = pairingCode == null ? "" : pairingCode.trim();
    }

    public synchronized void setCredentials(String secret, String session) {
        String nextSecret = secret == null ? "" : secret;
        String nextSession = session == null ? "" : session;
        boolean credentialsChanged = !this.secret.equals(nextSecret) || !this.session.equals(nextSession);
        this.secret = nextSecret;
        this.session = nextSession;
        if (credentialsChanged) {
            this.sendSequence = 0;
            this.lastBridgeSequence = 0;
        }
    }

    public synchronized boolean hasCredentials() {
        return !secret.isEmpty() && !session.isEmpty();
    }

    public synchronized String getDeviceId() {
        return deviceId;
    }

    public void send(JSONObject payload) {
        if (socket == null || host == null || host.trim().isEmpty() || port <= 0) {
            return;
        }

        sendExecutor.execute(() -> {
            try {
                synchronized (UdpDeckClient.this) {
                    String type = payload.optString("type", "");
                    if (!"hello".equalsIgnoreCase(type) && !hasCredentials()) {
                        return;
                    }
                    if (!deviceId.isEmpty()) {
                        payload.put("device", deviceId);
                    }
                    if (hasCredentials()) {
                        payload.put("session", session);
                        payload.put("seq", ++sendSequence);
                        payload.put("auth", computeInboundAuth(payload, secret));
                    }
                    if (!pairingCode.isEmpty() && "hello".equalsIgnoreCase(type)) {
                        payload.put("pairingCode", pairingCode);
                    }
                }
                byte[] body = payload.toString().getBytes(StandardCharsets.UTF_8);
                InetAddress address = InetAddress.getByName(host.trim());
                DatagramPacket packet = new DatagramPacket(body, body.length, address, port);
                socket.send(packet);
            } catch (Exception ex) {
                Log.w(TAG, "send failed to " + host + ":" + port, ex);
                // The UI keeps running even when the bridge is not reachable.
            }
        });
    }

    private void startReceiver() {
        receiveExecutor.execute(() -> {
            byte[] buffer = new byte[65507];
            while (!closed && socket != null && !socket.isClosed()) {
                try {
                    DatagramPacket packet = new DatagramPacket(buffer, buffer.length);
                    socket.receive(packet);
                    String targetHost = host == null ? "" : host.trim();
                    if (!targetHost.isEmpty() && !packet.getAddress().equals(InetAddress.getByName(targetHost))) {
                        continue;
                    }
                    String text = new String(packet.getData(), packet.getOffset(), packet.getLength(), StandardCharsets.UTF_8);
                    JSONObject message = new JSONObject(text);
                    JSONObject signedMessage = authorizeBridgeMessage(message);
                    if (signedMessage == null) {
                        continue;
                    }
                    Listener current = listener;
                    if (current != null) {
                        current.onMessage(signedMessage);
                    }
                } catch (Exception ex) {
                    if (closed) {
                        return;
                    }
                    Log.w(TAG, "receive failed", ex);
                }
            }
        });
    }

    private synchronized JSONObject authorizeBridgeMessage(JSONObject message) {
        if (!"TrainDeck".equalsIgnoreCase(message.optString("app", ""))
                || !deviceId.equals(message.optString("device", ""))) {
            return null;
        }

        String type = message.optString("type", "");
        if ("pair".equalsIgnoreCase(type)) {
            return !pairingCode.isEmpty()
                    && pairingCode.equals(message.optString("pairingCode", ""))
                    && !message.optString("secret", "").isEmpty()
                    && !message.optString("session", "").isEmpty()
                ? message : null;
        }
        if (!hasCredentials() || message.optString("payload", "").isEmpty()) {
            return null;
        }
        String messageSession = message.optString("session", "");
        boolean sessionRefresh = "session".equalsIgnoreCase(type);
        boolean sameSession = session.equals(messageSession);
        long messageSequence = message.optLong("seq", 0);
        if ((!sessionRefresh && !sameSession)
                || messageSequence <= 0
                || (sameSession && messageSequence <= lastBridgeSequence)) {
            return null;
        }
        String expected;
        try {
            expected = computeOutboundAuth(message, secret);
        } catch (Exception ex) {
            return null;
        }
        if (!constantTimeEquals(expected, message.optString("auth", ""))) {
            return null;
        }
        JSONObject inner;
        try {
            inner = new JSONObject(new String(Base64.getDecoder().decode(message.optString("payload")), StandardCharsets.UTF_8));
        } catch (Exception ex) {
            return null;
        }
        if (!deviceId.equals(inner.optString("device", ""))
                || !type.equalsIgnoreCase(inner.optString("type", ""))
                || message.optLong("seq", 0) != inner.optLong("seq", 0)
                || !message.optString("session", "").equals(inner.optString("session", ""))) {
            return null;
        }

        lastBridgeSequence = messageSequence;
        return inner;
    }

    private static String computeInboundAuth(JSONObject m, String secret) throws Exception {
        String canonical = String.join("\n",
                m.optString("app", ""), String.valueOf(m.optInt("version", 0)), m.optString("type", ""),
                m.optString("device", ""), m.optString("session", ""), String.valueOf(m.optLong("seq", 0)),
                m.optString("command", ""), m.optString("label", ""), m.optString("state", ""),
                m.optString("control", ""), number(m, "value"), m.optString("action", ""),
                number(m, "dx"), number(m, "dy"), String.valueOf(m.optLong("at", 0)));
        return hmac(secret, canonical);
    }

    private static String computeOutboundAuth(JSONObject m, String secret) throws Exception {
        String canonical = String.join("\n",
                m.optString("app", ""), String.valueOf(m.optInt("version", 0)), m.optString("type", ""),
                m.optString("device", ""), m.optString("session", ""), String.valueOf(m.optLong("seq", 0)),
                m.optString("payload", ""));
        return hmac(secret, canonical);
    }

    private static String number(JSONObject m, String key) {
        if (!m.has(key) || m.isNull(key)) return "";
        double value = m.optDouble(key, Double.NaN);
        return Double.isFinite(value)
                ? BigDecimal.valueOf(value).stripTrailingZeros().toPlainString()
                : "";
    }

    private static String hmac(String secret, String canonical) throws Exception {
        Mac mac = Mac.getInstance("HmacSHA256");
        mac.init(new SecretKeySpec(Base64.getDecoder().decode(secret), "HmacSHA256"));
        return Base64.getEncoder().encodeToString(mac.doFinal(canonical.getBytes(StandardCharsets.UTF_8)));
    }

    private static boolean constantTimeEquals(String expected, String actual) {
        try {
            return MessageDigest.isEqual(Base64.getDecoder().decode(expected), Base64.getDecoder().decode(actual));
        } catch (IllegalArgumentException ex) {
            return false;
        }
    }

    @Override
    public void close() {
        closed = true;
        sendExecutor.shutdownNow();
        receiveExecutor.shutdownNow();
        if (socket != null) {
            socket.close();
        }
    }
}
