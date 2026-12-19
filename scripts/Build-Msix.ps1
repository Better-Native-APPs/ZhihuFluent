[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',
    [string]$MSBuildPath,
    [string]$WindowsSdkBin,
    [string]$CertificateThumbprint,
    [switch]$CreateCertIfMissing,
    [switch]$Install
)

$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
$appProject = Join-Path $root 'src/Desktop/ZhihuFluent.App/ZhihuFluent.App.csproj'
$sourceManifestPath = Join-Path $root 'src/Desktop/ZhihuFluent.App/Package.appxmanifest'
[xml]$sourceManifest = Get-Content -LiteralPath $sourceManifestPath -Encoding UTF8 -Raw
$expectedPublisher = [string]$sourceManifest.Package.Identity.Publisher

$out = Join-Path $root 'artifacts/msix/x64'
$publish = Join-Path $out 'publish'
$layout = Join-Path $out 'layout'

if (-not $MSBuildPath) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (Test-Path $vswhere) {
        $MSBuildPath = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\amd64\MSBuild.exe' | Select-Object -First 1
    }
}
if (-not $MSBuildPath -or -not (Test-Path $MSBuildPath)) {
    throw 'Visual Studio MSBuild was not found. Pass -MSBuildPath.'
}

if (-not $WindowsSdkBin) {
    $sdkRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
    $candidate = Get-ChildItem -Path $sdkRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object { Test-Path (Join-Path $_.FullName 'x64/makeappx.exe') } |
        Sort-Object Name -Descending |
        Select-Object -First 1
    if ($candidate) {
        $WindowsSdkBin = Join-Path $candidate.FullName 'x64'
    }
}
$makeAppx = Join-Path $WindowsSdkBin 'makeappx.exe'
$signTool = Join-Path $WindowsSdkBin 'signtool.exe'
if (-not (Test-Path $makeAppx) -or -not (Test-Path $signTool)) {
    throw 'Windows SDK x64 tools (makeappx.exe / signtool.exe) were not found. Pass -WindowsSdkBin.'
}

