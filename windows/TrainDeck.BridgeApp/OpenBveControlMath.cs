using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace TrainDeck.OpenBve;

internal static class OpenBveControlMath
{
    public static int ToNotch(double normalized, int maximum)
    {
        if (double.IsNaN(normalized) || double.IsInfinity(normalized) || maximum <= 0)
        {
            return 0;
        }

        double bounded = normalized < 0d ? 0d : normalized > 1d ? 1d : normalized;
        return (int)Math.Round(bounded * maximum, MidpointRounding.AwayFromZero);
    }

    public static int ToReverser(double normalized)
    {
        if (double.IsNaN(normalized) || double.IsInfinity(normalized))
        {
            return 0;
        }

        return normalized <= -0.34d ? -1 : normalized >= 0.34d ? 1 : 0;
    }

    public static string SafeIdentity(string? value, int maximumLength = 512)
    {
        if (value == null || string.IsNullOrWhiteSpace(value) || maximumLength <= 0)
        {
            return "";
        }

        var trimmed = value.Trim();
        if (trimmed.Length > maximumLength || trimmed.Any(char.IsControl))
        {
            return "";
        }

        return trimmed;
    }

    public static bool TryCreateTrainIdentity(string? trainFolder, out string deckKey, out string displayName)
    {
        deckKey = "";
        displayName = "";
        string safePath = SafeIdentity(trainFolder, 2048);
        if (string.IsNullOrEmpty(safePath) || !Path.IsPathRooted(safePath))
        {
            return false;
        }

        try
        {
            string fullPath = Path.GetFullPath(safePath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(fullPath))
            {
                return false;
            }

            string canonical = fullPath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
                .ToUpperInvariant();
            byte[] hash;
            using (SHA256 sha256 = SHA256.Create())
            {
                hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(canonical));
            }
            var hex = new StringBuilder(hash.Length * 2);
            foreach (byte value in hash)
            {
                hex.Append(value.ToString("x2"));
            }

            displayName = SafeIdentity(new DirectoryInfo(fullPath).Name, 96);
            if (string.IsNullOrEmpty(displayName))
            {
                return false;
            }
            deckKey = "openbve.train." + hex;
            return true;
        }
        catch (Exception)
        {
            deckKey = "";
            displayName = "";
            return false;
        }
    }
}
