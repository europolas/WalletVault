# WalletVault: SFTP server setup and recovery

This guide covers Ubuntu and Debian servers running OpenSSH. Commands for accounts, services and firewalls may differ on other systems. Before running any commands, confirm that you can reach your provider’s web or recovery console. Keep your current administrator SSH session open.

## 1. What the server stores

The SFTP server stores an encrypted **working profile**. Your WalletVault PC password and SSH private key stay on your PC. A server administrator can copy, delete, replace or replay older encrypted files. Encryption protects the contents. Availability, revision history and independent backups need their own safeguards.

WalletVault requires hybrid SSH key exchange by default. Update OpenSSH on the server if it lacks support. For compatibility, you can explicitly allow classical exchange after verifying the server’s host key fingerprint. The exception applies to a single host, port and host key. Changing any of those requires a fresh confirmation.

The working profile is held in the PC’s memory while WalletVault is open. The SFTP profile locks when the configured idle timer expires, when Windows locks or sleeps, or when you choose Lock or press Ctrl+Shift+L. WalletVault removes its local working profile when it closes or locks. The encrypted SFTP connection settings and required Windows and TPM state remain. The Windows page file, hibernation and diagnostics may retain other traces. Use disk encryption and secure your Windows account.

The SSH account password and WalletVault PC password are **separate passwords**. Use a dedicated WalletVault SSH key for sign-in and a strong, unique PC password or passphrase. Anyone with a copy of the encrypted file can attempt offline guesses without triggering the app’s attempt counter.

## 2. Choose the option that matches your access

| Available access | What you can do |
|---|---|
| Root | Create a dedicated `walletvault` account with a `chroot`, and disable shell access and forwarding. |
| Account with sudo | Set up the same restrictions. The main command block invokes sudo when needed. |
| SSH without sudo | Restrict one key in your own account. The rest of the account remains accessible and there is no `chroot`. |
| Web control panel with SSH keys only | Upload a public key to the account specified by your provider. This alone creates no restricted SFTP account. |
| Managed SFTP | Ask for a dedicated user, a private directory, the host key fingerprint, and support for atomic OpenSSH POSIX rename. |

## 2.0. Create an administrator key and add it in the web console

If you need a new key for SSH access to the server, run this block in **Windows PowerShell** before connecting. It creates a separate administrator key and copies the **public** half to the clipboard. An existing key at that path is kept.

```powershell
$wvAdminKey = Join-Path $env:USERPROFILE ".ssh\walletvault-admin"
New-Item -ItemType Directory -Path (Split-Path $wvAdminKey) -Force | Out-Null
if ((Test-Path $wvAdminKey) -or (Test-Path "$wvAdminKey.pub")) {
    throw "A key already exists at $wvAdminKey. Keep it; do not overwrite it."
}
ssh-keygen -t ed25519 -a 64 -f $wvAdminKey -C "WalletVault server administration"
if ($LASTEXITCODE -ne 0) { throw "SSH key generation failed." }
Get-Content -Raw "$wvAdminKey.pub" | Set-Clipboard
Write-Output "Public key copied. Private key path for the next step: $wvAdminKey"
```

When `ssh-keygen` asks for a passphrase, choose a strong, separate passphrase and keep it safely. Paste the copied public key into **SSH keys / Add key** in the VPS control panel. Keep the private file without the `.pub` suffix on your PC. Assign the key to the correct VPS and account. Some providers install keys only during provisioning. For existing servers, use their console or ask support. Adding a key does not grant sudo or isolate SFTP.

If you already have an administrator key, enter its private file path in the next step. Use a different key for WalletVault. The app creates its own account key with **Generate SSH key**.

## 2.1. Connect from Windows Terminal

If you are using SSH in place of the provider’s web console, open Windows Terminal or PowerShell and paste this block. Use the SSH username and port supplied by your provider. Run this block on **your Windows PC**, then run the Bash blocks in the Linux server’s terminal.

