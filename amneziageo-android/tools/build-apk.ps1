<#
  Builds the installable AmneziaGeo Android APK into dist\, mirroring the Windows installer layout
  (build-installer.ps1 -> dist\AmneziaGeo-<version>-<target>.<ext>).

  Output : dist\AmneziaGeo-<version>-android.apk
  Version: -Version N.N.N.N override, else 0.0.1.<git-commit-count> (same scheme as the Windows bundle);
           all four fields are packed into the Android versionCode.

  The APK consumes the native Go engine (native\<abi>\libamneziawg-go.so); if it is missing the Engine
  build stops with the submodule/build-engine instructions.

  Usage (on the build machine):
    pwsh -File build-apk.ps1 [-c Release|Debug] [-v N.N.N.N] [-Abi android-arm64|android-arm|android-x64|android-x86] [-UpdateUrl <url>] [-Channel stable|beta|test]
  -Channel is the kind of the release; beta and test carry the console over adb. -Prerelease is -Channel beta.
  The update URL is baked into the package: the application reads it to offer its own update.
  Signing takes the SDK debug key unless ANDROID_KEYSTORE names a keystore, in which case ANDROID_KEY_ALIAS,
  ANDROID_STORE_PASS and ANDROID_KEY_PASS have to be set as well; a debug-signed build never updates over a
  release. Both configurations install as-is; Release is AOT-compiled and starts
  about twice as fast on a weak TV, so it is the default. Release is not debuggable: run-as cannot reach the
  application's private files, so set the device up through the interface and read results from logcat.
  -Abi selects one architecture; public releases take android-arm64 or android-arm.
  -TvEmulator builds a local x86_64 APK with the SDK debug key and the adb console.
