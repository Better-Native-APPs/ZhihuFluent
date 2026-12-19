[CmdletBinding()]
param(
    [string]$Ref = $env:GITHUB_REF,
    [string]$EventName = $env:GITHUB_EVENT_NAME
)

$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$manifestPath = Join-Path $root 'src/Desktop/ZhihuFluent.App/Package.appxmanifest'
$csprojPath = Join-Path $root 'src/Desktop/ZhihuFluent.App/ZhihuFluent.App.csproj'

[xml]$manifest = Get-Content -LiteralPath $manifestPath -Encoding UTF8 -Raw
[xml]$csproj = Get-Content -LiteralPath $csprojPath -Encoding UTF8 -Raw

$version = [string]$manifest.Package.Identity.Version
$csprojVersion = [string]($csproj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
if ($version -cnotmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "Invalid Package.appxmanifest version: $version"
}
if ($csprojVersion -and $csprojVersion -cne $version) {
    throw "Version mismatch: Package.appxmanifest=$version vs ZhihuFluent.App.csproj=$csprojVersion"
}

$parts = $version.Split('.')
$revision = [int]$parts[3]
$publish = $false
$prerelease = $false
$tag = "v$version"
$title = "ZhihuFluent $version"

if ($Ref -like 'refs/tags/*') {
    $pushedTag = $Ref.Substring('refs/tags/'.Length)
    if ($pushedTag -cne "v$version") {
        throw "Pushed tag '$pushedTag' must match Package.appxmanifest version 'v$version'."
    }
    if ($revision -ne 0) {
        throw "Full release tag '$pushedTag' must have fourth version part == 0 (got $version)."
    }
    $publish = $true
    $prerelease = $false
    $tag = $pushedTag
    $title = "ZhihuFluent $version"
} elseif ($EventName -eq 'push' -and $Ref -eq 'refs/heads/main' -and $revision -gt 0) {
    $publish = $true
    $prerelease = $true
    $tag = "v$version-pre"
    $title = "ZhihuFluent $version 预发布版"
}

function Set-Out([string]$Key, [string]$Val) {
    if ($env:GITHUB_OUTPUT) { Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "$Key=$Val" -Encoding utf8 }
    Write-Host "$Key=$Val"
}

Set-Out 'version' $version
Set-Out 'publish' ($publish.ToString().ToLowerInvariant())
Set-Out 'prerelease' ($prerelease.ToString().ToLowerInvariant())
Set-Out 'tag' $tag
Set-Out 'title' $title
