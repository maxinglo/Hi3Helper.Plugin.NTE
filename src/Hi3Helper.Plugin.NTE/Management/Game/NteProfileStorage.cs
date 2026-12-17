using Hi3Helper.Plugin.NTE.Management.Config;
using Nte.Login;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Hi3Helper.Plugin.NTE.Management.Game;

internal sealed record NteStoredProfile(string Root, string Id, string Version,
    Dictionary<string, NteSwitchResource> Files, string[] Metadata)
{
    internal IEnumerable<string> Paths => Files.Keys.Concat(Metadata);
    internal long Size => Files.Values.Sum(file => file.Size);
}

internal sealed record NteProfileJournal(string AppId, string Launcher, string From, string To,
    string[] Outgoing, string[] Incoming);

internal sealed record NteProfileReceipt(string Id, string AppId, Dictionary<string, NteVerifiedResource> Files);

[JsonSerializable(typeof(NteProfileReceipt))]
[JsonSerializable(typeof(NteProfileJournal))]
internal partial class NteProfileJson : JsonSerializerContext;

// 切换等级时保留原有资源；单独删除只处理已停用等级的清单文件，不清理个人数据和共用缓存。
internal sealed class NteProfileStorage(string root, NteRegionConfig baseRegion)
{
    private NteRegionConfig? _layout;
    private NteRegionConfig Region => _layout ??= baseRegion.ProfileLayout(root);
    internal const string Journal = ".collapse-nte/resource-switch.json";
    internal const string ProgressFile = ".collapse-nte/profile-progress";
    internal static string CompletionStamp(NteGameInstaller.DownloadTask file)
    {
        var info = new FileInfo(file.OutputPath);
        return $"{file.ExpectedMd5}:{info.Length}:{info.CreationTimeUtc.Ticks}:{info.LastWriteTimeUtc.Ticks}:{info.FullName}";
    }

    private const string Receipt = ".collapse-nte/parked.json";
    private const string Marker = ".collapse_nte_config";
    private string JournalPath => PathAt(root, Journal);
    private static string PathAt(string folder, string relative) => NteSharedInstallation.ManagedPath(folder, relative);

    internal string Slot(string id)
    {
        if (!NteRegionDefinition.ValidResourceProfile(id) || !NteRegionDefinition.IsSupportedAppId(Region.AppId))
            throw new InvalidDataException("Invalid resource profile identity.");
        return PathAt(root, $".collapse-nte/profiles/{Region.AppId}/{id}");
    }

    internal void EnsureIdle()
    {
        NteOfficialPatcherState.EnsureOfficialLauncherClosed(root, Region);
        NteSharedInstallation.EnsureGamesClosed(root);
        if (NteSharedInstallation.HasPendingSwitch(root) || NteSharedInstallation.Load(root) != null)
            throw new IOException("Resource switching cannot modify a shared server installation.");
        var installed = NteConfigProvider.DetectInstalledRegion(root);
        if (installed != null && installed.AppId != Region.AppId)
            throw new InvalidDataException("Different installed region.");
    }

    internal void Record(NteStoredProfile profile)
    {
        string folder = Slot(profile.Id);
        string marker = PathAt(folder, Marker);
        if (NteResourceCatalog.ReadSelection(folder, Region) == null)
        {
            string old = File.Exists(marker) ? File.ReadAllText(marker) :
                $"GameVersion={profile.Version}\nAppId={Region.AppId}\n";
            NteSharedInstallation.WriteAtomic(marker,
                Encoding.UTF8.GetBytes(old.TrimEnd() + $"\nResourceProfile={profile.Id}\n"));
        }
        var stamps = profile.Files.Values.ToDictionary(file => file.Path, file =>
            NteSharedInstallation.Stamp(PathAt(folder, file.Path), file.Size, file.Md5));
        var receipt = new NteProfileReceipt(profile.Id, Region.AppId, stamps);
        NteSharedInstallation.WriteAtomic(PathAt(folder, Receipt),
            JsonSerializer.SerializeToUtf8Bytes(receipt, NteProfileJson.Default.NteProfileReceipt));
    }