#>
param(
  [Alias('c')][ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
  [Alias('v')][string]$Version,
  [string]$UpdateUrl = 'https://github.com/bor-project/amneziageo/releases/latest/download/update.json',
  [ValidateSet('', 'stable', 'beta', 'test')][string]$Channel = '',
  [ValidateSet('', 'android-arm64', 'android-arm', 'android-x64', 'android-x86')][string]$Abi = '',
  [switch]$Prerelease,
  [switch]$TvEmulator
)

$ErrorActionPreference = 'Stop'

$channel = if ($Prerelease -and -not $Channel) { 'beta' } else { $Channel }
if ($TvEmulator) {
  if ($channel -or ($Abi -and $Abi -ne 'android-x64') -or $PSBoundParameters.ContainsKey('UpdateUrl')) {
    throw 'The Android TV emulator requires android-x64 without a release channel or update URL.'
  }
  $Abi = 'android-x64'
  $UpdateUrl = ''
}
if ($Configuration -eq 'Release' -and $channel) {
  if ($Abi -notin @('android-arm64', 'android-arm')) { throw 'Public releases require one phone/tablet/TV ABI: android-arm64 or android-arm.' }
  if (-not $env:ANDROID_KEYSTORE) { throw 'Public releases require the release keystore.' }
}

$tools = $PSScriptRoot
$root  = Split-Path $tools -Parent
$ui    = Join-Path $root 'AmneziaGeo.Android.Ui\AmneziaGeo.Android.Ui.csproj'
$dist  = Join-Path $tools 'dist'

if ($Version) {
  $version = $Version
}
else {
  $count = (& git -C $tools rev-list --count HEAD 2>$null | Out-String).Trim()
  if (-not $count) { $count = '0' }
  $version = "0.0.1.$count"
}
if ($version -notmatch '^(\d|1\d|20)\.\d{1,2}\.\d{1,2}\.\d{1,4}$') {
  throw "Invalid version '$version' (expected N.N.N.N, up to 20.99.99.9999)."
}

# Packs all four fields into the versionCode, which Android requires to grow with every update: taking the
# last field alone made a release reset it, and the device turned the new package down as a downgrade.
$field = $version.Split('.') | ForEach-Object { [int]$_ }
$code = $field[0] * 100000000 + $field[1] * 1000000 + $field[2] * 10000 + $field[3]
if ($code -lt 1) { $code = 1 }
Write-Host "== apk version $version (versionCode $code), configuration $Configuration =="

New-Item -ItemType Directory -Force -Path $dist | Out-Null

# Release keystore from the environment; the passwords stay in variables, off the command line.
$sign = @()
if ($TvEmulator) {
  $sign = @('-p:AndroidKeyStore=false', '-p:DebugCommands=true')
}
elseif ($env:ANDROID_KEYSTORE) {
  if (-not $env:ANDROID_KEY_ALIAS) { throw 'ANDROID_KEY_ALIAS is not set.' }
  Write-Host "   signing with $env:ANDROID_KEYSTORE"
  $sign = @(
    '-p:AndroidKeyStore=true',
    "-p:AndroidSigningKeyStore=$env:ANDROID_KEYSTORE",
    "-p:AndroidSigningKeyAlias=$env:ANDROID_KEY_ALIAS",
    '-p:AndroidSigningStorePass=env:ANDROID_STORE_PASS',
    '-p:AndroidSigningKeyPass=env:ANDROID_KEY_PASS'
  )
}
else {
  Write-Host '   signing with the SDK debug key - a build from another machine will not upgrade over it'
}

Write-Host '== build + sign APK =='
$runtime = @()
if ($Abi) { $runtime = @("-p:AndroidRuntimeIdentifiers=$Abi") }
& dotnet build $ui -c $Configuration -f net10.0-android -t:SignAndroidPackage `
  -p:AndroidPackageFormat=apk `
  -p:EmbedAssembliesIntoApk=true `
  "-p:ApplicationDisplayVersion=$version" `
  "-p:ApplicationVersion=$code" `
  "-p:UpdateUrl=$UpdateUrl" `
  "-p:ReleaseChannel=$channel" `
  @runtime `
  @sign `
  -v minimal -nologo
if ($LASTEXITCODE -ne 0) { throw "APK build failed ($LASTEXITCODE)" }

$binDir = Join-Path $root "AmneziaGeo.Android.Ui\bin\$Configuration\net10.0-android"
$apk = Get-ChildItem -Recurse $binDir -Filter *-Signed.apk -ErrorAction SilentlyContinue |
       Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $apk) {
  $apk = Get-ChildItem -Recurse $binDir -Filter *.apk -ErrorAction SilentlyContinue |
         Sort-Object LastWriteTime -Descending | Select-Object -First 1
}
if (-not $apk) { throw "APK not found under $binDir after build." }

if ($TvEmulator) {
  Add-Type -AssemblyName System.IO.Compression.FileSystem
  $apk = Get-Item -LiteralPath (Join-Path $binDir 'org.amneziageo.android-Signed.apk')
  $package = [IO.Compression.ZipFile]::OpenRead($apk.FullName)
  try {
    $libs = $package.Entries.FullName | Where-Object { $_ -like 'lib/*/*.so' }
    if (($libs | Where-Object { $_ -notlike 'lib/x86_64/*' }) -or
        $libs -notcontains 'lib/x86_64/libamneziawg-go.so' -or
        $libs -notcontains 'lib/x86_64/libamneziageo-xray.so') {
      throw 'Expected an x86_64 APK with both AmneziaWG and Xray.'
    }
  }
  finally {
    $package.Dispose()
  }
}

$target = if ($Abi) { $Abi } else { 'android' }
$distName = "AmneziaGeo-$version-$target.apk"
Copy-Item -Force $apk.FullName (Join-Path $dist $distName)
Write-Host "   -> dist\$distName  ($([math]::Round($apk.Length / 1MB, 1)) MB)"

Write-Host ''
Write-Host '== result (dist) =='
Get-ChildItem $dist -Filter *.apk | Select-Object Name, @{N = 'MB'; E = { [math]::Round($_.Length / 1MB, 1) } }
