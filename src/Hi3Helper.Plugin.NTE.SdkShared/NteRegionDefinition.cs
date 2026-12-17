using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Nte.Login;

// Public installation identity shared by the native plugin and LoginHost.
// SDK image/layout profiles are kept separately from these stable identities.
internal sealed class NteRegionDefinition
{
    internal const string CnAppId = "1289", GlobalAppId = "3000001", TaiwanAppId = "2000013";
    internal const string CnLauncherDirectory = "NTELauncher", GlobalLauncherDirectory = "NTEGlobal", TaiwanLauncherDirectory = "NTETW";
    internal const string RequiredGameArguments = "/Game/LoginAndCreate/Map/Updater/Updater_P -SAVEWINPOS=1";
    internal const string PatcherSdkRelativePath = "UserData/Patcher/PatcherSDK";
    internal static string GameExecutableRelativePath { get; } =
        Path.Combine("Client", "WindowsNoEditor", "HT", "Binaries", "Win64", "HTGame.exe");
    internal static NteRegionDefinition CN { get; } = new(NteHostRegion.CN, CnAppId, CnLauncherDirectory, "NTEGame.exe", 1);
    internal static NteRegionDefinition Global { get; } = new(NteHostRegion.Global, GlobalAppId, GlobalLauncherDirectory, "NTEGlobalGame.exe", 100);
    internal static NteRegionDefinition Taiwan { get; } = new(NteHostRegion.Taiwan, TaiwanAppId, TaiwanLauncherDirectory, "NTETWGame.exe", 100);

    internal NteHostRegion Region { get; }
    internal string AppId { get; }
    internal int ApplicationId => int.Parse(AppId, CultureInfo.InvariantCulture);
    internal string LauncherDirectory { get; }
    internal string LauncherExecutable { get; }
    internal uint LoginNotification { get; }
    internal bool IsOverseas => Region is NteHostRegion.Global or NteHostRegion.Taiwan;

    private NteRegionDefinition(NteHostRegion region, string appId, string launcher, string executable, uint notification)
    { Region = region; AppId = appId; LauncherDirectory = launcher; LauncherExecutable = executable; LoginNotification = notification; }

    internal static NteRegionDefinition From(NteHostRegion region) => region switch
    {
        NteHostRegion.CN => CN, NteHostRegion.Global => Global, NteHostRegion.Taiwan => Taiwan,
        _ => throw new ArgumentException("Unknown NTE region.", nameof(region))
    };
    internal static NteRegionDefinition FromLauncherDirectory(string directory) => directory switch
    {
        CnLauncherDirectory => CN, GlobalLauncherDirectory => Global, TaiwanLauncherDirectory => Taiwan,
        _ => throw new ArgumentException("Unknown NTE launcher directory.", nameof(directory))
    };
    internal static string? ReadResourceProfile(string? root, string launcher, string appId)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        string ini = Path.Combine(root, launcher, "UserData", "Config", "Config.ini");
        if (File.Exists(ini))
        {
            bool section = false;
            foreach (string raw in File.ReadLines(ini))
            {
                string line = raw.Trim();
                if (line.StartsWith('[')) section = line.Equals("[MulClient]", StringComparison.OrdinalIgnoreCase);
                int split = line.IndexOf('=');
                if (section && split > 0 && line[..split].Trim().Equals("Category", StringComparison.OrdinalIgnoreCase)
                    && line[(split + 1)..].Trim() is { Length: > 0 } id)
                    return id;
            }
        }
        string marker = Path.Combine(root, ".collapse_nte_config");
        if (!File.Exists(marker)) return null;
        string[] lines = File.ReadAllLines(marker);
        if (lines.Any(l => l.StartsWith("AppId=") && l != "AppId=" + appId)) return null;
        return lines.FirstOrDefault(l => l.StartsWith("ResourceProfile=", StringComparison.Ordinal))?["ResourceProfile=".Length..].Trim();
    }

    internal static bool ValidResourceProfile(string id) =>
        id.Length is > 0 and <= 128 && !id.EndsWith('.') &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    internal string InstalledSdkPath(string root)
    {
        string launcher = Path.Combine(root, LauncherDirectory);
        string? id = ReadResourceProfile(root, LauncherDirectory, AppId);
        if (id != null && ValidResourceProfile(id))
        {
            string scoped = Path.Combine(launcher, "UserData", "Patcher", id, "PatcherSDK");
            if (File.Exists(Path.Combine(scoped, "config.xml")) && File.Exists(Path.Combine(scoped, "ResList.xml")))
                return scoped;
        }
        return Path.Combine(launcher, "UserData", "Patcher", "PatcherSDK");
    }

    internal static bool IsSupportedAppId(string appId) => appId is CnAppId or GlobalAppId or TaiwanAppId;
}
