<#
  Builds the AmneziaGeo setup bundle(s) (AmneziaGeoSetup.exe). For each requested variant it:
    1. publishes the backend (App) and GUI (Ui) as ONE per-arch publish folder (stage),
    2. builds the per-machine MSI from that stage (AmneziaGeo.Windows.Installer.Package),
    3. publishes the WPF bootstrapper application (AmneziaGeo.Windows.Installer),
    4. generates a PayloadGroup over the BA publish folder (Burn does not auto-harvest it),
    5. builds the Burn bundle that hosts the BA and chains the MSI,
    6. builds the update layout - the same MSI with its files beside it and a bundle that takes them from there -
       and, given the installers of the release before (-Earlier), the patch that makes this layout out of the
       files a machine with that release holds, so the app's update fetches the patch instead of the installer,
  then copies the signed bundle into dist\ under an arch/payload-tagged name, with the patch beside it
  (AmneziaGeo-<version>-win-<arch>-<payload>.patch).

  BUILD MATRIX (#49) - which variants to build is the cross product of two axes, both spelled the way
  the output file is tagged (AmneziaGeo-<version>-win-<arch>-<payload>.exe):
    * arch    : x64 and/or arm64   (-> dotnet -r win-<arch>, WiX -p:Platform)
    * payload : fdd = framework-dependent deployment, needs the .NET 10 Desktop Runtime on the
                      target, light
                scd = self-contained deployment, bundles the runtime, installs anywhere, large
  Each axis takes a list or "all". Defaults come from installer.config.json -> build.{arch,payload}
  (arrays). Script flags override:
    -a,   -Arch x64,arm64     build only these arches, or all
    -p,   -Payload fdd,scd    build only these payload kinds, or all
    -ch,  -Channel <kind>     kind of the release: stable, beta or test; the update check starts on its channel
    -pre, -Prerelease         the same as -Channel beta, regardless of the config value
    -u,   -UpdateUrl <url>    bake this update manifest regardless of the config value
    -nu,  -NoUpdates          bake no update manifest, so the build never offers an update
    -b,   -Earlier <folder>   folder with the installers of the release before; each variant gets its patch
    -l,   -ListOnly           print the resolved matrix and exit (build nothing)
  With no flags and no config, the default is a single x64 fdd build (the prior behaviour).

  NOTE: tunnel.dll and wintun.dll are published per arch, so a bundle only runs on the architecture it
  was built for - the x64 build installs on an arm64 machine but never raises a tunnel there, which is
  why the BA refuses that pairing.

  The Version comes from -Version (the release tag), else 0.0.1.<git-commit-count>, and is stamped on
  both the bundle and the MSI; combined with the MSI MajorUpgrade/@AllowDowngrades this makes
  reinstall-same-code, update and downgrade all work.

  CONFIG OVERLAY: an optional positional environment name (prod/test/dev/...) overlays
  installer.config.<name>.json onto the base config (see installer-config.ps1). installer.config.local.json
  is always overlaid when present. Precedence: CLI flags > env overlay > local overlay > installer.config.json.

  Usage (on the build machine):
    pwsh -File build-installer.ps1 [<env>] [-c Release] [-a x64,arm64] [-p fdd,scd] [-s cert.pfx] [-r] [-l]

  SIGNING: off by default - the outputs are left unsigned. Pass -Sign <path to .pfx> to sign the
  staged binaries, the MSI and the bundle with that certificate (-SignPassword if it needs one).
  Every flag has a short lowercase alias; -h lists them.
#>
param(
    [Parameter(Position = 0)]
    [Alias('e')]
    [string]$Environment,
    [Alias('c')]
    [string]$Configuration,
    [Alias('v')]
    [string]$Version,
    [Alias('a')]
    [string[]]$Arch,
    # -SelfContained true,false is the older spelling of this axis; still bound, no longer documented.
    [Alias('p', 'SelfContained')]
    [string[]]$Payload,
    [Alias('ch')]
    [ValidateSet('', 'stable', 'beta', 'test')]
    [string]$Channel,
    [Alias('pre', 'AllowPrerelease')]
    [switch]$Prerelease,
    [Alias('u')]
    [string]$UpdateUrl,
    [Alias('nu')]
    [switch]$NoUpdates,
    [Alias('b')]
    [string]$Earlier,
    [Alias('s', 'SigningCert')]
    [string]$Sign,
    [Alias('sp')]
    [string]$SignPassword,
    [Alias('r')]
    [switch]$Rebuild,
    [Alias('l')]
    [switch]$ListOnly,
    [Alias('h')]
    [switch]$Help
)

$ErrorActionPreference = 'Stop'

if ($Help) {
    @(
        'build-installer.ps1 [<env>] [flags] - builds AmneziaGeoSetup.exe into dist\.',
        '',
        '  -e,   <env>               overlay installer.config.<env>.json, positional (e.g. ci)',
        '  -c,   -Configuration      Debug | Release',
        '  -v,   -Version N.N.N.N    bundle and binary version',
        '  -a,   -Arch x64,arm64     arches to build, or all',
        '  -p,   -Payload fdd,scd    fdd = framework-dependent, scd = self-contained, or all',
        '  -ch,  -Channel <kind>     kind of the release: stable, beta or test',
        '  -pre, -Prerelease         the same as -Channel beta',
        '  -u,   -UpdateUrl <url>    update manifest the build checks against',
        '  -nu,  -NoUpdates          build without updates',
        '  -b,   -Earlier <folder>   installers of the release before; each variant gets its patch from them',
        '  -s,   -Sign <path>        sign with this certificate file (.pfx); omitted = unsigned',
        '  -sp,  -SignPassword       password for the -Sign certificate',
        '  -r,   -Rebuild            clean before building',
        '  -l,   -ListOnly           print the resolved matrix and exit',
        '  -h,   -Help               this text',
        '',
        'Both axes take a list; every output is named AmneziaGeo-<version>-win-<arch>-<payload>.exe.',
        'Defaults, icon and update URL come from installer.config.json plus the .local and .<env>',
        'overlays. Precedence: flags > env > local > installer.config.json.',
        'Signing is off unless -Sign gives a certificate path (or a config overlay sets signingCert).'
    ) | Write-Host
    return
}

$bundleDir = $PSScriptRoot
$instDir   = Split-Path $bundleDir -Parent                       # ...\amneziageo-windows\installer
$win       = Split-Path $instDir -Parent                         # ...\amneziageo-windows

$appProj    = Join-Path $win 'AmneziaGeo.Windows.App\AmneziaGeo.Windows.App.csproj'
$uiProj     = Join-Path $win 'AmneziaGeo.Windows.Ui\AmneziaGeo.Windows.Ui.csproj'
$trayProj   = Join-Path $win 'AmneziaGeo.Windows.Tray\AmneziaGeo.Windows.Tray.csproj'
$cliProj    = Join-Path $win 'tools\AmneziaGeo.Windows.Cli\AmneziaGeo.Windows.Cli.csproj'
$baProj     = Join-Path $instDir 'AmneziaGeo.Windows.Installer\AmneziaGeo.Windows.Installer.csproj'
$msiProj    = Join-Path $instDir 'AmneziaGeo.Windows.Installer.Package\AmneziaGeo.Windows.Installer.Package.wixproj'
$bundleProj = Join-Path $bundleDir 'AmneziaGeo.Windows.Installer.Bundle.wixproj'
$deltasProj = Join-Path (Split-Path $win -Parent) 'amneziageo-lib\AmneziaGeo.Deltas\AmneziaGeo.Deltas.csproj'

$stage     = Join-Path $bundleDir 'stage'
$baPublish = Join-Path $bundleDir 'ba-publish'
$layoutMsi = Join-Path $bundleDir 'layout-msi'
$layout    = Join-Path $bundleDir 'layout'
$earlierDir = Join-Path $bundleDir 'earlier'
$genWxs    = Join-Path $bundleDir 'BaPayloads.generated.wxs'
$dist      = Join-Path $bundleDir 'dist'
$baExeName = 'AmneziaGeo.Windows.Installer.exe'

# ---- installer config: base installer.config.json + local/env overlays (installer-config.ps1). Every field
# is optional - null/empty => that feature is off: no icon => no icon anywhere; no updateUrl => updates
# disabled (and their UI hidden). ----
. (Join-Path $bundleDir 'installer-config.ps1')
$cfg = Read-InstallerConfig -BundleDir $bundleDir -Environment $Environment

# ---- signing target: -Sign <cert path>, else installer.config.json -> signingCert. Unset => unsigned. ----
function Resolve-Signing {
    if ($Sign) {
        if (-not (Test-Path $Sign)) { throw "-Sign '$Sign' not found." }
        $ts = if ($cfg -and $cfg.signingCert -and $cfg.signingCert.timestampUrl) { [string]$cfg.signingCert.timestampUrl } else { $null }
        return [pscustomobject]@{
            pfxPath      = (Resolve-Path $Sign).Path
            password     = $SignPassword
            timestampUrl = $ts
        }
    }
    if ($cfg -and $cfg.signingCert) { return $cfg.signingCert }
    return $null
}
$signing = Resolve-Signing

# ---- configuration (Debug/Release) and rebuild flag: config -> build.{configuration,rebuild},
# overridden by -Configuration / -Rebuild. ----
$cfgConfig = if ($cfg -and $cfg.build -and $cfg.build.configuration) { [string]$cfg.build.configuration } else { 'Release' }
$cfgRebuild = if ($cfg -and $cfg.build -and $null -ne $cfg.build.rebuild) { [bool]$cfg.build.rebuild } else { $false }
$Configuration = if ($Configuration) { $Configuration } else { $cfgConfig }
$rebuild = [bool]$Rebuild -or $cfgRebuild
if ($Configuration -notin @('Debug', 'Release')) { throw "Invalid Configuration '$Configuration' (expected Debug or Release)." }

# Update feed: -NoUpdates wins over -UpdateUrl, which wins over the config. No URL leaves the build without
# updates and hides their UI.
$updateUrl = if ($NoUpdates) {
    ''
} elseif ($UpdateUrl) {
    $UpdateUrl
} elseif ($cfg -and $cfg.updateUrl) {
    [string]$cfg.updateUrl
} else {
    ''
}

# The kind of the release, baked into the app as the channel its update check starts on: -Channel (CI passes the
# kind of the tag), else beta for -Prerelease or installer.config.json -> allowPrerelease (0/1 or true/false), else
# stable.
$releaseChannel = if ($Channel) { $Channel } elseif ($Prerelease) { 'beta' } elseif ($cfg -and $null -ne $cfg.allowPrerelease -and [bool]$cfg.allowPrerelease) { 'beta' } else { 'stable' }
$channelProps = @("-p:ReleaseChannel=$releaseChannel")

$iconAbs = ''
if ($cfg -and $cfg.iconPath) {
    $p = [string]$cfg.iconPath
    $iconAbs = if ([System.IO.Path]::IsPathRooted($p)) { $p } else { Join-Path $bundleDir $p }
    $iconAbs = [System.IO.Path]::GetFullPath($iconAbs)
    # A configured-but-missing icon is a config error, not an intent to disable it: fail loudly rather
    # than silently shipping a no-icon build. Only a null/empty iconPath means "no icon".
    if (-not (Test-Path $iconAbs)) { throw "iconPath '$p' set in installer.config.json but not found at $iconAbs" }
}
$hasIcon = if ($iconAbs) { 'true' } else { 'false' }

# Props appended to the relevant dotnet invocations (arrays expand to separate native args; empty = nothing).
$iconProps   = if ($hasIcon -eq 'true') { @('-p:HasIcon=true', "-p:IconFile=$iconAbs") } else { @('-p:HasIcon=false') }
$updateProps = if ($updateUrl) { @("-p:UpdateUrl=$updateUrl") } else { @() }

# ---- build matrix (arch x payload). Flags override installer.config.json -> build.* ----
$cfgArch    = if ($cfg -and $cfg.build -and $cfg.build.arch) { @($cfg.build.arch | ForEach-Object { [string]$_ }) } else { @('x64') }
if ($cfg -and $cfg.build -and $null -ne $cfg.build.selfContained) {
    throw 'installer.config.json: build.selfContained was renamed to build.payload (["fdd"] and/or ["scd"]).'
}
$cfgPayload = if ($cfg -and $cfg.build -and $cfg.build.payload) { @($cfg.build.payload | ForEach-Object { [string]$_ }) } else { @('fdd') }

# normalise flag inputs: accept comma- or space-separated (e.g. -a x64,arm64 or -a x64 arm64), tolerant of
# how `powershell -File` passes them, then validate against the allowed sets.
$archIn    = @($Arch    | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim().ToLowerInvariant() } | Where-Object { $_ })
$payloadIn = @($Payload | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim().ToLowerInvariant() } | Where-Object { $_ })

