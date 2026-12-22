#!/usr/bin/env bash
# Builds the installable AmneziaGeo Android APK into dist/, mirroring build-apk.ps1 and the Windows
# installer layout (dist/AmneziaGeo-<version>-<target>.<ext>).
#
# The APK consumes the native Go engine (AmneziaGeo.Android.Engine/native/<abi>/libamneziawg-go.so);
# build it first with build-engine-android.sh.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ANDROID_DIR="$(cd "$HERE/.." && pwd)"
UI="$ANDROID_DIR/AmneziaGeo.Android.Ui/AmneziaGeo.Android.Ui.csproj"
DIST="$HERE/dist"

CONFIGURATION="Release"
VERSION=""
ABIS=""
UPDATE_URL="https://github.com/bor-project/amneziageo/releases/latest/download/update.json"
CHANNEL=""
UNSIGNED=false

usage() {
  cat <<EOF
usage: build-apk.sh [options]

  --config <name>     Release or Debug (default: $CONFIGURATION)
  --version N.N.N.N   package version (default: 0.0.1.<commit count>); all four fields make the versionCode
  --abi <list>        runtime identifiers, comma separated: android-arm, android-arm64, android-x64
                      (default: every ABI the project declares);
                      one ABI names the APK after it: AmneziaGeo-<version>-android-arm64.apk
                      public releases require android-arm64 or android-arm
  --update-url <url>  update metadata baked into the package (default: $UPDATE_URL)
  --channel <kind>    kind of the release: stable, beta or test; beta and test carry the console over adb
  --prerelease        the same as --channel beta
  --unsigned          build a Release test APK for the release signer
  --help              this help

Both configurations produce installable APKs by default; Release is AOT-compiled and starts about twice as fast on a weak TV,
so it is the default. Signing takes the SDK debug key unless ANDROID_KEYSTORE names a keystore, in which
case ANDROID_KEY_ALIAS, ANDROID_STORE_PASS and ANDROID_KEY_PASS have to be set as well.
EOF
}

while [ $# -gt 0 ]; do
  case "$1" in
    --config|-c) CONFIGURATION="$2"; shift 2 ;;
    --version|-v) VERSION="$2"; shift 2 ;;
    --abi) ABIS="$(printf '%s' "$2" | tr ',' ';')"; shift 2 ;;
    --update-url) UPDATE_URL="$2"; shift 2 ;;
    --channel) CHANNEL="$2"; shift 2 ;;
    --prerelease) CHANNEL="beta"; shift ;;
    --unsigned) UNSIGNED=true; shift ;;
    --help|-h) usage; exit 0 ;;
    *) echo "unknown argument '$1'" >&2; usage >&2; exit 2 ;;
  esac
done

case "$CONFIGURATION" in
  Release|Debug) ;;
  *) echo "invalid configuration '$CONFIGURATION' (expected Release or Debug)" >&2; exit 2 ;;
esac

case "$CHANNEL" in
  ''|stable|beta|test) ;;
  *) echo "invalid channel '$CHANNEL' (expected stable, beta or test)" >&2; exit 2 ;;
esac

if $UNSIGNED && { [ "$CONFIGURATION" != Release ] || [ "$CHANNEL" != test ]; }; then
  echo '--unsigned requires --config Release and --channel test' >&2
  exit 2
fi

if [ "$CONFIGURATION" = Release ] && [ -n "$CHANNEL" ]; then
  case "$ABIS" in
    android-arm64|android-arm) ;;
    *) echo 'public releases require one phone/tablet/TV ABI: android-arm64 or android-arm' >&2; exit 2 ;;
  esac
  if ! $UNSIGNED; then
    : "${ANDROID_KEYSTORE:?public releases require the release keystore}"
  fi
fi

if [ -z "$VERSION" ]; then
  VERSION="0.0.1.$(git -C "$ANDROID_DIR" rev-list --count HEAD 2>/dev/null || echo 0)"
fi

