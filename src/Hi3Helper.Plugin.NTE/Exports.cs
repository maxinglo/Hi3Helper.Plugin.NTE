using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.NTE.Management.Game;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Hi3Helper.Plugin.NTE;

public partial class Exports : SharedStaticV1Ext<Exports>
{
    static Exports()
    {
        Load<NtePlugin>(PluginVersion.Value);
        RegisterIntegrityExports();
        RegisterRegionSwitchExports();
        TryRegisterApiExport<DiskSpaceQueryKind>("GetDiskSpaceQueryKindV1",
            kind => kind == GameInstallerKind.Update ? NteGameInstaller.UpdateDiskSpace : GameInstallerKind.None);
    }

    // Optional V1 extension. Zero keeps the host's default preflight for unsupported operations.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate GameInstallerKind DiskSpaceQueryKind(GameInstallerKind kind);

    [UnmanagedCallersOnly(EntryPoint = "TryGetApiExport", CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe int TryGetApiExport(char* exportName, void** delegateP) =>
        TryGetApiExportPointer(exportName, delegateP);
}