# true/false is how -SelfContained spelled the payload axis.
$payloadIn = @($payloadIn | ForEach-Object { switch ($_) { 'true' { 'scd' } 'false' { 'fdd' } default { $_ } } })

if ($archIn -contains 'all')    { $archIn    = @('x64', 'arm64') }
if ($payloadIn -contains 'all') { $payloadIn = @('fdd', 'scd') }

foreach ($a in $archIn)    { if ($a -notin @('x64', 'arm64')) { throw "Invalid -Arch '$a' (expected x64, arm64 or all)." } }
foreach ($p in $payloadIn) { if ($p -notin @('fdd', 'scd'))   { throw "Invalid -Payload '$p' (expected fdd, scd or all)." } }

$archList    = if ($archIn)    { $archIn }    else { $cfgArch }
$payloadList = if ($payloadIn) { $payloadIn } else { $cfgPayload }

$archList    = @($archList    | Select-Object -Unique)
$payloadList = @($payloadList | Select-Object -Unique)

$variants = @(foreach ($a in $archList) {
    foreach ($p in $payloadList) { [pscustomobject]@{ Arch = $a; SelfContained = ($p -eq 'scd') } }
})

Write-Host "== build matrix: $($variants.Count) variant(s) =="
foreach ($v in $variants) {
    Write-Host ("   - win-{0} {1} ({2})" -f $v.Arch, $(if ($v.SelfContained) { 'scd' } else { 'fdd' }), $(if ($v.SelfContained) { 'self-contained' } else { 'framework-dependent' }))
}
$hasLocal = Test-Path (Join-Path $bundleDir 'installer.config.local.json')
Write-Host "== config: env=$(if ($Environment) { $Environment } else { '(none)' }); local-overlay=$(if ($hasLocal) { 'yes' } else { 'no' }); configuration=$Configuration; rebuild=$rebuild; icon=$(if ($hasIcon -eq 'true') { $iconAbs } else { '(none)' }); updateUrl=$(if ($updateUrl) { $updateUrl } else { '(none)' }); channel=$releaseChannel; signing=$(if ($signing) { 'on' } else { 'off' }) =="
if ($ListOnly) { return }

