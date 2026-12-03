[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $AppPath,
    [Parameter(Mandatory)] [string] $OutputPath,
    [string] $IconPath,
    [ValidatePattern('^\d{1,4}\.\d{1,4}\.\d{1,4}$')] [string] $Version = '1.0.0'
)

$ErrorActionPreference = 'Stop'
$payloadPath = (Resolve-Path -LiteralPath $AppPath).Path
$packagePath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
if ([string]::Equals($payloadPath, $packagePath, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The installer and its payload must have different paths.'
}

$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    $compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'The Windows .NET Framework C# compiler was not found.'
}

$versionPath = Join-Path $PSScriptRoot ('AssemblyVersion-' + [guid]::NewGuid().ToString('N') + '.cs')
$versionSource = @"
using System.Reflection;
[assembly: AssemblyTitle("模型智商雷达安装程序")]
[assembly: AssemblyDescription("模型智商雷达安装程序")]
[assembly: AssemblyProduct("模型智商雷达")]
[assembly: AssemblyCompany("Model Radar")]
[assembly: AssemblyVersion("$Version.0")]
[assembly: AssemblyFileVersion("$Version.0")]
[assembly: AssemblyInformationalVersion("$Version")]
"@
[IO.File]::WriteAllText($versionPath, $versionSource, [Text.UTF8Encoding]::new($true))

try {
    $compilerArgs = @(
        '/nologo', '/codepage:65001', '/target:winexe', '/platform:anycpu', '/optimize+', '/warnaserror+',
        '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
        "/out:$packagePath", "/resource:$payloadPath,ModelRadar.Payload",
        "/win32manifest:$PSScriptRoot\Setup.manifest"
    )
    if ($IconPath) {
        $resolvedIcon = (Resolve-Path -LiteralPath $IconPath).Path
        $compilerArgs += "/win32icon:$resolvedIcon"
    }
    & $compiler @compilerArgs (Join-Path $PSScriptRoot 'Setup.cs') (Join-Path $PSScriptRoot 'SetupWindow.cs') $versionPath
    if ($LASTEXITCODE -ne 0) {
        throw "The installer compiler exited with code $LASTEXITCODE."
    }

    $verification = Start-Process -FilePath $packagePath -ArgumentList '--verify-payload' -WindowStyle Hidden -Wait -PassThru
    if ($verification.ExitCode -ne 0) {
        throw "The compiled installer payload failed validation with code $($verification.ExitCode)."
    }
    Get-Item -LiteralPath $packagePath
} finally {
    Remove-Item -LiteralPath $versionPath -Force -ErrorAction SilentlyContinue
}
