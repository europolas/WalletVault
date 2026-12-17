using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WalletVault;
public partial class MainWindow
{
    private Action? clearRevealedPrivateKey;
    private Func<string?>? privateKeyExportTestPath;
    private string[]? privateExportTestFrames;
    private void ShowPrivateKeyAccess()
    {
        if (Selected is not { } file) return;
        string id = Text(Header(file)["vault_id"]);
        var body = FormBody("Private key", "Reveal or export the selected wallet key after phone approval and your PC password.");
        returnPage = "wallets"; page = "private_key";
        body.Children.Add(Card(T(NetworkLabel(Network(file)) + " · " + Text(Record(file)["asset"]!["symbol"]) + "\n" + Text(Record(file)["address"]))));
        var note = T("The exported file is unencrypted. Anyone holding the key can use it without WalletVault approval. This action requires Phone 0.3.15 or later.");
        note.Margin = VerticalBlockPanel.After; body.Children.Add(note);
        body.Children.Add(Compact(AsyncButton("Unlock private key", async () =>
        {
            long generation = navigationGeneration, epoch = storageEpoch;
            var result = await Run(new() { ["action"] = "export", ["vault_id"] = id, ["password"] = "" }, notifyFailure: false);
            try
            {
                if (generation != navigationGeneration || epoch != storageEpoch || sftpLocked) return;
                if (result == null) { ShowPrivateKeyAccess(); await ShowErrorPrompt("Private key was not unlocked", lastOperationFailure ?? "The action was cancelled."); return; }
                var record = result["record"]?.AsObject() ?? throw new InvalidDataException("The core did not return the selected key.");
                if (Text(result["protocol"]) != "WalletVault/PrivateKeyExport/1" || Text(result["vault_id"]) != id || Text(record["id"]) != Text(Record(file)["id"]) || Text(record["address"]) != Text(Record(file)["address"]) || !JsonNode.DeepEquals(record["asset"], Record(file)["asset"]))
                    throw new InvalidDataException("The exported key does not match the selected record.");
                using var materialOnFailure = new PrivateKeyMaterial(Text(record["private_key"]));
                record.Remove("private_key");
                ShowUnlockedPrivateKey(file, materialOnFailure.Characters, Text(result["key_format"]));
            }
            catch (Exception e) when (e is not OutOfMemoryException) { ShowPrivateKeyAccess(); await ShowErrorPrompt("Private key was not unlocked", UserFacingFailure(e.Message)); }
            finally { result?.Clear(); }
        }, true)));
    }
    private void ShowUnlockedPrivateKey(JsonObject file, ReadOnlySpan<char> key, string format)
    {
        string formatCaption = format switch { "solana_base58_keypair_64" => "Solana keypair · Base58 · 64 bytes", "bitcoin_wif" => "Bitcoin private key · WIF", "evm_hex_32" => "Private key · hexadecimal · 32 bytes", "tron_hex_32" => "TRON private key · hexadecimal", "monero_keys_v1" => "Monero spend / view keys · JSON", _ => throw new InvalidDataException("Unsupported private key export format.") };
        var body = FormBody("Private key", "This view clears after 60 seconds, on navigation, or when the application is locked or closed.");
        returnPage = "wallets"; page = "private_key";
        var material = new PrivateKeyMaterial(key);
        var view = new PrivateKeyView(); body.Children.Add(view);
        view.Asset.Text = NetworkLabel(Network(file)) + " · " + Text(Record(file)["asset"]!["symbol"]);
        view.Wallet.Text = WalletNameOf(file) + " / " + RecordNameOf(file);
        view.Address.Text = Text(Record(file)["address"]);
        view.Format.Text = formatCaption;
        view.Key.Text = "••••••••••••••••••••••••••••••••";
        bool visible = false, cleared = false, wasRevealed=false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void Clear()
        {
            if (cleared) return; cleared = true; timer.Stop(); material.Dispose();
            if(wasRevealed)GuideComplete(23,"An explicitly authorized private key was revealed and then cleared.");
            view.Key.Clear(); view.Reveal.IsEnabled = view.Export.IsEnabled = false;
            view.State.Text = "Private key cleared. Unlock again to view or export it.";
        }
        clearRevealedPrivateKey = Clear;
        void Tick()
        {
            if (material.Remaining <= TimeSpan.Zero) { Clear(); return; }
            view.State.Text = $"Clears in {Math.Ceiling(material.Remaining.TotalSeconds):0} seconds. Saved files and copies you make remain outside WalletVault.";
        }
        timer.Tick += (_, _) => Tick(); Tick(); timer.Start();
        view.Reveal.Click += async (_, _) =>
        {
            if (material.Remaining <= TimeSpan.Zero) { Clear(); return; }
            try { visible = !visible;if(visible)wasRevealed=true;else if(wasRevealed)GuideComplete(23,"An explicitly authorized private key was revealed and hidden."); view.Key.Text = visible ? new string(material.Characters) : "••••••••••••••••••••••••••••••••"; view.Reveal.Content = visible ? "Hide private key" : "Show private key"; }
            catch (Exception e) when (e is not OutOfMemoryException) { Clear(); await ShowErrorPrompt("Private key is unavailable", e.Message); }
        };
        view.Export.Click += async (_, _) =>
        {
            var dialog = new SaveFileDialog { Title = "Save unencrypted private key", Filter = "Plaintext private key (*.txt)|*.txt", FileName = "WalletVault-private-key.txt", OverwritePrompt = false };
            string? chosen = testing && privateKeyExportTestPath != null ? privateKeyExportTestPath() : dialog.ShowDialog(this) == true ? dialog.FileName : null;
            if (chosen == null) return;
            try { material.WritePlaintext(chosen); view.State.Text = "Plaintext key saved. This file remains after the application locks or closes."; }
            catch (Exception e) when (e is not OutOfMemoryException) { await ShowErrorPrompt("Private key was not saved", e is IOException && File.Exists(chosen) ? "Choose a new filename. Existing files are never overwritten." : e.Message); }
        };
        view.Done.Click += (_, _) => { ClearSecrets(); ShowWallets(); };
    }
}
