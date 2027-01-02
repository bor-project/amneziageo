param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('x64', 'arm64')]
    [string] $Arch,
    [Parameter(Mandatory = $true)]
    [string] $Destination
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$version = '26.12.31'
$release = @{
    x64 = @{
        Asset = 'Xray-windows-64.zip'
        Sha256 = '541f954e95784443e84a0fe5fd09d636d139e155273b095cd810adc008bcd4b3'
    }
    arm64 = @{
        Asset = 'Xray-windows-arm64-v8a.zip'
        Sha256 = '79d7a4c270e22d763a8107d1e69b8d1ead834158650285d83c852f936ae5897d'
    }
}[$Arch]

$directory = [IO.Path]::GetFullPath($Destination)
$stamp = Join-Path $directory ('v' + $version + '-' + $Arch + '.stamp')
$files = 'xray.exe', 'geoip.dat', 'geosite.dat', 'LICENSE'
if ((Test-Path -LiteralPath $stamp) -and -not ($files | Where-Object {
    -not (Test-Path -LiteralPath (Join-Path $directory $_) -PathType Leaf)
})) {
    return
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('amneziageo-xray-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $archive = Join-Path $work $release.Asset
    $url = 'https://github.com/XTLS/Xray-core/releases/download/v' + $version + '/' + $release.Asset
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $archive
    $inputStream = [IO.File]::OpenRead($archive)
    try {
        $sha256 = [Security.Cryptography.SHA256]::Create()
        try {
            $digest = $sha256.ComputeHash($inputStream)
        } finally {
            $sha256.Dispose()
        }
    } finally {
        $inputStream.Dispose()
    }
    $actualHash = [BitConverter]::ToString($digest).Replace('-', '')
    if ($actualHash -ne $release.Sha256) {
        throw "Xray $version archive checksum mismatch for $Arch."
    }

    $expanded = Join-Path $work 'release'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $expanded)
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    foreach ($file in $files) {
        Copy-Item -LiteralPath (Join-Path $expanded $file) -Destination (Join-Path $directory $file) -Force
    }

    [IO.File]::WriteAllText($stamp, $release.Sha256)
}
finally {
    $resolved = (Resolve-Path -LiteralPath $work).Path
    if ($resolved -eq $work -and [IO.Path]::GetFileName($resolved).StartsWith('amneziageo-xray-')) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
