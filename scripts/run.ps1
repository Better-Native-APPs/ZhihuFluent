[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root "src\Desktop\ZhihuFluent.App\bin\x64\$Configuration\net11.0-windows10.0.22621.0\win-x64\ZhihuFluent.exe"
if (-not (Test-Path $exe)) {
    throw "Executable not found: $exe. Run scripts/build.ps1 first."
}
Start-Process -FilePath $exe
