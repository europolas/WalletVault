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
