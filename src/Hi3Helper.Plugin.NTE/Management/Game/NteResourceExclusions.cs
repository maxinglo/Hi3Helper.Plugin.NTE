using Hi3Helper.Plugin.NTE.Management.Config;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Xml;

namespace Hi3Helper.Plugin.NTE.Management.Game;

internal sealed class NteResourceExclusions
{
    private readonly Dictionary<string, string[]> _rules = new(StringComparer.OrdinalIgnoreCase);

    internal static NteResourceExclusions Parse(string text, string executable)
    {
        var result = new NteResourceExclusions();
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string section = "";
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            int split = line.IndexOf('=');
            if (line.StartsWith('[') && line.EndsWith(']')) section = line[1..^1];
            else if (split > 0)
                values[section + "/" + line[..split].Trim()] = line[(split + 1)..].Trim();
        }
        if (!values.TryGetValue("Game/ResourceTags", out var groups) ||
            values.GetValueOrDefault("Game/ResourceTagsAction") != "1") return result;
        string prefix = executable.Replace('\\', '/').Split('/')[0];
        foreach (string group in groups.Split(';', StringSplitOptions.TrimEntries))
        {
            string[] pair = group.Split(':', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || pair[1].Length == 0 ||
                !values.TryGetValue(pair[0] + "/ignoreList", out var patterns)) continue;
            result._rules[pair[1]] = patterns.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => p.Replace('\\', '/')).Select(p => p.StartsWith('/') ? prefix + p : p).ToArray();
        }
        return result;
    }

    internal void Apply(XmlElement root, string? gameRoot, NteRegionConfig region)
    {
        if (_rules.Count == 0) return;
        var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(gameRoot))
        {
            string previous = NteInstalledManifest.PathFor(gameRoot, region);
            if (!File.Exists(previous)) previous = Path.Combine(gameRoot, region.SdkDirectory, "ResList.xml");
            if (File.Exists(previous))
                retained.UnionWith(NteRegionSwitchManifest.Read(
                    NteResListDecryptor.Decrypt(File.ReadAllBytes(previous), region.AppId)).Keys);
        }
        foreach (XmlElement group in root.SelectNodes("BaseVersion")!)
        {
            if (!_rules.TryGetValue(group.GetAttribute("tag"), out var patterns)) continue;
            foreach (XmlElement file in group.SelectNodes(".//Res[@filename] | .//Entry[@name]")!)
            {
                string path = file.GetAttribute(file.Name == "Res" ? "filename" : "name").Replace('\\', '/');
                if (!retained.Contains(path) && patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, path)))
                    file.ParentNode!.RemoveChild(file);
            }
            foreach (XmlElement empty in group.SelectNodes(".//Pak[not(Entry)]")!)
                empty.ParentNode!.RemoveChild(empty);
        }
    }
}
