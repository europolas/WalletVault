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