```powershell
$wvServer = Read-Host "Server IP or hostname"
$wvUser = Read-Host "SSH login user supplied by your provider"
$wvPort = Read-Host "SSH port (Enter for 22)"
if ([string]::IsNullOrWhiteSpace($wvPort)) { $wvPort = 22 }
$wvKey = Read-Host "Administrator private key file path (Enter for password/default SSH agent)"
if ([string]::IsNullOrWhiteSpace($wvKey)) {
    ssh -p $wvPort "$wvUser@$wvServer"
} else {
    ssh -i $wvKey -o IdentitiesOnly=yes -p $wvPort "$wvUser@$wvServer"
}
```

Compare the server’s host key fingerprint with the one in the provider’s console before accepting the first SSH connection. SSH prompts for the account password separately if required. Keep passwords out of commands.

## 3. SSH keys and the provider’s control panel

1. Keep the administrator key for administration. Confirm which user the control panel installs it for and whether your provider requires a reboot.
2. In WalletVault, open **Security → Profile location → SFTP server**, select **SSH key**, then select **Generate SSH key**. Copy only the **Public key** field. To use the same key in the Backups form, select **Save private key** here, then select that file in Backups. WalletVault does not write an unsaved generated private key to disk.
3. Keep the WalletVault key out of the root account. The main setup adds it to the dedicated `walletvault` account.
4. If the web panel only supports the main or root account, use it for administrative access and create the application account over SSH. Without sudo, ask your provider to create a dedicated account or use the limited setup in section 5.
5. If you add key restrictions to `authorized_keys`, do not add a second, unrestricted copy of that key through the web panel. The unrestricted entry can defeat the restrictions. Check whether your provider’s panel overwrites manual edits.

## 4. Root or sudo: set up the recommended dedicated account

Copy the **entire** block into Bash on the server. When prompted, paste the WalletVault **public** key as a single line. If you already generated a key in the app, the setup dialog inserts it into its copy of the command. This leaves root and your administrator sign-in rules intact.

Install `openssh-server` with the server’s package manager if it is missing. This block stops if required configuration is missing or the account name is already in use for another purpose. It preserves existing public keys.

