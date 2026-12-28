using System.Diagnostics;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace TrainDeck.BridgeApp;

internal sealed class GameStreamServer : IDisposable
{
    private const int FrameWidth = 640;
    private const int FrameHeight = 360;
    private const int FrameIntervalMs = 66;
    private const long JpegQuality = 58L;
    private const string Boundary = "traindeckframe";
    private const int MaxJpegBytes = 512 * 1024;
    private static readonly TimeSpan CapabilityLifetime = TimeSpan.FromMinutes(10);

    private readonly Action<string> log;
    private readonly WindowsGraphicsCaptureSource modernCapture;
    private CancellationTokenSource? cts;
    private TcpListener? listener;
    private Task? acceptTask;
    private DateTimeOffset lastModernCaptureAttempt = DateTimeOffset.MinValue;
    private readonly ConcurrentDictionary<string, DateTimeOffset> capabilityTokens = new(StringComparer.Ordinal);

    public GameStreamServer(Action<string> log)
    {
        this.log = log;
        modernCapture = new WindowsGraphicsCaptureSource(log, FrameWidth, FrameHeight, JpegQuality);
    }

    public int Port { get; private set; }
    public bool IsRunning => listener is not null;

    public string CreateCapabilityToken()
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        capabilityTokens[token] = DateTimeOffset.UtcNow + CapabilityLifetime;
        return token;
    }

    public long RefreshCapabilityToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || !capabilityTokens.ContainsKey(token))
        {
            return 0;
        }

        var expires = DateTimeOffset.UtcNow + CapabilityLifetime;
        capabilityTokens[token] = expires;
        return expires.ToUnixTimeMilliseconds();
    }

    public void RevokeCapabilityToken(string token)
    {
        if (!string.IsNullOrWhiteSpace(token))
        {
            capabilityTokens.TryRemove(token, out _);
        }
    }

    public void Start(int port)
    {
        if (listener is not null)
        {
            return;
        }

        Port = port;
        cts = new CancellationTokenSource();
        listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        EnsureModernCapture();
        acceptTask = Task.Run(() => AcceptLoopAsync(cts.Token));
        log($"Game view stream listening on TCP {port}.");
    }

    public void Stop()
    {
        cts?.Cancel();
        listener?.Stop();
        modernCapture.Stop();
        capabilityTokens.Clear();
        listener = null;
        cts?.Dispose();
        cts = null;
    }

    public void Dispose()
    {
        Stop();
        modernCapture.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && listener is not null)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                log($"Game view accept failed: {ex.Message}");
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, token), token);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, token);
                if (!TryGetAuthorizedPath(request, out var path))
                {
                    await WriteAsciiAsync(stream, "HTTP/1.1 401 Unauthorized\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n", token);
                    return;
                }

                if (path.Equals("/snapshot.jpg", StringComparison.OrdinalIgnoreCase))
                {
                    await SendSnapshotAsync(stream, token);
                    return;
                }

                if (!path.Equals("/stream.mjpg", StringComparison.OrdinalIgnoreCase)
                    && !path.Equals("/", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteAsciiAsync(stream, "HTTP/1.1 404 Not Found\r\nConnection: close\r\n\r\n", token);
                    return;
                }

                await WriteAsciiAsync(stream,
                    "HTTP/1.1 200 OK\r\n" +
                    "Cache-Control: no-store, no-cache, must-revalidate, max-age=0\r\n" +
                    "Pragma: no-cache\r\n" +
                    "Connection: close\r\n" +
                    $"Content-Type: multipart/x-mixed-replace; boundary={Boundary}\r\n\r\n",
                    token);

                while (!token.IsCancellationRequested && client.Connected)
                {
                    var jpeg = CaptureJpeg();
                    if (jpeg.Length > MaxJpegBytes)
                    {
                        await Task.Delay(FrameIntervalMs, token);
                        continue;
                    }
                    await WriteAsciiAsync(stream,
                        $"--{Boundary}\r\nContent-Type: image/jpeg\r\nContent-Length: {jpeg.Length}\r\n\r\n",
                        token);
                    await stream.WriteAsync(jpeg, token);
                    await WriteAsciiAsync(stream, "\r\n", token);
                    await stream.FlushAsync(token);
                    await Task.Delay(FrameIntervalMs, token);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (Exception ex)
        {
            log($"Game view request failed: {ex.Message}");
        }
    }

    private async Task SendSnapshotAsync(NetworkStream stream, CancellationToken token)
    {
        var jpeg = CaptureJpeg();
        if (jpeg.Length > MaxJpegBytes)
        {
            await WriteAsciiAsync(stream, "HTTP/1.1 413 Payload Too Large\r\nConnection: close\r\n\r\n", token);
            return;
        }
        await WriteAsciiAsync(stream,
            "HTTP/1.1 200 OK\r\n" +
            "Cache-Control: no-store, no-cache, must-revalidate, max-age=0\r\n" +
            "Pragma: no-cache\r\n" +
            "Connection: close\r\n" +
            $"Content-Type: image/jpeg\r\nContent-Length: {jpeg.Length}\r\n\r\n",
            token);
        await stream.WriteAsync(jpeg, token);
    }

    private static async Task<string> ReadRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[4096];
        var received = 0;
        while (received < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(received, buffer.Length - received), token);
            if (read <= 0)
            {
                break;
            }

            received += read;
            if (received >= 4
                && Encoding.ASCII.GetString(buffer, 0, received).Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                break;
            }
        }

        return Encoding.ASCII.GetString(buffer, 0, received);
    }

    private bool TryGetAuthorizedPath(string request, out string path)
    {
        path = "";
        var firstLine = request.Split("\r\n", StringSplitOptions.None).FirstOrDefault() ?? "";
        var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !string.Equals(parts[0], "GET", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Uri.TryCreate("http://127.0.0.1" + parts[1], UriKind.Absolute, out var uri))
        {
            return false;
        }

        var token = uri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Split('=', 2))
            .Where(item => item.Length == 2 && string.Equals(item[0], "token", StringComparison.OrdinalIgnoreCase))
            .Select(item => Uri.UnescapeDataString(item[1]))
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(token)
            || !capabilityTokens.TryGetValue(token, out var expires)
            || expires <= DateTimeOffset.UtcNow)
        {
            capabilityTokens.TryRemove(token ?? "", out _);
            return false;
        }

        path = uri.AbsolutePath;
        return true;
    }

    private static async Task WriteAsciiAsync(NetworkStream stream, string value, CancellationToken token)
        => await stream.WriteAsync(Encoding.ASCII.GetBytes(value), token);

    private byte[] CaptureJpeg()
    {
        EnsureModernCapture();
        if (modernCapture.TryGetLatestJpeg(out var jpeg))
        {
            return jpeg;
        }

        var primaryBounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1280, 720);
        var sourceBounds = GetTrainSimWorldBounds() ?? primaryBounds;
        try
        {
            return CaptureJpeg(sourceBounds);
        }
        catch when (sourceBounds != primaryBounds)
        {
            try
            {
                return CaptureJpeg(primaryBounds);
            }
            catch
            {
                return PlaceholderJpeg();
            }
        }
        catch
        {
            return PlaceholderJpeg();
        }
    }

    private void EnsureModernCapture()
    {
        if (modernCapture.IsRunning)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (now - lastModernCaptureAttempt < TimeSpan.FromSeconds(5))
        {
            return;
        }

        lastModernCaptureAttempt = now;
        modernCapture.TryStartForTrainSimWorld();
    }

    private static byte[] CaptureJpeg(Rectangle sourceBounds)
    {
        if (sourceBounds.Width <= 0 || sourceBounds.Height <= 0)
        {
            sourceBounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1280, 720);
        }
        using var source = CaptureBitmap(sourceBounds);

        var scale = Math.Min(FrameWidth / (double)source.Width, FrameHeight / (double)source.Height);
        var width = Math.Max(1, (int)Math.Round(source.Width * scale));
        var height = Math.Max(1, (int)Math.Round(source.Height * scale));
        using var frame = new Bitmap(FrameWidth, FrameHeight, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(frame))
        {
            graphics.Clear(Color.Black);
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            graphics.DrawImage(source, (FrameWidth - width) / 2, (FrameHeight - height) / 2, width, height);
        }

        using var output = new MemoryStream();
        var encoder = ImageCodecInfo.GetImageEncoders().First(codec => codec.MimeType == "image/jpeg");
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, JpegQuality);
        frame.Save(output, encoder, parameters);
        return output.ToArray();
    }

    private static Bitmap CaptureBitmap(Rectangle sourceBounds)
    {
        var source = new Bitmap(sourceBounds.Width, sourceBounds.Height, PixelFormat.Format24bppRgb);
        try
        {
            using var graphics = Graphics.FromImage(source);
            graphics.CopyFromScreen(sourceBounds.Left, sourceBounds.Top, 0, 0, sourceBounds.Size, CopyPixelOperation.SourceCopy);
            return source;
        }
        catch
        {
            source.Dispose();
            return CaptureBitmapWithBitBlt(sourceBounds);
        }
    }

    private static Bitmap CaptureBitmapWithBitBlt(Rectangle sourceBounds)
    {
        const int sourceCopyWithLayeredWindows = unchecked((int)0x40CC0020);
        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            throw new InvalidOperationException("Screen DC unavailable.");
        }

        var memoryDc = IntPtr.Zero;
        var bitmap = IntPtr.Zero;
        var previous = IntPtr.Zero;
        try
        {
            memoryDc = CreateCompatibleDC(screenDc);
            bitmap = CreateCompatibleBitmap(screenDc, sourceBounds.Width, sourceBounds.Height);
            if (memoryDc == IntPtr.Zero || bitmap == IntPtr.Zero)
            {
                throw new InvalidOperationException("Compatible capture bitmap unavailable.");
            }

            previous = SelectObject(memoryDc, bitmap);
            if (!BitBlt(memoryDc, 0, 0, sourceBounds.Width, sourceBounds.Height, screenDc, sourceBounds.Left, sourceBounds.Top, sourceCopyWithLayeredWindows))
            {
                throw new InvalidOperationException("BitBlt capture failed.");
            }

            using var captured = Image.FromHbitmap(bitmap);
            return new Bitmap(captured);
        }
        finally
        {
            if (previous != IntPtr.Zero && memoryDc != IntPtr.Zero)
            {
                SelectObject(memoryDc, previous);
            }
            if (bitmap != IntPtr.Zero)
            {
                DeleteObject(bitmap);
            }
            if (memoryDc != IntPtr.Zero)
            {
                DeleteDC(memoryDc);
            }
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static byte[] PlaceholderJpeg()
    {
        using var frame = new Bitmap(FrameWidth, FrameHeight, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(frame))
        {
            graphics.Clear(Color.Black);
            using var font = new Font("Segoe UI", 20F, FontStyle.Bold);
            using var brush = new SolidBrush(Color.FromArgb(174, 219, 190));
            var text = "TrainDeck game view";
            var size = graphics.MeasureString(text, font);
            graphics.DrawString(text, font, brush, (FrameWidth - size.Width) / 2F, FrameHeight / 2F - size.Height);

            using var smallFont = new Font("Segoe UI", 11F, FontStyle.Regular);
            using var smallBrush = new SolidBrush(Color.FromArgb(126, 136, 146));
            var help = "Screen capture unavailable";
            var helpSize = graphics.MeasureString(help, smallFont);
            graphics.DrawString(help, smallFont, smallBrush, (FrameWidth - helpSize.Width) / 2F, FrameHeight / 2F + 8F);
        }

        using var output = new MemoryStream();
        var encoder = ImageCodecInfo.GetImageEncoders().First(codec => codec.MimeType == "image/jpeg");
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, JpegQuality);
        frame.Save(output, encoder, parameters);
        return output.ToArray();
    }

    private static Rectangle? GetTrainSimWorldBounds()
    {
        try
        {
            var process = Process.GetProcessesByName("TrainSimWorld")
                .Where(item => item.MainWindowHandle != IntPtr.Zero)
                .FirstOrDefault();
            if (process is null || !GetWindowRect(process.MainWindowHandle, out var rect))
            {
                return null;
            }

            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            return width > 0 && height > 0
                ? new Rectangle(rect.Left, rect.Top, width, height)
                : null;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, int rop);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeRect
    {
        public readonly int Left;
        public readonly int Top;
        public readonly int Right;
        public readonly int Bottom;
    }
}
