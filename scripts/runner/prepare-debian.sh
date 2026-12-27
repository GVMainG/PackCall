#!/usr/bin/env bash
# Bootstrap a new Debian 13 VM as root, before registering it with GitHub.
set -euo pipefail

[[ $(id -u) == 0 ]]
. /etc/os-release
[[ $ID == debian && $VERSION_CODENAME == trixie && $(dpkg --print-architecture) == amd64 ]]
admin=${1:?pass the SSH administration IPv4 address}
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
export DEBIAN_FRONTEND=noninteractive

apt-get update -o Acquire::Retries=2
apt-get install -y --no-install-recommends \
  ca-certificates curl dbus-user-session fuse-overlayfs git libicu76 nftables \
  python3 slirp4netns uidmap
if [[ -c /dev/virtio-ports/org.qemu.guest_agent.0 ]]; then
  apt-get install -y --no-install-recommends qemu-guest-agent
  systemctl start qemu-guest-agent
fi
install -m 0755 -d /etc/systemd/resolved.conf.d
cat > /etc/systemd/resolved.conf.d/packcall-runner.conf <<'EOF'
[Resolve]
DNS=9.9.9.9 1.1.1.1
Domains=~.
EOF
systemctl restart systemd-resolved
bash "$here/guest-firewall.sh" "$admin"

install -m 0755 -d /etc/apt/keyrings
curl -4fsSLo /etc/apt/keyrings/docker.asc --connect-timeout 8 --max-time 30 --retry 2 \
  https://download.docker.com/linux/debian/gpg
chmod a+r /etc/apt/keyrings/docker.asc
cat > /etc/apt/sources.list.d/docker.sources <<'EOF'
Types: deb
URIs: https://download.docker.com/linux/debian
Suites: trixie
Components: stable
Architectures: amd64
Signed-By: /etc/apt/keyrings/docker.asc
EOF
systemctl mask docker.service docker.socket containerd.service
apt-get update -o Acquire::Retries=2
apt-get install -y --no-install-recommends docker-ce docker-ce-cli docker-ce-rootless-extras docker-compose-plugin

if ! id packcall-runner >/dev/null 2>&1; then
  useradd --create-home --shell /bin/bash packcall-runner
fi
uid=$(id -u packcall-runner)
runtime="/run/user/$uid"
loginctl enable-linger packcall-runner
systemctl start "user@$uid.service"
runuser -u packcall-runner -- env XDG_RUNTIME_DIR="$runtime" \
  DBUS_SESSION_BUS_ADDRESS="unix:path=$runtime/bus" dockerd-rootless-setuptool.sh install

install -o root -g root -m 0755 -d /usr/local/lib/packcall-runner
install -o root -g root -m 0644 "$here/guard.py" /usr/local/lib/packcall-runner/guard.py
install -o root -g root -m 0755 "$here/job-started.sh" /usr/local/lib/packcall-runner/job-started.sh
test ! -S /var/run/docker.sock
runuser -u packcall-runner -- env DOCKER_HOST="unix://$runtime/docker.sock" docker info \
  --format '{{json .SecurityOptions}}' | python3 -c \
  'import json,sys; assert "name=rootless" in json.load(sys.stdin)'
runuser -u packcall-runner -- docker compose version