    internal NteStoredProfile Read(string folder, string id, bool deleting = false, bool recording = false)
    {
        _ = Slot(id);
        string? selected = NteResourceCatalog.ReadSelection(folder, Region);
        if (!id.Equals(selected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Profile marker does not match the requested installation.");
        if (folder != root && !recording && File.Exists(PathAt(folder, ProgressFile)))
            throw new IOException("Finish the interrupted profile download before activation or removal.");
        var scoped = Region with { ResourceDirectory = id };
        string scopedConfig = scoped.SdkDirectory + "/config.xml";
        var layout = File.Exists(PathAt(folder, scopedConfig)) ? scoped : Region;
        string config = layout.SdkDirectory + "/config.xml", list = layout.SdkDirectory + "/ResList.xml";
        string configPath = PathAt(folder, config), listPath = PathAt(folder, list);
        if (!File.Exists(configPath) || !File.Exists(listPath))
            throw new InvalidDataException("Missing installed SDK state.");
        string version = NteGameManager.ParseReleaseVersion(File.ReadAllText(configPath)).ToString();
        string pluginList = NteInstalledManifest.PathFor(folder, layout);
        List<string> metadata = [config, list];
        if (File.Exists(PathAt(folder, Marker))) metadata.Add(Marker);
        if (File.Exists(pluginList)) metadata.Add(Path.GetRelativePath(folder, pluginList).Replace('\\', '/'));
        byte[] bytes = NteResListDecryptor.Decrypt(File.ReadAllBytes(File.Exists(pluginList) ? pluginList : listPath), Region.AppId);
        var files = NteRegionSwitchManifest.Read(bytes);
        if (files.Count == 0 || NteResListParser.Parse(bytes).Version != version)
            throw new InvalidDataException("Missing or stale installed profile manifest.");
        NteProfileReceipt? receipt = null;
        if (folder != root && !recording)
        {
            receipt = JsonSerializer.Deserialize(File.ReadAllBytes(PathAt(folder, Receipt)),
                NteProfileJson.Default.NteProfileReceipt);
            if (receipt == null || receipt.AppId != Region.AppId || receipt.Files.Count != files.Count ||
                !id.Equals(receipt.Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid parked profile receipt.");
        }
        foreach (var file in files.Values)
        {
            Validate(file.Path, id);
            FileInfo info = new(PathAt(folder, file.Path));
            if (!info.Exists && deleting) continue;
            if (receipt != null && (!receipt.Files.TryGetValue(file.Path, out var stamp) ||
                stamp.Size != file.Size || stamp.Md5 != file.Md5 || stamp.Written != info.LastWriteTimeUtc.Ticks ||
                stamp.Created != info.CreationTimeUtc.Ticks))
                throw new IOException("Parked resource changed outside Collapse: " + file.Path);
            if (!info.Exists || info.Length != file.Size)
                throw new IOException("Incomplete or modified resource profile: " + file.Path);
        }
        return new(folder, id, version, files, [.. metadata]);
    }

    private void SetCategory(string from, string to)
    {
        string path = PathAt(root, Region.LauncherDirectoryName + "/UserData/Config/Config.ini");
        if (!File.Exists(path)) return;
        // Pass through unrelated INI bytes, including legacy code pages and line endings.
        string text = Encoding.Latin1.GetString(File.ReadAllBytes(path));
        if (text.Contains('\0')) throw new InvalidDataException("Unsupported launcher INI encoding.");
        string[] lines = text.Split('\n');
        bool section = false;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (i == 0 && line.StartsWith("\u00ef\u00bb\u00bf", StringComparison.Ordinal)) line = line[3..];
            if (line.StartsWith('[')) section = line.Equals("[MulClient]", StringComparison.OrdinalIgnoreCase);
            int eq = lines[i].IndexOf('=');
            if (!section || eq <= 0 || !lines[i][..eq].Trim().Equals("Category", StringComparison.OrdinalIgnoreCase)) continue;
            string current = lines[i][(eq + 1)..].Trim();
            if (current.Equals(to, StringComparison.OrdinalIgnoreCase)) return;
            if (!current.Equals(from, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Official profile changed during the operation.");
            lines[i] = lines[i][..(eq + 1)] + to + (lines[i].EndsWith('\r') ? "\r" : "");
            NteSharedInstallation.WriteAtomic(path, Encoding.Latin1.GetBytes(string.Join('\n', lines)));
            return;
        }
    }

    private static void Move(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Move(source, destination);
    }

    internal void Activate(NteStoredProfile active, NteStoredProfile target, CancellationToken token)
    {
        EnsureIdle();
        string oldSlot = Slot(active.Id), nextSlot = Slot(target.Id);
        if (oldSlot.Equals(nextSlot, StringComparison.OrdinalIgnoreCase) || active.Root != root || target.Root != nextSlot)
            throw new InvalidOperationException("Invalid profile switch roots.");
        var journal = new NteProfileJournal(Region.AppId, Region.LauncherDirectoryName, active.Id, target.Id,
            active.Paths.ToArray(), target.Paths.ToArray());
        if (File.Exists(JournalPath)) throw new IOException("Pending resource switch.");
        foreach (string path in journal.Outgoing) Validate(path, active.Id);
        foreach (string path in journal.Incoming) Validate(path, target.Id);
        var outgoing = new HashSet<string>(journal.Outgoing, StringComparer.OrdinalIgnoreCase);
        foreach (string path in journal.Outgoing)
            if (File.Exists(PathAt(oldSlot, path))) throw new IOException("Profile backup already exists: " + path);
        foreach (string path in journal.Incoming)
            if (!outgoing.Contains(path) && File.Exists(PathAt(root, path)))
                throw new IOException("Unmanaged file would be replaced: " + path);
        token.ThrowIfCancellationRequested();
        NteSharedInstallation.WriteAtomic(JournalPath, JsonSerializer.SerializeToUtf8Bytes(journal, NteProfileJson.Default.NteProfileJournal));
        try
        {
            foreach (string path in journal.Outgoing)
            {
                token.ThrowIfCancellationRequested();
                Move(PathAt(root, path), PathAt(oldSlot, path));
            }
            foreach (string path in journal.Incoming)
            {
                token.ThrowIfCancellationRequested();
                Move(PathAt(nextSlot, path), PathAt(root, path));
            }
            token.ThrowIfCancellationRequested();
            Record(active);
            SetCategory(active.Id, target.Id);
            File.Delete(JournalPath);
        }
        catch
        {
            Recover();
            throw;
        }
    }

    internal void Recover()
    {
        if (!File.Exists(JournalPath)) return;
        var journal = JsonSerializer.Deserialize(File.ReadAllBytes(JournalPath), NteProfileJson.Default.NteProfileJournal)
            ?? throw new InvalidDataException("Empty resource switch journal.");
        if (journal.AppId != Region.AppId || journal.Launcher != Region.LauncherDirectoryName ||
            journal.From.Equals(journal.To, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Wrong resource switch journal.");
        string next = Slot(journal.To), old = Slot(journal.From);
        foreach (string path in journal.Incoming.Reverse())
        {
            Validate(path, journal.To);
            if (!File.Exists(PathAt(next, path))) Move(PathAt(root, path), PathAt(next, path));
        }
        foreach (string path in journal.Outgoing.Reverse())
        {
            Validate(path, journal.From);
            if (File.Exists(PathAt(old, path))) Move(PathAt(old, path), PathAt(root, path));
        }
        SetCategory(journal.To, journal.From);
        File.Delete(JournalPath);
    }

    internal long RemoveInactive(string id, CancellationToken token)
    {
        EnsureIdle();
        string active = NteResourceCatalog.ReadSelection(root, Region)
            ?? throw new InvalidDataException("Unknown active profile.");
        if (active.Equals(id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Cannot delete the active profile.");
        string slot = Slot(id);
        var stored = Read(slot, id, deleting: true);
        token.ThrowIfCancellationRequested();
        long removed = 0;
        foreach (var file in stored.Files.Values)
        {
            token.ThrowIfCancellationRequested();
            Validate(file.Path, id);
            string path = PathAt(slot, file.Path);
            if (!File.Exists(path)) continue;
            if (new FileInfo(path).Length != file.Size) throw new IOException("Resource changed during removal.");
            File.Delete(path);
            removed += file.Size;
        }
        foreach (string path in stored.Metadata)
            File.Delete(PathAt(slot, path));
        File.Delete(PathAt(slot, Receipt));
        return removed;
    }

    private void Validate(string path, string id)
    {
        if (path.Split('/', '\\').Any(part => part is "" or "." or ".." || part.EndsWith(' ') || part.EndsWith('.')))
            throw new InvalidDataException("Invalid profile path.");
        if (path == Marker || path.StartsWith("Client/", StringComparison.OrdinalIgnoreCase)) return;
        foreach (var layout in new[] { Region, Region with { ResourceDirectory = id } })
            if (path == layout.SdkDirectory + "/config.xml" || path == layout.SdkDirectory + "/ResList.xml" ||
                PathAt(root, path) == NteInstalledManifest.PathFor(root, layout)) return;
        throw new InvalidDataException("Unexpected resource profile path.");
    }
}
