using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TrainDeck.BridgeApp;

internal enum TrainSimulator
{
    None,
    TrainSimWorld,
    OpenRails,
    OpenBve
}

internal static class ForegroundAppDetector
{
    private const int ShowNormal = 1;
    private const int ShowRestore = 9;

    public static bool IsTrainSimWorldForeground()
        => IsForeground(TrainSimulator.TrainSimWorld);

    public static bool IsForeground(TrainSimulator simulator)
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        GetWindowThreadProcessId(hwnd, out var processId);
        if (processId == 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById((int)processId);
            return Matches(process, simulator);
        }
        catch
        {
            return false;
        }
    }

    public static bool FocusTrainSimWorld()
        => Focus(TrainSimulator.TrainSimWorld);

    public static bool Focus(TrainSimulator simulator)
    {
        try
        {
            var target = Process.GetProcesses()
                .Where(process => Matches(process, simulator))
                .Where(process => process.MainWindowHandle != IntPtr.Zero)
                .OrderByDescending(process => MatchesTitle(process.MainWindowTitle, simulator))
                .FirstOrDefault();

            if (target is null)
            {
                return false;
            }

            var targetWindow = target.MainWindowHandle;
            var foregroundWindow = GetForegroundWindow();
            var foregroundThread = foregroundWindow == IntPtr.Zero
                ? 0
                : GetWindowThreadProcessId(foregroundWindow, out _);
            var targetThread = GetWindowThreadProcessId(targetWindow, out _);
            var attached = false;
            if (foregroundThread != 0 && targetThread != 0 && foregroundThread != targetThread)
            {
                attached = AttachThreadInput(foregroundThread, targetThread, true);
            }

            ShowWindow(targetWindow, ShowRestore);
            ShowWindow(targetWindow, ShowNormal);
            BringWindowToTop(targetWindow);
            SetActiveWindow(targetWindow);
            var focused = SetForegroundWindow(targetWindow);

            if (attached)
            {
                AttachThreadInput(foregroundThread, targetThread, false);
            }

            return focused || IsForeground(simulator);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsTrainSimWorldRunning()
        => IsRunning(TrainSimulator.TrainSimWorld);

    public static bool IsRunning(TrainSimulator simulator)
    {
        try
        {
            return Process.GetProcesses().Any(process => Matches(process, simulator));
        }
        catch
        {
            return false;
        }
    }

    public static TrainSimulator ForegroundSimulator()
    {
        foreach (var simulator in new[] { TrainSimulator.TrainSimWorld, TrainSimulator.OpenRails, TrainSimulator.OpenBve })
        {
            if (IsForeground(simulator))
            {
                return simulator;
            }
        }

        return TrainSimulator.None;
    }

    public static string DisplayName(TrainSimulator simulator) => simulator switch
    {
        TrainSimulator.TrainSimWorld => "Train Sim World",
        TrainSimulator.OpenRails => "Open Rails",
        TrainSimulator.OpenBve => "openBVE",
        _ => "No simulator"
    };

    private static bool Matches(Process process, TrainSimulator simulator)
    {
        try
        {
            return MatchesProcessName(process.ProcessName, simulator)
                || MatchesTitle(process.MainWindowTitle, simulator);
        }
        catch
        {
            return false;
        }
    }

    private static bool MatchesProcessName(string name, TrainSimulator simulator) => simulator switch
    {
        TrainSimulator.TrainSimWorld => name.Equals("TrainSimWorld", StringComparison.OrdinalIgnoreCase),
        TrainSimulator.OpenRails => name.Equals("RunActivity", StringComparison.OrdinalIgnoreCase),
        TrainSimulator.OpenBve => name.Equals("OpenBve", StringComparison.OrdinalIgnoreCase)
            || name.Equals("OpenBve-32", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static bool MatchesTitle(string title, TrainSimulator simulator) => simulator switch
    {
        TrainSimulator.TrainSimWorld => title.Contains("Train Sim World", StringComparison.OrdinalIgnoreCase),
        TrainSimulator.OpenRails => title.Contains("Open Rails", StringComparison.OrdinalIgnoreCase),
        TrainSimulator.OpenBve => title.Contains("openBVE", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    public static string DescribeForeground()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return "none";
        }

        GetWindowThreadProcessId(hwnd, out var processId);
        if (processId == 0)
        {
            return "unknown";
        }

        try
        {
            using var process = Process.GetProcessById((int)processId);
            var title = string.IsNullOrWhiteSpace(process.MainWindowTitle)
                ? ""
                : $" '{process.MainWindowTitle}'";
            return $"{process.ProcessName}/{process.Id}{title}";
        }
        catch
        {
            return $"pid {processId}";
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
}
