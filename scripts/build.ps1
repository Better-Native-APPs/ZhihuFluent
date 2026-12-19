[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$msbuild = $null
if (Test-Path $vswhere) {
    $msbuild = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\Current\Bin\MSBuild.exe' | Select-Object -First 1
}
if (-not $msbuild) {
    $msbuild = Join-Path $env:ProgramFiles 'Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe'
}
if (-not (Test-Path $msbuild)) {
    throw 'Visual Studio MSBuild was not found.'
}

$logs = Join-Path $root 'artifacts\logs'
New-Item -ItemType Directory -Path $logs -Force | Out-Null
$log = Join-Path $logs "build-$Configuration-x64.log"

Push-Location $root
try {
    Write-Host "MSBuild: $msbuild"
    & $msbuild (Join-Path $root 'ZhihuFluent.sln') /restore /t:Build /m /nologo /verbosity:minimal "/p:Configuration=$Configuration" /p:Platform=x64 "/flp:logfile=$log;verbosity=normal;encoding=UTF-8"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
finally {
    Pop-Location
}

$exe = Join-Path $root "src\Desktop\ZhihuFluent.App\bin\x64\$Configuration\net11.0-windows10.0.22621.0\win-x64\ZhihuFluent.exe"
if (-not (Test-Path $exe)) {
    throw "Build finished but executable not found: $exe"
}
Write-Host "Built: $exe"
