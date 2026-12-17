using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
namespace WalletVault;

internal static class ClipboardOwnership
{
    [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool OpenClipboard(IntPtr window);
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format,IntPtr data);
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool EmptyClipboard();
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags,UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr handle);
    [DllImport("kernel32.dll")] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool GlobalUnlock(IntPtr handle);
    internal static uint Copy(string value,IntPtr owner)
    {
        if(owner==IntPtr.Zero||!OpenClipboard(owner))throw new System.IO.IOException("The clipboard is busy. Try copying again.");
        IntPtr memory=IntPtr.Zero;
        try
        {
            var bytes=System.Text.Encoding.Unicode.GetBytes(value+'\0');
            memory=GlobalAlloc(2,(UIntPtr)bytes.Length);
            if(memory==IntPtr.Zero)throw new System.IO.IOException("Clipboard storage could not be allocated.");
            var pointer=GlobalLock(memory);if(pointer==IntPtr.Zero)throw new System.IO.IOException("Clipboard storage is unavailable.");
            try{Marshal.Copy(bytes,0,pointer,bytes.Length);}finally{GlobalUnlock(memory);}
            if(!EmptyClipboard()||SetClipboardData(13,memory)==IntPtr.Zero)throw new System.IO.IOException("The clipboard could not accept this address.");
            memory=IntPtr.Zero;
        }
        finally{if(memory!=IntPtr.Zero)GlobalFree(memory);CloseClipboard();}
        // Capture the committed state after closing the clipboard. Owner +
        // sequence + exact value are rechecked together under the next lock;
        // another app taking ownership is never mistaken for our copy.
        return GetClipboardSequenceNumber();
    }
    internal static bool TryClear(uint sequence,string expected,IntPtr owner,out bool cleared)
    {
        cleared=false;
        if(!OpenClipboard(owner))return false;
        try
        {
            if(GetClipboardSequenceNumber()!=sequence||GetClipboardOwner()!=owner)return true;
            var handle=GetClipboardData(13);if(handle==IntPtr.Zero)return true;
            if(GlobalSize(handle).ToUInt64()<(ulong)(expected.Length+1)*2)return true;
            var data=GlobalLock(handle);if(data==IntPtr.Zero)return false;
            bool same;
            try{same=Marshal.PtrToStringUni(data,expected.Length+1)==expected+'\0';}
            finally{GlobalUnlock(handle);}
            if(same)cleared=EmptyClipboard();
            return !same||cleared;
        }
        finally{CloseClipboard();}
    }
}
public partial class MainWindow
{
    private string? copiedPublicAddress;
    private uint copiedAddressSequence;
    private IntPtr copiedAddressOwner;
    private string copiedAddressStatus="";
    private readonly DispatcherTimer clipboardExpiry=new(){Interval=TimeSpan.FromSeconds(60)};
    private void CopyPublicAddress(string address,string caption="Public address copied.")
    {
        copiedAddressOwner=new WindowInteropHelper(this).Handle;copiedAddressSequence=ClipboardOwnership.Copy(address,copiedAddressOwner);copiedPublicAddress=address;
        copiedAddressStatus=caption;Status.Text=caption;
        clipboardExpiry.Stop();clipboardExpiry.Interval=TimeSpan.FromSeconds(60);clipboardExpiry.Start();
    }
    private void InitializePublicClipboard()
    {
        clipboardExpiry.Tick+=(_,_)=>
        {
            if(copiedPublicAddress==null){clipboardExpiry.Stop();return;}
            if(!ClipboardOwnership.TryClear(copiedAddressSequence,copiedPublicAddress,copiedAddressOwner,out bool cleared)){clipboardExpiry.Interval=TimeSpan.FromSeconds(1);return;}
            clipboardExpiry.Stop();
            if(Status.Text==copiedAddressStatus)Status.Text=cleared?"Copied public address cleared from the clipboard.":"Clipboard contents changed outside WalletVault.";
        };
        Closing+=(_,e)=>{if(!e.Cancel&&copiedPublicAddress!=null)ClipboardOwnership.TryClear(copiedAddressSequence,copiedPublicAddress,copiedAddressOwner,out bool ignored);};
        Closed+=(_,_)=>{clipboardExpiry.Stop();copiedPublicAddress=null;};
    }
    private void ProtectRecipientPaste(TextBox input)
    {
        DataObject.AddPastingHandler(input,async(_,e)=>
        {
            if(copiedPublicAddress==null||!e.DataObject.GetDataPresent(DataFormats.UnicodeText))return;
            string value=(e.DataObject.GetData(DataFormats.UnicodeText) as string??"").Trim();
            if(value.Length>200||value.Any(char.IsControl)){e.CancelCommand();await ShowErrorPrompt("Invalid recipient address","Paste one address of at most 200 characters without control characters.",input);return;}
            if(value.Length==0||string.Equals(value,copiedPublicAddress,StringComparison.Ordinal))return;
            e.CancelCommand();long epoch=storageEpoch;
            bool accept=await ShowConfirmationPrompt("Check the pasted recipient","This address differs from the last address copied in WalletVault. It may be an intentional change. Compare the full recipient independently before continuing.\n\nPasted address:\n"+value,"Use this address");
            if(accept&&epoch==storageEpoch&&!sftpLocked&&input.IsVisible)input.Text=value;
        });
    }
}
