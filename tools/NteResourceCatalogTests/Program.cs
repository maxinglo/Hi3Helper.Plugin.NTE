using Hi3Helper.Plugin.NTE.Management.Config;
using Hi3Helper.Plugin.NTE.Management.Game;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

static void Check(bool ok, string scenario)
{
    if (!ok) throw new Exception(scenario);
    Console.WriteLine("PASS " + scenario);
}

if (args.Contains("--live"))
{
    using HttpClient client = new();
    foreach (var region in new[] { NteConfigProvider.CN, NteConfigProvider.Global, NteConfigProvider.Taiwan })
    {
        var catalog = await NtePatcherConfig.DiscoverCatalogAsync(client, default, region);
        Console.WriteLine($"{region.ProfileName}: {catalog.Profiles.Count} profiles");
        foreach (var patcher in catalog.Profiles.Select(p => p.Patcher).Append(catalog.Default).DistinctBy(p => p.BranchName))
            Console.WriteLine($"{patcher.BranchName} {NteGameManager.ParseReleaseVersion(await patcher.ReadReleaseConfigAsync(client, default))}");
    }
    if (args.Length > 2)
    {
        var channel = NteConfigProvider.CN with { LauncherVersionIniUrl = args[2] };
        var catalog = await NtePatcherConfig.DiscoverCatalogAsync(client, default, channel);
        Console.WriteLine($"Additional launcher: {string.Join(", ", catalog.Profiles.Select(p => p.Patcher.BranchName))}");
    }
    if (args.Length >= 2)
    {
        var local = new NteGameManager(client);
        local.SetGamePath(args[1]);
        local.LoadConfig();
        var loader = new NteGameInstaller(local, client);
        var resources = await loader.GetIntegrityManifestAsync(default);
        local.GetCurrentGameVersion(out var installed);
        var storage = new NteProfileStorage(args[1], local.BaseRegion);
        if (local.ActiveProfile is { } active)
        {
            Console.WriteLine($"Active ownership: {storage.Read(args[1], active.Id).Files.Count} resources");
            foreach (var profile in local.ResourceCatalog!.Profiles.Where(x => x.Id != active.Id))
                Console.WriteLine(await loader.PrepareProfileAsync(profile.Id, false, null, null, default));
        }
        Console.WriteLine($"Active {local.ActiveProfile?.Id}, installed {installed}, remote {resources.Version}, {resources.GetTotalExtractedSize()} bytes");
    }
    return;
}

await ProfileTests.RunAsync();

using Fixture handler = new();
using HttpClient http = new(handler);
var regionConfig = NteConfigProvider.Global;
var manager = new NteGameManager(http, regionConfig);
var installer = new NteGameInstaller(manager, http);
var root = Directory.CreateTempSubdirectory("nte-catalog-");
try
{
    manager.SetGamePath(root.FullName);
    Check(await manager.InitAsyncInner(true, default) == 0 && manager.ActiveProfile == null, "single branch fallback");
    handler.Multi = true;
    var catalog = await manager.RefreshCatalogAsync(default);
    Check(catalog.Profiles.Count == 3 && catalog.Resolve(null, "small")?.Id == "lite", "dynamic profiles and installed branch");
    Check(catalog.Resolve("EXTRA", null)?.Names["en"] == "Extra", "localized metadata");
    await manager.SelectInstallProfileAsync("lite", default);
    var first = await installer.GetIntegrityManifestAsync(default);
    Check(manager.BranchName == "small" && handler.ListReads == 1, "selected profile and verified catalog reuse");
    Check(manager.Region.SdkDirectory != regionConfig.SdkDirectory, "isolated SDK directory");
    handler.SmallBranch = "next";
    Check(await manager.InitAsyncInner(true, default) == 0 && manager.BranchName == "next" && handler.ListReads == 2,
        "same profile follows a changed branch");
    var second = await installer.GetIntegrityManifestAsync(default);
    Check(!ReferenceEquals(first, second) && first.Version == second.Version, "same version invalidates old manifest");
    var ini = Path.Combine(root.FullName, regionConfig.LauncherDirectoryName, "UserData", "Config", "Config.ini");
    Directory.CreateDirectory(Path.GetDirectoryName(ini)!);
    File.WriteAllText(ini, "[MulClient]\nCategory=extra\n[Game_extra]\nVersion=9.9.9\n");
    var third = await installer.GetIntegrityManifestAsync(default);
    manager.GetCurrentGameVersion(out var version);
    Check(manager.BranchName == "third" && version == Hi3Helper.Plugin.Core.Management.GameVersion.Empty &&
        !ReferenceEquals(second, third), "official selection, version hint is not an install");
    var sdk = Path.Combine(root.FullName, manager.Region.SdkDirectory);
    Directory.CreateDirectory(Path.Combine(sdk, "rc_check_tmp"));
    File.WriteAllText(Path.Combine(sdk, "rc_check_tmp", "ResList.xml"), "preview");
    var definition = Nte.Login.NteRegionDefinition.Global;
    Check(definition.InstalledSdkPath(root.FullName) != Path.GetFullPath(sdk), "ignore check-only SDK data");
    File.WriteAllText(Path.Combine(sdk, "config.xml"), "<config><LocalBranch>third</LocalBranch><ResVersion>1.2.3</ResVersion></config>");
    File.WriteAllText(Path.Combine(sdk, "ResList.xml"), Fixture.Manifest);
    string exe = Path.Combine(root.FullName, regionConfig.GameExecutableName);
    Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
    File.WriteAllText(exe, "");
    Check(definition.InstalledSdkPath(root.FullName) == Path.GetFullPath(sdk), "launch uses installed profile SDK");
    manager.LoadConfig();
    manager.SaveConfig();
    File.Delete(ini);
    Check(NteResourceCatalog.ReadSelection(root.FullName, regionConfig) == "extra", "persist selected profile");
    var plan = await installer.GetPreloadPlanAsync(default);
    Check(plan?.BranchName == "preview_third", "profile-specific preload");
    var oldReport = await NteGameIntegrity.CheckAsync(first, root.FullName, null, default);
    try { await installer.RepairFilesAsync(oldReport, null, null, default); throw new Exception("Reused stale report"); }
    catch (InvalidOperationException) { Check(true, "reject stale repair report"); }
    handler.Multi = false;
    Check(await manager.InitAsyncInner(true, default) != 0 && manager.CurrentRelease == null,
        "removed profile never silently changes branch");
    foreach (string invalid in new[] { "../bad", "LITE" })
    {
        try { NteResourceCatalog.Parse(catalog.Default, handler.List(invalid)); throw new Exception("Accepted " + invalid); }
        catch (InvalidDataException) { Check(true, "reject " + invalid); }
    }
}
finally { installer.Dispose(); root.Delete(true); }

