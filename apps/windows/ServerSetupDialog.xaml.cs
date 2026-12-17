using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Text.RegularExpressions;
namespace WalletVault;
public partial class ServerSetupDialog : Window
{
    internal const string RecoveryInstructions="""
INDEPENDENT RECOVERY

Without root/sudo, a start directory is NOT confinement. If the SFTP account can
rewrite its own authorized_keys, a stolen app key can remove its key restrictions.
Prefer a provider-managed isolated account or an administrator-created chroot.

Server revisions are useful for interrupted writes, but share the server's failure
and account-deletion risks. They are NOT an independent recovery backup.

Use Backups > Create full backup after adding keys or changing
security settings. Save the encrypted .wvbackup to a removable encrypted drive,
or copy that export to a separate server/account. Disconnect the removable drive.
The active SFTP credentials must not be able to erase the independent backup.

Keep the WalletVault recovery phrase and its original phone PIN separately.
Full recovery also needs the PC password used when that backup was made.
A raw SFTP working-profile revision is tied to the original Windows/TPM identity;
it is not a replacement for a full recovery export on a new PC.
Test full recovery with synthetic data before relying on it for funds.

INTERRUPTED SESSION

A crash or network loss can leave session.lock inside the configured profile directory. WalletVault never steals
this lock automatically: doing so could overwrite another live session.
First close WalletVault on EVERY computer and verify no client is still connected.
Only then, in the administrator's server console:

wv_sftp_stale_lock() (
    set -euo pipefail
    local WV_DIR WV_DEST
    read -r -p 'Absolute server-side profile directory (e.g. /srv/walletvault/profile/my-profile): ' WV_DIR </dev/tty
    [[ "$WV_DIR" = /* && -f "${WV_DIR%/}/session.lock" && ! -L "${WV_DIR%/}/session.lock" ]] || return 1
    WV_DEST=$(mktemp -d /root/walletvault-interrupted.XXXXXX)
    chmod 0700 "$WV_DEST"
    mv -- "${WV_DIR%/}/session.lock" "$WV_DEST/session.lock"
    printf 'Interrupted lock quarantined at %s\n' "$WV_DEST/session.lock"
)
if [ "$(id -u)" -eq 0 ]; then wv_sftp_stale_lock; else sudo bash -c "$(declare -f wv_sftp_stale_lock); wv_sftp_stale_lock"; fi
unset -f wv_sftp_stale_lock

Unlock again. If the saved revision differs, WalletVault blocks automatic rollback;
use your independent recovery backup rather than deleting or replacing profile files.

OTHER LIMITS

Server administrator access can copy, delete or replay encrypted files. Client-side
integrity checks detect alteration; a locally retained authenticated revision anchor
blocks known rollback. Restoring an old PC image can also roll back that anchor.
SFTP upload verification and atomic rename do not guarantee survival of arbitrary
server hardware/power failure. Use reliable storage and independent backups.

No app can guarantee removal of Windows pagefile, hibernation, crash-dump or malware
copies. Enable full-disk encryption and protect the operating system.
""";
    internal const string FingerprintCommands="""
# Read-only SSH host public key fingerprints; no root normally needed.
for WV_HOST_KEY in /etc/ssh/ssh_host_*_key.pub; do
    ssh-keygen -lf "$WV_HOST_KEY" -E sha256
done
""";
    internal const string FingerprintInstructions="""
WHAT IS THIS FIELD?

The SHA256 fingerprint identifies your server's public SSH host key.
WalletVault compares it on every new connection, before SFTP authentication.
A mismatch blocks the connection. Your account SSH key/password authenticates
YOU to the server; this fingerprint authenticates the SERVER to WalletVault.
The fingerprint is public and is not your private SSH key or wallet key.

WHERE TO GET IT

Open your VPS provider's trusted web console (or ask its administrator).
Run this read-only command on the SERVER; root is normally not needed:

ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub -E sha256

If that file is unavailable, list the configured public host key fingerprints:

for WV_HOST_KEY in /etc/ssh/ssh_host_*_key.pub; do
    ssh-keygen -lf "$WV_HOST_KEY" -E sha256
done

Paste ONLY SHA256:... into WalletVault. Do not paste the leading number,
server name, (ED25519)/(RSA) suffix, or contents of a private key file.
Different host key algorithms have different fingerprints. The value must
match the host key offered to WalletVault by the server.

OPTIONAL MANUAL VERIFICATION

You can leave this field blank. WalletVault then retrieves the server's
fingerprint without sending your account password or private SSH key and
asks you to confirm that server. It saves the confirmed fingerprint and
checks it on subsequent connections. Confirming an unverified first key
cannot detect an attacker already intercepting that first connection.
Comparing with your trusted provider console adds that protection.
A pasted fingerprint must match exactly; WalletVault never silently replaces it.

CHANGED FINGERPRINT

Reinstalling a VPS or rotating host keys can change its fingerprint. Verify
the new value through the provider console before updating settings.
An IP address, encrypted connection, or ssh-keyscan result obtained through
the same untrusted connection alone does not establish server identity.
A matching key does not prove that the server itself is free of malware.
""";
    private readonly string publicKey;
    public ServerSetupDialog(string generatedPublicKey="",bool fingerprintInfo=false,bool backupOnly=false)
    {
        publicKey=generatedPublicKey;
        InitializeComponent();
        MainWindow.TrackWindowScale(this);
        if(!fingerprintInfo) DialogDescription.Text=backupOnly?
            "Archive backup setup: keep active storage unchanged. Generate and save your SSH key first; run the dedicated-account recipe as root / sudo, then enter walletvault and /profile in Backups. Verify the host key through the server console. The optional password recipe applies only to that dedicated account.":
            "Root / sudo runs these setup commands; WalletVault connects as the dedicated account, never root. Generate and save your SSH key first. Use /profile inside the chroot, not /srv/walletvault/profile. Existing Local wallets can use Backups without switching working storage. Review commands before running them.";
        Loaded+=(_,_)=>{if(Owner is {} owner) {foreach(var name in new[]{"CanvasBrush","TextBrush","SecondaryTextBrush","CardBrush","StrokeBrush","BodyFontSize","CaptionFontSize","SubtitleFontSize","TitleFontSize"}) if(owner.TryFindResource(name) is {} value) Resources[name]=value;Commands.FontSize=12*TextScale.Factor;} };
        Method.SelectionChanged+=(_,_)=>Describe();
        CopyButton.Click+=(_,_)=>Clipboard.SetText(fingerprintInfo?FingerprintCommands:Commands.Text);FullGuideButton.Click+=(_,_)=>ShowGuide();CloseButton.Click+=(_,_)=>Close();Describe();
        if(fingerprintInfo){
            CopyButton.Content="Copy commands";Title="Server host key fingerprint";DialogHeading.Text="Verify your SFTP server";
            DialogDescription.Text="This public fingerprint identifies the server. It is different from the SSH key WalletVault generates for your account.";
            Method.Visibility=Visibility.Collapsed;Commands.Text=FingerprintInstructions;Commands.ScrollToHome();
        }
    }
    internal Window? ShowGuide()
    {
        string path=Path.Combine(AppContext.BaseDirectory,"SFTP-server-guide.md");
        if(!File.Exists(path))return null;
        var document=new FlowDocument { PagePadding=new Thickness(20),FontFamily=FontFamily,FontSize=14*TextScale.Factor };
        var lines=File.ReadAllLines(path);
        string section="SFTP";
        int commandNumber=0;
        for(int i=0;i<lines.Length;i++)
        {
            string line=lines[i];
            if(line.StartsWith("```",StringComparison.Ordinal))
            {
                var code=new System.Text.StringBuilder();
                while(++i<lines.Length&&!lines[i].StartsWith("```",StringComparison.Ordinal))code.AppendLine(lines[i]);
                var box=new TextBox{Text=code.ToString().TrimEnd(),IsReadOnly=true,FontFamily=new FontFamily("Consolas"),
                    FontSize=12*TextScale.Factor,TextWrapping=TextWrapping.NoWrap,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto};
                AutomationProperties.SetName(box,$"Command block {++commandNumber} · {section}");
                AutomationProperties.SetHelpText(box,"Select and copy these commands.");
                document.Blocks.Add(new BlockUIContainer(box));
                continue;
            }
            if(string.IsNullOrWhiteSpace(line))continue;
            if(line.StartsWith('|')&&i+1<lines.Length&&lines[i+1].StartsWith('|')&&
                TableCells(lines[i+1]).All(cell=>Regex.IsMatch(cell,@"^:?-{3,}:?$")))
            {
                var columns=TableCells(line);
                var table=new Table{CellSpacing=0,Margin=new Thickness(0,8,0,12)};
                for(int c=0;c<columns.Length;c++)table.Columns.Add(new(){Width=new GridLength(c==0?1:2,GridUnitType.Star)});
                var group=new TableRowGroup();table.RowGroups.Add(group);
                void AddRow(string[] cells,bool header)
                {
                    var row=new TableRow();
                    foreach(var text in cells)
                    {
                        var cell=new TableCell(GuideParagraph(text)){Padding=new Thickness(8,5,8,5),BorderThickness=new Thickness(0,0,0,1)};
                        cell.SetResourceReference(TableCell.BorderBrushProperty,"StrokeBrush");
                        if(header){cell.FontWeight=FontWeights.SemiBold;cell.SetResourceReference(TableCell.BackgroundProperty,"CardBrush");}
                        row.Cells.Add(cell);
                    }
                    group.Rows.Add(row);
                }
                AddRow(columns,true);
                i++;
                while(i+1<lines.Length&&lines[i+1].StartsWith('|')&&TableCells(lines[i+1]).Length==columns.Length)
                    AddRow(TableCells(lines[++i]),false);
                document.Blocks.Add(table);
                continue;
            }
            int level=line.TakeWhile(c=>c=='#').Count();
            bool heading=level>0&&level<line.Length&&line[level]==' ';
            var paragraph=GuideParagraph(heading?line[(level+1)..]:line);
            if(heading)
            {
                section=line[(level+1)..];
                paragraph.FontWeight=FontWeights.SemiBold;paragraph.FontSize=(level==1?23:17)*TextScale.Factor;
                AutomationProperties.SetHeadingLevel(paragraph,level==1?AutomationHeadingLevel.Level1:AutomationHeadingLevel.Level2);
            }
            document.Blocks.Add(paragraph);
        }
        var view=new FlowDocumentScrollViewer{Document=document};
        var window=new Window{Owner=this,Title="WalletVault · SFTP server setup and recovery",Content=view,Width=820,Height=680,
            MinWidth=500,MinHeight=400,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        FluentTheme.Apply(window,FluentTheme.Dark,false);
        MainWindow.TrackWindowScale(window);
        window.SetResourceReference(BackgroundProperty,"CanvasBrush");
        document.SetResourceReference(FlowDocument.ForegroundProperty,"TextBrush");
        view.SetResourceReference(Control.BackgroundProperty,"CanvasBrush");
        window.Show();return window;
    }
    private static string[] TableCells(string line)=>line.Trim().Trim('|').Split('|',StringSplitOptions.TrimEntries);
    private static Paragraph GuideParagraph(string text)
    {
        var paragraph=new Paragraph{Margin=new Thickness(0,4,0,4)};
        int start=0;
        foreach(Match token in Regex.Matches(text,@"\*\*(.+?)\*\*|`([^`]+)`"))
        {
            paragraph.Inlines.Add(new Run(text[start..token.Index]));
            if(token.Groups[1].Success)paragraph.Inlines.Add(new Bold(new Run(token.Groups[1].Value)));
            else paragraph.Inlines.Add(new Run(token.Groups[2].Value){FontFamily=new FontFamily("Consolas")});
            start=token.Index+token.Length;
        }
        paragraph.Inlines.Add(new Run(text[start..]));
        return paragraph;
    }
    private static string Resource(string name)
    {
        using var stream=typeof(ServerSetupDialog).Assembly.GetManifestResourceStream("WalletVault.Sftp."+name)!;
        using var reader=new StreamReader(stream);return reader.ReadToEnd();
    }
    private void Describe()
    {
        if(Commands==null)return;
        Commands.Text=Method.SelectedIndex switch {0=>Resource("setup-ubuntu-debian.sh"),1=>Resource("no-admin.sh"),2=>Resource("password-auth.sh"),3=>Resource("maintenance.sh"),4=>Resource("firewall.sh"),5=>Resource("admin-key-login.sh"),_=>RecoveryInstructions};
        // Only app-generated public keys are interpolated; never server passwords or private keys.
        if(System.Text.RegularExpressions.Regex.IsMatch(publicKey,@"\A(?:ssh-ed25519|ssh-rsa) [A-Za-z0-9+/]+={0,2} WalletVault\z")) Commands.Text=Commands.Text.Replace("local WV_KEY=\"${WV_PUBLIC_KEY:-}\"","local WV_KEY='"+publicKey+"'");
        Commands.ScrollToHome();
    }
}
public partial class MainWindow
{
    private string storageSetupPublicKey="";
    private ServerSetupDialog CreateSftpServerDialog(bool backupOnly=false){var dialog=new ServerSetupDialog(storageSetupPublicKey,backupOnly:backupOnly){Owner=this};FluentTheme.Apply(dialog,FluentTheme.Dark,false);return dialog;}
    private void ShowSftpFingerprintInfo(){var dialog=new ServerSetupDialog(fingerprintInfo:true){Owner=this};FluentTheme.Apply(dialog,FluentTheme.Dark,false);dialog.ShowDialog();}
    private async Task<bool> ConfirmSftpIdentity(SftpConnectionSettings settings,Func<bool>? stillCurrent=null,
        Func<string,string,string,Task<bool>>? confirm=null)
    {
        if(settings.Fingerprint.Length>0)return true;
        string detected=await SftpProfileSession.ProbeFingerprintAsync(settings);
        if(stillCurrent?.Invoke()==false)return false;
        bool accepted=await (confirm??ShowConfirmationPrompt)("Confirm SFTP server",$"{settings.Host}:{settings.Port}\n\nServer host key: {detected}\n\nCompare this value with your VPS provider console. If you skip independent verification, the first connection could be to an impersonator. WalletVault will save this key and block future changes.\n\nConnect to this server?","Connect");
        if(accepted){settings.Fingerprint=detected;RecordActivity("sftp_hostkey","OPERATION_COMPLETED",ActivityOutcome.Completed,"sftp");}
        return accepted;
    }
    private void ShowSftpServerInstructions(bool backupOnly=false)=>CreateSftpServerDialog(backupOnly).ShowDialog();
}
