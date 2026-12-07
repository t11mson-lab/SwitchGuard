#!/usr/bin/env bash
# Enable a read-only SNMP agent on an Arch/Omarchy client so SwitchGuard can read
# HOST-RESOURCES-MIB (CPU, memory, disks, software). Run with sudo.
#   sudo ./scripts/enable-linux-host-snmp.sh [community] [allowed-network]
# Defaults: community "public", network 172.30.0.0/16 (the lab stand only).
set -euo pipefail
community="${1:-public}"
network="${2:-172.30.0.0/16}"
[[ $EUID -eq 0 ]] || { echo 'Запустите через sudo.' >&2; exit 1; }
[[ "$community" =~ ^[A-Za-z0-9._-]{1,64}$ ]] || { echo 'Community: латиница, цифры, . _ - (до 64 символов).' >&2; exit 1; }
[[ "$network" =~ ^[0-9.]+/[0-9]+$ ]] || { echo 'Сеть в формате 172.30.0.0/16.' >&2; exit 1; }

pacman -S --needed --noconfirm net-snmp
install -d -m 755 /etc/snmp
if [[ -f /etc/snmp/snmpd.conf ]]; then cp -a /etc/snmp/snmpd.conf "/etc/snmp/snmpd.conf.bak-$(date +%Y%m%d%H%M%S)"; fi
cat > /etc/snmp/snmpd.conf <<EOF
# SwitchGuard: read-only access from the lab stand only.
# Listening addresses are supplied by the Arch snmpd.service (udp: udp6:).
# Do not repeat agentAddress here: duplicate endpoints prevent startup.
rocommunity ${community} ${network}
sysName $(hostname)
sysLocation Lab stand
sysContact local administrator
# Report real filesystems, skip pseudo filesystems.
skipNFSInHostResources yes
EOF
chmod 600 /etc/snmp/snmpd.conf
systemctl enable --now snmpd
systemctl restart snmpd
if command -v ufw >/dev/null && ufw status | grep -q 'Status: active'; then
  ufw allow from "$network" to any port 161 proto udp comment 'SwitchGuard SNMP'
  ufw allow from "$network" to any port 5353 proto udp comment 'SwitchGuard mDNS name'
fi
sleep 1
systemctl is-active snmpd
echo "Готово: SNMP только на чтение для ${network}."
