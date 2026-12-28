using System;
using System.IO;
using System.Linq;
using System.Reflection;
using TrainDeck.OpenBve;

namespace TrainDeck.OpenBvePlugin;

internal static class OpenBveTrainIdentity
{
    private const string SimulatorAssemblyName = "OpenBve";
    private const string LoadingTypeName = "OpenBve.Loading";
    private const string TrainFolderMemberName = "CurrentTrainFolder";

    public static bool TryRead(out string deckKey, out string displayName)
    {
        deckKey = "";
        displayName = "";
        try
        {
            Assembly? simulator = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(candidate => string.Equals(
                    candidate.GetName().Name, SimulatorAssemblyName, StringComparison.OrdinalIgnoreCase));
            Type? loading = simulator?.GetType(LoadingTypeName, false);
            FieldInfo? trainFolder = loading?.GetField(
                TrainFolderMemberName,
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (trainFolder?.FieldType != typeof(string))
            {
                return false;
            }

            string? path = trainFolder.GetValue(null) as string;
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                return false;
            }
            return OpenBveControlMath.TryCreateTrainIdentity(path, out deckKey, out displayName);
        }
        catch (Exception)
        {
            deckKey = "";
            displayName = "";
            return false;
        }
    }
}
