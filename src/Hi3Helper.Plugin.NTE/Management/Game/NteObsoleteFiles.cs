using Hi3Helper.Plugin.Core;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Hi3Helper.Plugin.NTE.Management.Game;

internal partial class NteGameInstaller
{
    private (string Root, NteResListParser Manifest)? _cleanupBasis;

    private NteObsoleteFiles PlanObsoleteFiles(string root, CancellationToken token)
    {
        if (_cleanupBasis is not { } old || _originalRemoteManifest == null ||
            !string.Equals(old.Root, Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
            return NteObsoleteFiles.Empty(root);

        // 正式更新只回收旧清单独有的资源。保护所有目标分组、差量源文件和断点缓存。
        return NteObsoleteFiles.Plan(root, old.Manifest, NteResListParser.Parse(_originalRemoteManifest), token);
    }
}

internal sealed class NteObsoleteFiles
{
    private sealed record Candidate(string Relative, long Bytes, long Written, long Created);

    private readonly string root;
    private readonly List<Candidate> files;

    private NteObsoleteFiles(string root, List<Candidate> files)
    {
        this.root = root;
        this.files = files;
    }

    internal static NteObsoleteFiles Empty(string root) => new(root, []);

    internal static NteObsoleteFiles Plan(string root, NteResListParser installed, NteResListParser target,
        CancellationToken token)
    {
        if (NteSharedInstallation.HasPendingSwitch(root) || NteSharedInstallation.Load(root) != null)
            return Empty(root);

        // A delta reads the installed target path or a content-addressed cache entry.
        // Compare against the full manifest, never the filtered list of unfinished jobs.
        var keep = NteGameInstaller.BuildDownloadTasks(target, root, token)
            .Select(t => t.OutputPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (keep.Count == 0) return Empty(root);

        List<Candidate> files = [];
        foreach (var old in NteGameInstaller.BuildDownloadTasks(installed, root, token))
        {
            token.ThrowIfCancellationRequested();
            if (!keep.Add(old.OutputPath) || old.TotalSize <= 0 || !NtePatchList.IsMd5(old.ExpectedMd5)) continue;
            string relative = Path.GetRelativePath(root, old.OutputPath);
            if (!IsManagedResource(relative)) continue;
            try
            {
                FileInfo info = new(NteSharedInstallation.ManagedPath(root, relative));
                if (info.Exists && info.Length == old.TotalSize &&
                    (info.Attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == 0)
                    files.Add(new(relative, info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                SharedStatic.InstanceLogger?.LogWarning(ex, "[NTE Update] Skipping obsolete candidate {Path}", relative);
            }
        }
        files.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        return new(root, files);
    }

    private static bool IsManagedResource(string relative)
    {
        string path = relative.Replace('\\', '/');
        const string content = "Client/WindowsNoEditor/HT/Content/";
        if (!path.StartsWith(content, StringComparison.OrdinalIgnoreCase) || path.Contains(':')) return false;
        string name = path[content.Length..];
        if (name.StartsWith("Movies/", StringComparison.OrdinalIgnoreCase))
            return name.EndsWith(".usm", StringComparison.OrdinalIgnoreCase);
        return Path.GetDirectoryName(name)?.ToUpperInvariant() is "PAKS" or "PATCHPAKS" or "TAGPATCHPAKS" &&
               Path.GetFileName(name).StartsWith("pakchunk", StringComparison.OrdinalIgnoreCase) &&
               Path.GetExtension(name).ToUpperInvariant() is ".PAK" or ".UCAS" or ".UTOC" or ".SIG";
    }

    internal long RequiredBeforeCleanup(long required) => Math.Max(0, required - files.Sum(file => file.Bytes));

    internal void MakeRoom(long required, Func<long> freeSpace, CancellationToken token)
    {
        if (files.Count == 0 || freeSpace() < RequiredBeforeCleanup(required)) return;
        foreach (Candidate file in files)
        {
            if (freeSpace() >= required) break;
            TryRemove(file, token);
        }
    }

    internal void Finish(CancellationToken token)
    {
        foreach (Candidate file in files) TryRemove(file, token);
    }

    private void TryRemove(Candidate file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            FileInfo info = new(NteSharedInstallation.ManagedPath(root, file.Relative));
            if (!info.Exists || info.Length != file.Bytes || info.LastWriteTimeUtc.Ticks != file.Written ||
                info.CreationTimeUtc.Ticks != file.Created) return;
            info.Delete();
            SharedStatic.InstanceLogger?.LogInformation("[NTE Update] Removed obsolete {Path} ({Bytes} bytes)",
                file.Relative, file.Bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            SharedStatic.InstanceLogger?.LogWarning(ex, "[NTE Update] Could not remove obsolete {Path}", file.Relative);
        }
    }
}