if ! printf '%s' "$VERSION" | grep -Eq '^([0-9]|1[0-9]|20)\.[0-9]{1,2}\.[0-9]{1,2}\.[0-9]{1,4}$'; then
  echo "invalid version '$VERSION' (expected N.N.N.N, up to 20.99.99.9999)" >&2
  exit 2
fi

# Packs all four fields into the versionCode, which Android requires to grow with every update: taking the
# last field alone made a release reset it, and the device turned the new package down as a downgrade.
version_code() {
  local IFS='.'
  set -- $1
  echo $((10#$1 * 100000000 + 10#$2 * 1000000 + 10#$3 * 10000 + 10#$4))
}

CODE="$(version_code "$VERSION")"
if [ "$CODE" -lt 1 ]; then
  CODE=1
fi

echo "== apk version $VERSION (versionCode $CODE), configuration $CONFIGURATION =="
mkdir -p "$DIST"

target=SignAndroidPackage
if $UNSIGNED; then
  target=PackageForAndroid
fi

args=(
  "$UI"
  -c "$CONFIGURATION"
  -f net10.0-android
  "-t:$target"
  -p:AndroidPackageFormat=apk
  -p:EmbedAssembliesIntoApk=true
  "-p:ApplicationDisplayVersion=$VERSION"
  "-p:ApplicationVersion=$CODE"
  "-p:UpdateUrl=$UPDATE_URL"
  "-p:ReleaseChannel=$CHANNEL"
)

if [ -n "$ABIS" ]; then
  args+=("-p:AndroidRuntimeIdentifiers=\"$ABIS\"")
fi

# Release keystore from the environment; the passwords stay in variables, off the command line.
if $UNSIGNED; then
  args+=(-p:AndroidKeyStore=false)
elif [ -n "${ANDROID_KEYSTORE:-}" ]; then
  echo "   signing with $ANDROID_KEYSTORE"
  args+=(
    -p:AndroidKeyStore=true
    "-p:AndroidSigningKeyStore=$ANDROID_KEYSTORE"
    "-p:AndroidSigningKeyAlias=${ANDROID_KEY_ALIAS:?ANDROID_KEY_ALIAS is not set}"
    -p:AndroidSigningStorePass=env:ANDROID_STORE_PASS
    -p:AndroidSigningKeyPass=env:ANDROID_KEY_PASS
  )
else
  echo '   signing with the SDK debug key - a build from another machine will not upgrade over it'
fi

if $UNSIGNED; then
  echo '== build unsigned APK =='
else
  echo '== build + sign APK =='
fi
dotnet build "${args[@]}" -v minimal --nologo

BIN="$ANDROID_DIR/AmneziaGeo.Android.Ui/bin/$CONFIGURATION/net10.0-android"
if $UNSIGNED; then
  apk="$BIN/org.amneziageo.android.apk"
else
  apk="$(find "$BIN" -name '*-Signed.apk' -printf '%T@ %p\n' 2>/dev/null | sort -nr | head -1 | cut -d' ' -f2-)"
  if [ -z "$apk" ]; then
    apk="$(find "$BIN" -name '*.apk' -printf '%T@ %p\n' 2>/dev/null | sort -nr | head -1 | cut -d' ' -f2-)"
  fi
fi
if [ ! -s "$apk" ]; then
  echo "APK not found under $BIN after build." >&2
  exit 1
fi

# One ABI names the package after it, as the release publishes it for the app's own update.
case "$ABIS" in
  ''|*';'*) name="AmneziaGeo-$VERSION-android.apk" ;;
  *) name="AmneziaGeo-$VERSION-$ABIS.apk" ;;
esac
if $UNSIGNED; then
  name="${name%.apk}-unsigned.apk"
fi
cp -f "$apk" "$DIST/$name"

echo
echo "== result (dist) =="
size="$(stat -c %s "$DIST/$name" 2>/dev/null || stat -f %z "$DIST/$name")"
printf '   %s  %s MB\n' "$DIST/$name" "$((size / 1048576))"
