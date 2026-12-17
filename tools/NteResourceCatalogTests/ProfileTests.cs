using Hi3Helper.Plugin.NTE.Management.Config;
using Hi3Helper.Plugin.NTE.Management.Game;
using System.Security.Cryptography;
using System.Text;

internal static class ProfileTests
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        Console.WriteLine("PASS " + label);
    }

    static string Hash(string value) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(value)));
    static string List(string data) => $"<ResList version='1.2.3'><Res filename='Client/common' filesize='3' md5='{Hash("abc")}'/>" +
        $"<Res filename='Client/content' filesize='3' md5='{Hash(data)}'/></ResList>";

    public static async Task RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("nte-rotation-");
        string root = temp.FullName;
        var region = NteConfigProvider.Global;
        var store = new NteProfileStorage(root, region);
        using Fixture handler = new() { Multi = true, CustomManifest = List("new") };
        using HttpClient http = new(handler);
        var manager = new NteGameManager(http, region);
        var installer = new NteGameInstaller(manager, http);
        string Write(string name, string value)
        {
            string path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, value);
            return path;
        }
        try
        {
            var filters = NteResourceExclusions.Parse("[Game]\nResourceTags=Optional:future\nResourceTagsAction=1\n" +
                "[Optional]\nignoreList=/Somewhere/*", "Client/Game.exe");
            var doc = NteOfficialPatcherState.ParseXml("<ResList><BaseVersion tag='future'><ResList>" +
                "<Res filename='Client/Somewhere/a'/><Res filename='Client/base'/><Package><Pak>" +
                "<Entry name='Client/Somewhere/b'/></Pak></Package></ResList></BaseVersion>" +
                "<BaseVersion tag='other'><ResList><Res filename='Client/Somewhere/c'/></ResList></BaseVersion></ResList>");
            filters.Apply(doc.DocumentElement!, null, region);
            Check(doc.SelectNodes("//Res")!.Count == 2 && doc.SelectNodes("//Pak")!.Count == 0,
                "official ignore rules are scoped to dynamic tags for direct and packed resources");
            string common = Write("Client/common", "abc");
            string content = Write("Client/content", "old");
            string personal = Write("Client/personal", "saved");
            string ini = Write(region.LauncherDirectoryName + "/UserData/Config/Config.ini",
                "[MulClient]\r\nCategory=standard\r\ngameList=Game_standard|Game_lite\r\n[User]\r\nKeep=1\r\n");
            Write(".collapse_nte_config", $"AppId={region.AppId}\nGameVersion=1.2.3\n");
            Write(region.SdkDirectory + "/config.xml", "<config><LocalBranch>base</LocalBranch><ResVersion>1.2.3</ResVersion></config>");
            Write(region.SdkDirectory + "/ResList.xml", List("old"));
            manager.SetGamePath(root);
            manager.LoadConfig();
            var estimate = await installer.PrepareProfileAsync("lite", false, null, null, default);
            Check(estimate.DownloadBytes == 3 && estimate.InstalledBytes == 6 && !Directory.Exists(store.Slot("lite")),
                "metadata-only plan distinguishes same-size content");
            Write(NtePreloadCache.PathFor(root, region.AppId, Hash("new"), 3), "new");
            var plan = await installer.PrepareProfileAsync("lite", true, null, null, default);
            Check(plan.DownloadBytes == 0 && File.ReadAllText(common) == "abc" && File.ReadAllText(content) == "old",
                "stage from active content and preload without changing active files");
            Check(File.Exists(NtePreloadCache.PathFor(root, region.AppId, Hash("new"), 3)), "retain shared preload");
            Check(installer.InspectInstalledProfile("lite").InstalledBytes == 6, "inspect installed profile size");
            string slot = store.Slot("lite");
            string staged = Path.Combine(slot, "Client/content");
            using (File.Open(staged, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { installer.SwitchProfile("lite", default); throw new Exception("Locked file was moved."); }
                catch (IOException) { }
            }
            Check(File.ReadAllText(content) == "old" && File.ReadAllText(staged) == "new" &&
                !File.Exists(Path.Combine(root, NteProfileStorage.Journal)), "locked target rolls back");
            installer.SwitchProfile("lite", default);
            Check(File.ReadAllText(content) == "new" && File.ReadAllText(personal) == "saved" &&
                File.ReadAllText(ini).Contains("Category=lite\r\n") && File.ReadAllText(ini).Contains("[User]\r\nKeep=1"),
                "switch updates category and preserves unrelated files and INI values");
            Check(NteResourceCatalog.ReadSelection(store.Slot("standard"), region) == "standard",
                "legacy installation without a profile marker is restorable");
            installer.SwitchProfile("standard", default);
            Check(File.ReadAllText(content) == "old" && File.ReadAllText(staged) == "new", "reverse switch without network");
            try { installer.RemoveProfile("standard", null, default); throw new Exception("Active profile removed."); }
            catch (InvalidOperationException) { Check(true, "protect active profile"); }
            var stamp = File.GetLastWriteTimeUtc(staged);
            File.SetLastWriteTimeUtc(staged, stamp.AddHours(-1));
            try { installer.RemoveProfile("lite", null, default); throw new Exception("Modified file removed."); }
            catch (IOException) { Check(File.Exists(staged), "protect externally modified parked file"); }
            File.SetLastWriteTimeUtc(staged, stamp);
            var active = store.Read(root, "standard");
            var parked = store.Read(slot, "lite");
            var interrupted = new NteProfileJournal(region.AppId, region.LauncherDirectoryName, active.Id, parked.Id,
                active.Paths.ToArray(), parked.Paths.ToArray());
            Write(NteProfileStorage.Journal, System.Text.Json.JsonSerializer.Serialize(interrupted, NteProfileJson.Default.NteProfileJournal));
            string old = Path.Combine(store.Slot("standard"), "Client/content");
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            File.Move(content, old);
            File.Move(staged, content);
            try { using var operation = NteGameOperation.Acquire(root); throw new Exception("Pending switch bypassed."); }
            catch (InvalidOperationException) { Check(true, "block concurrent update during recovery"); }
            installer.RecoverProfileSwitch();
            Check(File.ReadAllText(content) == "old" && File.ReadAllText(staged) == "new", "recover interrupted switch");
            string unrelated = Write(Path.Combine(slot, "Client/keep"), "saved");
            Check(installer.RemoveProfile("lite", null, default) == 6 && !File.Exists(staged) &&
                File.Exists(unrelated) && File.ReadAllText(common) == "abc" && File.ReadAllText(personal) == "saved",
                "delete only inactive manifest files");
            await installer.PrepareProfileAsync("lite", true, null, null, default);
            Check(installer.RemoveProfile("standard", "lite", default) == 6 && File.ReadAllText(content) == "new" &&
                File.ReadAllText(personal) == "saved", "switch before removing the active resource profile");
        }
        finally { installer.Dispose(); temp.Delete(true); }
    }
}