```bash
# WalletVault: dedicated SFTP account on Ubuntu/Debian with OpenSSH.
# Keep the current administrator connection open. This does not disable it.
# Paste the entire block into bash. Root OR a sudo-capable account is supported.
wv_sftp_setup() (
    set -euo pipefail
    local WV_KEY="${WV_PUBLIC_KEY:-}"
    if [ -z "$WV_KEY" ]; then
        read -r -p 'Paste the WalletVault PUBLIC SSH key (one line): ' WV_KEY </dev/tty
    fi
    case "$WV_KEY" in
        'ssh-rsa '*|'ssh-ed25519 '*|'ecdsa-sha2-nistp256 '*) ;;
        *) echo 'A complete SSH PUBLIC key is required. Do not enter a password/private key.' >&2; return 1 ;;
    esac
    if printf '%s' "$WV_KEY" | grep -q '[[:cntrl:]]'; then echo 'Public key must be one line.' >&2; return 1; fi
    local WV_KEY_CHECK
    WV_KEY_CHECK=$(mktemp)
    printf '%s\n' "$WV_KEY" > "$WV_KEY_CHECK"
    ssh-keygen -l -f "$WV_KEY_CHECK" >/dev/null || { rm -f "$WV_KEY_CHECK"; return 1; }
    rm -f "$WV_KEY_CHECK"
    test -x /usr/sbin/sshd || { echo 'Install openssh-server first.' >&2; return 1; }
    /usr/sbin/sshd -t
    grep -Eq '^[[:space:]]*Include[[:space:]].*/sshd_config.d/' /etc/ssh/sshd_config || { echo 'This server does not include sshd_config.d. Ask its administrator to install the Match block.' >&2; return 1; }
    /usr/sbin/sshd -T | grep -x 'usepam yes' >/dev/null || { echo 'This Ubuntu/Debian recipe expects UsePAM yes. Ask the administrator to review account authentication.' >&2; return 1; }
    if id walletvault >/dev/null 2>&1; then
        test "$(getent passwd walletvault | cut -d: -f6)" = /profile || { echo 'Existing walletvault account has another home; refusing to modify it.' >&2; return 1; }
        test "$(getent passwd walletvault | cut -d: -f7)" = /usr/sbin/nologin || { echo 'Existing walletvault account has another shell; refusing to modify it.' >&2; return 1; }
    else
        useradd --no-create-home --home-dir /profile --shell /usr/sbin/nologin walletvault
    fi
    install -d -o root -g root -m 0755 /srv/walletvault
    install -d -o walletvault -g walletvault -m 0700 /srv/walletvault/profile
    install -d -o root -g root -m 0755 /etc/ssh/authorized_keys
    touch /etc/ssh/authorized_keys/walletvault
    chown root:root /etc/ssh/authorized_keys/walletvault
    chmod 0644 /etc/ssh/authorized_keys/walletvault
    grep -qxF "$WV_KEY" /etc/ssh/authorized_keys/walletvault || printf '%s\n' "$WV_KEY" >> /etc/ssh/authorized_keys/walletvault
    local WV_CONF=/etc/ssh/sshd_config.d/90-walletvault.conf
    local WV_OLD
    WV_OLD=$(mktemp /etc/ssh/walletvault-config-before.XXXXXX)
    local WV_HAD_OLD=no
    if [ -f "$WV_CONF" ]; then
        grep -q '^# WalletVault dedicated SFTP account$' "$WV_CONF" || { echo 'An unrelated configuration exists; refusing to overwrite it.' >&2; rm -f "$WV_OLD"; return 1; }
        cp -p "$WV_CONF" "$WV_OLD"
        WV_HAD_OLD=yes
    fi
    cat > "$WV_CONF" <<'WV_CONFIG'
# WalletVault dedicated SFTP account
Match User walletvault
    ChrootDirectory /srv/walletvault
    ForceCommand internal-sftp -u 077
    AuthorizedKeysFile /etc/ssh/authorized_keys/%u
    PubkeyAuthentication yes
    PasswordAuthentication no
    KbdInteractiveAuthentication no
    DisableForwarding yes
    AllowTcpForwarding no
    AllowAgentForwarding no
    X11Forwarding no
    PermitTTY no
    PermitTunnel no
    MaxAuthTries 3
    MaxSessions 2
Match all
WV_CONFIG
    chmod 0644 "$WV_CONF"
    if ! /usr/sbin/sshd -t; then
        if [ "$WV_HAD_OLD" = yes ]; then cp -p "$WV_OLD" "$WV_CONF"; else rm -f "$WV_CONF"; fi
        rm -f "$WV_OLD"
        echo 'Validation failed. Previous configuration restored; SSH was NOT reloaded.' >&2
        return 1
    fi
    rm -f "$WV_OLD"
    systemctl reload ssh || systemctl reload sshd
    echo 'Dedicated account ready. App user: walletvault; remote directory: /profile.'
    echo 'Keep the administrator session open until the new SFTP login is tested.'
    echo 'Server host-key fingerprints (compare the algorithm used by the app):'
    for WV_HOST_KEY in /etc/ssh/ssh_host_*_key.pub; do ssh-keygen -lf "$WV_HOST_KEY" -E sha256; done
    echo 'Effective account restrictions:'
    /usr/sbin/sshd -T -C user=walletvault,host=localhost,addr=127.0.0.1 | grep -E '^(chrootdirectory|forcecommand|disableforwarding|permittty|passwordauthentication|authorizedkeysfile) '
)
if [ "$(id -u)" -eq 0 ]; then
    wv_sftp_setup
elif command -v sudo >/dev/null 2>&1; then
    sudo bash -c "$(declare -f wv_sftp_setup); wv_sftp_setup"
else
    echo 'Root/sudo is required for a real chroot. Use the no-admin instructions or ask your provider.' >&2
    false
fi
unset -f wv_sftp_setup
```

