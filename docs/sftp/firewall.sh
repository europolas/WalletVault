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
