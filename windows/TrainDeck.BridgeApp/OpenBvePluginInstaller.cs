using System.Diagnostics;

namespace TrainDeck.BridgeApp;

internal static class OpenBvePluginInstaller
{
    private const string PluginFileName = "TrainDeck.OpenBvePlugin.dll";

    public static string? FindOpenBveDirectory()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "openBVE"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "openBVE")
        };
        return candidates.FirstOrDefault(path => File.Exists(Path.Combine(path, "OpenBve.exe")));
    }

    public static string PackagedPluginPath()
        => Path.Combine(AppContext.BaseDirectory, "plugins", "openbve", PluginFileName);

    public static string InstallPlugin()
    {
        var openBveDirectory = FindOpenBveDirectory()
            ?? throw new DirectoryNotFoundException("openBVE was not found in either Program Files directory.");
        var source = PackagedPluginPath();
        if (!File.Exists(source))
        {
            throw new FileNotFoundException("The packaged TrainDeck openBVE plugin is missing.", source);
        }

        var pluginDirectory = Path.Combine(openBveDirectory, "Data", "InputDevicePlugins");
        if (!Directory.Exists(pluginDirectory))
        {
            throw new DirectoryNotFoundException($"openBVE input plugin directory was not found: {pluginDirectory}");
        }

        var destination = Path.Combine(pluginDirectory, PluginFileName);
        if (File.Exists(destination)
            && File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(destination)))
        {
            return $"openBVE plugin is already current: {destination}";
        }

        File.Copy(source, destination, overwrite: true);
        return $"Installed openBVE plugin: {destination}. Enable TrainDeck in openBVE Options > Input Device, then load a train.";
    }

    public static async Task<string> InstallElevatedAsync()
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("Could not resolve the TrainDeck Bridge executable path.");
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = executable,
            Arguments = "--install-openbve-plugin",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        }) ?? throw new InvalidOperationException("Could not start the openBVE plugin installer.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"openBVE plugin installation exited with code {process.ExitCode}.");
        }
        return "openBVE TrainDeck plugin installed or updated. Enable it once in openBVE Options > Input Device.";
    }
}