# ---- Authenticode signing. Off unless -Sign (or a config signingCert) resolved a certificate. ----
# signtool is not on PATH; resolve it once (PATH first, then the newest x64 build under the Windows SDK).
$script:Signtool = $null
function Resolve-Signtool {
    if ($script:Signtool) { return $script:Signtool }
    $c = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($c) { $script:Signtool = $c.Source; return $script:Signtool }
    $found = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin' -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
             Where-Object { $_.FullName -like '*\x64\*' } | Sort-Object FullName -Descending
    if (-not $found) { throw 'signtool.exe not found - install the Windows SDK or add signtool to PATH.' }
    $script:Signtool = $found[0].FullName
    return $script:Signtool
}

# Fail fast (before the long publishes) if signing is configured but the cert is missing.
function Assert-SigningCert {
    if (-not $signing) { return }
    $sc = $signing
    if ($sc.pfxPath) {
        if (-not (Test-Path $sc.pfxPath)) { throw "signingCert.pfxPath '$($sc.pfxPath)' not found." }
        return
    }
    $store = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -ErrorAction SilentlyContinue
    $match = if ($sc.thumbprint) { $store | Where-Object { $_.Thumbprint -eq $sc.thumbprint -and $_.HasPrivateKey } }
             elseif ($sc.subject) { $store | Where-Object { $_.Subject -like "*$($sc.subject)*" -and $_.HasPrivateKey } }
             else { $null }
    if (-not $match) {
        throw "signing is enabled but no matching code-signing certificate is installed. " +
              "Run dev-signing-cert.ps1 to create a self-signed dev cert, or pass -Sign <path to .pfx>."
    }
}

