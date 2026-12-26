param(
    [ValidateSet('x64', 'arm64', 'both')]
    [string]$Arch = 'both',

    [string]$ToolchainDirectory
)

$ErrorActionPreference = 'Stop'
$windows = Split-Path -Parent $PSScriptRoot
$module = Join-Path $windows 'gateway'
$singTun = Join-Path $windows 'sing-tun'
if (-not (Test-Path -LiteralPath (Join-Path $singTun 'go.mod'))) {
    throw 'Initialize the sing-tun submodule before building the gateway.'
}

if (-not $ToolchainDirectory) {
    $ToolchainDirectory = Join-Path $windows 'amneziawg-windows\.deps'
}
$deps = (Resolve-Path -LiteralPath $ToolchainDirectory).Path
$goRoot = Join-Path $deps 'go-win7'
$go = Join-Path $goRoot 'bin\go.exe'
$compilers = Join-Path $deps 'llvm-mingw\bin'
if (-not (Test-Path -LiteralPath $go)) {
    throw "Run build-engine-win7.ps1 to prepare the Windows 7 Go toolchain in $deps."
}

$targets = if ($Arch -eq 'both') { @('x64', 'arm64') } else { @($Arch) }
$architecture = @{
    x64 = @{ Go = 'amd64'; Compiler = 'x86_64-w64-mingw32-gcc' }
    arm64 = @{ Go = 'arm64'; Compiler = 'aarch64-w64-mingw32-gcc' }
}
$saved = @{}
foreach ($name in @('PATH', 'GOROOT', 'GOPATH', 'GOCACHE', 'GOTOOLCHAIN', 'GOOS', 'GOARCH', 'CGO_ENABLED', 'CGO_CFLAGS', 'CC')) {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}

Push-Location $module
try {
    $env:PATH = "$compilers;$($env:PATH)"
    $env:GOROOT = $goRoot
    $env:GOPATH = Join-Path $deps 'gopath'
    $env:GOCACHE = Join-Path $deps 'gocache-win7'
    $env:GOTOOLCHAIN = 'local'
    $env:GOOS = 'windows'
    $env:CGO_ENABLED = '1'
    $env:CGO_CFLAGS = '-O3 -std=gnu11 -DWINVER=0x0601'
    foreach ($target in $targets) {
        $env:GOARCH = $architecture[$target].Go
        $env:CC = $architecture[$target].Compiler
        $compiler = Join-Path $compilers "$($env:CC).exe"
        if (-not (Test-Path -LiteralPath $compiler)) {
            throw "Run build-engine-win7.ps1 -Arch $target to prepare $compiler."
        }

        $output = Join-Path $module "bin\$target\AmneziaGeo.Gateway.dll"
        & $go build -overlay overlay.json -mod=readonly -tags with_gvisor -buildmode c-shared -trimpath -ldflags '-s -w' -o $output bridge.go
        if ($LASTEXITCODE -ne 0) {
            throw "Gateway build failed for $target."
        }

        Write-Host "Built $output"
    }
}
finally {
    Pop-Location
    foreach ($name in $saved.Keys) {
        [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process')
    }
}
