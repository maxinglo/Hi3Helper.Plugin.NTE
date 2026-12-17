using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml;
using Hi3Helper.Plugin.NTE.Management.Config;
using Hi3Helper.Plugin.Core;
using Microsoft.Extensions.Logging;

namespace Hi3Helper.Plugin.NTE.Management.Game;

/// <summary>Persist the official SDK state only after the selected game resources have been verified.</summary>
internal static class NteOfficialPatcherState
{
    private static readonly byte[] RemoteKey = "20991231@patcher"u8.ToArray();
    private static readonly byte[] RemoteIv = "2099123123590000"u8.ToArray();

    internal static XmlDocument ParseXml(string xml)
    {
        if (xml.StartsWith('\uFEFF')) xml = xml[1..];
        using StringReader text = new(xml);
        using XmlReader reader = XmlReader.Create(text,
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        XmlDocument doc = new() { XmlResolver = null };
        doc.Load(reader);
        return doc;
    }

    // 预下载、正式更新和完整性修复按目标版本的分组选择资源，不固定组名，也不复制旧组的文件清单。
    internal static byte[] SelectInstalledBaseVersions(byte[] remoteManifest, string? gameRoot,
        NteRegionConfig? region = null, string? releaseXml = null, string? installedManifest = null,
        NteResourceExclusions? exclusions = null)
    {
        XmlDocument remote = ParseXml(Encoding.UTF8.GetString(remoteManifest));
        XmlElement root = remote.DocumentElement ?? throw new InvalidDataException("Missing resource manifest.");
        if (root.Name != "ResList") throw new InvalidDataException("Invalid remote resource manifest.");

        HashSet<string> tags = new(StringComparer.OrdinalIgnoreCase);
        if (releaseXml != null)
        {
            XmlDocument release = ParseXml(releaseXml);
            // The SDK spells this element BaseVerson in the release configuration.
            foreach (XmlElement entry in release.SelectNodes("/config/BaseVerson/Res | /config/BaseVersion/Res")!)
            {
                string tag = entry.GetAttribute("Tag").Trim();
                if (tag.Length == 0) tag = entry.GetAttribute("tag").Trim();
                if (tag.Length > 0) tags.Add(tag);
            }
        }

        if (tags.Count == 0)
        {
            if (installedManifest != null) AddInstalledTags(ParseXml(installedManifest), tags);
            else if (gameRoot != null) ReadInstalledTags(gameRoot, region ?? NteConfigProvider.CN, tags);
        }

        foreach (XmlElement group in root.SelectNodes("BaseVersion")!)
            if (!tags.Contains(group.GetAttribute("tag").Trim()))
                root.RemoveChild(group);

        if (region != null) exclusions?.Apply(root, gameRoot, region);
        return Encoding.UTF8.GetBytes(remote.OuterXml);
    }

    private static void AddInstalledTags(XmlDocument installed, HashSet<string> tags)
    {
        if (installed.DocumentElement?.Name != "ResList")
            throw new InvalidDataException("Invalid installed manifest.");
        foreach (XmlElement node in installed.DocumentElement.SelectNodes("BaseVersion")!)
        {
            string tag = node.GetAttribute("tag").Trim();
            if (tag.Length > 0) tags.Add(tag);
        }
    }

    private static void ReadInstalledTags(string gameRoot, NteRegionConfig region, HashSet<string> tags)
    {
        foreach (string localPath in region.PatcherDirectoriesFor(gameRoot)
                     .Select(directory => Path.Combine(gameRoot, directory, "ResList.xml"))
                     .Append(NteInstalledManifest.PathFor(gameRoot, region)))
        {
            if (!File.Exists(localPath)) continue;
            try
            {
                XmlDocument installed = ParseXml(Encoding.UTF8.GetString(
                    NteResListDecryptor.Decrypt(File.ReadAllBytes(localPath), region.AppId)));
                AddInstalledTags(installed, tags);
                if (tags.Count > 0) return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException
                                           or CryptographicException)
            {
                SharedStatic.InstanceLogger.LogWarning(ex,
                    "[NTE Update] Cannot read optional resources from installed manifest; trying the next metadata record.");
            }
        }
    }

    internal static byte[] EncodeRemoteConfiguration(string xml)
        => Encrypt(Compress(Encoding.UTF8.GetBytes(xml)), RemoteKey, RemoteIv);

    internal static string DecodeRemoteConfiguration(string encoded)
        => Encoding.UTF8.GetString(Decompress(Decrypt(Convert.FromBase64String(encoded), RemoteKey, RemoteIv)));

    internal static byte[] CreateLocalManifest(byte[] selectedManifest, string appId, string? gameRoot = null)
    {
        XmlDocument doc = ParseXml(Encoding.UTF8.GetString(selectedManifest));
        XmlElement root = doc.DocumentElement!;
        // The SDK stores ordinary archive entries as individual installed resources. Optional base versions keep their own layout.
        foreach (XmlNode package in root.SelectNodes("Package")!)
        {
            foreach (XmlElement entry in package.SelectNodes("Pak/Entry")!)
            {
                XmlElement resource = doc.CreateElement("Res");
                resource.SetAttribute("filename", entry.GetAttribute("name"));
                resource.SetAttribute("filesize", entry.GetAttribute("size"));
                resource.SetAttribute("md5", entry.GetAttribute("md5"));
                if (entry.HasAttribute("timestamp"))
                    resource.SetAttribute("timestamp", entry.GetAttribute("timestamp"));
                root.AppendChild(resource);
            }

            root.RemoveChild(package);
        }

        if (gameRoot != null)
            foreach (XmlElement resource in root.SelectNodes("Res")!)
            {
                string path = NteGameInstaller.ResolveResourcePath(gameRoot, resource.GetAttribute("filename"));
                if (!File.Exists(path))
                    throw new IOException("Verified resource disappeared before official state commit: " + path);
                if (new FileInfo(path).Length != long.Parse(resource.GetAttribute("filesize"),
                        System.Globalization.CultureInfo.InvariantCulture))
                    throw new IOException("Verified resource changed before official state commit: " + path);
                resource.SetAttribute("timestamp",
                    new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds()
                        .ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

        byte[] plain = Encoding.UTF8.GetBytes(doc.OuterXml);
        string key = (appId + "@Patcher").PadRight(16, '0');
        if (key.Length != 16) throw new InvalidDataException("Unsupported official SDK application identifier.");
        byte[] encrypted = Encrypt(Compress(plain), Encoding.ASCII.GetBytes(key), "PatcherSDK000000"u8.ToArray());
        byte[] result = new byte[16 + encrypted.Length];
        "PatcherXML0\0"u8.CopyTo(result);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(12), plain.Length);
        encrypted.CopyTo(result, 16);
        return result;
    }

    internal static string CreateConfiguration(string currentXml, string releaseXml, string branch,
        byte[] selectedManifest, bool verifiedRelease = false)
    {
        XmlDocument local = ParseXml(currentXml);
        XmlDocument release = ParseXml(releaseXml);
        XmlElement target = release.DocumentElement ?? throw new InvalidDataException("Missing release configuration.");
        XmlElement root = local.DocumentElement ?? throw new InvalidDataException("Missing installed configuration.");
        if (root.Name != "config" || target.Name != "config")
            throw new InvalidDataException("Invalid official configuration root.");
        if (!NtePatcherConfig.IsValidBranch(branch))
            throw new InvalidDataException("Invalid official game branch.");
        if (root.SelectSingleNode("LocalBranch")?.InnerText != branch)
        {
            string previousBranch = root["LocalBranch"]?.InnerText ?? "";
            if (!Core.Management.GameVersion.TryParse(target["ResVersion"]?.InnerText, out var released) ||
                Core.Management.GameVersion.TryParse(root["ResVersion"]?.InnerText, out var installed) &&
                released < installed)
                throw new InvalidDataException(
                    $"Cannot change official branch from '{previousBranch}' to '{branch}': invalid or older target version.");
            bool advertised = root["LocalBranch"] != null && root["PreReleaseBranch"]?.InnerText == branch &&
                              Core.Management.GameVersion.TryParse(root["PreReleaseVersion"]?.InnerText,
                                  out var preview) && released >= preview;
            // A validated official release can advance without a local preload advertisement.
            // Callers may assert this only after checking the original manifest hash and version.
            if (!verifiedRelease && !advertised)
                throw new InvalidDataException(
                    $"Cannot change official branch from '{previousBranch}' to '{branch}' without verified release metadata.");
            XmlNode localBranch = root["LocalBranch"] ?? root.AppendChild(local.CreateElement("LocalBranch"))!;
            localBranch.InnerText = branch;
        }

        void Set(string name, string value)
        {
            XmlNode node = root.SelectSingleNode(name) ?? root.AppendChild(local.CreateElement(name))!;
            node.InnerText = value;
        }

        foreach (string field in new[] { "ResVersion", "ResSize" })
            Set(field,
                target.SelectSingleNode(field)?.InnerText ??
                throw new InvalidDataException("Missing release field: " + field));
        foreach (string field in new[] { "PreReleaseBranch", "PreReleaseVersion" })
        {
            if (target[field] is { } advertised) Set(field, advertised.InnerText);
            else if (root[field] is { } obsolete) root.RemoveChild(obsolete);
        }

        XmlDocument manifest = ParseXml(Encoding.UTF8.GetString(selectedManifest));
        if (verifiedRelease && manifest.DocumentElement?.GetAttribute("version") != target["ResVersion"]?.InnerText)
            throw new InvalidDataException("Cannot commit official state for a different game version.");
        Set("ResCount",
            (manifest.DocumentElement!.SelectNodes("Res")!.Count +
             manifest.DocumentElement.SelectNodes("Package/Pak/Entry")!.Count)
            .ToString(System.Globalization.CultureInfo.InvariantCulture));
        XmlNode extra = root.SelectSingleNode("Extra") ?? root.AppendChild(local.CreateElement("Extra"))!;
        foreach (string name in new[] { "diffHash", "listHash" })
        {
            string value = target.SelectSingleNode("Extra/" + name)?.InnerText ??
                           throw new InvalidDataException("Missing release hash: " + name);
            XmlNode node = extra.SelectSingleNode(name) ?? extra.AppendChild(local.CreateElement(name))!;
            node.InnerText = value;
        }

        Set("RemoteContent", Convert.ToBase64String(EncodeRemoteConfiguration(releaseXml)));
        return local.OuterXml;
    }

    internal static void SeedLauncherMetadata(string root, NteRegionConfig region)
    {
        // The launcher's inventory excludes the local record of the installed Client.
        string active = region.SdkDirectoryFor(root);
        string config = NteSharedInstallation.ManagedPath(root, active + "/config.xml");
        if (File.Exists(config)) return;
        foreach (string directory in region.PatcherDirectoriesFor(root))
        {
            if (directory == active) continue;
            string sourceConfig = NteSharedInstallation.ManagedPath(root, directory + "/config.xml");
            string sourceManifest = NteSharedInstallation.ManagedPath(root, directory + "/ResList.xml");
            if (!File.Exists(sourceConfig) || !File.Exists(sourceManifest)) continue;

            string manifest = NteSharedInstallation.ManagedPath(root, active + "/ResList.xml");
            NteSharedInstallation.WriteAtomic(manifest, File.ReadAllBytes(sourceManifest));
            NteSharedInstallation.WriteAtomic(config, File.ReadAllBytes(sourceConfig));
            return;
        }
    }

    internal static void Commit(string gameRoot, string branch, string appId, string releaseXml,
        byte[] originalRemoteManifest, byte[] selectedManifest, CancellationToken token, string? backupDirectory = null)
        => Commit(gameRoot, branch, NteConfigProvider.GetRegion(appId), releaseXml, originalRemoteManifest,
            selectedManifest, token, backupDirectory);

    internal static void Commit(string gameRoot, string branch, NteRegionConfig region, string releaseXml,
        byte[] originalRemoteManifest, byte[] selectedManifest, CancellationToken token, string? backupDirectory = null)
    {
        string appId = region.AppId;
        string directory = NteSharedInstallation.ManagedPath(gameRoot, region.SdkDirectoryFor(gameRoot));
        string configPath = Path.Combine(directory, "config.xml");
        EnsureOfficialLauncherClosed(gameRoot, region);
        XmlDocument release = ParseXml(releaseXml);
        string expected = release.SelectSingleNode("config/Extra/listHash")?.InnerText ??
                          throw new InvalidDataException("Missing official manifest identity.");
        if (!Convert.ToHexString(MD5.HashData(originalRemoteManifest))
                .Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Official resource manifest differs from the release configuration.");
        string targetVersion = release.SelectSingleNode("config/ResVersion")?.InnerText ?? "";
        if (ParseXml(Encoding.UTF8.GetString(selectedManifest)).DocumentElement?.GetAttribute("version") !=
            targetVersion)
            throw new InvalidDataException("Cannot commit official state for a different game version.");
        string manifestPath = Path.Combine(directory, "ResList.xml");
        if (!File.Exists(configPath) || !File.Exists(manifestPath))
        {
            string current;
            if (File.Exists(configPath)) current = File.ReadAllText(configPath);
            else
            {
                XmlDocument seed = ParseXml(releaseXml);
                XmlElement local = seed.CreateElement("LocalBranch");
                local.InnerText = branch;
                seed.DocumentElement!.AppendChild(local);
                current = seed.OuterXml;
            }

            byte[] installed = CreateLocalManifest(selectedManifest, appId, gameRoot);
            byte[] configuration =
                Encoding.UTF8.GetBytes(CreateConfiguration(current, releaseXml, branch, selectedManifest,
                    verifiedRelease: true));
            token.ThrowIfCancellationRequested();
            NteSharedInstallation.WriteAtomic(manifestPath, installed);
            NteSharedInstallation.WriteAtomic(configPath, configuration);
            return;
        }

        byte[] oldConfig = File.ReadAllBytes(configPath);
        byte[] oldManifest = File.ReadAllBytes(manifestPath);
        byte[] newManifest = CreateLocalManifest(selectedManifest, appId, gameRoot);
        string newConfig =
            CreateConfiguration(Encoding.UTF8.GetString(oldConfig), releaseXml, branch, selectedManifest,
                verifiedRelease: true);
        string backup =
            Path.Combine(
                backupDirectory ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "CollapseLauncher", "Plugins", "NTE", "StateBackups"), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backup);
        File.WriteAllBytes(Path.Combine(backup, "config.xml"), oldConfig);
        File.WriteAllBytes(Path.Combine(backup, "ResList.xml"), oldManifest);
        token.ThrowIfCancellationRequested();
        try
        {
            Replace(manifestPath, newManifest);
            Replace(configPath, Encoding.UTF8.GetBytes(newConfig));
        }
        catch
        {
            Replace(manifestPath, oldManifest);
            Replace(configPath, oldConfig);
            throw;
        }
    }

    internal static void EnsureOfficialLauncherClosed(string gameRoot, NteRegionConfig? region = null)
    {
        region ??= NteConfigProvider.CN;
        string[] names = region.IsTaiwan ? ["NTETWGame", "NTETWUpdate", "NTETWLauncher"] :
            region.IsGlobal ? ["NTEGlobalGame", "NTEGlobalUpdate", "NTEGlobalLauncher"] :
            ["NTEGame", "NTEUpdate", "NTELauncher"];
        foreach (string name in names)
        {
            Process[] processes = Process.GetProcessesByName(name);
            try
            {
                if (processes.Length != 0)
                    throw new IOException(
                        "Exit the official NTE launcher before updating or repairing the game with Collapse.");
            }
            finally
            {
                foreach (Process process in processes) process.Dispose();
            }
        }
    }

    private static void Replace(string path, byte[] bytes)
    {
        string temp = path + ".collapse-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static byte[] Compress(byte[] bytes)
    {
        using MemoryStream output = new();
        using (ZLibStream stream = new(output, CompressionLevel.Optimal, true)) stream.Write(bytes);
        return output.ToArray();
    }

    private static byte[] Decompress(byte[] bytes)
    {
        using MemoryStream input = new(bytes);
        using ZLibStream stream = new(input, CompressionMode.Decompress);
        using MemoryStream output = new();
        stream.CopyTo(output);
        return output.ToArray();
    }

    private static byte[] Encrypt(byte[] bytes, byte[] key, byte[] iv)
    {
        using Aes aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        using ICryptoTransform transform = aes.CreateEncryptor();
        return transform.TransformFinalBlock(bytes, 0, bytes.Length);
    }

    private static byte[] Decrypt(byte[] bytes, byte[] key, byte[] iv)
    {
        using Aes aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        using ICryptoTransform transform = aes.CreateDecryptor();
        return transform.TransformFinalBlock(bytes, 0, bytes.Length);
    }
}