# Sign one or more files in a single signtool call (one timestamp round-trip). No-op when signing is off.
function Invoke-Sign {
    param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Files)
    if (-not $signing) { return }
    $Files = @($Files | Where-Object { $_ -and (Test-Path $_) })
    if (-not $Files) { return }
    $sc = $signing
    $a = @('sign', '/fd', 'SHA256')
    if     ($sc.pfxPath)    { $a += @('/f', [string]$sc.pfxPath); if ($sc.password) { $a += @('/p', [string]$sc.password) } }
    elseif ($sc.subject)    { $a += @('/n', [string]$sc.subject) }       # ... or pick from the store by subject
    elseif ($sc.thumbprint) { $a += @('/sha1', [string]$sc.thumbprint) } # ... or by thumbprint
    else   { Write-Host '   signing set but none of pfxPath/subject/thumbprint given - skipping signing'; return }
    if ($sc.timestampUrl)   { $a += @('/tr', [string]$sc.timestampUrl, '/td', 'SHA256') }
    $a += $Files
    Write-Host "== sign $($Files.Count) file(s): $((($Files | ForEach-Object { Split-Path $_ -Leaf }) -join ', ')) =="
    # Retry transient signtool failures (AV file-lock on freshly written outputs, timestamp-server hiccups).
    $tool = Resolve-Signtool
    $attempts = 4
    for ($i = 1; $i -le $attempts; $i++) {
        & $tool @a
        if ($LASTEXITCODE -eq 0) { break }
        if ($i -eq $attempts) { throw "signtool failed ($LASTEXITCODE) after $attempts attempts" }
        Write-Host "   signtool failed ($LASTEXITCODE), retry $i/$($attempts - 1) in $(2 * $i)s"
        Start-Sleep -Seconds (2 * $i)
    }
}