In the app, enter the server address, its actual SSH port, `walletvault` as the username, `/profile` as the directory and the verified server host key fingerprint. From inside the `chroot`, the server’s `/srv/walletvault/profile` appears as `/profile`. Enter the shorter path in WalletVault.

Keep `/srv/walletvault` owned by root and unwritable by the app account. Only the inner `profile` directory is writable. The public key file is root-owned and is read during authentication. It contains public keys only. `internal-sftp` allows file operations. `DisableForwarding`, `PermitTTY no` and the nologin shell restrict other channels. Server administrators retain their normal access.

## 5. SSH access without root or sudo

Ask your provider for a separate, isolated SFTP account if possible. With an ordinary account, the following limits **only WalletVault’s key**. It forces SFTP and disables forwarding and PTY access for that key. The `-d` flag only sets the initial directory. SFTP can still reach other files readable by the account. Other keys and password sign-in keep their permissions. If the account can edit its own `authorized_keys` over SFTP, a holder of the app key can remove the restrictions. Use provider-managed isolation or the root/sudo setup for a real boundary.

Run this block as your own account. It preserves the existing `authorized_keys` entries and refuses to add a duplicate key. Ask your provider if it uses a different key file or removes key options.

```bash
# No root/sudo: restrict ONLY the WalletVault key in your OWN account.
# WARNING: the start directory below is NOT a chroot. Other readable files remain
# reachable through SFTP. Password/other-key logins keep their existing privileges.
# If this account can rewrite its own authorized_keys, a holder of the app key
# can remove these restrictions through SFTP. This is NOT durable confinement.
# Prefer a provider-managed isolated SFTP account with root-managed key policy.
# Never run this as root. Use a provider-created dedicated account when available.
# Keep an administrator login / provider web console available.
wv_sftp_key_only() (
    set -euo pipefail
    test "$(id -u)" -ne 0 || { echo 'Use the root/sudo recipe for a dedicated chroot account.' >&2; return 1; }
    local WV_KEY="${WV_PUBLIC_KEY:-}"
    if [ -z "$WV_KEY" ]; then read -r -p 'Paste WalletVault PUBLIC SSH key (one line): ' WV_KEY </dev/tty; fi
    case "$WV_KEY" in 'ssh-rsa '*|'ssh-ed25519 '*|'ecdsa-sha2-nistp256 '*) ;; *) echo 'Invalid public key.' >&2; return 1;; esac
    if printf '%s' "$WV_KEY" | grep -q '[[:cntrl:]]'; then echo 'Public key must be one line.' >&2; return 1; fi
    case "$HOME" in *[!a-zA-Z0-9_./-]*) echo 'Home path needs administrator-reviewed quoting.' >&2; return 1;; esac
    local WV_CHECK
    WV_CHECK=$(mktemp)
    printf '%s\n' "$WV_KEY" > "$WV_CHECK"
    ssh-keygen -lf "$WV_CHECK" >/dev/null || { rm -f "$WV_CHECK"; return 1; }
    rm -f "$WV_CHECK"
    install -d -m 0700 "$HOME/.ssh" "$HOME/WalletVault"
    touch "$HOME/.ssh/authorized_keys"
    chmod 0600 "$HOME/.ssh/authorized_keys"
    # Preserve all existing administrator/provider keys. Reject a duplicate
    # unrestricted copy of this key: it would defeat these restrictions.
    if grep -Fq "$(printf '%s' "$WV_KEY" | awk '{print $2}')" "$HOME/.ssh/authorized_keys"; then
        echo 'This key already exists. Ask the administrator to inspect its options before adding it again.' >&2; return 1
    fi
    printf 'restrict,command="internal-sftp -d %s/WalletVault -u 077" %s\n' "$HOME" "$WV_KEY" >> "$HOME/.ssh/authorized_keys"
    printf 'App user: %s\nApp remote directory: %s/WalletVault\n' "$(id -un)" "$HOME"
    echo 'Obtain the server host fingerprint through the trusted provider console.'
    echo 'This limits this key only. It does NOT isolate the whole account or filesystem.'
)
wv_sftp_key_only
unset -f wv_sftp_key_only
```

