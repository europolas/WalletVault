using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace WalletVault;

public partial class MainWindow
{
    private sealed class SftpKeySelection : IDisposable
    {
        internal string PrivateKey { get; private set; } = "";
        internal string PublicKey { get; private set; } = "";
        internal bool Disposed { get; private set; }
        internal bool HasSavedCopy { get; private set; }
        internal bool CanSave => !Disposed && PrivateKey.Length > 0;
        internal void Generate()
        {
            if (Disposed) throw new ObjectDisposedException(nameof(SftpKeySelection));
            (PrivateKey, PublicKey) = SftpProfileSession.GenerateKey();
            HasSavedCopy = false;
        }
        internal void Load(string path)
        {
            if (Disposed) throw new ObjectDisposedException(nameof(SftpKeySelection));
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is <= 0 or > 64 * 1024) throw new InvalidDataException("The SSH private key file must contain 1 to 65536 bytes.");
            byte[] bytes = new byte[checked((int)file.Length)];
            try
            {
                file.ReadExactly(bytes);
                if (file.ReadByte() != -1) throw new IOException("The SSH key file changed while reading.");
                using var parsed = new Renci.SshNet.PrivateKeyFile(new MemoryStream(bytes, writable: false));
                PrivateKey = Encoding.UTF8.GetString(bytes);
                HasSavedCopy = true;
                try { PublicKey = SftpProfileSession.PublicFromPrivate(PrivateKey); }
                catch (Exception e) when (e is CryptographicException or ArgumentException or NotSupportedException) { PublicKey = ""; }
            }
            catch (Renci.SshNet.Common.SshException) { throw new InvalidDataException("The SSH private key could not be read. Choose the complete, unencrypted SSH private key file or use the dedicated SFTP account password."); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        internal void Save(string path)
        {
            if (!CanSave) throw new InvalidOperationException("Generate or select an SSH key first.");
            PrivateFile.WriteUtf8New(path, PrivateKey.AsSpan());
            HasSavedCopy = true;
        }
        public void Dispose() { PrivateKey = PublicKey = ""; Disposed = true; }
    }

    // Native autosize actions wrap as whole buttons. The key itself is never
    // displayed, copied, logged, or persisted merely by generating it.
    private static void SftpActionRow(Panel parent, params Button[] buttons) => ActionRow(parent, buttons);

    private SftpKeySelection AddSftpKeyFields(Panel parent, Action? selected = null)
    {
        long epoch = storageEpoch, generation = navigationGeneration;
        var origin = PageHost.Content;
        var choice = new SftpKeySelection();
        var publicKey = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MinHeight = 56 };
        Field(parent, "Public key — add this to the server authorized_keys", publicKey);
        var status = T("No SSH key selected. Generated keys remain temporary until you explicitly save them or save a working-profile connection.", "Caption");
        parent.Children.Add(status);
        Button save = null!;
        void Update(string text)
        {
            publicKey.Text = storageSetupPublicKey = choice.PublicKey;
            status.Text = text;
            save.IsEnabled = choice.CanSave;
        }
        var generate = ActionButton("Generate SSH key", () =>
        {
            choice.Generate();
            Update("SSH key generated for this form. Add its public key using Server setup instructions. Save the private key before leaving if you need it in another form or after restart.");
            selected?.Invoke();
        });
        var load = ActionButton("Choose existing SSH private key", () =>
        {
            var dialog = new OpenFileDialog { Title = "Choose the dedicated SFTP account SSH private key" };
            if (dialog.ShowDialog(this) != true) return;
            choice.Load(dialog.FileName);
            Update("SSH key selected for this form only. Its matching public key must already be authorized on the server.");
            selected?.Invoke();
        });
        save = AsyncButton("Save SSH private key", async () =>
        {
            if (!choice.CanSave) return;
            if (!await ShowConfirmationPrompt("Save the SSH private key?", "This file is a private login credential for your dedicated SFTP account. It is not a wallet key and does not replace your recovery backup. The exported file is not encrypted; save it on an encrypted drive and keep it private. WalletVault restricts its Windows file permissions and never overwrites an existing file.", "Choose file")) return;
            if (choice.Disposed || epoch != storageEpoch || generation != navigationGeneration || !IsCurrentForm(origin)) return;
            var dialog = new SaveFileDialog { Title = "Save SSH private key", FileName = "WalletVault-SFTP-private-key.pem", Filter = "SSH private key (*.pem)|*.pem|All files (*.*)|*.*", OverwritePrompt = false };
            if (dialog.ShowDialog(this) != true) return;
            if (choice.Disposed || epoch != storageEpoch || generation != navigationGeneration || !IsCurrentForm(origin)) return;
            string destination = Path.GetFullPath(dialog.FileName), profile = Path.GetFullPath(CoreClient.DataRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (destination.StartsWith(profile, StringComparison.OrdinalIgnoreCase)) throw new IOException("Choose a private-key location outside the active WalletVault profile directory.");
            choice.Save(destination);
            Update("SSH private key saved to your selected file with restricted permissions. Choose that file in Backups when needed; this form has not changed active storage.");
            Notice("SSH private key saved. Keep the file private and separate from your recovery information.", PromptKind.Success);
        });
        save.IsEnabled = false;
        SftpActionRow(parent, generate, load, save);
        void Cleanup()
        {
            if(choice.Disposed)return;
            if (storageSetupPublicKey == choice.PublicKey) storageSetupPublicKey = "";
            choice.Dispose(); publicKey.Clear(); status.Text = "No SSH key selected."; save.IsEnabled = false;
            Closed-=WindowClosed;
        }
        void WindowClosed(object? sender,EventArgs e)=>Cleanup();
        Closed+=WindowClosed;
        parent.Unloaded += (_, _) =>
        {
            // Native theme template reconnection can briefly unload the same
            // live form. Discard only when its actual operation context ends.
            if(epoch!=storageEpoch||generation!=navigationGeneration||!IsCurrentForm(origin))Cleanup();
        };
        return choice;
    }

    private static void ScrollFormWithMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (e.Handled || sender is not ScrollViewer { ScrollableHeight: > 0 } viewer) return;
        DependencyObject? target = e.OriginalSource as DependencyObject;
        while (target != null && !ReferenceEquals(target, viewer))
        {
            if (target is ComboBox { IsDropDownOpen: true } or ScrollViewer { ScrollableHeight: > 0 }) return;
            target = target is Visual || target is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(target) : LogicalTreeHelper.GetParent(target);
        }
        int lines=SystemParameters.WheelScrollLines;
        if(lines==0)return;
        double step=lines<0?viewer.ViewportHeight:16*lines;
        viewer.ScrollToVerticalOffset(viewer.VerticalOffset - e.Delta / 120d * step);
        e.Handled = true;
    }

    private void NameSftpScrollArea()
    {
        if (PageHost.Content is not ScrollViewer viewer) return;
        AutomationProperties.SetName(viewer, "SFTP form scroll area");
    }
}
