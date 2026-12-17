using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Utility;
using Hi3Helper.Plugin.NTE.Management.Config;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices.Marshalling;
using System.Xml;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core;

namespace Hi3Helper.Plugin.NTE.Management.Game;

[GeneratedComClass]
internal partial class NteGameManager : GameManagerBase
{
    private readonly NteRegionConfig _baseRegion;
    internal NteRegionConfig Region { get; private set; }
    internal NteRegionConfig BaseRegion => _baseRegion;
    internal NteResourceCatalog? ResourceCatalog { get; private set; }
    internal NteResourceProfile? ActiveProfile { get; private set; }
    private string? _requestedProfile;
    private string? _resolvedPath;
    internal sealed record ReleaseIdentity(string? Root, string? Profile, string Sdk, string Branch, string Xml, string? Rules);
    internal ReleaseIdentity? CurrentRelease => ReleaseConfigXml == null || ApiGameVersion == GameVersion.Empty ||
        CurrentGameInstallPath != _resolvedPath ? null :
        new(_resolvedPath, ActiveProfile?.Id, Region.SdkDirectory, BranchName, ReleaseConfigXml, ResourceCatalog?.RulesChecksum);

    internal async Task<NteResourceCatalog> RefreshCatalogAsync(CancellationToken token)
        => ResourceCatalog = await NtePatcherConfig.DiscoverCatalogAsync(ApiResponseHttpClient, token,
            _baseRegion, ResourceCatalog).ConfigureAwait(false);

    internal async Task SelectInstallProfileAsync(string id, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Missing resource profile.", nameof(id));
        if (IsInstalled || NteResourceCatalog.ReadBranch(CurrentGameInstallPath, _baseRegion) != null ||
            NteResourceCatalog.ReadSelection(CurrentGameInstallPath, _baseRegion) != null)
            throw new InvalidOperationException("Cannot change the profile of an installed game in place.");
        var catalog = await RefreshCatalogAsync(token).ConfigureAwait(false);
        _requestedProfile = catalog.Resolve(id, null)?.Id ?? throw new InvalidDataException("No resource profiles.");
        ApiGameVersion = GameVersion.Empty;
        PreloadRelease = null;
        ApiPreloadGameVersion = GameVersion.Empty;
    }

    internal NteGameManager(HttpClient? httpClient = null, NteRegionConfig? region = null)
    {
        _baseRegion = Region = region ?? NteConfigProvider.CN;
        GameResBaseUrls = Region.ResourceUrls;
        BranchName = Region.DefaultBranch;
        AppId = Region.AppId;
        if (httpClient != null) ApiResponseHttpClient = httpClient;
    }

    internal string? ReleaseConfigXml { get; private set; }
    internal NtePreloadRelease? PreloadRelease { get; private set; }
    private string? _lastSelectedPath;

    internal bool IsGamePathCompatible(string gamePath)
    {
        NteRegionConfig? installedRegion = NteConfigProvider.DetectInstalledRegion(gamePath);
        return installedRegion == null || installedRegion.AppId == Region.AppId ||
            installedRegion.IsOverseas && Region.IsOverseas && NteSharedInstallation.Contains(gamePath, Region);
    }

    private bool AcceptCurrentGamePath()
    {
        if (string.IsNullOrWhiteSpace(CurrentGameInstallPath)) return false;
        if (IsGamePathCompatible(CurrentGameInstallPath)) return true;
        SharedStatic.InstanceLogger.LogWarning("Ignoring a different NTE region's installation path for {Profile}: {Path}",
            Region.ProfileName, CurrentGameInstallPath);
        CurrentGameInstallPath = null;
        _lastSelectedPath = null;
        CurrentGameVersion = GameVersion.Empty;
        return false;
    }

    [field: AllowNull, MaybeNull]
    protected override HttpClient ApiResponseHttpClient
    {
        get => field ??= new PluginHttpClientBuilder()
            .AllowRedirections()
            .AllowUntrustedCert()
            .Create();
        set;
    }

    /// <summary>CDN 资源基础 URL 列表（从 PatcherConfig 或默认值）</summary>
    internal string[] GameResBaseUrls { get; private set; } = NteConfigProvider.GameResBaseUrls;