Enter the username and **full** path printed at the end of the command in WalletVault. Password-based SSH does not inherit these key restrictions.

## 6. Alternative: a server account password

Prefer an SSH key. To use a password, first complete the dedicated account setup in section 4. `passwd` prompts for a new **server account password**. Keep it out of the command and use a separate WalletVault PC password. Only the isolated `walletvault` account gains password sign-in. Shell and forwarding stay disabled.

```bash
# Optional alternative AFTER the dedicated-account recipe has succeeded.
# SSH keys are recommended. The server password must differ from the PC password.
# Run as root, or prefix the administrative commands with sudo.
# This enables password login ONLY for the restricted walletvault SFTP account.
wv_sftp_password() (
    set -euo pipefail
    local WV_CONF=/etc/ssh/sshd_config.d/90-walletvault.conf
    grep -q '^# WalletVault dedicated SFTP account$' "$WV_CONF"
    local WV_OLD
    WV_OLD=$(mktemp /etc/ssh/walletvault-password-before.XXXXXX)
    cp -p "$WV_CONF" "$WV_OLD"
    passwd walletvault </dev/tty
    sed -i 's/^    PasswordAuthentication no$/    PasswordAuthentication yes/' "$WV_CONF"
    if /usr/sbin/sshd -t; then
        systemctl reload ssh || systemctl reload sshd
        rm -f "$WV_OLD"
    else
        cp -p "$WV_OLD" "$WV_CONF"; rm -f "$WV_OLD"; return 1
    fi
)
if [ "$(id -u)" -eq 0 ]; then wv_sftp_password; else sudo bash -c "$(declare -f wv_sftp_password); wv_sftp_password"; fi
unset -f wv_sftp_password
```

## 7. Verify the server’s identity

Use the trusted server or provider console to display its host key fingerprints:

```bash
for WV_HOST_KEY in /etc/ssh/ssh_host_*_key.pub; do ssh-keygen -lf "$WV_HOST_KEY" -E sha256; done
```

Compare the app’s value with the `SHA256:...` fingerprint for the same key algorithm. Prefer an Ed25519 host key. Running `ssh-keyscan` over an untrusted network cannot establish the server’s identity on its own. If the fingerprint changes unexpectedly, use the provider’s console to confirm that the server was rebuilt or the host keys were legitimately rotated before accepting it.

WalletVault can detect the host key if the fingerprint field is empty. The app asks you to verify it and pins the accepted key for later connections. Without an independent comparison, initial trust depends on the first connection. The information button provides commands to obtain the fingerprint. Detection does not sign in to the account.

## 8. Updates, firewall and monitoring

Enable MFA and use a separate strong password for the provider account. Protect access to the recovery console and administrator SSH key. Remove unused administrator accounts or keys after confirming you have another working way in. Changing the SSH port alone provides limited protection.

The optional Ubuntu/Debian commands below install tools and display system state. Firewall activation is a separate step. On a shared server, allow the ports used by other services first. The provider’s network firewall is a separate layer. Restricting access to a single client IP can lock you out if that address changes.

