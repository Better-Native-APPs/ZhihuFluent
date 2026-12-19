[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Version,
    [Parameter(Mandatory)] [string]$OutputPath,
    [string]$Tag,
    [string]$Repository = 'Better-Native-APPs/ZhihuFluent',
    [string]$Name = 'ZhihuFluent',
    [string]$Publisher = 'CN=Better Native APPs',
    [string]$Architecture = 'x64',
    [string]$FrameworkName = 'Microsoft.WindowsAppRuntime.2',
    [string]$FrameworkPublisher = 'CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US',
    [string]$FrameworkVersion = '2.7.2.0',
    [string]$FrameworkFileName = 'Microsoft.WindowsAppRuntime.2-x64.msix',
    [int]$HoursBetweenUpdateChecks = 4
)

# Generates a Windows MSIX App Installer manifest (2021 schema) pointing to GitHub Releases.
# Used both for embedding Update.appinstaller inside the MSIX (uap13:AutoUpdate on Windows 11)
# and for publishing Update.appinstaller alongside the signed MSIX on GitHub Releases.
$ErrorActionPreference = 'Stop'

if ($Version -cnotmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "Invalid package version: $Version"
}

$parts = $Version.Split('.')
$isPrerelease = ([int]$parts[3]) -gt 0
if (-not $Tag) {
    $Tag = if ($isPrerelease) { "v$Version-pre" } else { "v$Version" }
}

$repo = $Repository.Trim().Trim('/')
$msixName = "${Name}_${Version}_${Architecture}.msix"
$appInstallerUri = "https://github.com/$repo/releases/latest/download/Update.appinstaller"
$packageUri = "https://github.com/$repo/releases/download/$Tag/$msixName"
$frameworkUri = "https://github.com/$repo/releases/download/$Tag/$FrameworkFileName"

$escName = [Security.SecurityElement]::Escape($Name)
$escPub = [Security.SecurityElement]::Escape($Publisher)
$escArch = [Security.SecurityElement]::Escape($Architecture)
$escPkgUri = [Security.SecurityElement]::Escape($packageUri)
$escAppUri = [Security.SecurityElement]::Escape($appInstallerUri)
$escDepName = [Security.SecurityElement]::Escape($FrameworkName)
$escDepPub = [Security.SecurityElement]::Escape($FrameworkPublisher)
$escDepVer = [Security.SecurityElement]::Escape($FrameworkVersion)
$escDepUri = [Security.SecurityElement]::Escape($frameworkUri)

$xml = @"
<?xml version="1.0" encoding="utf-8"?>
<AppInstaller
    xmlns="http://schemas.microsoft.com/appx/appinstaller/2021"
    Version="$Version"
    Uri="$escAppUri">
  <MainPackage
      Name="$escName"
      Publisher="$escPub"
      Version="$Version"
      ProcessorArchitecture="$escArch"
      Uri="$escPkgUri" />
  <Dependencies>
    <Package
        Name="$escDepName"
        Publisher="$escDepPub"
        Version="$escDepVer"
        ProcessorArchitecture="$escArch"
        Uri="$escDepUri" />
  </Dependencies>
  <UpdateSettings>
    <OnLaunch
        HoursBetweenUpdateChecks="$HoursBetweenUpdateChecks"
        ShowPrompt="false" />
    <AutomaticBackgroundTask />
  </UpdateSettings>
</AppInstaller>
"@

$parent = Split-Path -Path $OutputPath -Parent
if ($parent) {
    [void][IO.Directory]::CreateDirectory($parent)
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText($OutputPath, $xml.Replace("`r`n", "`n").Replace("`n", "`r`n") + "`r`n", $utf8NoBom)
Write-Host "Generated AppInstaller manifest: $([IO.Path]::GetFileName($OutputPath)) (version=$Version, tag=$Tag, uri=$appInstallerUri)"
