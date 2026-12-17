using Hi3Helper.Plugin.Core.Management;
using System.Collections.Generic;
using Nte.Login;

namespace Hi3Helper.Plugin.NTE.Management.Config;

public sealed record NteRegionConfig(
    string ProfileName,
    string ZoneName,
    string ZoneLogoUrl,
    string ZonePosterUrl,
    string ZoneHomePageUrl,
    string GameExecutableName,
    string LauncherGameDirectoryName,
    string GameAppDataPath,
    string GameLogFileName,
    string GameVendorName,
    string GameRegistryKeyName,
    string GameMainLanguage,
    GameReleaseChannel ReleaseChannel,
    IReadOnlyList<string> SupportedLanguages
)
{
    internal NteHostRegion HostRegion { get; init; } = NteHostRegion.CN;
    public string AppId { get; init; } = NteRegionDefinition.CnAppId;
    public string LauncherVersionIniUrl { get; init; } = NteConfigProvider.LauncherVersionIniUrl;
    public string LauncherDirectoryName { get; init; } = NteRegionDefinition.CnLauncherDirectory;
    public string DefaultBranch { get; init; } = NteConfigProvider.DefaultBranchName;
    public string[] ResourceUrls { get; init; } = NteConfigProvider.GameResBaseUrls;
    public bool IsGlobal => AppId == NteRegionDefinition.GlobalAppId;
    public bool IsTaiwan => AppId == NteRegionDefinition.TaiwanAppId;
    internal bool IsBilibili => HostRegion == NteHostRegion.Bilibili;
    public bool IsOverseas => IsGlobal || IsTaiwan;
    public string LauncherPageUrl { get; init; } = NteConfigProvider.LauncherHtmlUrl;
    public string StorageName => HostRegion == NteHostRegion.CN ? "" : HostRegion.ToString();
    internal string? ResourceDirectory { get; init; }
    private string SdkRelative => ResourceDirectory == null ? NteRegionDefinition.PatcherSdkRelativePath
        : "UserData/Patcher/" + ResourceDirectory + "/PatcherSDK";
    public string SdkDirectory => LauncherDirectoryName + "/" + SdkRelative;

    private bool FixedLayout { get; init; }
    internal string LauncherDirectoryFor(string root) => FixedLayout ? LauncherDirectoryName :
        NteRegionDefinition.From(HostRegion).LauncherDirectoryFor(root);

    internal NteRegionConfig ProfileLayout(string root)
    {
        if (FixedLayout) return this;
        string directory = NteRegionDefinition.From(HostRegion).ProfileLauncherDirectory(root);
        return this with { LauncherDirectoryName = directory, FixedLayout = true };
    }

    internal string SdkDirectoryFor(string root) => LauncherDirectoryFor(root) + "/" + SdkRelative;

    internal IEnumerable<string> PatcherDirectoriesFor(string root)
    {
        string active = SdkDirectoryFor(root);
        yield return active;
        if (IsOverseas)
        {
            if (active != SdkDirectory) yield return SdkDirectory;
            yield break;
        }

        foreach (string launcher in NteRegionDefinition.MainlandLauncherDirectories)
        {
            string sdk = launcher + "/" + SdkRelative;
            if (sdk != active) yield return sdk;
        }
    }
}

