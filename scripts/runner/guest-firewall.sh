#!/usr/bin/env bash
# Run as root inside a dedicated Debian runner VM.
set -euo pipefail

admin=$(python3 -c 'from ipaddress import IPv4Address; import sys; print(IPv4Address(sys.argv[1]))' "${1:?pass the SSH administration IPv4 address}")
rules=$(mktemp)
trap 'rm -f -- "$rules"' EXIT

cat > "$rules" <<EOF
flush ruleset

table inet packcall_runner {
  chain input {
    type filter hook input priority filter; policy drop;
    iifname "lo" accept
    ct state established,related accept
    udp sport 67 udp dport 68 accept
    ip saddr $admin tcp dport 22 accept
  }

  chain forward {
    type filter hook forward priority filter; policy drop;
  }

  chain output {
    type filter hook output priority filter; policy drop;
    oifname "lo" accept
    ct state established,related accept
    udp sport 68 udp dport 67 accept
    ip daddr { 0.0.0.0/8, 10.0.0.0/8, 100.64.0.0/10, 127.0.0.0/8,
               169.254.0.0/16, 172.16.0.0/12, 192.0.0.0/24, 192.168.0.0/16,
               198.18.0.0/15, 224.0.0.0/4, 240.0.0.0/4 } reject
    meta nfproto ipv4 udp dport { 53, 123 } accept
    meta nfproto ipv4 tcp dport { 53, 80, 443 } accept
  }
}
EOF

/usr/sbin/nft -c -f "$rules"
install -m 0644 "$rules" /etc/nftables.conf
systemctl enable --now nftables
systemctl reload nftables
