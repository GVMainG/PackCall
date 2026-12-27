#!/usr/bin/env bash
set -euo pipefail

destination=${1:?pass an installation directory}
mkdir -p "$destination"
download=$(mktemp -d)
trap 'rm -rf -- "$download"' EXIT

install_tool() {
  local url=$1 checksum=$2 binary=$3 archive="$download/tool.tar.gz"
  curl --fail --silent --show-error --location --retry 3 "$url" -o "$archive"
  printf '%s  %s\n' "$checksum" "$archive" | sha256sum --check
  tar -xzf "$archive" -C "$destination" "$binary"
}

install_tool \
  https://github.com/oras-project/oras/releases/download/v1.5.0/oras_1.5.0_linux_amd64.tar.gz \
  a3f9600ede822fa0eacc1160cb27243c1253f62cf2ddada7bebe203c551e6bb6 oras

if [[ ${2:-} == scan ]]; then
  install_tool \
    https://github.com/aquasecurity/trivy/releases/download/v0.77.0/trivy_0.77.0_Linux-64bit.tar.gz \
    c9504e6ff8184b91e8e7266c84ad8538f76347f1e5488e07cb083855883cd9a6 trivy
fi