$now = Get-Date
$cert = $null
if ($CertificateThumbprint) {
    $cert = Get-Item "Cert:\CurrentUser\My\$CertificateThumbprint" -ErrorAction Stop
    if (-not $cert.HasPrivateKey) {
        throw "Certificate $CertificateThumbprint does not have a private key."
    }
    if ($cert.Subject -cne $expectedPublisher) {
        throw "Certificate subject '$($cert.Subject)' does not match manifest Publisher '$expectedPublisher'."
    }
} else {
    $cert = Get-ChildItem 'Cert:\CurrentUser\My' -ErrorAction SilentlyContinue | Where-Object {
        $_.HasPrivateKey -and
        $_.NotAfter -gt $now -and
        $_.Subject -ceq $expectedPublisher
    } | Sort-Object NotAfter -Descending | Select-Object -First 1

    if (-not $cert -and $CreateCertIfMissing) {
        Write-Host "Creating self-signed code-signing certificate for $expectedPublisher in Cert:\CurrentUser\My..."
        $cert = New-SelfSignedCertificate `
            -Type Custom `
            -Subject $expectedPublisher `
            -FriendlyName 'ZhihuFluent Code Signing' `
            -KeyUsage DigitalSignature `
            -KeyAlgorithm RSA `
            -KeyLength 2048 `
            -HashAlgorithm SHA256 `
            -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}') `
            -NotAfter $now.AddYears(5) `
            -CertStoreLocation 'Cert:\CurrentUser\My'
    }
}
if (-not $cert) {
    throw "No valid signing certificate matching '$expectedPublisher' was found in Cert:\CurrentUser\My. Re-run with -CreateCertIfMissing or pass -CertificateThumbprint."
}

Write-Host "Using signing certificate: $($cert.Subject) [$($cert.Thumbprint)]"

if (Test-Path $out) {
    Remove-Item -Path $out -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $publish, $layout | Out-Null

$commonArgs = @(
    $appProject,
    '/nologo',
    '/nr:false',
    "/p:Configuration=$Configuration",
    '/p:Platform=x64',
    '/p:RuntimeIdentifier=win-x64',
    '/p:WindowsPackageType=MSIX',
    '/p:SelfContained=true',
    '/p:PublishTrimmed=false',
    '/p:PublishAot=false',
    '/p:Deterministic=true',
    '/p:DebugType=none',
    '/p:DebugSymbols=false',
    ("/p:PathMap=$root=/_/"),
    '/p:GenerateAppxPackageOnBuild=false',
    '/p:AppxPackageSigningEnabled=false',
    "/p:PublishDir=$publish\",
    '/v:minimal'
)

Write-Host "Restoring & publishing ZhihuFluent ($Configuration x64 MSIX)..."
& $MSBuildPath @($commonArgs + '/t:Restore')
if ($LASTEXITCODE -ne 0) { throw "MSBuild restore failed ($LASTEXITCODE)." }

& $MSBuildPath @($commonArgs + '/t:Publish')
if ($LASTEXITCODE -ne 0) { throw "MSBuild publish failed ($LASTEXITCODE)." }

$binDir = Join-Path $root "src/Desktop/ZhihuFluent.App/bin/x64/$Configuration/net11.0-windows10.0.22621.0/win-x64"
$recipePath = Join-Path $binDir 'ZhihuFluent.App.build.appxrecipe'
if (-not (Test-Path $recipePath)) {
    $recipePath = Get-ChildItem -Path (Join-Path $root 'src/Desktop/ZhihuFluent.App/bin') -Recurse -Filter '*.build.appxrecipe' |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}
if (-not $recipePath -or -not (Test-Path $recipePath)) {
    throw "Could not locate generated .build.appxrecipe under $binDir."
}

Write-Host "Staging MSIX layout from $recipePath..."
[xml]$recipe = Get-Content -LiteralPath $recipePath -Encoding UTF8 -Raw
$ns = New-Object System.Xml.XmlNamespaceManager($recipe.NameTable)
$ns.AddNamespace('m', 'http://schemas.microsoft.com/developer/msbuild/2003')

foreach ($item in $recipe.SelectNodes('//m:AppxPackagedFile|//m:AppXManifest', $ns)) {
    $relative = [string]$item.PackagePath
    if ([string]::IsNullOrWhiteSpace($relative)) { continue }
    if ([IO.Path]::IsPathRooted($relative) -or ($relative.Split('\') -contains '..')) {
        throw "Invalid recipe path: $relative"
    }
    $from = [string]$item.Include
    $publishedCandidate = Join-Path $publish $relative
    if (Test-Path -LiteralPath $publishedCandidate -PathType Leaf) {
        $from = $publishedCandidate
    }
    if (-not (Test-Path -LiteralPath $from -PathType Leaf)) {
        throw "Missing packaged file: $from -> $relative"
    }
    $to = Join-Path $layout $relative
    New-Item -ItemType Directory -Force -Path (Split-Path $to -Parent) | Out-Null
    Copy-Item -LiteralPath $from -Destination $to -Force
}

# Also ensure every self-contained runtime file from PublishDir is staged (without clobbering manifest/PRI).
Get-ChildItem -Path $publish -Recurse -File | ForEach-Object {
    $rel = $_.FullName.Substring($publish.Length).TrimStart('\', '/')
    if ($rel -ieq 'AppxManifest.xml' -or $rel -ilike '*.pdb') { return }
    $dest = Join-Path $layout $rel
    if (-not (Test-Path -LiteralPath $dest -PathType Leaf)) {
        New-Item -ItemType Directory -Force -Path (Split-Path $dest -Parent) | Out-Null
        Copy-Item -LiteralPath $_.FullName -Destination $dest -Force
    }
}

$stagedManifestPath = Join-Path $layout 'AppxManifest.xml'
if (-not (Test-Path -LiteralPath $stagedManifestPath)) {
    throw "Staged AppxManifest.xml is missing in $layout."
}

[xml]$manifest = Get-Content -LiteralPath $stagedManifestPath -Encoding UTF8 -Raw
$version = [string]$manifest.Package.Identity.Version
if ($manifest.Package.Identity.Publisher -cne $cert.Subject) {
    throw "Staged manifest Publisher '$($manifest.Package.Identity.Publisher)' does not match certificate '$($cert.Subject)'."
}

$msixPath = Join-Path $out "ZhihuFluent_${version}_x64.msix"
$cerPath = Join-Path $out 'ZhihuFluent.cer'
Export-Certificate -Cert $cert -FilePath $cerPath -Type CERT -Force | Out-Null

Write-Host "Packing MSIX -> $msixPath"
& $makeAppx pack /d $layout /p $msixPath /h SHA256 /o
if ($LASTEXITCODE -ne 0) { throw "makeappx pack failed ($LASTEXITCODE)." }

Write-Host "Signing MSIX with $($cert.Subject)..."
& $signTool sign /fd SHA256 /sha1 $cert.Thumbprint /s My $msixPath
if ($LASTEXITCODE -ne 0) { throw "signtool sign failed ($LASTEXITCODE)." }

Write-Host "Built & signed MSIX: $msixPath"
Write-Host "Exported public cert: $cerPath"

if ($Install) {
    Write-Host "Installing MSIX package..."
    Get-Process ZhihuFluent -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 300
    Add-AppxPackage -Path $msixPath -ForceApplicationShutdown -ErrorAction Stop
    $pkg = Get-AppxPackage -Name 'ZhihuFluent' | Select-Object -First 1
    Write-Host "Installed: $($pkg.PackageFullName)"
    Write-Host "FamilyName: $($pkg.PackageFamilyName)"
}
