[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Path,
    [string] $ExpectedVersion
)

$ErrorActionPreference = 'Stop'
$pluginPath = (Resolve-Path -LiteralPath $Path).Path
if (-not ('NteNativeSmoke' -as [type])) {
    Add-Type -CompilerOptions '/unsafe' -TypeDefinition @'
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.IO;

public static unsafe class NteNativeSmoke
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Logger(int* level, void* eventId, char* message, int length);
    private static readonly Logger Log = (level, eventId, message, length) =>
    {
        if (*level >= 3) Console.WriteLine(new string(message, 0, length));
    };
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct MemoryBlock
    {
        public byte* Handle;
        public int Length;
        public byte IsDisposable;
    }

    public static string Run(string path, string expectedVersion)
    {
        // NativeAOT libraries cannot be unloaded safely; keep the module loaded for this process.
        nint module = NativeLibrary.Load(path);
        nint resolver = NativeLibrary.GetExport(module, "TryGetApiExport");
        nint Find(string name)
        {
            void* result = null;
            fixed (char* key = name)
            {
                int status = ((delegate* unmanaged[Cdecl]<char*, void**, int>)resolver)(key, &result);
                if (status != 0 || result == null)
                    throw new InvalidOperationException("Missing plugin API export: " + name);
            }
            return (nint)result;
        }
        Version ReadVersion(string export)
        {
            int* data = (int*)((delegate* unmanaged[Cdecl]<void*>)Find(export))();
            return new Version(data[0], data[1], data[2], data[3]);
        }
        Version standard = ReadVersion("GetPluginStandardVersion");
        if (standard != new Version(0, 1, 6, 2))
            throw new InvalidOperationException("Unexpected API standard: " + standard);
        Version version = ReadVersion("GetPluginVersion");
        var spaceQuery = (delegate* unmanaged[Cdecl]<int, int>)Find("GetDiskSpaceQueryKindV1");
        int updateSpace = spaceQuery(2);
        if (updateSpace == 0 || updateSpace == 2 || spaceQuery(1) != 0 || spaceQuery(4) != 0)
            throw new InvalidOperationException("Invalid update disk space query contract.");
        ((delegate* unmanaged[Cdecl]<nint, void>)Find("SetLoggerCallback"))(Marshal.GetFunctionPointerForDelegate(Log));
        if (!string.IsNullOrEmpty(expectedVersion))
        {
            Version expected = Version.Parse(expectedVersion);
            expected = new Version(expected.Major, expected.Minor, expected.Build, Math.Max(0, expected.Revision));
            if (version != expected)
                throw new InvalidOperationException("Plugin version mismatch: " + version + " != " + expected);
        }
        foreach (string export in new[] { "GetPlugin", "GetGameSettingsPage", "SetGameSettingValue", "ApplyGameSettings", "CheckNteGameIntegrity", "RepairNteGame", "PlanNteRegionSwitch", "SwitchNteRegion" })
            Find(export);
        // Exercise the NativeAOT JSON/result ABI without downloading or touching
        // a real game installation. Recovery preview must be strictly read-only.
        string fixture = Path.Combine(Path.GetDirectoryName(path), ".region-switch-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(fixture, ".collapse-nte"));
        try
        {
            string journal = Path.Combine(fixture, ".collapse-nte", "switch.json");
            File.WriteAllText(journal, "{}");
            string report = Path.Combine(fixture, "result.json");
            string target = "2000013";
            int status;
            fixed (char* rootPointer = fixture, targetPointer = target, reportPointer = report)
                status = ((delegate* unmanaged[Cdecl]<char*, int, char*, int, char*, int, nint, int>)Find("PlanNteRegionSwitch"))(
                    rootPointer, fixture.Length, targetPointer, target.Length, reportPointer, report.Length, 0);
            Check(status, "PlanNteRegionSwitch");
            if (!File.ReadAllText(report).Contains("\"RecoveryRequired\": true") || File.ReadAllText(journal) != "{}")
                throw new InvalidOperationException("Native region preview failed to preserve a pending transaction.");
            File.Delete(journal);
            target = "1289";
            fixed (char* rootPointer = fixture, targetPointer = target, reportPointer = report)
                status = ((delegate* unmanaged[Cdecl]<char*, int, char*, int, char*, int, nint, int>)Find("SwitchNteRegion"))(
                    rootPointer, fixture.Length, targetPointer, target.Length, reportPointer, report.Length, 0);
            if (status >= 0 || !File.ReadAllText(report).Contains("Taiwan and Global only"))
                throw new InvalidOperationException("Native switch did not reject an unsupported region.");
        }
        finally { Directory.Delete(fixture, true); }
        nint unknown = (nint)((delegate* unmanaged[Cdecl]<void*>)Find("GetPlugin"))();
        if (unknown == 0)
            throw new InvalidOperationException("GetPlugin returned a null COM pointer.");
        nint plugin = 0;
        try
        {
            Guid pluginId = new Guid("436f6c6c-6170-7365-727f-000000000010");
            void** unknownTable = *(void***)unknown;
            Marshal.ThrowExceptionForHR(
                ((delegate* unmanaged[MemberFunction]<nint, Guid*, nint*, int>)unknownTable[0])(unknown, &pluginId, &plugin));
            // IPlugin's vtable is fixed by the pinned Core API 0.1.6 contract.
            void** table = *(void***)plugin;
            nint updater = 0;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[MemberFunction]<nint, nint*, int>)table[15])(plugin, &updater));
            if (updater == 0)
                throw new InvalidOperationException("Missing NTE self-update interface.");
            Marshal.Release(updater);
            int sourceCount = 0;
            char** sources = null;
            ((delegate* unmanaged[Cdecl]<int*, char***, void>)Find("GetPluginUpdateCdnList"))(&sourceCount, &sources);
            try
            {
                if (sourceCount != 2 || sources == null ||
                    Marshal.PtrToStringUni((nint)sources[0]) != "https://github.com/maxinglo/Hi3Helper.Plugin.NTE/releases/download/collapse-update" ||
                    Marshal.PtrToStringUni((nint)sources[1]) != "https://plugins.freedorm.net/collapse-plugins/nte/collapse-update")
                    throw new InvalidOperationException("Unexpected NTE plugin update sources.");
            }
            finally
            {
                if (sources != null)
                {
                    for (int i = 0; i < sourceCount; i++)
                        Marshal.FreeCoTaskMem((nint)sources[i]);
                    NativeMemory.Free(sources);
                }
            }
            int count = 0;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[MemberFunction]<nint, int*, int>)table[8])(plugin, &count));
            string[] profiles = { "NteCN", "NteGlobal", "NteTaiwan", "NteBilibili" };
            if (count != profiles.Length)
                throw new InvalidOperationException("Expected separate China, Global, Taiwan and Bilibili NTE presets.");
            foreach (string locale in new[] { "en-US", "zh-CN" })
            {
                fixed (char* localePointer = locale)
                    Marshal.ThrowExceptionForHR(((delegate* unmanaged[MemberFunction]<nint, char*, int>)table[14])(plugin, localePointer));
                char* name = null;
                try
                {
                    Marshal.ThrowExceptionForHR(((delegate* unmanaged[MemberFunction]<nint, char**, int>)table[4])(plugin, &name));
                    string expectedName = locale == "zh-CN" ? "\u5f02\u73af\u63d2\u4ef6" : "Neverness to Everness Plugin";
                    if (Marshal.PtrToStringUni((nint)name) != expectedName)
                        throw new InvalidOperationException("Localized plugin metadata failed for " + locale);
                }
                finally { Marshal.FreeCoTaskMem((nint)name); }
            }
            for (int presetIndex = 0; presetIndex < count; presetIndex++)
            {
                nint preset = 0;
                Check(((delegate* unmanaged[MemberFunction]<nint, int, nint*, int>)table[11])(plugin, presetIndex, &preset),
                    "IPlugin.GetPresetConfig");
                if (preset == 0)
                    throw new InvalidOperationException("Missing NTE preset COM pointer.");
                nint presetInterface = 0;
                try
                {
                    Guid presetId = new Guid("436f6c6c-6170-7365-727f-000000000011");
                    Check(Marshal.QueryInterface(preset, in presetId, out presetInterface), "QueryInterface(IPluginPresetConfig)");
                    void** presetTable = *(void***)presetInterface;
                    char* name = null;
                    string profile;
                    try
                    {
                        Check(((delegate* unmanaged[MemberFunction]<nint, char**, int>)presetTable[6])(presetInterface, &name),
                            "IPluginPresetConfig.comGet_ProfileName");
                        profile = Marshal.PtrToStringUni((nint)name);
                        if (profile != profiles[presetIndex])
                            throw new InvalidOperationException("Unexpected NTE preset profile at index " + presetIndex);
                    }
                    finally { Marshal.FreeCoTaskMem((nint)name); }

                    MemoryBlock page = default;
                    int result = ((delegate* unmanaged[Cdecl]<nint, MemoryBlock*, int>)Find("GetGameSettingsPage"))(preset, &page);
                    try
                    {
                        Check(result, "GetGameSettingsPage");
                        if (result != 0 || page.Handle == null || page.Length <= 0)
                            throw new InvalidOperationException("The NTE settings page was not returned for " + profile);
                        string json = Marshal.PtrToStringUTF8((nint)page.Handle, page.Length);
                        bool hasLoginSettings = profile != "NteBilibili";
                        bool hasServerSettings = profile is "NteGlobal" or "NteTaiwan";
                        if (json == null || !json.Contains("dynamicBackground") || !json.Contains("overlayEnabled") ||
                            !json.Contains("launch.graphicsApi") || !json.Contains("dx11") ||
                            !json.Contains("launch.officialLauncher") ||
                            json.Contains("login.experimentalWindowsHello") != hasLoginSettings ||
                            json.Contains("server.switchTarget") != hasServerSettings)
                            throw new InvalidOperationException("Unexpected settings page for " + profile);
                    }
                    finally { if (page.IsDisposable != 0) NativeMemory.Free(page.Handle); }
                    if (profile == "NteBilibili") CheckSharedMainlandPath(presetInterface);
                }
                finally
                {
                    if (presetInterface != 0) Marshal.Release(presetInterface);
                    Marshal.Release(preset);
                }
            }
        }
        finally
        {
            if (plugin != 0) Marshal.Release(plugin);
            Marshal.Release(unknown);
        }
        return "Native ABI, update sources, region preview/rejection, en/zh metadata and regional settings OK; Core " + standard + "; NTE " + version;
    }

    private static void CheckSharedMainlandPath(nint preset)
    {
        DirectoryInfo fixture = Directory.CreateTempSubdirectory("nte-shared-mainland-");
        nint unknown = 0, manager = 0;
        char* selected = null;
        try
        {
            string root = fixture.FullName;
            string executable = Path.Combine(root, "Client/WindowsNoEditor/HT/Binaries/Win64/HTGame.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(executable));
            File.WriteAllBytes(executable, []);
            File.WriteAllText(Path.Combine(root, ".collapse_nte_config"), "GameVersion=1.5.4\n");
            void** presetTable = *(void***)preset;
            Check(((delegate* unmanaged[MemberFunction]<nint, nint*, int>)presetTable[25])(preset, &unknown), "GetGameManager");
            Guid managerId = new Guid("436f6c6c-6170-7365-727f-000000000012");
            Check(Marshal.QueryInterface(unknown, in managerId, out manager), "QueryInterface(IGameManager)");
            void** table = *(void***)manager;
            fixed (char* path = root)
                Check(((delegate* unmanaged[MemberFunction]<nint, char*, int>)table[6])(manager, path), "SetGamePath");
            Check(((delegate* unmanaged[MemberFunction]<nint, int>)table[14])(manager), "LoadConfig");
            Check(((delegate* unmanaged[MemberFunction]<nint, char**, int>)table[5])(manager, &selected), "GetGamePath");
            int installed = 0;
            Check(((delegate* unmanaged[MemberFunction]<nint, int*, int>)table[11])(manager, &installed), "IsGameInstalled");
            if (Marshal.PtrToStringUni((nint)selected) != root || installed != 0)
                throw new InvalidOperationException("Bilibili must retain the mainland game path and request its launcher setup.");
        }
        finally
        {
            Marshal.FreeCoTaskMem((nint)selected);
            if (manager != 0) Marshal.Release(manager);
            if (unknown != 0) Marshal.Release(unknown);
            fixture.Delete(true);
        }
    }

    private static void Check(int result, string operation)
    {
        if (result < 0)
            throw new InvalidOperationException(operation + " failed with HRESULT 0x" + result.ToString("X8"),
                Marshal.GetExceptionForHR(result));
    }
}
'@
}
Write-Host ([NteNativeSmoke]::Run($pluginPath, $ExpectedVersion))
