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