```bash
# OPTIONAL Ubuntu/Debian maintenance, root OR sudo.
# Installs tools and enables daily updates. Does not change SSH login policy.
# Review package manager output and plan reboots after security updates.
wv_sftp_maintenance() (
    set -euo pipefail
    apt-get update
    apt-get install --yes openssh-server ca-certificates unattended-upgrades fail2ban ufw
    cat > /etc/apt/apt.conf.d/20auto-upgrades <<'WV_APT'
APT::Periodic::Update-Package-Lists "1";
APT::Periodic::Unattended-Upgrade "1";
WV_APT
    systemctl enable --now apt-daily.timer apt-daily-upgrade.timer
    local WV_PORTS
    WV_PORTS=$(/usr/sbin/sshd -T | awk '$1=="port"{print $2}' | paste -sd, -)
    # Systemd-journal backend; use the real configured SSH ports.
    cat > /etc/fail2ban/jail.d/walletvault-sshd.local <<WV_JAIL
[sshd]
enabled = true
backend = systemd
port = $WV_PORTS
findtime = 10m
maxretry = 5
bantime = 15m
WV_JAIL
    fail2ban-client -t
    systemctl enable --now fail2ban
    systemctl restart fail2ban
    for WV_ATTEMPT in 1 2 3 4 5 6 7 8 9 10; do
        if fail2ban-client ping >/dev/null 2>&1; then break; fi
        sleep 1
    done
    fail2ban-client status sshd
    echo 'Check SSH listeners and required services BEFORE configuring a firewall:'
    /usr/sbin/sshd -T | grep '^port '
    ss -lntup
    ufw status verbose
    df -h /
    du -sh /srv/walletvault/profile
    echo 'Review updates, authentication logs and disk space regularly.'
    echo 'Keep the provider web console available in case your IP is banned.'
)
if [ "$(id -u)" -eq 0 ]; then wv_sftp_maintenance; else sudo bash -c "$(declare -f wv_sftp_maintenance); wv_sftp_maintenance"; fi
unset -f wv_sftp_maintenance
```

This block creates an SSH fail2ban jail using the systemd journal and actual SSH ports. Failed sign-in attempts can ban your own IP, so keep the provider’s console available. Automatic updates still require administrator review and occasional restarts.

On a **dedicated SFTP server**, you can also run the firewall block. It lists listening services, asks for `SFTP-ONLY` and confirms the actual SSH port. A provider or systemd socket may use a different port from the one shown by `sshd -T`. On shared hosts, allow other services first. Test a new connection before closing the original administrator session.

```bash
# OPTIONAL: only for a dedicated SFTP-only Ubuntu/Debian server.
# A shared web/mail/database server needs its other service ports allowed FIRST.
# Provider firewall rules must also allow SSH. Keep the recovery console open.
wv_sftp_firewall() (
    set -euo pipefail
    command -v ufw >/dev/null
    ss -lntup
    ufw status verbose
    local WV_CONFIRM WV_PORT WV_ACTIVE_PORT WV_DEFAULT_PORT
    read -r -p 'Type SFTP-ONLY after confirming no other inbound service is needed: ' WV_CONFIRM </dev/tty
    test "$WV_CONFIRM" = SFTP-ONLY || { echo 'No firewall changes made.'; return 1; }
    WV_DEFAULT_PORT="${SSH_CONNECTION:-}"
    WV_DEFAULT_PORT="${WV_DEFAULT_PORT##* }"
    if ! [[ "$WV_DEFAULT_PORT" =~ ^[0-9]+$ ]]; then WV_DEFAULT_PORT=$(/usr/sbin/sshd -T | awk '$1=="port"{print $2;exit}'); fi
    read -r -p "Actual SSH port from your provider/current session [$WV_DEFAULT_PORT]: " WV_ACTIVE_PORT </dev/tty
    WV_ACTIVE_PORT="${WV_ACTIVE_PORT:-$WV_DEFAULT_PORT}"
    [[ "$WV_ACTIVE_PORT" =~ ^[0-9]+$ ]] && [ "$WV_ACTIVE_PORT" -ge 1 ] && [ "$WV_ACTIVE_PORT" -le 65535 ] || { echo 'Invalid SSH port; no firewall change made.' >&2; return 1; }
    ufw allow "$WV_ACTIVE_PORT/tcp"
    # Also permit every SSH port reported by sshd. A provider/systemd socket can
    # use another port, which is why the actual-session port was confirmed above.
    while read -r WV_PORT; do ufw allow "$WV_PORT/tcp"; done < <(/usr/sbin/sshd -T | awk '$1=="port" {print $2}')
    ufw default deny incoming
    ufw default allow outgoing
    ufw --force enable
    ufw status verbose
    echo 'Verify a second administrator connection before closing this one.'
    echo 'Emergency recovery from the provider console: ufw disable'
)
if [ "$(id -u)" -eq 0 ]; then wv_sftp_firewall; else sudo bash -c "$(declare -f wv_sftp_firewall); wv_sftp_firewall"; fi
unset -f wv_sftp_firewall
```

