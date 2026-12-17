using System.Runtime.InteropServices;
namespace WalletVault;

// Read-only device discovery. No provisioning, DA/PCR change or software TPM.
internal sealed record NativeTpmSnapshot(bool Tpm2,uint NativeError,uint InterfaceType)
{
    [StructLayout(LayoutKind.Sequential)]private struct DeviceInfo {internal uint StructureVersion,TpmVersion,InterfaceType,ImplementationRevision;}
    [DllImport("tbs.dll",ExactSpelling=true)]private static extern uint Tbsi_GetDeviceInfo(uint size,out DeviceInfo info);
    internal static NativeTpmSnapshot Read()
    {
        try{uint error=Tbsi_GetDeviceInfo((uint)Marshal.SizeOf<DeviceInfo>(),out var info);return new(error==0&&info.TpmVersion==2,error,info.InterfaceType);}
        catch(Exception error)when(error is DllNotFoundException or EntryPointNotFoundException){return new(false,0xffffffff,0);}
    }
}
