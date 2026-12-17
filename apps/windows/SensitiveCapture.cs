using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
namespace WalletVault;

internal static class WindowCapturePolicy
{
    internal const uint Exclude=0x11;
    [DllImport("user32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetWindowDisplayAffinity(IntPtr window,uint affinity);
    [DllImport("user32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetWindowDisplayAffinity(IntPtr window,out uint affinity);
}
public partial class MainWindow
{
    private bool captureProtected;
    private int captureProtectionError;
    private void UpdateSensitiveCapture()
    {
        bool sensitive=PageHost.Content is PhoneAuthorization or VerifyBatchAuthorization or WizardFlowPage { ContainsApproval: true } or ReceiveCryptoView || secrets.Any(p=>p.IsVisible) || clearRevealedPrivateKey!=null;
        var handle=new WindowInteropHelper(this).Handle;
        if(handle==IntPtr.Zero||sensitive==captureProtected)return;
        if(WindowCapturePolicy.SetWindowDisplayAffinity(handle,sensitive?WindowCapturePolicy.Exclude:0))
        {captureProtected=sensitive;captureProtectionError=0;}
        else captureProtectionError=Marshal.GetLastWin32Error();
    }
}