# Sign OUR OWN binaries (everything named AmneziaGeo.*) under a publish folder. Third-party and .NET
# runtime assemblies keep their original publisher signatures - we never re-sign them with our cert.
function Invoke-SignLibraries([string]$dir) {
    if (-not $signing) { return }
    $ours = @(Get-ChildItem -Recurse -File $dir -Include 'AmneziaGeo*.dll', 'AmneziaGeo*.exe' -ErrorAction SilentlyContinue |
              Select-Object -ExpandProperty FullName)
    if ($ours) { Invoke-Sign @ours }
}

# Sign a Burn bundle the WiX-correct way: detach the engine, sign it, reattach, then sign the whole
# bundle. Signing the bundle .exe DIRECTLY shifts the file so Burn's recorded attached-container offset
# goes stale, and at runtime Burn fails to extract its own payloads ("failed to resolve source for
# WixAttachedContainer", 0x80070002 - the install dies right after the BA appears). detach/reattach
# rewrites the .wixburn section so the attached container stays locatable after the signature is added.
function Invoke-SignBundle([string]$bundle) {
    if (-not $signing) { return }
    if (-not (Get-Command wix -ErrorAction SilentlyContinue)) { throw 'wix CLI not found - needed to sign the Burn bundle (detach/reattach).' }
    $engine = Join-Path ([System.IO.Path]::GetDirectoryName($bundle)) 'burnengine.exe'
    $out    = "$bundle.signed"
    Write-Host '== sign bundle (detach engine -> sign -> reattach -> sign bundle) =='
    & wix burn detach $bundle -engine $engine -acceptEula wix7
    if ($LASTEXITCODE -ne 0) { throw "wix burn detach failed ($LASTEXITCODE)" }
    Invoke-Sign $engine
    & wix burn reattach $bundle -engine $engine -o $out -acceptEula wix7
    if ($LASTEXITCODE -ne 0) { throw "wix burn reattach failed ($LASTEXITCODE)" }
    Move-Item -Force $out $bundle
    Remove-Item -Force $engine
    Invoke-Sign $bundle
}

# wix.exe: the one on PATH, else the one the WiX SDK package brought into the NuGet cache.
function Get-WixExe {
    $onPath = Get-Command wix -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    $packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
    $host64 = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'x64' }
    $found = Get-ChildItem (Join-Path $packages 'wixtoolset.sdk') -Recurse -Filter wix.exe -ErrorAction SilentlyContinue |
             Where-Object { $_.Directory.Name -eq $host64 } | Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $found) { throw 'wix.exe is neither on PATH nor in the NuGet cache of WixToolset.Sdk' }
    return $found.FullName
}

# Makes <base>.patch beside the installer: the files of the release before are taken out of its installer, and the
# patch turns what a machine with that release holds into the update layout. Without that installer, or when the
# patch does not come out, the installer goes without one.
function Write-Patch([string]$dir, [string]$base, [string]$target) {
    if (-not $Earlier) { return }
    $was = Get-ChildItem $Earlier -File -Filter "AmneziaGeo-*-$target.exe" -ErrorAction SilentlyContinue |
           Sort-Object Name | Select-Object -Last 1
    if (-not $was) {
        Write-Host "   no earlier installer for $target under $Earlier - no patch"
        return
    }

    $patch = "$base.patch"
    try {
        if (Test-Path $earlierDir) { Remove-Item -Recurse -Force $earlierDir }
        & (Get-WixExe) burn extract $was.FullName -o (Join-Path $earlierDir 'bundle') -oba (Join-Path $earlierDir 'ba') -acceptEula wix7 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "wix burn extract failed ($LASTEXITCODE)" }
        $wasMsi = Get-ChildItem (Join-Path $earlierDir 'bundle') -Recurse -File -Filter *.msi | Select-Object -First 1
        if (-not $wasMsi) { throw "no MSI in $($was.Name)" }
        $tree = Join-Path $earlierDir 'tree'
        $run = Start-Process msiexec.exe -ArgumentList @('/a', "`"$($wasMsi.FullName)`"", '/qn', "TARGETDIR=`"$tree`"") -Wait -PassThru
        if ($run.ExitCode -ne 0) { throw "msiexec /a failed ($($run.ExitCode))" }
        Get-ChildItem -Recurse -File $dir -Filter *.wixpdb | Remove-Item -Force
        dotnet run -c Release --project $deltasProj -- --tree $dir --earlier $tree --held PFiles64 --asset "$base.exe" --out $patch
        if ($LASTEXITCODE -ne 0) { throw "the patch tool failed ($LASTEXITCODE)" }
        if (Test-Path $patch) { Write-Host "   -> dist\$(Split-Path $patch -Leaf) (from $($was.Name))" }
    }
    catch {
        Write-Warning "no patch for $target - $_"
        if (Test-Path $patch) { Remove-Item -Force $patch }
    }
    finally {
        if (Test-Path $earlierDir) { Remove-Item -Recurse -Force $earlierDir }
    }
}