## 9. Keep an independent full recovery backup

`current.wvs` and any legacy `revision-*.wvs` are working profile files on the same server. They share exposure to server loss, account compromise and deletion. The working profile is tied to the original Windows user and TPM state. Use a full recovery archive when restoring on a different PC.

In WalletVault select **Backups → Create full backup**. Store the encrypted `.wvbackup` file on a removable encrypted drive, a separate server or a separate account. Keep the independent backup outside the active WalletVault SFTP account’s write access.

For Maximum protection, keep the 24-word WalletVault recovery phrase and its original phone PIN separate from the archive. Keep the PC password used to create the archive. Create a fresh backup after adding keys or changing the password or protection settings. An export date does not prove that the media or archive remains readable. Verify recovery with synthetic data in a separate empty profile.

## 10. Interrupted connections and session locks

Only one session may write at a time. A connection loss or process crash may leave `session.lock`. WalletVault leaves the lock in place because another session may still be active.

1. Close WalletVault on all PCs and confirm that no other client is using the profile.
2. Once every session is closed, an administrator can quarantine the lock. Enter the actual server path. For example, with the recommended chroot, the app’s `/profile/qa` maps to `/srv/walletvault/profile/qa` on the server.

```bash
wv_sftp_stale_lock() (
    set -euo pipefail
    local WV_DIR WV_DEST
    read -r -p 'Absolute server-side profile directory: ' WV_DIR </dev/tty
    [[ "$WV_DIR" = /* && -f "${WV_DIR%/}/session.lock" && ! -L "${WV_DIR%/}/session.lock" ]] || return 1
    WV_DEST=$(mktemp -d /root/walletvault-interrupted.XXXXXX)
    chmod 0700 "$WV_DEST"
    mv -- "${WV_DIR%/}/session.lock" "$WV_DEST/session.lock"
    printf 'Interrupted lock quarantined at %s\n' "$WV_DEST/session.lock"
)
if [ "$(id -u)" -eq 0 ]; then wv_sftp_stale_lock; else sudo bash -c "$(declare -f wv_sftp_stale_lock); wv_sftp_stale_lock"; fi
unset -f wv_sftp_stale_lock
```

Without sudo, you can quarantine the lock in your own directory using your provider’s file manager. Close every session first. If you cannot verify that a session ended, ask the administrator.

If WalletVault detects a profile revision mismatch, preserve `current.wvs` and the local connection settings for investigation. Use an independent full backup to recover. The app’s revision anchor detects a known rollback. Restoring an old image of the whole PC can also roll back that anchor.

## 11. Check your first connection

- Run **Test connection**, confirm the verified host fingerprint and review the result. Select **Move profile to SFTP** when the connection is ready.
- Check that the status bar shows **SFTP**. Locking the app shows the unlock page.
- Confirm that an incorrect PC password cannot unlock the connection settings.
- Add a synthetic recipient, close WalletVault, then reopen it. The entry should load from the server.
- Disconnect the network and confirm that any unsaved change is reported as incomplete.
- Verify a separate full recovery with synthetic data before using real funds.

## 12. Replace or recover a lost server

On the unlock screen, expand **Connection settings and server-loss recovery**. Enter your PC password above the section and edit the connection fields that changed. Blank fields retain the previous values. Verify the new host’s fingerprint independently. Editing connection settings does not require the old server to respond.