    /// <summary>分支名称（从 PatcherConfig 或默认值）</summary>
    internal string BranchName { get; private set; } = NteConfigProvider.DefaultBranchName;

    /// <summary>应用 ID（从 PatcherConfig 或默认值）</summary>
    internal string AppId { get; private set; } = NteConfigProvider.DefaultAppId;

    protected override bool HasPreload => IsInstalled && CurrentGameVersion == ApiGameVersion && !HasUpdate &&
        PreloadRelease != null && CurrentGameVersion < PreloadRelease.Version;

    protected override bool HasUpdate =>
        IsInstalled &&
        CurrentGameVersion != GameVersion.Empty &&
        ApiGameVersion != GameVersion.Empty &&
        (CurrentGameVersion < ApiGameVersion || !string.IsNullOrEmpty(CurrentGameInstallPath) && NteSharedInstallation.NeedsActivation(CurrentGameInstallPath, Region));

    protected override bool IsInstalled
    {
        get
        {
            if (string.IsNullOrEmpty(CurrentGameInstallPath))
                return false;

            if (CurrentGameVersion == GameVersion.Empty)
                return false;

            // 检查游戏主可执行文件是否存在
            string exePath = Path.Combine(CurrentGameInstallPath, Region.GameExecutableName);

            return File.Exists(exePath) && IsGamePathCompatible(CurrentGameInstallPath);
        }
    }

    protected override void SetCurrentGameVersionInner(in GameVersion gameVersion)
    {
        // 版本在 SaveConfig 时持久化
    }

    protected override void SetGamePathInner(string gamePath)
    {
        string? normalized = string.IsNullOrWhiteSpace(gamePath) ? null : Path.GetFullPath(gamePath);
        if (!string.Equals(_lastSelectedPath, normalized, StringComparison.OrdinalIgnoreCase))
        {
            if (_lastSelectedPath != null) _requestedProfile = null;
            _resolvedPath = null;
            ReleaseConfigXml = null;
            ActiveProfile = null;
            Region = _baseRegion;
            CurrentGameVersion = GameVersion.Empty;
        }
        _lastSelectedPath = normalized;
        AcceptCurrentGamePath();
    }

    internal void ReloadProfile()
    {
        ActiveProfile = null;
        Region = _baseRegion;
        _requestedProfile = null;
        _resolvedPath = null;
        ReleaseConfigXml = null;
        PreloadRelease = null;
        ApiGameVersion = ApiPreloadGameVersion = GameVersion.Empty;
        LoadConfig();
    }

    public override void LoadConfig()
    {
        CurrentGameVersion = GameVersion.Empty;
        if (!AcceptCurrentGamePath() || string.IsNullOrEmpty(CurrentGameInstallPath))
            return;

        NteSharedInstallationState? shared = NteSharedInstallation.Load(CurrentGameInstallPath);
        if (shared?.Profiles.TryGetValue(Region.AppId, out NteSharedProfile? profile) == true &&
            GameVersion.TryParse(profile.Version, out GameVersion sharedVersion))
        {
            CurrentGameVersion = sharedVersion;
            return;
        }
        string sdk = ActiveProfile == null
            ? Nte.Login.NteRegionDefinition.FromLauncherDirectory(Region.LauncherDirectoryName).InstalledSdkPath(CurrentGameInstallPath)
            : Path.Combine(CurrentGameInstallPath, Region.SdkDirectory);
        string officialConfigPath = Path.Combine(sdk, "config.xml");
        if (File.Exists(officialConfigPath))
        {
            try
            {
                CurrentGameVersion = ParseReleaseVersion(File.ReadAllText(officialConfigPath));
                SharedStatic.InstanceLogger.LogInformation("[NteCNGameManager::LoadConfig] Official installed version={V}", CurrentGameVersion);
                return;
            }
            catch (Exception ex) when (ex is IOException or XmlException or InvalidDataException)
            {
                SharedStatic.InstanceLogger.LogWarning(ex, "[NteCNGameManager::LoadConfig] Cannot read official version");
            }
        }

        string configPath = Path.Combine(CurrentGameInstallPath, ".collapse_nte_config");
        if (!File.Exists(configPath))
            return;

        try
        {
            string[] lines = File.ReadAllLines(configPath);
            foreach (string line in lines)
            {
                int eqIdx = line.IndexOf('=');
                if (eqIdx <= 0) continue;

                string key = line[..eqIdx].Trim();
                string value = line[(eqIdx + 1)..].Trim();

                switch (key)
                {
                    case "GameVersion":
                        if (GameVersion.TryParse(value, out GameVersion ver))
                            CurrentGameVersion = ver;
                        break;
                }
            }

            SharedStatic.InstanceLogger.LogInformation(
                "[NteCNGameManager::LoadConfig] Loaded config: Version={V}",
                CurrentGameVersion);
        }
        catch (Exception ex)
        {
            SharedStatic.InstanceLogger.LogWarning(ex,
                "[NteCNGameManager::LoadConfig] Failed to load config");
        }
    }