# Build one matrix variant end-to-end (steps 1-6) and drop the signed bundle into dist\.
function Build-Variant {
    param([string]$Arch, [bool]$SelfContained)

    $rid   = "win-$Arch"
    $scStr = if ($SelfContained) { 'true' } else { 'false' }
    $tag   = if ($SelfContained) { 'scd' } else { 'fdd' }
    $kind  = if ($SelfContained) { 'self-contained' } else { 'framework-dependent' }
    # Only the framework-dependent payload is tagged; self-contained is the unmarked default. The file name and
    # the baked BuildTarget share this suffix so the app self-updater (AmneziaGeo-<version>-<BuildTarget>.exe)
    # resolves the matching asset.
    $targetSuffix = if ($SelfContained) { '' } else { '-fdd' }
    $buildTarget  = "win-$Arch$targetSuffix"
    Write-Host ''
    Write-Host "########## variant win-$Arch ($kind) ##########"

    # ---- 0. clean all projects before building (rebuild flag). Platform is a WiX concept: pass it only to
    # the MSI/bundle; the SDK projects clean without it (Platform=arm64 on an SDK project fights their RID
    # -> spurious NETSDK1032 noise). ----
    if ($rebuild) {
        Write-Host "== clean projects (rebuild) =="
        # SDK projects: clean, then drop obj so each per-arch variant restores fresh. Switching arch between
        # variants otherwise leaves a stale project.assets.json -> spurious NETSDK1047/1032 on the next clean.
        foreach ($p in @($appProj, $uiProj, $trayProj, $cliProj, $baProj)) {
            dotnet clean $p -c $Configuration -v q -nologo 2>$null
            $objDir = Join-Path (Split-Path $p -Parent) 'obj'
            if (Test-Path $objDir) { Remove-Item -Recurse -Force $objDir -ErrorAction SilentlyContinue }
        }
        foreach ($p in @($msiProj, $bundleProj)) {
            dotnet clean $p -c $Configuration -p:Platform=$Arch -v q -nologo 2>$null
        }
    }

    # ---- 1. stage the publish (App first, UI second, same folder) ----
    if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null

    $managedPublishArgs = @()
    if ($SelfContained -and $releaseChannel -ne 'test') {
        $managedArtifacts = Join-Path $bundleDir 'obj\without-createdump'
        $managedPublishArgs = @('-p:ExcludeCreatedump=true', '--artifacts-path', $managedArtifacts)
    }

    Write-Host "== publish backend (AmneziaGeo.Windows.App, $rid, $kind) =="
    dotnet publish $appProj -c $Configuration -r $rid --self-contained $scStr -p:PublishTrimmed=false -p:PublishSingleFile=false -p:Version=$version "-p:BuildTarget=$buildTarget" $updateProps $channelProps $engineProps @managedPublishArgs -o $stage
    if ($LASTEXITCODE -ne 0) { throw "App publish failed ($LASTEXITCODE)" }

    Write-Host "== publish GUI (AmneziaGeo.Windows.Ui, $rid, $kind) =="
    dotnet publish $uiProj -c $Configuration -r $rid --self-contained $scStr -p:PublishTrimmed=false -p:PublishSingleFile=false -p:Version=$version $iconProps @managedPublishArgs -o $stage
    if ($LASTEXITCODE -ne 0) { throw "UI publish failed ($LASTEXITCODE)" }

    # The resident tray anchor, NativeAOT (self-contained native regardless of the App/Ui payload kind), into the
    # same stage: the shortcuts target it and it launches the GUI. AOT keeps its idle footprint a few MB.
    Write-Host "== publish tray (AmneziaGeo.Windows.Tray, $rid, NativeAOT) =="
    dotnet publish $trayProj -c $Configuration -r $rid -p:Version=$version $iconProps -o $stage
    if ($LASTEXITCODE -ne 0) { throw "Tray publish failed ($LASTEXITCODE)" }

    if ($releaseChannel -eq 'test') {
        Write-Host "== publish console (AmneziaGeo.Windows.Cli, $rid) =="
        dotnet publish $cliProj -c $Configuration -r $rid --self-contained $scStr -p:PublishTrimmed=false -p:PublishSingleFile=false -p:Version=$version -o $stage
        if ($LASTEXITCODE -ne 0) { throw "Console publish failed ($LASTEXITCODE)" }
    }

    $quicRuntime = Join-Path $stage 'native\quic\msquic.dll'
    $appLocalQuic = Join-Path $stage 'msquic.dll'
    [IO.File]::Copy($quicRuntime, $appLocalQuic, $true)
    [IO.File]::Delete($quicRuntime)

    # Sign our libraries/exes in the stage BEFORE the MSI packs them, so the installed files are signed.
    Invoke-SignLibraries $stage

    # A clean Windows has no VC++ Redistributable, so nothing staged may import its DLLs without a copy.
    & (Join-Path $win 'tools\check-native-deps.ps1') -Path $stage

    # ---- 2. build the MSI from the stage (per-arch Platform => per-arch bin\ and output name) ----
    Write-Host '== build MSI =='
    dotnet build $msiProj -c $Configuration -p:Platform=$Arch -p:Version=$version -p:StageDir=$stage "-p:HasIcon=$hasIcon"
    if ($LASTEXITCODE -ne 0) { throw "MSI build failed ($LASTEXITCODE)" }

    $msiBin = Join-Path (Split-Path $msiProj -Parent) (Join-Path 'bin' $Arch)
    $msi = Get-ChildItem -Recurse $msiBin -Filter *.msi -ErrorAction SilentlyContinue |
           Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $msi) { throw "MSI not found under $msiBin after build." }
    Write-Host "   MSI: $($msi.FullName)"
    Invoke-Sign $msi.FullName

    # ---- 3. publish the bootstrapper application ----
    if (Test-Path $baPublish) { Remove-Item -Recurse -Force $baPublish }
    Write-Host "== publish bootstrapper application ($rid, $kind) =="
    dotnet publish $baProj -c $Configuration -r $rid --self-contained $scStr -p:PublishTrimmed=false -p:PublishSingleFile=false @managedPublishArgs -o $baPublish
    if ($LASTEXITCODE -ne 0) { throw "BA publish failed ($LASTEXITCODE)" }

    $baExe = Join-Path $baPublish $baExeName
    if (-not (Test-Path $baExe)) { throw "BA exe not found: $baExe" }

    # Sign our bootstrapper binaries before Burn embeds them as payloads (incl. the BA exe itself).
    Invoke-SignLibraries $baPublish
    & (Join-Path $win 'tools\check-native-deps.ps1') -Path $baPublish

    # ---- 4. generate the PayloadGroup over the BA publish folder (every file except the BA exe) ----
    Write-Host '== generate BA payload group =='
    $prefix = $baPublish.TrimEnd('\') + '\'
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('<?xml version="1.0" encoding="utf-8"?>')
    $lines.Add('<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">')
    $lines.Add('  <Fragment>')
    $lines.Add('    <PayloadGroup Id="BaPayloads">')
    foreach ($f in Get-ChildItem -Recurse -File $baPublish) {
        $rel = $f.FullName.Substring($prefix.Length)
        if ($rel -ieq $baExeName) { continue }
        $name = [System.Security.SecurityElement]::Escape($rel)
        $src  = [System.Security.SecurityElement]::Escape($f.FullName)
        $lines.Add("      <Payload Name=`"$name`" SourceFile=`"$src`" />")
    }
    $lines.Add('    </PayloadGroup>')
    $lines.Add('  </Fragment>')
    $lines.Add('</Wix>')
    Set-Content -Path $genWxs -Value $lines -Encoding UTF8

    # ---- 5. build the bundle (per-arch Platform => per-arch bin\) ----
    Write-Host '== build bundle =='
    dotnet build $bundleProj -c $Configuration -p:Platform=$Arch -p:BundleVersion=$version -p:BaExe=$baExe -p:MsiPath=$($msi.FullName) $iconProps
    if ($LASTEXITCODE -ne 0) { throw "Bundle build failed ($LASTEXITCODE)" }

    $bundleBin = Join-Path $bundleDir (Join-Path 'bin' $Arch)
    $setupExe = Get-ChildItem -Recurse $bundleBin -Filter AmneziaGeoSetup.exe -ErrorAction SilentlyContinue |
                Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $setupExe) { throw "AmneziaGeoSetup.exe not found under $bundleBin after build." }
    Invoke-SignBundle $setupExe.FullName

    # ---- 6. the update layout: the MSI built again with its files beside it, a bundle that takes it from there, and
    # the patch that makes the layout out of the release before ----
    Write-Host '== build update layout =='
    foreach ($d in @($layoutMsi, $layout)) { if (Test-Path $d) { Remove-Item -Recurse -Force $d } }
    dotnet build $msiProj -c $Configuration -p:Platform=$Arch -p:Version=$version -p:StageDir=$stage "-p:HasIcon=$hasIcon" -p:Compressed=no "-p:OutputPath=$layoutMsi\" "-p:IntermediateOutputPath=obj\$Arch\layout\"
    if ($LASTEXITCODE -ne 0) { throw "Layout MSI build failed ($LASTEXITCODE)" }
    $looseMsi = Join-Path $layoutMsi $msi.Name
    if (-not (Test-Path $looseMsi)) { throw "Layout MSI not found: $looseMsi" }
    Invoke-Sign $looseMsi

    dotnet build $bundleProj -c $Configuration -p:Platform=$Arch -p:BundleVersion=$version -p:BaExe=$baExe -p:MsiPath=$looseMsi -p:MsiCompressed=no "-p:OutputPath=$layout\" "-p:IntermediateOutputPath=obj\$Arch\layout\" $iconProps
    if ($LASTEXITCODE -ne 0) { throw "Layout bundle build failed ($LASTEXITCODE)" }
    $layoutSetup = Join-Path $layout 'AmneziaGeoSetup.exe'
    if (-not (Test-Path $layoutSetup)) { throw "AmneziaGeoSetup.exe not found under $layout after build." }
    Invoke-SignBundle $layoutSetup

    # ---- collect into dist\ under a version-stamped name; only fdd is tagged, scd is unmarked ----
    $distName = "AmneziaGeo-$version-$buildTarget.exe"
    Copy-Item -Force $setupExe.FullName (Join-Path $dist $distName)
    Write-Host "   -> dist\$distName"
    Write-Patch $layout (Join-Path $dist "AmneziaGeo-$version-$buildTarget") $buildTarget
}

