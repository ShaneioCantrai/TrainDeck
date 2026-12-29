using System.Diagnostics;
using Microsoft.Win32;
using System.Text.RegularExpressions;

namespace TrainDeck.BridgeApp;

internal static class TswSteamLauncher
{
    private const string HttpApiLaunchOption = "-HTTPAPI";
    private static readonly (int Version, string AppId)[] SupportedGames =
        [(7, "4678800"), (6, "3656800"), (5, "2967990")];
    private const string LaunchOptionsPattern = @"(?m)^(?<indent>[ \t]*)""LaunchOptions""[ \t]+""(?<value>(?:\\.|[^""\\])*)""[ \t]*(?=\r?$)";

    public static async Task<string> LaunchWithHttpApiAsync()
    {
        if (IsTrainSimWorldRunning())
            return "TSW is already running. Restart the game with -HTTPAPI if the API is disabled.";

        var target = FindTarget();
        if (target is null)
            return "No installed TSW 5/6/7 Steam game found. Launch your chosen game with -HTTPAPI manually.";

        var (version, appId, steamExe) = target.Value;
        var optionStatus = GetLaunchOptionStatus(target.Value);
        var prefix = $"TSW{version}";
        // Always pass the flag directly. A steam:// URL cannot carry it reliably.
        if (steamExe is not null)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = steamExe,
                Arguments = $"-applaunch {appId} {HttpApiLaunchOption}",
                UseShellExecute = false
            });
            if (await WaitForTrainSimWorldAsync(TimeSpan.FromSeconds(24)))
                return $"{prefix} launch requested with -HTTPAPI.";
            return $"{prefix} launch requested; waiting for the game/API. If needed, start it manually.";
        }

        if (!optionStatus.Enabled)
            return $"{prefix} launch option is not enabled. Set -HTTPAPI in Steam and launch manually.";
        Process.Start(new ProcessStartInfo
        {
            FileName = $"steam://rungameid/{appId}",
            UseShellExecute = true
        });
        return $"{prefix} launch requested through Steam.";
    }

    public static string EnsureHttpApiLaunchOption()
    {
        var target = FindTarget();
        if (target is null)
            return "No unambiguous installed Steam TSW target found. Add -HTTPAPI in the chosen game's launcher.";
        var (version, appId, steamExe) = target.Value;
        var localConfig = FindSteamLocalConfig(steamExe, appId);
        if (localConfig is null)
            return $"Could not identify a single Steam user's localconfig.vdf for TSW{version}. Add -HTTPAPI manually.";

        var text = File.ReadAllText(localConfig);
        var updated = AddHttpApiOption(text, appId);
        if (updated is null)
            return $"TSW{version} local launch-options block not found. Add -HTTPAPI in Steam.";
        if (updated == text)
            return $"TSW{version} Steam launch option already includes -HTTPAPI.";

        // Preserve the entire existing file and avoid overwriting a concurrent Steam edit.
        var backup = $"{localConfig}.traindeck-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.bak";
        var temp = $"{localConfig}.traindeck-{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, updated);
            if (File.ReadAllText(localConfig) != text)
                return "Steam configuration changed during setup. Retry after Steam is closed.";
            File.Replace(temp, localConfig, backup);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        return $"Wrote -HTTPAPI to TSW{version} Steam launch options; backed up {Path.GetFileName(backup)}. Steam may overwrite the setting while running.";
    }

    public static TswLaunchOptionStatus GetLaunchOptionStatus()
    {
        var target = FindTarget();
        return target is null
            ? new(false, false, "No unambiguous installed Steam TSW target found.")
            : GetLaunchOptionStatus(target.Value);
    }

    private static TswLaunchOptionStatus GetLaunchOptionStatus((int Version, string AppId, string? SteamExe) target)
    {
        var config = FindSteamLocalConfig(target.SteamExe, target.AppId);
        if (config is null) return new(false, false, $"No Steam configuration found for TSW{target.Version}.");
        var text = File.ReadAllText(config);
        var updated = AddHttpApiOption(text, target.AppId);
        var enabled = updated is not null && updated == text;
        return new(true, enabled, $"TSW{target.Version} API launch option is {(enabled ? "enabled" : "not enabled")}.");
    }

    // Select the running Steam version when known; otherwise the newest actually installed game.
    // An active Epic/unknown game must not cause us to modify another Steam title.
    private static (int Version, string AppId, string? SteamExe)? FindTarget()
    {
        var steamExe = FindSteamExe();
        var steamRoot = steamExe is null
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam")
            : Path.GetDirectoryName(steamExe)!;
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamRoot };
        var libraryFile = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        try
        {
            if (File.Exists(libraryFile))
            {
                foreach (Match match in Regex.Matches(File.ReadAllText(libraryFile), @"""path""[ \t]+""(?<path>(?:\\.|[^""\\])*)""",
                    RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
                {
                    var path = match.Groups["path"].Value.Replace(@"\\", @"\");
                    if (Path.IsPathFullyQualified(path)) libraries.Add(path);
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (RegexMatchTimeoutException) { }

        var installed = SupportedGames.Where(game => libraries.Any(root =>
            File.Exists(Path.Combine(root, "steamapps", $"appmanifest_{game.AppId}.acf"))))
            .Select(game => game.Version).ToArray();
        var running = TswHttpApiClient.DetectRunningGameIdentity();
        if (IsTrainSimWorldRunning() && (running.Version is null || running.Epic != false))
            return null;
        var selected = SelectInstalledVersion(installed, running.Version);
        if (selected is null) return null;
        var app = SupportedGames.Single(game => game.Version == selected);
        return (app.Version, app.AppId, steamExe);
    }

    internal static int? SelectInstalledVersion(IEnumerable<int> installed, int? runningVersion)
    {
        var known = installed.Where(version => SupportedGames.Any(game => game.Version == version)).Distinct().ToArray();
        if (runningVersion is not null) return known.Contains(runningVersion.Value) ? runningVersion : null;
        return known.Length == 0 ? null : known.Max();
    }

    public static bool IsTrainSimWorldRunning()
    {
        foreach (var name in new[] { "TrainSimWorld", "TrainSimWorld-Win64-Shipping" })
        {
            var processes = Process.GetProcessesByName(name);
            try { if (processes.Length > 0) return true; }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        return false;
    }

    private static async Task<bool> WaitForTrainSimWorldAsync(TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (IsTrainSimWorldRunning()) return true;
            await Task.Delay(500);
        }
        return false;
    }

    private static string? FindSteamLocalConfig(string? steamExe, string appId)
    {
        var root = Path.Combine(steamExe is null
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam")
            : Path.GetDirectoryName(steamExe)!, "userdata");
        if (!Directory.Exists(root)) return null;
        try
        {
            var active = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam\ActiveProcess", "ActiveUser", null);
            if (active is int activeUser && activeUser != 0)
            {
                var config = Path.Combine(root, unchecked((uint)activeUser).ToString(System.Globalization.CultureInfo.InvariantCulture), "config", "localconfig.vdf");
                return File.Exists(config) ? config : null;
            }

            var candidates = Directory.EnumerateDirectories(root)
                .Select(dir => Path.Combine(dir, "config", "localconfig.vdf"))
                .Where(File.Exists)
                .Where(path => FindAppBlock(File.ReadAllText(path), appId) is not null)
                .Take(2).ToArray();
            return candidates.Length == 1 ? candidates[0] : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string? FindSteamExe()
    {
        foreach (var registryPath in new[]
        {
            @"HKEY_CURRENT_USER\Software\Valve\Steam",
            @"HKEY_LOCAL_MACHINE\Software\Valve\Steam",
            @"HKEY_LOCAL_MACHINE\Software\WOW6432Node\Valve\Steam"
        })
        {
            var steamExe = Registry.GetValue(registryPath, "SteamExe", null) as string;
            if (!string.IsNullOrWhiteSpace(steamExe) && File.Exists(steamExe)) return steamExe;
            var installPath = Registry.GetValue(registryPath, "InstallPath", null) as string
                ?? Registry.GetValue(registryPath, "SteamPath", null) as string;
            if (!string.IsNullOrWhiteSpace(installPath))
            {
                var candidate = Path.Combine(installPath, "steam.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }
        var standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam", "steam.exe");
        return File.Exists(standard) ? standard : null;
    }

    internal static string? AddHttpApiOption(string text, string appId)
    {
        if (!SupportedGames.Any(game => game.AppId == appId)) return null;
        var range = FindAppBlock(text, appId);
        if (range is null) return null;
        var (start, end) = range.Value;
        var block = text[start..end];
        var match = Regex.Match(block, LaunchOptionsPattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        string updated;
        if (match.Success)
        {
            var value = match.Groups["value"];
            if (ContainsHttpApiOption(value.Value)) return text;
            var addition = string.IsNullOrWhiteSpace(value.Value) ? HttpApiLaunchOption : $" {HttpApiLaunchOption}";
            updated = block.Insert(value.Index + value.Length, addition);
        }
        else
        {
            var closeIndex = block.LastIndexOf('}');
            var closeLineStart = block.LastIndexOf('\n', closeIndex) + 1;
            if (closeLineStart <= 0 || !string.IsNullOrWhiteSpace(block[closeLineStart..closeIndex]))
                return null;
            var indent = block[closeLineStart..closeIndex] + "\t";
            var newline = block.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            updated = block.Insert(closeLineStart, $"{indent}\"LaunchOptions\"\t\t\"{HttpApiLaunchOption}\"{newline}");
        }
        return text[..start] + updated + text[end..];
    }

    private static (int Start, int End)? FindAppBlock(string text, string appId)
    {
        // IDs are constants from SupportedGames; avoid matching unrelated nested blocks.
        var appMatch = Regex.Match(text, $@"(?m)^[ \t]+""{Regex.Escape(appId)}""[ \t]*\r?\n[ \t]+\{{",
            RegexOptions.None, TimeSpan.FromSeconds(1));
        while (appMatch.Success)
        {
            var openBrace = appMatch.Index + appMatch.Length - 1;
            var closeBrace = FindMatchingBrace(text, openBrace);
            if (closeBrace < 0) return null;
            var block = text[appMatch.Index..(closeBrace + 1)];
            if (block.Contains("\"LastPlayed\"", StringComparison.Ordinal)
                && (block.Contains($"\"{appId}_eula_", StringComparison.Ordinal)
                    || block.Contains("\"Playtime\"", StringComparison.Ordinal)
                    || block.Contains("\"BadgeData\"", StringComparison.Ordinal)))
                return (appMatch.Index, closeBrace + 1);
            appMatch = appMatch.NextMatch();
        }
        return null;
    }

    private static int FindMatchingBrace(string text, int openBrace)
    {
        var depth = 0;
        var quoted = false;
        for (var i = openBrace; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted && ch == '\\') { i++; continue; }
            if (ch == '"') { quoted = !quoted; continue; }
            if (quoted) continue;
            if (ch == '{') depth++;
            else if (ch == '}' && --depth == 0) return i;
        }
        return -1;
    }

    private static bool ContainsHttpApiOption(string launchOptions) =>
        launchOptions.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(option => string.Equals(option.Trim('"'), HttpApiLaunchOption, StringComparison.OrdinalIgnoreCase));
}

internal sealed record TswLaunchOptionStatus(bool SteamConfigFound, bool Enabled, string Message);
