[CmdletBinding()]
param([switch] $Check)

$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'Build Model Radar on Windows 11.'
}

$sourceRoot = Join-Path $PSScriptRoot 'src'
$dist = Join-Path $PSScriptRoot 'dist'
$null = New-Item -Path $dist -ItemType Directory -Force
$appPath = Join-Path $dist 'ModelRadar.exe'
$buildApp = Join-Path $sourceRoot 'app\Build-App.ps1'
$buildInstaller = Join-Path $sourceRoot 'installer\Build-Installer.ps1'

& $buildApp -OutputPath $appPath | Out-Null
$appVersion = [version]((Get-Item -LiteralPath $appPath).VersionInfo.FileVersion)
$version = $appVersion.ToString(3)
$setupPath = Join-Path $dist "ModelRadar-Setup-$version.exe"
$iconPath = Join-Path $sourceRoot 'app\ModelRadar.ico'
& $buildInstaller -AppPath $appPath -OutputPath $setupPath -IconPath $iconPath -Version $version | Out-Null

if ($Check) {
    $smokePath = Join-Path $dist 'smoke'
    $null = New-Item -Path $smokePath -ItemType Directory -Force
    $diagnosticsPath = Join-Path $smokePath 'Diagnostics.exe'
    & $buildApp -OutputPath $diagnosticsPath -Diagnostics | Out-Null
    & $diagnosticsPath $smokePath
    if ($LASTEXITCODE -ne 0) { throw 'Desktop checks failed.' }
}

Get-Item -LiteralPath $appPath, $setupPath
