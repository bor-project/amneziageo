#!/usr/bin/env bash
set -euo pipefail

arch="$1"
output="$2"
version=2.6.5
case "$arch" in
  amd64)
    triplet=x86_64-linux-gnu
    package_hash=87a548ee7537e0845be02711cc3817e93b329f4585cc6bf60482098f5a199d21
    ;;
  arm64)
    triplet=aarch64-linux-gnu
    package_hash=d41b0dda458521e36a6006de6d1b96c117e3c6cbae47760f1b6e979147e55bd8
    ;;
  *)
    echo "Unsupported MsQuic architecture: $arch" >&2
    exit 2
    ;;
esac

stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT

fetch() {
  local url="$1" file="$2" hash="$3"
  curl --fail --silent --show-error --location --retry 2 --max-time 120 --output "$file" "$url"
  if ! printf '%s  %s\n' "$hash" "$file" | sha256sum --check --status; then
    echo "MsQuic checksum mismatch: $url" >&2
    return 1
  fi
}

repo=https://packages.microsoft.com/ubuntu/22.04/prod/pool/main/libm/libmsquic
source="https://raw.githubusercontent.com/microsoft/msquic/v$version"
fetch "$repo/libmsquic_${version}_${arch}.deb" "$stage/msquic.deb" "$package_hash"
fetch "$source/LICENSE" "$stage/LICENSE" fd532481d828e13a0b13ccb598e02338a3617740675a862ee6bdc1541b68e93d
fetch "$source/THIRD-PARTY-NOTICES" "$stage/THIRD-PARTY-NOTICES" fd4d104f2a12adf1b69b7f4dead5e27927fbb098d21731b5b0dc5ac40bd60af2

dpkg-deb --extract "$stage/msquic.deb" "$stage"
install -D -m 0644 "$stage/usr/lib/$triplet/libmsquic.so.$version" "$output/libmsquic.so.2"
install -D -m 0644 "$stage/LICENSE" "$output/licenses/msquic/LICENSE"
install -D -m 0644 "$stage/THIRD-PARTY-NOTICES" "$output/licenses/msquic/THIRD-PARTY-NOTICES"