    public override void SaveConfig()
    {
        if (!AcceptCurrentGamePath() || string.IsNullOrEmpty(CurrentGameInstallPath))
            return;

        try
        {
            if (NteSharedInstallation.HasPendingSwitch(CurrentGameInstallPath) ||
                File.Exists(Path.Combine(CurrentGameInstallPath, NteProfileStorage.Journal))) return;
            if (NteSharedInstallation.Load(CurrentGameInstallPath) is { } shared && shared.ActiveAppId != Region.AppId) return;
            string configPath = Path.Combine(CurrentGameInstallPath, ".collapse_nte_config");
            Directory.CreateDirectory(CurrentGameInstallPath);
            string? savedProfile = ActiveProfile?.Id ?? NteResourceCatalog.ReadSelection(CurrentGameInstallPath, Region);
            if (savedProfile != null && !Nte.Login.NteRegionDefinition.ValidResourceProfile(savedProfile))
                throw new InvalidDataException("Invalid resource profile marker.");
            File.WriteAllText(configPath, $"GameVersion={CurrentGameVersion}\n" + (Region.IsOverseas ? $"AppId={Region.AppId}\n" : "") +
                (savedProfile == null ? "" : $"ResourceProfile={savedProfile}\n"));

            _requestedProfile = null;
            SharedStatic.InstanceLogger.LogInformation(
                "[NteCNGameManager::SaveConfig] Saved config: Version={V}",
                CurrentGameVersion);
        }
        catch (Exception ex)
        {
            SharedStatic.InstanceLogger.LogWarning(ex,
                "[NteCNGameManager::SaveConfig] Failed to save config");
        }
    }

    protected override Task<string?> FindExistingInstallPathAsyncInner(CancellationToken token)
    {
        string? sharedRoot = NteSharedInstallation.FindRoot(Region);
        if (sharedRoot != null) return Task.FromResult<string?>(sharedRoot);
        // 尝试从注册表查找已有安装路径（仅 Windows）
        if (OperatingSystem.IsWindows())
        {
            try
            {
                string? installPath = FindInstallPathFromRegistry();
                if (!string.IsNullOrEmpty(installPath) && Directory.Exists(installPath) &&
                    IsGamePathCompatible(installPath) && File.Exists(Path.Combine(installPath, Region.GameExecutableName)))
                {
                    SharedStatic.InstanceLogger.LogInformation(
                        "[NteCNGameManager::FindExistingInstallPathAsyncInner] Found install path from registry: {Path}",
                        installPath);
                    return Task.FromResult<string?>(installPath);
                }
            }
            catch (Exception ex)
            {
                SharedStatic.InstanceLogger.LogDebug(ex,
                    "[NteCNGameManager::FindExistingInstallPathAsyncInner] Registry lookup failed");
            }
        }

        return Task.FromResult<string?>(null);
    }

