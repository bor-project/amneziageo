#!/usr/bin/env bash
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
if [ "$#" -ne 3 ] || { [ "$1" != linux ] && [ "$1" != android ]; }; then
  echo "usage: $0 {linux|android} vX.Y.Z.W-test.N <output-directory>" >&2
  exit 2
fi
platform=$1
tag=$2
output=$(realpath -m "$3")
if [ -e "$output" ]; then
  echo "Output directory already exists: $output" >&2
  exit 1
fi

plan=$(python3 "$root/.github/scripts/release_policy.py" prepare-test --repo "$root" --tag "$tag")
version=$(jq -er .version <<< "$plan")
git -C "$root" submodule update --init --recursive
mkdir -p "$(dirname "$output")"
temporary=$(mktemp -d "$output.stage.XXXXXXXX")
trap 'rm -rf -- "$temporary"' EXIT
cd "$root"
if [ "$platform" = linux ]; then
  amneziageo-linux/tools/build-engine-linux.sh
  amneziageo-linux/tools/build-deb.sh --arch amd64,arm64 --version "$version" --channel test --out "$temporary"
else
  amneziageo-android/tools/build-engine-android.sh
  for arch in arm64 arm; do
    amneziageo-android/tools/build-apk.sh --config Release --version "$version" --channel test --abi "android-$arch" --unsigned
    name="AmneziaGeo-$version-android-$arch"
    cp "amneziageo-android/tools/dist/$name-unsigned.apk" "$temporary/$name.apk"
  done
fi
printf '%s\n' "$plan" > "$temporary/build.json"
mv -T --no-clobber "$temporary" "$output"
test ! -d "$temporary"