sealed class Fixture : HttpMessageHandler
{
    public string? CustomManifest;
    public const string Manifest = "<ResList version='1.2.3' tag='baseTag'><Res filename='a' filesize='1' md5='01234567890123456789012345678901'/></ResList>";
    public bool Multi;
    public int ListReads;
    public string SmallBranch = "small";
    static string App => NteConfigProvider.Global.AppId;
    static object Config(string branch) => new { appId = App, branchName = branch, gameResUrl = new[] { "https://cdn.example" } };
    public string List(string last = "extra") => JsonSerializer.Serialize(new[]
    {
        new { abbr = "standard", previousGame = true, displayName = new { en = "Standard" }, resConfig = Config("base") },
        new { abbr = "lite", previousGame = false, displayName = new { en = "Lite" }, resConfig = Config(SmallBranch) },
        new { abbr = last, previousGame = false, displayName = new { en = "Extra" }, resConfig = Config("third") }
    });
    static string Hash(string text) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text)));
    static HttpContent Zip(string name, string text)
    {
        using MemoryStream output = new();
        using (ZipArchive archive = new(output, ZipArchiveMode.Create, true))
        using (Stream entry = archive.CreateEntry(name).Open())
            entry.Write(Encoding.UTF8.GetBytes(text));
        return new ByteArrayContent(output.ToArray());
    }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        string name = Path.GetFileName(request.RequestUri!.AbsolutePath);
        if (name == "GameListConfig.json.zip") ListReads++;
        string list = List();
        string profile = Multi ? $"<File Path='/{App}/ClientConfig/GameListConfig.json' Size='{list.Length}' Checksum='{Hash(list)}'/>" : "";
        string branch = request.RequestUri.Segments[1].TrimEnd('/');
        string version = branch.StartsWith("preview_") ? "1.2.4" : "1.2.3";
        string manifest = (CustomManifest ?? Manifest).Replace("1.2.3", version);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = name switch
            {
                "Version.ini" => new StringContent("FileListURL=https://cdn.example/AllFiles.xml"),
                "AllFiles.xml" => new StringContent($"<All_Files><File Path='/{App}/PatcherConfig/PatcherConfig.json'/>{profile}</All_Files>"),
                "PatcherConfig.json.zip" => Zip("PatcherConfig.json", JsonSerializer.Serialize(Config("base"))),
                "GameListConfig.json.zip" => Zip("GameListConfig.json", list),
                "config.xml" => new StringContent($"<config><ResVersion>{version}</ResVersion><PreReleaseStatus>start</PreReleaseStatus><PreReleaseBranch>preview_{branch}</PreReleaseBranch><PreReleaseVersion>1.2.4</PreReleaseVersion><ResSize>3</ResSize><Extra><diffHash>01234567890123456789012345678901</diffHash><listHash>{Hash(manifest)}</listHash></Extra></config>"),
                "ResList.bin.zip" => Zip("ResList.bin", manifest),
                _ => throw new Exception(name)
            }
        });
    }
}