    [SupportedOSPlatform("windows")]
    private string? FindInstallPathFromRegistry()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            Region.GameRegistryKeyName);
        return key?.GetValue("InstallPath") as string;
    }

    protected override async Task<int> InitAsync(CancellationToken token)
    {
        return await InitAsyncInner(false, token).ConfigureAwait(false);
    }

    /// <summary>
    /// 内部初始化方法，可被 Installer 调用以强制刷新。
    /// 从 config.xml 获取游戏版本。
    /// </summary>
    internal async Task<int> InitAsyncInner(bool forceRefresh, CancellationToken token)
    {
        try
        {
            string? root = CurrentGameInstallPath;
            string? selected = NteResourceCatalog.ReadSelection(root, _baseRegion);
            if (!forceRefresh && CurrentRelease != null &&
                string.Equals(selected ?? ActiveProfile?.Id, ActiveProfile?.Id, StringComparison.OrdinalIgnoreCase))
                return 0;

            PreloadRelease = null;
            ApiPreloadGameVersion = GameVersion.Empty;
            var catalog = await RefreshCatalogAsync(token).ConfigureAwait(false);
            string? branch = NteResourceCatalog.ReadBranch(root, _baseRegion);
            if (selected == null && _requestedProfile == null && root == _resolvedPath &&
                (branch == null || branch == BranchName))
                selected = ActiveProfile?.Id;
            if (selected != null) _requestedProfile = null;
            if (branch != null && selected == null && _requestedProfile != null)
                throw new InvalidOperationException("The destination already contains a game installation.");
            var profile = catalog.Resolve(selected ?? _requestedProfile, branch);
            NtePatcherConfig patcher = profile?.Patcher ?? catalog.Default;
            NteRegionConfig active = _baseRegion;
            if (profile != null)
            {
                var scoped = _baseRegion with { ResourceDirectory = profile.Id };
                bool installed = !string.IsNullOrEmpty(root) && File.Exists(Path.Combine(root, scoped.SdkDirectory, "config.xml"))
                    && File.Exists(Path.Combine(root, scoped.SdkDirectory, "ResList.xml"));
                if (installed || (!profile.PreviousGame && branch == null && patcher.BranchName != catalog.Default.BranchName))
                    active = scoped;
                else if (branch != null && branch != patcher.BranchName &&
                    catalog.Profiles.Any(p => p.Id != profile.Id && p.Patcher.BranchName == branch))
                    throw new InvalidDataException("The selected profile does not match the installed resource branch.");
            }
            string xml = await patcher.ReadReleaseConfigAsync(ApiResponseHttpClient, token).ConfigureAwait(false);
            GameVersion version = ParseReleaseVersion(xml);
            if (root != CurrentGameInstallPath) throw new InvalidOperationException("Game path changed during discovery.");
            bool reload = Region != active || _resolvedPath != root || ActiveProfile?.Id != profile?.Id;
            Region = active;
            ActiveProfile = profile;
            _resolvedPath = root;
            if (reload && !string.IsNullOrEmpty(root) && profile != null) LoadConfig();
            if (root != CurrentGameInstallPath) throw new InvalidOperationException("Incompatible game directory.");
            GameResBaseUrls = patcher.ResourceUrls;
            BranchName = patcher.BranchName;
            AppId = patcher.AppId;
            ReleaseConfigXml = xml;
            ApiGameVersion = version;
            PreloadRelease = NtePreloadRelease.Parse(xml, version);
            ApiPreloadGameVersion = PreloadRelease?.Version ?? GameVersion.Empty;
            SharedStatic.InstanceLogger.LogInformation(
                "[NteCNGameManager::InitAsyncInner] Active branch={Branch}, API version={Version}", BranchName, version);
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PreloadRelease = null;
            ApiPreloadGameVersion = GameVersion.Empty;
            ApiGameVersion = GameVersion.Empty;
            SharedStatic.InstanceLogger.LogError(ex, "[NteCNGameManager::InitAsyncInner] Cannot resolve the active official game release");
            return -1;
        }
    }

    internal static GameVersion ParseReleaseVersion(string xml)
    {
        using StringReader input = new(xml);
        using XmlReader reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        XmlDocument document = new() { XmlResolver = null };
        document.Load(reader);
        string? value = document.DocumentElement?["ResVersion"]?.InnerText;
        if (!GameVersion.TryParse(value, out GameVersion version) || version == GameVersion.Empty)
            throw new InvalidDataException("Official config has no valid ResVersion.");
        return version;
    }
}
