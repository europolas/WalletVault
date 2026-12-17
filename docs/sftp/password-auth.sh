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
