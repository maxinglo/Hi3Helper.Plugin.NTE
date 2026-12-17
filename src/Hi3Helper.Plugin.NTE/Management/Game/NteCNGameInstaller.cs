using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Utility;
using Hi3Helper.Plugin.NTE.Management.Config;
using Nte.Login;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Hi3Helper.Plugin.NTE.Management.Api.Media;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices.Marshalling;
using System.Threading;
using System.Threading.Tasks;

namespace Hi3Helper.Plugin.NTE.Management.Game;

[GeneratedComClass]
internal partial class NteGameInstaller(IGameManager gameManager, HttpClient? downloadHttpClient = null)
    : GameInstallerBase(gameManager)
{
    private readonly HttpClient _downloadHttpClient = downloadHttpClient ?? new PluginHttpClientBuilder()
        .SetAllowedDecompression(DecompressionMethods.GZip)
        .AllowCookies()
        .AllowRedirections()
        .AllowUntrustedCert()
        .Create();

    /// <summary>缓存的资源清单</summary>
    private NteResListParser? _cachedResList;
    private NteGameManager.ReleaseIdentity? _manifestRelease;

    private bool HasCurrentManifest()
    {
        if (_cachedResList == null || _manifestRelease == null || GameManager is not NteGameManager manager ||
            manager.CurrentRelease != _manifestRelease) return false;
        string? selected = NteResourceCatalog.ReadSelection(_manifestRelease.Root, manager.BaseRegion);
        return selected == null || selected.Equals(_manifestRelease.Profile, StringComparison.OrdinalIgnoreCase);
    }

    private byte[]? _originalRemoteManifest;
    private byte[]? _selectedManifest;
    private NteResListParser? _installedResList;
    private NtePatchList _releasePatches = new();
    private NtePreloadPlan? _preloadPlan;
    private string? _preloadXml;
    private readonly NteFileVerificationCache _verificationCache = new();
    internal TimeSpan MetadataRequestTimeout { get; set; } = NteLauncherResourceClient.MetadataTimeout;
    internal Action<long, long> ReportPerFileProgress { get; set; } = SharedStaticV1Ext.InvokePerFileProgress;

    internal async Task<NteResListParser> GetIntegrityManifestAsync(CancellationToken token)
    {
        await EnsureActiveManifestAsync(token).ConfigureAwait(false);
        return _cachedResList ?? throw new InvalidOperationException("Cannot load the official resource manifest.");
    }

    private async Task EnsureActiveManifestAsync(CancellationToken token)
    {
        if (!HasCurrentManifest() && await InitGameResourcesAsync(token).ConfigureAwait(false) != 0)
            throw new InvalidOperationException("Cannot resolve the official resource manifest.");
    }

    internal Task RepairFilesAsync(NteIntegrityReport report, InstallProgressDelegate? progress,
        InstallProgressStateDelegate? state, CancellationToken token)
    {
        if (!report.Completed || !HasCurrentManifest() || !ReferenceEquals(report.Source, _cachedResList) ||
            !string.Equals(report.GameRoot, Path.GetFullPath(EnsureAndGetGamePath()), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Repair requires a completed check of the active resource manifest.");
        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
        foreach (NteIntegrityIssue issue in report.Issues)
            paths.Add(ResolveResourcePath(EnsureAndGetGamePath(), issue.Path));
        return RunInstallAsync(progress, state, GameInstallerKind.Update, token, paths, operationHeld: true);
    }

    /// <summary>
    /// 初始化安装器：
    /// 1. 初始化 GameManager 以获取 API 版本
    /// 2. 下载并解密 ResList.bin.zip
    /// 3. 解析资源清单
    /// </summary>
    protected override Task<int> InitAsync(CancellationToken token) =>
        ((NteGameManager)GameManager).TryGetLauncherOnlyPath(out _)
            ? Task.FromResult(0) : InitGameResourcesAsync(token);

    private async Task<int> InitGameResourcesAsync(CancellationToken token)
    {
        _manifestRelease = null;
        _cachedResList = null;
        _preloadPlan = null;
        _preloadXml = null;
        _releasePatches = new();
        SharedStatic.InstanceLogger.LogDebug("[NteCNInstaller::InitAsync] Starting initialization...");

        // 初始化 GameManager
        if (GameManager is not NteGameManager mgr)
            throw new InvalidOperationException("GameManager is not NteCNGameManager");

        int mgrResult = await mgr.InitAsyncInner(true, token).ConfigureAwait(false);
        if (mgrResult != 0)
        {
            SharedStatic.InstanceLogger.LogError("[NteCNInstaller::InitAsync] GameManager init failed: {Result}",
                mgrResult);
            return mgrResult;
        }

        var release = mgr.CurrentRelease ?? throw new InvalidOperationException("Missing active release.");
        GameManager.GetApiGameVersion(out GameVersion apiVer);
        string gameVersion = apiVer.ToString();
        string branchName = mgr.BranchName;

        SharedStatic.InstanceLogger.LogInformation(
            "[NteCNInstaller::InitAsync] API Version={V}, Branch={B}", gameVersion, branchName);

        // 下载 ResList.bin.zip
        var archive = await DownloadManifestArchiveAsync(branchName, gameVersion, token).ConfigureAwait(false);
        byte[] resListXmlBytes = archive.Manifest;
        string? releaseHash = NteOfficialPatcherState.ParseXml(mgr.ReleaseConfigXml!)
            .SelectSingleNode("config/Extra/listHash")?.InnerText;
        if (mgr.ActiveProfile != null || !string.IsNullOrWhiteSpace(releaseHash))
            NtePatchList.ValidateHash(resListXmlBytes, releaseHash);
        _releasePatches = NtePatchList.Parse(archive.Patches, mgr.ReleaseConfigXml);

        // 解析资源清单
        _originalRemoteManifest = resListXmlBytes;
        GameManager.GetGamePath(out string? currentPath);
        _selectedManifest =
            NteOfficialPatcherState.SelectInstalledBaseVersions(resListXmlBytes, currentPath, mgr.Region, mgr.ReleaseConfigXml,
                exclusions: mgr.ResourceCatalog?.Exclusions);
        _cachedResList = NteResListParser.Parse(_selectedManifest);
        if (_cachedResList.Version != gameVersion)
            throw new InvalidDataException("Resource manifest does not match the selected game version.");

        // A local resource list remains usable when only the displayed version marker was rolled back.
        _installedResList = null;
        _cleanupBasis = null;
        GameManager.GetCurrentGameVersion(out GameVersion installedVersion);
        if (!string.IsNullOrEmpty(currentPath) && installedVersion != GameVersion.Empty && installedVersion <= apiVer)
        {
            _installedResList = await NteInstalledManifest
                .LoadAsync(currentPath, mgr.Region, installedVersion, apiVer, token)
                .ConfigureAwait(false);
            if (_installedResList != null && !string.IsNullOrWhiteSpace(releaseHash) &&
                GameVersion.TryParse(_installedResList.Version, out GameVersion basis) && basis < apiVer)
                _cleanupBasis = (Path.GetFullPath(currentPath), _installedResList);
            if (_installedResList == null && installedVersion == apiVer) _installedResList = _cachedResList;
            try
            {
                if (_installedResList == null)
                {
                    NteResListParser previous = NteResListParser.Parse(await DownloadAndDecryptResListAsync(
                        branchName, installedVersion.ToString(), token).ConfigureAwait(false));
                    if (previous.Version == installedVersion.ToString()) _installedResList = previous;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SharedStatic.InstanceLogger.LogWarning(ex,
                    "[NTE Update] No installed-version manifest; planning from metadata without scanning game contents. Use repair for a full integrity check.");
            }

            SharedStatic.InstanceLogger.LogInformation(
                "[NTE Update] Manifest basis={ManifestVersion}, recorded version={RecordedVersion}, release={ReleaseVersion}; no game file checksums read during planning.",
                _installedResList?.Version ?? "unavailable", installedVersion, apiVer);
        }

        SharedStatic.InstanceLogger.LogInformation(
            "[NteCNInstaller::InitAsync] Parsed ResList: {ResCount} resources, {PakCount} paks, " +
            "{BvResCount} base-version resources, {BvPakCount} base-version paks, " +
            "total install size: {Size:F2} GB",
            _cachedResList.Resources.Count,
            _cachedResList.Paks.Count,
            _cachedResList.BaseVersionResources.Count,
            _cachedResList.BaseVersionPaks.Count,
            _cachedResList.GetTotalInstallSize() / 1024.0 / 1024.0 / 1024.0);

        if (release != mgr.CurrentRelease) throw new InvalidOperationException("Resource profile changed during initialization.");
        _manifestRelease = release;
        return 0;
    }

    // 更新下载量只统计传输字节，磁盘预检单独按调度器的峰值和安全余量计算。
    internal const GameInstallerKind UpdateDiskSpace = GameInstallerKind.Update | (GameInstallerKind)0x40000000;

    /// <summary>
    /// 获取下载总量或更新所需的额外磁盘空间。
    /// </summary>
    protected override async Task<long> GetGameSizeAsyncInner(GameInstallerKind gameInstallerKind,
        CancellationToken token)
    {
        if (gameInstallerKind == GameInstallerKind.Preload)
            return await GetPreloadSizeAsync(false, token).ConfigureAwait(false);
        NteGameManager manager = (NteGameManager)GameManager;
        if (manager.TryGetLauncherOnlyPath(out string? launcherOnlyPath))
            return await new NteOfficialLauncherInstaller(_downloadHttpClient)
                .GetRemainingSizeAsync(launcherOnlyPath, manager.Region, token).ConfigureAwait(false);
        await EnsureActiveManifestAsync(token).ConfigureAwait(false);

        if (_cachedResList == null)
            return 0L;

        if (gameInstallerKind == GameInstallerKind.Install)
            return _cachedResList.GetTotalExtractedSize();

        if (gameInstallerKind is GameInstallerKind.Update or UpdateDiskSpace)
        {
            GameManager.GetGamePath(out string? gamePath);
            if (string.IsNullOrEmpty(gamePath))
                return _cachedResList.GetTotalExtractedSize();

            return await Task.Factory.StartNew(() =>
            {
                var plan = BuildUpdateTasks(BuildDownloadTasks(_cachedResList, gamePath, token),
                    gamePath, ((NteGameManager)GameManager).AppId, token);
                if (gameInstallerKind != UpdateDiskSpace) return CalculateTotalBytes(plan);
                long required = NteDownloadSpace.RequiredFreeBytes(plan.Select(NteDownloadSpace.Capture),
                    NteDownloadScheduler.ReserveBytes);
                return PlanObsoleteFiles(gamePath, token).RequiredBeforeCleanup(required);
            }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        }

        return 0L;
    }

    /// <summary>
    /// 获取已下载的文件总大小。
    /// </summary>
    protected override async Task<long> GetGameDownloadedSizeAsyncInner(GameInstallerKind gameInstallerKind,
        CancellationToken token)
    {
        if (gameInstallerKind == GameInstallerKind.Preload)
            return await GetPreloadSizeAsync(true, token).ConfigureAwait(false);
        if (((NteGameManager)GameManager).TryGetLauncherOnlyPath(out _)) return 0L;
        await EnsureActiveManifestAsync(token).ConfigureAwait(false);

        if (_cachedResList == null)
            return 0L;

        GameManager.GetGamePath(out string? gamePath);
        if (string.IsNullOrEmpty(gamePath))
            return 0L;

        return await Task.Factory.StartNew(() =>
        {
            if (gameInstallerKind == GameInstallerKind.Update)
            {
                var plan = BuildUpdateTasks(BuildDownloadTasks(_cachedResList, gamePath, token),
                    gamePath, ((NteGameManager)GameManager).AppId, token);
                return plan.Sum(task => NteDownloadSpace.Capture(task).ResumableBytes);
            }

            return CalculateDownloadedBytes(BuildDownloadTasks(_cachedResList, gamePath, token));
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
    }

    /// <summary>
    /// 开始全新安装。
    /// </summary>
    protected override async Task StartInstallAsyncInner(
        InstallProgressDelegate? progressDelegate,
        InstallProgressStateDelegate? progressStateDelegate,
        CancellationToken token)
    {
        if (await TryInstallMainlandLauncherAsync(progressDelegate, progressStateDelegate, token).ConfigureAwait(false))
            return;
        await EnsureActiveManifestAsync(token).ConfigureAwait(false);

        await RunInstallAsync(progressDelegate, progressStateDelegate, GameInstallerKind.Install, token)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 开始更新，按剩余下载量选择完整资源或官方差分链。
    /// </summary>
    protected override async Task StartUpdateAsyncInner(
        InstallProgressDelegate? progressDelegate,
        InstallProgressStateDelegate? progressStateDelegate,
        CancellationToken token)
    {
        if (await TryInstallMainlandLauncherAsync(progressDelegate, progressStateDelegate, token).ConfigureAwait(false))
            return;
        progressStateDelegate?.Invoke(InstallProgressState.Preparing);
        InstallProgress preparing = new();
        progressDelegate?.Invoke(in preparing);
        SharedStatic.InstanceLogger.LogInformation(
            "[NTE Update] Refreshing release metadata before building the update plan.");
        if (await InitGameResourcesAsync(token).ConfigureAwait(false) != 0)
            throw new InvalidOperationException("Cannot refresh the official game release before updating.");

        await RunInstallAsync(progressDelegate, progressStateDelegate, GameInstallerKind.Update, token)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 下载官方已开放的下个版本资源，保留当前安装与版本状态。
    /// </summary>
    protected override Task StartPreloadAsyncInner(
        InstallProgressDelegate? progressDelegate,
        InstallProgressStateDelegate? progressStateDelegate,
        CancellationToken token)
        => PreloadAsync(progressDelegate, progressStateDelegate, token);

    /// <summary>
    /// 卸载游戏。
    /// </summary>
    protected override async Task UninstallAsyncInner(CancellationToken token)
    {
        GameManager.IsGameInstalled(out bool isInstalled);
        if (!isInstalled)
            return;

        GameManager.GetGamePath(out string? installPath);
        if (string.IsNullOrEmpty(installPath))
            return;

        NteGameManager active = (NteGameManager)GameManager;
        NteSharedInstallationState? shared = NteSharedInstallation.Load(installPath);
        using FileStream sharedOperation = NteGameOperation.Acquire(installPath);
        if (!active.Region.IsOverseas &&
            NteOfficialLauncherInstaller.IsReady(installPath, NteConfigProvider.CN,
                NteRegionDefinition.CN.LauncherDirectoryFor(installPath)) &&
            NteOfficialLauncherInstaller.IsReady(installPath, NteConfigProvider.Bilibili,
                NteRegionDefinition.Bilibili.LauncherDirectoryFor(installPath)))
            throw new IOException("The mainland and Bilibili profiles share this game directory. Uninstalling the entire directory would remove both.");

        if (shared != null)
        {
            NteSharedInstallation.EnsureGamesClosed(installPath);
            if (NteSharedInstallation.HasPendingSwitch(installPath)) throw new IOException("Recover the interrupted server switch before uninstalling.");
        }
        if (shared is { Profiles.Count: > 1 } && GameManager is NteGameManager manager)
        {
            if (shared.ActiveAppId == manager.Region.AppId)
            {
                string remaining = System.Linq.Enumerable.First(shared.Profiles.Keys, id => id != manager.Region.AppId);
                using var client = new PluginHttpClientBuilder().AllowRedirections().Create();
                await new NteRegionSwitchService(client).SwitchAsync(installPath, NteConfigProvider.GetRegion(remaining), null, token, operationHeld: true).ConfigureAwait(false);
            }
            NteSharedInstallation.RemoveProfile(installPath, manager.Region);
            return;
        }
        SharedStatic.InstanceLogger.LogInformation("[NteCNInstaller::UninstallAsyncInner] Uninstalling from: {Path}", installPath);
        string removal = Path.GetFullPath(installPath).TrimEnd(Path.DirectorySeparatorChar);
        if (removal.Equals(Path.GetPathRoot(removal)!.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A drive root cannot be uninstalled as an NTE game directory.");
        await Task.Run(() => Directory.Delete(removal, true), token).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        _downloadHttpClient.Dispose();
        GC.SuppressFinalize(this);
    }

    #region ResList 下载和解密

    /// <summary>
    /// 下载 ResList.bin.zip，解压并解密，返回 XML 字节。
    /// </summary>
    internal async Task<byte[]> DownloadAndDecryptResListAsync(
        string branchName, string gameVersion, CancellationToken token)
        => (await DownloadManifestArchiveAsync(branchName, gameVersion, token).ConfigureAwait(false)).Manifest;

    private async Task<(byte[] Manifest, byte[]? Patches)> DownloadManifestArchiveAsync(
        string branchName, string gameVersion, CancellationToken token)
    {
        Exception? lastException = null;

        // 尝试所有 CDN
        string[] resourceRoots = ((NteGameManager)GameManager).GameResBaseUrls;
        for (int i = 0; i < resourceRoots.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(MetadataRequestTimeout);
            CancellationToken attempt = deadline.Token;
            string url =
                $"{resourceRoots[i].TrimEnd('/')}/{branchName}/Version/Windows/version/{gameVersion}/ResList.bin.zip";

            try
            {
                SharedStatic.InstanceLogger.LogDebug(
                    "[NteCNInstaller::DownloadAndDecryptResListAsync] Downloading ResList from: {Url}", url);

                using HttpResponseMessage response = await _downloadHttpClient
                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, attempt)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                await using Stream zipStream = await response.Content.ReadAsStreamAsync(attempt)
                    .ConfigureAwait(false);

                // ZipArchive synchronously reads non-seekable inputs. Buffer this small metadata archive
                // asynchronously so a stalled response body observes the endpoint deadline and user cancellation.
                using MemoryStream zipBuffer = new();
                await zipStream.CopyToAsync(zipBuffer, attempt).ConfigureAwait(false);
                zipBuffer.Position = 0;
                using ZipArchive archive = new(zipBuffer, ZipArchiveMode.Read, leaveOpen: false);

                ZipArchiveEntry? resListEntry = null;
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (entry.FullName.EndsWith("ResList.bin", StringComparison.OrdinalIgnoreCase))
                    {
                        resListEntry = entry;
                        break;
                    }
                }

                if (resListEntry == null)
                    throw new InvalidDataException("ResList.bin not found in zip archive");

                // 读取加密数据
                await using Stream entryStream = resListEntry.Open();
                byte[] encryptedData = await ReadAllBytesAsync(entryStream, attempt).ConfigureAwait(false);

                // 解密
                byte[] decryptedXml =
                    NteResListDecryptor.Decrypt(encryptedData.AsSpan(), ((NteGameManager)GameManager).AppId);

                SharedStatic.InstanceLogger.LogInformation(
                    "[NteCNInstaller::DownloadAndDecryptResListAsync] Successfully decrypted ResList: {Size} bytes",
                    decryptedXml.Length);

                byte[]? patches = null;
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (!entry.FullName.Equals("lastdiff.bin", StringComparison.OrdinalIgnoreCase)) continue;
                    await using Stream diffStream = entry.Open();
                    byte[] bytes = await ReadAllBytesAsync(diffStream, attempt).ConfigureAwait(false);
                    patches = NteResListDecryptor.Decrypt(bytes.AsSpan(), ((NteGameManager)GameManager).AppId);
                    break;
                }

                return (decryptedXml, patches);
            }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
            {
                lastException = new TimeoutException($"Official resource manifest request timed out: {url}", ex);
                SharedStatic.InstanceLogger.LogWarning(
                    "[NteCNInstaller::DownloadAndDecryptResListAsync] CDN {Index} timed out; trying the next endpoint",
                    i);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SharedStatic.InstanceLogger.LogWarning(ex,
                    "[NteCNInstaller::DownloadAndDecryptResListAsync] CDN {Index} failed: {Msg}", i, ex.Message);
                lastException = ex;
            }
        }

        throw lastException ?? new HttpRequestException("Failed to download ResList from all CDNs");
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream, CancellationToken token)
    {
        using MemoryStream ms = new();
        byte[] buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
        {
            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    #endregion
}
