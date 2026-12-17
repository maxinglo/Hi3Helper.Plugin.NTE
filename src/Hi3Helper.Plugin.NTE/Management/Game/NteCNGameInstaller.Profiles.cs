using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Utility;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hi3Helper.Plugin.NTE.Management.Game;

internal sealed record NteProfilePlan(string Id, string Version, long InstalledBytes, long DownloadBytes, long RequiredFreeBytes);

internal partial class NteGameInstaller
{
    private NteStoredProfile? _profileSource;

    internal NteProfilePlan InspectInstalledProfile(string id)
    {
        string root = EnsureAndGetGamePath();
        using var operation = NteGameOperation.Acquire(root);
        var region = ((NteGameManager)GameManager).BaseRegion;
        var store = new NteProfileStorage(root, region);
        string? active = NteResourceCatalog.ReadSelection(root, region);
        var stored = store.Read(id.Equals(active, StringComparison.OrdinalIgnoreCase) ? root : store.Slot(id), id);
        return new(id, stored.Version, stored.Size, 0, 0);
    }

    internal async Task<NteProfilePlan> PrepareProfileAsync(string id, bool download, InstallProgressDelegate? progress,
        InstallProgressStateDelegate? state, CancellationToken token)
    {
        string root = EnsureAndGetGamePath();
        using var operation = NteGameOperation.Acquire(root);
        var manager = (NteGameManager)GameManager;
        var store = new NteProfileStorage(root, manager.BaseRegion);
        if (download) store.EnsureIdle();
        var catalog = await manager.RefreshCatalogAsync(token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Missing resource profile.", nameof(id));
        var target = catalog.Resolve(id, null) ?? throw new InvalidOperationException("No resource profiles.");
        string current = NteResourceCatalog.ReadSelection(root, manager.BaseRegion)
            ?? throw new InvalidDataException("Cannot identify the active resource profile.");
        if (current.Equals(target.Id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Use the normal updater for the active profile.");

        string slot = store.Slot(target.Id);
        if (NteResourceCatalog.ReadSelection(slot, manager.BaseRegion) is { } stagedId &&
            !stagedId.Equals(target.Id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected resource profile in the staging directory.");
        var source = store.Read(root, current);
        var stagedManager = new NteGameManager(_downloadHttpClient, manager.BaseRegion.ProfileLayout(root));
        stagedManager.SetGamePath(slot);
        if (NteResourceCatalog.ReadSelection(slot, manager.BaseRegion) == null)
            await stagedManager.SelectInstallProfileAsync(target.Id, token).ConfigureAwait(false);
        else stagedManager.LoadConfig();

        // The parent owns the shared HTTP client and the lock for both installation roots.
        var staged = new NteGameInstaller(stagedManager, _downloadHttpClient)
        {
            _profileSource = source, ReportPerFileProgress = ReportPerFileProgress
        };
        if (await staged.InitAsync(token).ConfigureAwait(false) != 0 || stagedManager.ActiveProfile?.Id != target.Id ||
            staged._cachedResList == null || staged._selectedManifest == null)
            throw new InvalidOperationException("Cannot resolve the requested resource profile.");
        foreach (var file in NteRegionSwitchManifest.Read(staged._selectedManifest).Values)
            _ = NteSharedInstallation.ManagedPath(slot, file.Path);
        string pending = NteSharedInstallation.ManagedPath(slot, NteProfileStorage.ProgressFile);
        var files = BuildDownloadTasks(staged._cachedResList, slot, token);
        if (File.Exists(pending))
        {
            var completed = File.ReadLines(pending).ToHashSet(StringComparer.Ordinal);
            foreach (var file in files)
                if (File.Exists(file.OutputPath) && completed.Contains(NteProfileStorage.CompletionStamp(file)))
                    staged._verificationCache.RememberVerified(file.OutputPath, file.TotalSize, file.ExpectedMd5);
        }
        var space = staged.BuildUpdateTasks(files, slot, stagedManager.AppId, token)
            .Select(NteDownloadSpace.Capture).ToArray();
        long network = space.Sum(s => s.NetworkBytes);
        long disk = NteDownloadSpace.RequiredFreeBytes(space, NteDownloadScheduler.ReserveBytes);
        var plan = new NteProfilePlan(target.Id, staged._cachedResList.Version, staged._cachedResList.GetTotalExtractedSize(),
            network, disk);
        if (download)
        {
            store.EnsureIdle();
            Directory.CreateDirectory(Path.GetDirectoryName(pending)!);
            await staged.RunInstallAsync(progress, state, GameInstallerKind.Update, token, operationHeld: true)
                .ConfigureAwait(false);
            store.Record(store.Read(slot, target.Id, recording: true));
            File.Delete(pending);
        }
        return plan;
    }

    internal void RecoverProfileSwitch()
    {
        string root = EnsureAndGetGamePath();
        using var operation = NteGameOperation.Acquire(root, recoveringProfile: true);
        var manager = (NteGameManager)GameManager;
        var store = new NteProfileStorage(root, manager.BaseRegion);
        store.EnsureIdle();
        store.Recover();
        manager.ReloadProfile();
    }

    internal void SwitchProfile(string id, CancellationToken token)
    {
        string root = EnsureAndGetGamePath();
        using var operation = NteGameOperation.Acquire(root);
        var manager = (NteGameManager)GameManager;
        var store = new NteProfileStorage(root, manager.BaseRegion);
        string current = NteResourceCatalog.ReadSelection(root, manager.BaseRegion)
            ?? throw new InvalidDataException("Unknown installed resource profile.");
        if (id.Equals(current, StringComparison.OrdinalIgnoreCase)) return;
        store.Activate(store.Read(root, current), store.Read(store.Slot(id), id), token);
        manager.ReloadProfile();
    }

    internal long RemoveProfile(string id, string? switchTo, CancellationToken token)
    {
        string root = EnsureAndGetGamePath();
        using var operation = NteGameOperation.Acquire(root);
        var manager = (NteGameManager)GameManager;
        var store = new NteProfileStorage(root, manager.BaseRegion);
        store.EnsureIdle();
        string current = NteResourceCatalog.ReadSelection(root, manager.BaseRegion)
            ?? throw new InvalidDataException("Unknown active resource profile.");
        if (current.Equals(id, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(switchTo) || switchTo.Equals(id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Select another installed profile before removing the active one.");
            store.Activate(store.Read(root, current), store.Read(store.Slot(switchTo), switchTo), token);
            manager.ReloadProfile();
        }
        return store.RemoveInactive(id, token);
    }
}