If the replacement server already has the correct encrypted working profile, save the new address and unlock. If the working profile was lost, prepare an **empty** remote directory, save the new address and fingerprint and choose **Create empty SFTP destination for full recovery**. WalletVault refuses to overwrite an existing profile. Restore the independent `.wvbackup` using the PC password for that archive and its recovery flow. The destination profile’s PC password must match the archive password.

To recover to a local profile instead, enter the PC password on the unlock screen and choose **Use local storage to recover an independent backup**. The app opens local recovery and keeps the SFTP configuration encrypted. This action neither downloads nor deletes the remote working profile.

For a routine move with both locations available, open **Security → Profile location** and select the new location. WalletVault verifies the move before switching the active store. Keep an independent full backup. A recovery archive still uses the password set when that particular archive was created.

## 13. Optional: require keys for administrator SSH

In a second terminal, first confirm administrator SSH access with your private key. Keep the first session and the provider’s root recovery console available. This block disables general password and keyboard-interactive sign-in, while keeping root key login. If your SSH MFA uses keyboard-interactive authentication, ask the administrator to adapt the policy. A separate SFTP account password rule can remain an exception.

```bash
# OPTIONAL administrator hardening, only AFTER a SECOND admin key login succeeds.
# A provider-panel public-key upload is not proof that the private key works.
# Keep the current session and the provider recovery console open.
wv_admin_key_login() (
    set -euo pipefail
    local WV_CONFIRM
    read -r -p 'Type KEY-LOGIN-VERIFIED after testing a second administrator key login: ' WV_CONFIRM </dev/tty
    test "$WV_CONFIRM" = KEY-LOGIN-VERIFIED || { echo 'No SSH policy changes made.'; return 1; }
    local WV_CONF=/etc/ssh/sshd_config.d/00-walletvault-admin-key-login.conf
    test ! -e "$WV_CONF" || { echo 'Policy file already exists; inspect it instead of overwriting.' >&2; return 1; }
    cat > "$WV_CONF" <<'WV_ADMIN'
# WalletVault optional administrator key-only login
PubkeyAuthentication yes
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitRootLogin prohibit-password
WV_ADMIN
    chmod 0644 "$WV_CONF"
    if ! /usr/sbin/sshd -t; then rm -f "$WV_CONF"; return 1; fi
    if ! /usr/sbin/sshd -T | grep -x 'passwordauthentication no' >/dev/null; then
        rm -f "$WV_CONF"; echo 'Another earlier setting overrides this policy. Ask the administrator to review it.' >&2; return 1
    fi
    systemctl reload ssh || systemctl reload sshd
    echo 'Verify ANOTHER administrator key login before closing this session.'
    echo 'A dedicated SFTP-password Match block can intentionally override the global password policy.'
    echo 'If locked out, use the provider ROOT recovery console:'
    echo 'rm /etc/ssh/sshd_config.d/00-walletvault-admin-key-login.conf'
    echo '/usr/sbin/sshd -t && systemctl reload ssh'
)
if [ "$(id -u)" -eq 0 ]; then wv_admin_key_login; else sudo bash -c "$(declare -f wv_admin_key_login); wv_admin_key_login"; fi
unset -f wv_admin_key_login
```

## Sources and scope

- [OpenSSH authorized_keys options](https://man.openbsd.org/sshd#AUTHORIZED_KEYS_FILE_FORMAT)
- [OpenSSH chroot and ForceCommand](https://man.openbsd.org/sshd_config#ChrootDirectory)
- [OpenSSH host key verification](https://man.openbsd.org/ssh#VERIFYING_HOST_KEYS)
- [Microsoft guidance on page files, crash dumps and hibernation](https://learn.microsoft.com/en-us/windows/security/operating-system-security/data-protection/bitlocker/countermeasures)

A provider-specific configuration or a host running other services may need additional review. The in-app recipes come from the same scripts in `docs/sftp`.
