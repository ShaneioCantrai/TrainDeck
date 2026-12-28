using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.Foundation;

namespace TrainDeck.BridgeApp;

internal sealed class WindowsGraphicsCaptureSource : IDisposable
{
    private static readonly TimeSpan FrameFreshness = TimeSpan.FromSeconds(2);

    private readonly Action<string> log;
    private readonly int frameWidth;
    private readonly int frameHeight;
    private readonly double jpegQuality;
    private readonly object sync = new();
    private Direct3D11CaptureFramePool? framePool;
    private GraphicsCaptureSession? session;
    private GraphicsCaptureItem? item;
    private IDirect3DDevice? device;
    private SizeInt32 lastSize;
    private byte[]? latestJpeg;
    private DateTimeOffset latestJpegAt = DateTimeOffset.MinValue;
    private int frameEncodeBusy;
    private int captureGeneration;
    private bool disposed;

    public WindowsGraphicsCaptureSource(Action<string> log, int frameWidth, int frameHeight, long jpegQuality)
    {
        this.log = log;
        this.frameWidth = frameWidth;
        this.frameHeight = frameHeight;
        this.jpegQuality = Math.Clamp(jpegQuality / 100.0, 0.01, 1.0);
    }

    public bool IsRunning => session is not null;

    public bool TryStartForTrainSimWorld()
    {
        if (IsRunning)
        {
            return true;
        }

        if (!GraphicsCaptureSession.IsSupported())
        {
            log("Game view WGC unavailable: Windows.Graphics.Capture is not supported on this desktop.");
            return false;
        }

        var hwnd = GetTrainSimWorldWindow();
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            device = Direct3D11DeviceFactory.CreateDevice();
            item = CreateItemForWindow(hwnd);
            lastSize = item.Size;
            framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                device,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                lastSize);
            framePool.FrameArrived += OnFrameArrived;
            session = framePool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = false;
            Interlocked.Increment(ref captureGeneration);
            session.StartCapture();
            log($"Game view using Windows.Graphics.Capture for TSW window {lastSize.Width}x{lastSize.Height}.");
            return true;
        }
        catch (Exception ex)
        {
            CleanupAfterFailedStart();
            log($"Game view WGC start failed: {ex.Message}");
            return false;
        }
    }

    public bool TryGetLatestJpeg(out byte[] jpeg)
    {
        lock (sync)
        {
            if (latestJpeg is not null && DateTimeOffset.UtcNow - latestJpegAt <= FrameFreshness)
            {
                jpeg = latestJpeg;
                return true;
            }
        }

        jpeg = [];
        return false;
    }

    public void Stop()
    {
        Interlocked.Increment(ref captureGeneration);
        if (framePool is not null)
        {
            framePool.FrameArrived -= OnFrameArrived;
        }

        SafeDispose(session);
        SafeDispose(framePool);
        session = null;
        framePool = null;
        item = null;
        device = null;
        latestJpeg = null;
        latestJpegAt = DateTimeOffset.MinValue;
    }

    private void CleanupAfterFailedStart()
    {
        try
        {
            Stop();
        }
        catch (Exception ex)
        {
            log($"Game view WGC cleanup warning: {ex.Message}");
            session = null;
            framePool = null;
            item = null;
            device = null;
            latestJpeg = null;
            latestJpegAt = DateTimeOffset.MinValue;
        }
    }

    private static void SafeDispose(object? instance)
    {
        if (instance is null)
        {
            return;
        }

        try
        {
            if (instance is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Stop();
    }

    private async void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (Interlocked.CompareExchange(ref frameEncodeBusy, 1, 0) != 0)
        {
            return;
        }

        var generation = Volatile.Read(ref captureGeneration);
        try
        {
            using var frame = sender.TryGetNextFrame();
            if (frame is null)
            {
                return;
            }

            var captureDevice = device;
            if (captureDevice is null || generation != Volatile.Read(ref captureGeneration))
            {
                return;
            }

            if (frame.ContentSize.Width != lastSize.Width || frame.ContentSize.Height != lastSize.Height)
            {
                lastSize = frame.ContentSize;
                sender.Recreate(captureDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, lastSize);
            }

            var jpeg = await EncodeFrameAsync(frame.Surface, frame.ContentSize);
            lock (sync)
            {
                if (generation == captureGeneration && session is not null)
                {
                    latestJpeg = jpeg;
                    latestJpegAt = DateTimeOffset.UtcNow;
                }
            }
        }
        catch (Exception ex)
        {
            log($"Game view WGC frame failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref frameEncodeBusy, 0);
        }
    }

    private async Task<byte[]> EncodeFrameAsync(IDirect3DSurface surface, SizeInt32 sourceSize)
    {
        using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(surface);
        using var converted = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
        var scaled = FitInside(sourceSize.Width, sourceSize.Height, frameWidth, frameHeight);
        encoder.BitmapTransform.ScaledWidth = (uint)scaled.Width;
        encoder.BitmapTransform.ScaledHeight = (uint)scaled.Height;
        encoder.IsThumbnailGenerated = false;
        encoder.SetSoftwareBitmap(converted);
        await encoder.BitmapProperties.SetPropertiesAsync(new Dictionary<string, BitmapTypedValue>
        {
            ["ImageQuality"] = new(jpegQuality, PropertyType.Single)
        });
        await encoder.FlushAsync();

        var length = checked((int)stream.Size);
        if (length <= 0 || length > 16 * 1024 * 1024)
        {
            throw new InvalidDataException($"Captured JPEG size {length} is outside the supported range.");
        }

        var bytes = new byte[length];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        var loaded = await reader.LoadAsync((uint)length);
        if (loaded != length)
        {
            throw new EndOfStreamException($"Captured JPEG was truncated ({loaded} of {length} bytes). ");
        }
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static SizeInt32 FitInside(int sourceWidth, int sourceHeight, int maxWidth, int maxHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return new SizeInt32(maxWidth, maxHeight);
        }

        var scale = Math.Min(maxWidth / (double)sourceWidth, maxHeight / (double)sourceHeight);
        return new SizeInt32(
            Math.Max(1, (int)Math.Round(sourceWidth * scale)),
            Math.Max(1, (int)Math.Round(sourceHeight * scale)));
    }

    private static IntPtr GetTrainSimWorldWindow()
    {
        try
        {
            return Process.GetProcessesByName("TrainSimWorld")
                .Where(process => process.MainWindowHandle != IntPtr.Zero)
                .Select(process => process.MainWindowHandle)
                .FirstOrDefault();
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private static GraphicsCaptureItem CreateItemForWindow(IntPtr hwnd)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        var factoryGuid = typeof(IGraphicsCaptureItemInterop).GUID;
        var itemGuid = new Guid("79c3f95b-31f7-4ec2-a464-632ef5d30760");
        IntPtr className = IntPtr.Zero;
        IntPtr factoryPtr = IntPtr.Zero;
        IntPtr itemPtr = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(WindowsCreateString(
                "Windows.Graphics.Capture.GraphicsCaptureItem",
                "Windows.Graphics.Capture.GraphicsCaptureItem".Length,
                out className));
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(className, ref factoryGuid, out factoryPtr));
            var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPtr);
            Marshal.ThrowExceptionForHR(interop.CreateForWindow(hwnd, ref itemGuid, out itemPtr));
            return WinRT.ComWrappersSupport.CreateRcwForComObject<GraphicsCaptureItem>(itemPtr);
        }
        finally
        {
            if (itemPtr != IntPtr.Zero)
            {
                Marshal.Release(itemPtr);
            }
            if (factoryPtr != IntPtr.Zero)
            {
                Marshal.Release(factoryPtr);
            }
            if (className != IntPtr.Zero)
            {
                WindowsDeleteString(className);
            }
        }
    }

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr result);
        int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr result);
    }

    [DllImport("api-ms-win-core-winrt-l1-1-0.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    private static class Direct3D11DeviceFactory
    {
        private const int D3D_DRIVER_TYPE_HARDWARE = 1;
        private const int D3D_DRIVER_TYPE_WARP = 5;
        private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
        private const uint D3D11_SDK_VERSION = 7;

        private static readonly int[] FeatureLevels =
        [
            0xb100,
            0xb000,
            0xa100,
            0xa000,
            0x9300,
            0x9200,
            0x9100
        ];

        public static IDirect3DDevice CreateDevice()
        {
            var hr = D3D11CreateDevice(
                IntPtr.Zero,
                D3D_DRIVER_TYPE_HARDWARE,
                IntPtr.Zero,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                FeatureLevels,
                FeatureLevels.Length,
                D3D11_SDK_VERSION,
                out var d3dDevice,
                out _,
                out var context);

            if (hr < 0)
            {
                hr = D3D11CreateDevice(
                    IntPtr.Zero,
                    D3D_DRIVER_TYPE_WARP,
                    IntPtr.Zero,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    FeatureLevels,
                    FeatureLevels.Length,
                    D3D11_SDK_VERSION,
                    out d3dDevice,
                    out _,
                    out context);
            }

            Marshal.ThrowExceptionForHR(hr);
            try
            {
                var dxgiDeviceGuid = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d3dDevice, in dxgiDeviceGuid, out var dxgiDevice));
                try
                {
                    Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out var inspectable));
                    try
                    {
                        return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
                    }
                    finally
                    {
                        Marshal.Release(inspectable);
                    }
                }
                finally
                {
                    Marshal.Release(dxgiDevice);
                }
            }
            finally
            {
                if (context != IntPtr.Zero)
                {
                    Marshal.Release(context);
                }
                if (d3dDevice != IntPtr.Zero)
                {
                    Marshal.Release(d3dDevice);
                }
            }
        }

        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(
            IntPtr pAdapter,
            int driverType,
            IntPtr software,
            uint flags,
            int[] featureLevels,
            int featureLevelsCount,
            uint sdkVersion,
            out IntPtr device,
            out int featureLevel,
            out IntPtr immediateContext);

        [DllImport("d3d11.dll")]
        private static extern int CreateDirect3D11DeviceFromDXGIDevice(
            IntPtr dxgiDevice,
            out IntPtr graphicsDevice);
    }
}
