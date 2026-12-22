#Requires -Version 7.0

param(
    [Parameter(Mandatory)]
    [string]$Tag,

    [Parameter(Mandatory)]
    [string]$Output,

    [string]$Sign,

    [string]$SignPassword
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = Split-Path $PSScriptRoot -Parent
$target = [System.IO.Path]::GetFullPath($Output, (Get-Location).Path)
if (Test-Path -LiteralPath $target) {
    throw "Output directory already exists: $target"
}

$plan = python (Join-Path $repo '.github/scripts/release_policy.py') prepare-test --repo $repo --tag $Tag
$version = ($plan | ConvertFrom-Json).version
git -C $repo submodule update --init --recursive
[System.IO.Directory]::CreateDirectory((Split-Path $target -Parent)) | Out-Null
$temporary = "$target.stage.$([guid]::NewGuid().ToString('N'))"
[System.IO.Directory]::CreateDirectory($temporary) | Out-Null
Push-Location $repo
try {
    foreach ($arch in @('x64', 'arm64')) {
        & './amneziageo-windows/tools/build-engine-win7.ps1' -Arch $arch
        & './amneziageo-windows/tools/build-gateway.ps1' -Arch $arch
    }

    $bundle = './amneziageo-windows/installer/AmneziaGeo.Windows.Installer.Bundle'
    $signing = @{}
    if ($Sign) {
        $signing = @{ Sign = $Sign; SignPassword = $SignPassword }
    }

    & "$bundle/build-installer.ps1" ci -Version $version -Arch all -Payload all -Channel test @signing
    foreach ($arch in @('x64', 'arm64')) {
        foreach ($suffix in @('-fdd', '')) {
            $name = "AmneziaGeo-$version-win-$arch$suffix.exe"
            Copy-Item -LiteralPath "$bundle/dist/$name" -Destination $temporary
        }
    }

    Set-Content -LiteralPath "$temporary/build.json" -Value $plan -Encoding utf8NoBOM
    [System.IO.Directory]::Move($temporary, $target)
}
finally {
    Pop-Location
    if (Test-Path -LiteralPath $temporary -PathType Container) {
        foreach ($file in Get-ChildItem -LiteralPath $temporary -File -Force) {
            Remove-Item -LiteralPath $file.FullName -Force
        }
        [System.IO.Directory]::Delete($temporary)
    }
}
