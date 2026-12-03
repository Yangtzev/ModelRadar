param(
    [string]$OutputPath = (Join-Path $PSScriptRoot 'ModelRadar.exe'),
    [switch]$Diagnostics
)

$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler)) { throw 'The Windows .NET Framework C# compiler is required.' }

$output = [IO.Path]::GetFullPath($OutputPath)
$repo = Split-Path $PSScriptRoot -Parent
$arguments = @(
    '/nologo', '/optimize+', '/langversion:5', '/codepage:65001', '/utf8output', '/warn:4', '/platform:anycpu',
    ('/out:' + $output),
    ('/win32icon:' + (Join-Path $PSScriptRoot 'ModelRadar.ico')),
    ('/win32manifest:' + (Join-Path $PSScriptRoot 'app.manifest')),
    '/reference:System.dll', '/reference:System.Core.dll', '/reference:System.Drawing.dll',
    '/reference:System.Windows.Forms.dll', '/reference:System.Xml.dll', '/reference:System.Xml.Linq.dll',
    '/reference:System.Web.Extensions.dll'
)
$sources = @(
    (Join-Path $PSScriptRoot 'Program.cs'), (Join-Path $PSScriptRoot 'RadarSettings.cs'),
    (Join-Path $PSScriptRoot 'TrayIcon.cs'),
    (Join-Path $repo 'ui\RadarPopup.cs'),
    (Join-Path $repo 'data\BenchmarkData.cs'), (Join-Path $repo 'data\BundledSnapshots.cs')
)
if ($Diagnostics) {
    $arguments += @('/target:exe', '/main:RadarTray.Diagnostics', '/define:DIAGNOSTICS')
    $sources += (Join-Path $PSScriptRoot 'Diagnostics.cs')
} else {
    $arguments += @('/target:winexe', '/main:RadarTray.Program')
}
& $compiler @arguments @sources
if ($LASTEXITCODE -ne 0) { throw 'ModelRadar compilation failed.' }
Get-Item -LiteralPath $output