Assert-SigningCert

# ---- version: -Version override (deploy.ps1 drives it), else 0.0.1.<commit count> ----
if ($Version) {
    if ($Version -notmatch '^\d+\.\d+\.\d+\.\d+$') { throw "Invalid -Version '$Version' (expected N.N.N.N)." }
    $version = $Version
    Write-Host "== bundle version $version (explicit) =="
}
else {
    $build = (& git -C $win rev-list --count HEAD).Trim()
    if (-not $build) { $build = '0' }
    $version = "0.0.1.$build"
    Write-Host "== bundle version $version =="
}

# ---- AmneziaWG engine version: `git describe --tags` of the bundled amneziawg-windows submodule,
# baked into the agent (App.csproj reads -p:AmneziaEngineVersion) so the UI can show it (tunnel.dll has
# no version resource). Passed explicitly so the published App.dll gets it regardless of the build host's
# submodule/git state. Unresolved (no tag / no submodule) => not passed => the UI shows "н/д". ----
$submodule = Join-Path $win 'amneziawg-windows'
$engineVersion = ''
try {
    $engineVersion = (& git -C $submodule describe --tags 2>$null | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) { $engineVersion = '' }
} catch { $engineVersion = '' }
$engineProps = if ($engineVersion) { @("-p:AmneziaEngineVersion=$engineVersion") } else { @() }
Write-Host "== engine version $(if ($engineVersion) { $engineVersion } else { '(unresolved)' }) =="

if (Test-Path $dist) { Remove-Item -Recurse -Force $dist }
New-Item -ItemType Directory -Force -Path $dist | Out-Null

foreach ($v in $variants) {
    Build-Variant -Arch $v.Arch -SelfContained $v.SelfContained
}

Write-Host ''
Write-Host '== result (dist) =='
Get-ChildItem $dist -File |
    Select-Object Name, @{N = 'MB'; E = { [math]::Round($_.Length / 1MB, 1) } }
