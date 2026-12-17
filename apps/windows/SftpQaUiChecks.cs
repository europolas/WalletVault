using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    // Called only by the native isolated UI suite. No user profile, real server,
    // account password or financial private key participates in these checks.
    private async Task CheckSftpQaUi(Action<string> save)
    {
        if (!testing || fixtureRoot == null) throw new InvalidOperationException("Isolated UI mode required.");
        double width = Width, height = Height;
        try
        {
            string keyPath = Path.Combine(fixtureRoot, "generated-backup-ssh-key.pem");
            if (File.Exists(keyPath)) File.Delete(keyPath);
            try
            {
                using var generated = new SftpKeySelection(); generated.Generate();
                if (!generated.CanSave || generated.HasSavedCopy) throw new InvalidOperationException("A fresh SSH key is incorrectly described as persisted.");
                generated.Save(keyPath);
                if (!generated.HasSavedCopy) throw new InvalidOperationException("Explicit SSH export did not mark the saved copy.");
                using var reopened = new SftpKeySelection(); reopened.Load(keyPath);
                if (reopened.PublicKey != generated.PublicKey || reopened.PrivateKey != generated.PrivateKey) throw new InvalidOperationException("An exported generated SSH key cannot be used by the backup selector.");
                byte[] before = SHA256.HashData(File.ReadAllBytes(keyPath)); bool refused = false;
                try { generated.Save(keyPath); } catch (IOException) { refused = true; }
                if (!refused || !before.SequenceEqual(SHA256.HashData(File.ReadAllBytes(keyPath)))) throw new InvalidOperationException("SSH private-key export overwrote an existing file.");
                generated.Dispose();
                if (generated.CanSave || generated.PrivateKey.Length != 0) throw new InvalidOperationException("An unloaded SSH key selection remains usable.");
            }
            finally { if (File.Exists(keyPath)) File.Delete(keyPath); }

            foreach (bool dark in new[] { false, true })
            {
                FluentTheme.Apply(this, dark, false); Width = 1120; Height = 720;
                Navigate("phone");
                var storage=ShowProfileStorageDialog();
                UpdateLayout();
                Descendants(FormDialogHost).OfType<System.Windows.Controls.Primitives.ToggleButton>()
                    .Single(c=>AutomationProperties.GetName(c)=="SFTP server").IsChecked=true;
                var viewer=Descendants(FormDialogOverlay).OfType<ScrollViewer>().First();
                viewer.ScrollToBottom();UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var move=Descendants(FormDialogHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Move profile to SFTP");
                if(move.TranslatePoint(new Point(0,move.ActualHeight),viewer).Y>viewer.ActualHeight+1)
                    throw new InvalidOperationException("The move button is clipped after scrolling.");
                save("ui-wpf-qa-sftp-scroll-"+(dark?"dark":"light")+".png");
                closeFormDialog!.Invoke();
                await storage;

                ShowPortableBackupForm(initialDestination: 2); UpdateLayout();
                var backupGenerate = Descendants(PageHost).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Generate SSH key");
                backupGenerate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!Descendants(PageHost).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Save SSH private key").IsEnabled) throw new InvalidOperationException("Backup setup cannot generate and export its own SSH key.");
                if (!Descendants(PageHost).OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Server setup instructions")) throw new InvalidOperationException("Backup setup has no matching server recipe.");
                save("ui-wpf-qa-sftp-backup-key-" + (dark ? "dark" : "light") + ".png");
            }
        }
        finally { Width = width; Height = height; FluentTheme.Apply(this, false, false); Navigate("wallets"); }
    }
}
