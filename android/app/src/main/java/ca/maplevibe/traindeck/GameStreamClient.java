package ca.maplevibe.traindeck;

import android.graphics.Bitmap;
import android.graphics.BitmapFactory;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.util.Locale;

public final class GameStreamClient {
    private static final int MAX_FRAME_BYTES = 512 * 1024;
    private static final int MAX_HEADER_LINE_BYTES = 4096;
    public interface Listener {
        void onFrame(Bitmap bitmap);
    }

    private final Listener listener;
    private volatile boolean running = false;
    private volatile long generation = 0;
    private Thread worker;
    private String currentUrl = "";

    public GameStreamClient(Listener listener) {
        this.listener = listener;
    }

    public synchronized void start(String streamUrl) {
        if (streamUrl == null || streamUrl.trim().isEmpty()) {
            stop();
            return;
        }

        String nextUrl = streamUrl.trim();
        if (running && nextUrl.equals(currentUrl) && worker != null && worker.isAlive()) {
            return;
        }

        stop();
        long runGeneration = ++generation;
        running = true;
        currentUrl = nextUrl;
        worker = new Thread(() -> runStream(nextUrl, runGeneration), "TrainDeckGameStream");
        worker.setDaemon(true);
        worker.start();
    }

    public synchronized void stop() {
        running = false;
        generation++;
        currentUrl = "";
        if (worker != null) {
            worker.interrupt();
            worker = null;
        }
    }

    private void runStream(String streamUrl, long runGeneration) {
        while (isCurrent(runGeneration)) {
            HttpURLConnection connection = null;
            try {
                connection = (HttpURLConnection) new URL(streamUrl).openConnection();
                connection.setConnectTimeout(3000);
                connection.setReadTimeout(4000);
                connection.setUseCaches(false);
                connection.setRequestProperty("Cache-Control", "no-cache");
                connection.connect();
                try (InputStream input = connection.getInputStream()) {
                    readMultipart(input, runGeneration);
                }
            } catch (Exception ignored) {
                if (isCurrent(runGeneration)) {
                    sleepQuietly(750L);
                }
            } finally {
                if (connection != null) {
                    connection.disconnect();
                }
            }
        }
    }

    private void readMultipart(InputStream input, long runGeneration) throws Exception {
        BitmapFactory.Options options = new BitmapFactory.Options();
        options.inPreferredConfig = Bitmap.Config.RGB_565;

        while (isCurrent(runGeneration)) {
            String line = readLine(input);
            if (line == null) {
                return;
            }

            if (!line.startsWith("--") || line.length() > MAX_HEADER_LINE_BYTES) {
                continue;
            }

            int contentLength = -1;
            while (isCurrent(runGeneration)) {
                line = readLine(input);
                if (line == null) {
                    return;
                }
                if (line.isEmpty()) {
                    break;
                }

                String lower = line.toLowerCase(Locale.US);
                if (lower.startsWith("content-length:")) {
                    try {
                        contentLength = Integer.parseInt(line.substring(line.indexOf(':') + 1).trim());
                    } catch (NumberFormatException ignored) {
                        contentLength = -1;
                    }
                }
            }

            if (contentLength <= 0 || contentLength > MAX_FRAME_BYTES) {
                if (contentLength > MAX_FRAME_BYTES) {
                    return;
                }
                continue;
            }

            byte[] jpeg = readFully(input, contentLength);
            if (jpeg.length != contentLength) {
                return;
            }

            Bitmap bitmap = BitmapFactory.decodeByteArray(jpeg, 0, jpeg.length, options);
            if (bitmap != null) {
                if (isCurrent(runGeneration)) {
                    listener.onFrame(bitmap);
                } else {
                    bitmap.recycle();
                }
            }
        }
    }

    private boolean isCurrent(long runGeneration) {
        return running && generation == runGeneration;
    }

    private static byte[] readFully(InputStream input, int length) throws Exception {
        byte[] data = new byte[length];
        int offset = 0;
        while (offset < length) {
            int read = input.read(data, offset, length - offset);
            if (read < 0) {
                break;
            }
            offset += read;
        }
        if (offset == length) {
            return data;
        }

        byte[] partial = new byte[offset];
        System.arraycopy(data, 0, partial, 0, offset);
        return partial;
    }

    private static String readLine(InputStream input) throws Exception {
        ByteArrayOutputStream output = new ByteArrayOutputStream(96);
        int value;
        while ((value = input.read()) != -1) {
            if (value == '\n') {
                break;
            }
            if (value != '\r') {
                output.write(value);
            }
            if (output.size() > MAX_HEADER_LINE_BYTES) {
                throw new IllegalArgumentException("Game stream header too large");
            }
        }

        if (value == -1 && output.size() == 0) {
            return null;
        }

        return output.toString("US-ASCII").trim();
    }

    private static void sleepQuietly(long millis) {
        try {
            Thread.sleep(millis);
        } catch (InterruptedException ignored) {
            Thread.currentThread().interrupt();
        }
    }
}
