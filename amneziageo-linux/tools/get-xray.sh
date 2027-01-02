#!/usr/bin/env bash
set -euo pipefail

case "$1" in
  amd64) asset=Xray-linux-64.zip; digest=0bbcb82064445b3bac014f36769a5edb0450572648663980b37348c4ecd2b6dd ;;
  arm64) asset=Xray-linux-arm64-v8a.zip; digest=4ec39fc76592cc756f213157852600e2b973721367f84cae63015ddffa8b3b03 ;;
  *) echo "Unsupported Xray architecture: $1" >&2; exit 1 ;;
esac
destination=$2
version=26.12.31
scratch="$(mktemp -d)"
trap 'rm -rf -- "$scratch"' EXIT
cache="$HOME/.cache/amneziageo/xray"
if [ -n "${XDG_CACHE_HOME:-}" ]; then
  cache="$XDG_CACHE_HOME/amneziageo/xray"
fi
mkdir -p "$cache"
archive="$cache/$version-$asset"
if ! printf '%s  %s\n' "$digest" "$archive" | sha256sum --check --status 2>/dev/null; then
  download="$scratch/$asset"
  curl -fsSL --retry 2 --connect-timeout 10 --max-time 600 --speed-limit 1024 --speed-time 45 -o "$download" \
    "https://github.com/XTLS/Xray-core/releases/download/v$version/$asset"
  printf '%s  %s\n' "$digest" "$download" | sha256sum --check --status
  mv -f -- "$download" "$archive"
fi
mkdir -p "$destination"
for file in xray geoip.dat geosite.dat LICENSE; do
  unzip -p "$archive" "$file" > "$scratch/$file"
done
install -m 0755 "$scratch/xray" "$destination/xray"
install -m 0644 "$scratch/geoip.dat" "$scratch/geosite.dat" "$destination/"
install -m 0644 "$scratch/LICENSE" "$destination/LICENSE.xray"
