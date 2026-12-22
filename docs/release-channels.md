# Release channels

| Branch | Channel | Tag example | Publication |
| --- | --- | --- | --- |
| `master` | stable | `v1.12.0.0` | GitHub Releases |
| `beta` | beta | `v1.12.0.1-beta.1` | GitHub Releases |
| `test` | test | `v1.12.0.2-test.1` | srvapp |
| `dev` | development | None | None |

Ordinary branch pushes do not publish packages. Stable and beta use the public release workflow after a valid tag push or a manual run. Start a manual run from `master` or `beta` and supply the full tag. Publication creates a missing public Git tag after its builds pass. Stable becomes GitHub `latest`. Beta is a prerelease.

Every build uses the current head of its channel branch. Its artifacts and manifest share the numeric version and source commit. A stable version ends in `.0`. Increase the fourth field for a development or test version. Increase the third field and reset the fourth to zero for a stable release. Do not reuse a numeric version across channels.

## Private test builds

Use a clean checkout of the current `origin/test` on every builder and the same complete `vX.Y.Z.W-test.N` tag on each. Test tags identify releases on srvapp. The test build scripts validate the source commit against the remote branch and the staging script checks that all platform builds came from that commit.

Build the Windows installers on a Windows machine with PowerShell 7, Python, the .NET SDK, Go and the Windows engine build tools. Pass the configured signing certificate with `-Sign` when signing is available.

```powershell
pwsh -File tools/build-test-release.ps1 -Tag v1.12.0.2-test.1 -Output C:\test-stage\windows
```

Build the Debian packages with the repository .NET and Go toolchains. Build the Android packages with the .NET Android workload and the Android SDK and NDK.

```sh
tools/build-test-release.sh linux v1.12.0.2-test.1 /var/tmp/test-stage/linux
tools/build-test-release.sh android v1.12.0.2-test.1 /var/tmp/test-stage/android-unsigned
```

Create dedicated private staging on srvapp and transfer only the unsigned APKs and their build record. Sign on srvapp, then copy the signed directory to the staging host. The signing key stays on srvapp.

```sh
sign_stage=$(ssh srvapp 'mktemp -d /var/tmp/ag-sign-apk.XXXXXXXX')
scp -p /var/tmp/test-stage/android-unsigned/{build.json,*.apk} "srvapp:$sign_stage/"
ssh srvapp sh -s -- "$sign_stage" <<'REMOTE'
set -eu
stage=$1
mkdir -m 700 "$stage/signed"
for arch in arm64 arm; do
  name="AmneziaGeo-1.12.0.2-android-$arch.apk"
  amneziageo-sign-test-apk "$stage/$name" "$stage/signed/$name"
done
cp "$stage/build.json" "$stage/signed/"
REMOTE
scp -rp "srvapp:$sign_stage/signed" /var/tmp/test-stage/android
```

Bring the three build directories together on a staging host with Android build-tools. The staging command verifies both APKs against the public release certificate. Transfer the resulting release directory to private staging on srvapp.

```sh
python3 tools/stage-test-release.py v1.12.0.2-test.1 /var/tmp/test-stage/{windows,linux,android,release}
```

Keep the staging directory owned by the publisher account with mode 0700. Run the publisher on srvapp. It verifies the staged assets, signs the manifest and updates the index on the external disk shared with nginx.

The publisher keeps the three most recent releases per product by default. To change the retention limit, set `max_versions` in `/etc/amneziageo-test/publisher.json` on srvapp. A release for selected platforms becomes the current release. Only devices with a compatible package in that release receive the offer.

```sh
amneziageo-publish-test publish client v1.12.0.2-test.1 /var/tmp/test-stage/release
```

Test installations and legacy installations with Test selected keep the Test option after switching to Stable or Beta. Set `update-channel` to select the channel. The `test-update-url` setting takes an HTTPS feed root. Set it to `auto` to restore the default. The client reads the test index, then verifies the manifest and signature for the selected tag. Stable and Beta keep their existing update sources. [Client test index](https://aleksej.ddns.net/amneziageo/test/client/index.json)

The client appends `client/index.json` to the HTTPS root and reads the first entry in `releases`. An empty array (`{"releases":[]}`) completes the check with **No updates.** A missing array, an invalid tag, a failed signature check or a network failure reports an error. Test never falls back to the regular update servers or GitHub.
