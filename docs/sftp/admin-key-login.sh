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
