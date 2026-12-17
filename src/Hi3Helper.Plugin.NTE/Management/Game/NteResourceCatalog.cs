using Hi3Helper.Plugin.NTE.Management.Config;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Hi3Helper.Plugin.NTE.Management.Game;

internal sealed record NteResourceProfile(string Id, IReadOnlyDictionary<string, string> Names,
    int? OsType, bool PreviousGame, NtePatcherConfig Patcher);

// 各区服从官方启动器清单发现资源等级，按等级标识跟随分支更新，不固定名称、版本或等级数量。
internal sealed record NteResourceCatalog(NtePatcherConfig Default, IReadOnlyList<NteResourceProfile> Profiles)
{
    internal string? Checksum { get; init; }
    internal string? RulesChecksum { get; init; }
    internal NteResourceExclusions? Exclusions { get; init; }

    internal static NteResourceCatalog Parse(NtePatcherConfig fallback, string? json)
    {
        if (json == null) return new(fallback, []);
        using JsonDocument doc = JsonDocument.Parse(json);
        List<NteResourceProfile> profiles = [];
        HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement item in doc.RootElement.EnumerateArray())
        {
            string id = item.GetProperty("abbr").GetString() ?? "";
            if (!Nte.Login.NteRegionDefinition.ValidResourceProfile(id) || !ids.Add(id))
                throw new InvalidDataException("Invalid or duplicate resource profile.");
            Dictionary<string, string> names = new(StringComparer.OrdinalIgnoreCase);
            if (item.TryGetProperty("displayName", out var display))
                foreach (var name in display.EnumerateObject())
                    names[name.Name] = name.Value.GetString() ?? id;
            profiles.Add(new(id, names,
                item.TryGetProperty("osType", out var os) ? os.GetInt32() : null,
                item.TryGetProperty("previousGame", out var legacy) && legacy.GetBoolean(),
                NtePatcherConfig.Parse(item.GetProperty("resConfig").GetRawText(), fallback.AppId)));
        }
        if (profiles.Count == 0) throw new InvalidDataException("Empty official resource catalog.");
        return new(fallback, profiles);
    }

    internal NteResourceProfile? Resolve(string? requested, string? installedBranch)
    {
        if (!string.IsNullOrEmpty(requested))
            return Profiles.FirstOrDefault(p => p.Id.Equals(requested, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException("The selected resource profile is unavailable: " + requested);
        if (Profiles.Count == 0) return null;
        return Profiles.FirstOrDefault(p => p.Patcher.BranchName == installedBranch)
            ?? Profiles.FirstOrDefault(p => p.Patcher.BranchName == Default.BranchName)
            ?? Profiles.SingleOrDefault(p => p.PreviousGame)
            ?? (Profiles.Count == 1 ? Profiles[0] : throw new InvalidDataException("Ambiguous default resource profile."));
    }

    internal static string? ReadSelection(string? root, NteRegionConfig region)
        => Nte.Login.NteRegionDefinition.ReadResourceProfile(root, string.IsNullOrEmpty(root) ? region.LauncherDirectoryName : region.ProfileLayout(root).LauncherDirectoryName, region.AppId);

    internal static string? ReadBranch(string? root, NteRegionConfig region)
    {
        if (string.IsNullOrEmpty(root)) return null;
        string path = Path.Combine(root, region.ProfileLayout(root).SdkDirectory, "config.xml");
        return File.Exists(path) ? NteOfficialPatcherState.ParseXml(File.ReadAllText(path))
            .DocumentElement?["LocalBranch"]?.InnerText.Trim() : null;
    }
}
