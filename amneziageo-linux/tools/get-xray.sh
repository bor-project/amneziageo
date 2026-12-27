#!/usr/bin/env bash
set -euo pipefail

case "$1" in
  amd64) asset=Xray-linux-64.zip; digest=e4bd9119f50ae7c41658b1abd0679ae06f98bd864a2907ff33f2f2cf7081b214 ;;
  arm64) asset=Xray-linux-arm64-v8a.zip; digest=1811c8f1da0c3b6dc707ebaf1c8390e987ba39859a8f0a7aadd8526157f2ec8d ;;
  *) echo "Unsupported Xray architecture: $1" >&2; exit 1 ;;
esac
destination=$2
version=26.10.31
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
