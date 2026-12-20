[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',
    [string]$MSBuildPath,
    [string]$WindowsSdkBin,
    [string]$CertificateThumbprint,
    [string]$Tag,
    [string]$Repository = 'Better-Native-APPs/ZhihuFluent',
    [switch]$Unsigned,
    [switch]$CreateCertIfMissing,
    [switch]$PackageDelivery,
    [switch]$Install
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root = Split-Path $PSScriptRoot -Parent
$appProject = Join-Path $root 'src/Desktop/ZhihuFluent.App/ZhihuFluent.App.csproj'
$sourceManifestPath = Join-Path $root 'src/Desktop/ZhihuFluent.App/Package.appxmanifest'
[xml]$sourceManifest = Get-Content -LiteralPath $sourceManifestPath -Encoding UTF8 -Raw
$expectedName = [string]$sourceManifest.Package.Identity.Name
$expectedPublisher = [string]$sourceManifest.Package.Identity.Publisher
$version = [string]$sourceManifest.Package.Identity.Version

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

$cert = $null
if (-not $Unsigned) {
    $now = Get-Date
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
                -FriendlyName 'Better Native APPs Code Signing' `
                -KeyUsage DigitalSignature `
                -KeyAlgorithm RSA `
                -KeyLength 3072 `
                -HashAlgorithm SHA256 `
                -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}') `
                -NotAfter $now.AddYears(10) `
                -CertStoreLocation 'Cert:\CurrentUser\My'
        }
    }
    if (-not $cert) {
        throw "No valid signing certificate matching '$expectedPublisher' was found in Cert:\CurrentUser\My. Re-run with -CreateCertIfMissing, -Unsigned, or pass -CertificateThumbprint."
    }
    Write-Host "Using signing certificate: $($cert.Subject) [$($cert.Thumbprint)]"
}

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
$mns = New-Object System.Xml.XmlNamespaceManager($manifest.NameTable)
$mns.AddNamespace('f', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
$identity = $manifest.SelectSingleNode('/f:Package/f:Identity', $mns)
if ($identity.GetAttribute('Name') -cne $expectedName -or $identity.GetAttribute('Publisher') -cne $expectedPublisher -or $identity.GetAttribute('Version') -cne $version) {
    throw "Staged manifest identity differs from source manifest."
}

# Locate Microsoft's signed WindowsAppRuntime x64 framework MSIX from restored NuGet packages.
$depNode = $manifest.SelectSingleNode('/f:Package/f:Dependencies/f:PackageDependency', $mns)
if ($null -eq $depNode) {
    throw 'Expected Microsoft.WindowsAppRuntime PackageDependency in staged AppxManifest.xml.'
}
$depName = $depNode.GetAttribute('Name')
$depPub = $depNode.GetAttribute('Publisher')
$depMinVer = $depNode.GetAttribute('MinVersion')

$assetsJsonPath = Join-Path $root 'src/Desktop/ZhihuFluent.App/obj/project.assets.json'
$assetsJson = Get-Content -LiteralPath $assetsJsonPath -Encoding UTF8 -Raw | ConvertFrom-Json
$runtimeLib = @($assetsJson.libraries.PSObject.Properties | Where-Object { $_.Name -like 'Microsoft.WindowsAppSDK.Runtime/*' }) | Select-Object -First 1
if (-not $runtimeLib) {
    throw 'Could not locate Microsoft.WindowsAppSDK.Runtime in obj/project.assets.json.'
}
$frameworkSource = $null
foreach ($folder in $assetsJson.packageFolders.PSObject.Properties) {
    $candidate = Join-Path (Join-Path $folder.Name $runtimeLib.Value.path) "tools/MSIX/win10-x64/$depName.msix"
    if (Test-Path -LiteralPath $candidate -PathType Leaf) {
        $frameworkSource = $candidate
        break
    }
}
if (-not $frameworkSource) {
    throw "Could not find $depName.msix in restored Microsoft.WindowsAppSDK.Runtime package."
}
if ((Get-AuthenticodeSignature -LiteralPath $frameworkSource).Status -ne 'Valid') {
    throw "Framework MSIX signature is not Valid: $frameworkSource"
}

$frameworkFileName = "$depName-x64.msix"
$frameworkOut = Join-Path $out $frameworkFileName
Copy-Item -LiteralPath $frameworkSource -Destination $frameworkOut -Force
$frameworkSha = (Get-FileHash -LiteralPath $frameworkOut -Algorithm SHA256).Hash.ToLowerInvariant()

# Read exact framework version from its internal AppxManifest.xml.
$fzip = [IO.Compression.ZipFile]::OpenRead($frameworkOut)
try {
    $fe = $fzip.GetEntry('AppxManifest.xml')
    $fsr = New-Object IO.StreamReader($fe.Open())
    [xml]$fdoc = $fsr.ReadToEnd()
    $fsr.Dispose()
    $frameworkVersion = [string]$fdoc.Package.Identity.Version
} finally {
    $fzip.Dispose()
}

# Embed Update.appinstaller inside the MSIX layout (Windows 11 uap13:AutoUpdate) and emit top-level copy.
$newAppInstaller = Join-Path $PSScriptRoot 'ci/New-AppInstaller.ps1'
$appInstallerArgs = @{
    Version            = $version
    Repository         = $Repository
    Name               = $expectedName
    Publisher          = $expectedPublisher
    Architecture       = 'x64'
    FrameworkName      = $depName
    FrameworkPublisher = $depPub
    FrameworkVersion   = $frameworkVersion
    FrameworkFileName  = $frameworkFileName
}
if ($Tag) { $appInstallerArgs.Tag = $Tag }

& $newAppInstaller @appInstallerArgs -OutputPath (Join-Path $layout 'Update.appinstaller')
$topAppInstaller = Join-Path $out 'Update.appinstaller'
& $newAppInstaller @appInstallerArgs -OutputPath $topAppInstaller

$msixFileName = "${expectedName}_${version}_x64.msix"
$msixPath = Join-Path $out $msixFileName
Write-Host "Packing MSIX -> $msixPath"
& $makeAppx pack /d $layout /p $msixPath /h SHA256 /o
if ($LASTEXITCODE -ne 0) { throw "makeappx pack failed ($LASTEXITCODE)." }

$cerPath = Join-Path $out 'BetterNativeAPPs.cer'
if (-not $Unsigned) {
    Write-Host "Signing MSIX with $($cert.Subject) (RFC3161 timestamped)..."
    $signed = $false
    foreach ($tsa in @('http://timestamp.digicert.com', 'http://timestamp.sectigo.com')) {
        & $signTool sign /fd SHA256 /td SHA256 /tr $tsa /sha1 $cert.Thumbprint /s My $msixPath
        if ($LASTEXITCODE -eq 0) {
            $signed = $true
            break
        }
        Write-Warning "Timestamp server $tsa failed ($LASTEXITCODE); trying next..."
    }
    if (-not $signed) {
        Write-Warning 'All timestamp servers failed; falling back to non-timestamped SHA-256 signature.'
        & $signTool sign /fd SHA256 /sha1 $cert.Thumbprint /s My $msixPath
        if ($LASTEXITCODE -ne 0) { throw "signtool sign failed ($LASTEXITCODE)." }
    }
    Export-Certificate -Cert $cert -FilePath $cerPath -Type CERT -Force | Out-Null
    Write-Host "Built & signed MSIX: $msixPath"
    Write-Host "Exported public cert: $cerPath"
} else {
    Write-Host "Built unsigned MSIX: $msixPath"
}

if ($PackageDelivery) {
    if ($Unsigned) {
        throw '-PackageDelivery requires a signed build.'
    }
    $deliveryName = "${expectedName}-${version}"
    $deliveryDir = Join-Path $out $deliveryName
    $payloadDir = Join-Path $deliveryDir 'payload'
    if (Test-Path $deliveryDir) { Remove-Item -Path $deliveryDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $payloadDir | Out-Null

    Copy-Item -LiteralPath $msixPath -Destination (Join-Path $payloadDir $msixFileName) -Force
    Copy-Item -LiteralPath $cerPath -Destination (Join-Path $payloadDir 'BetterNativeAPPs.cer') -Force
    Copy-Item -LiteralPath $frameworkOut -Destination (Join-Path $payloadDir $frameworkFileName) -Force

    $msixSha = (Get-FileHash -LiteralPath (Join-Path $payloadDir $msixFileName) -Algorithm SHA256).Hash.ToLowerInvariant()
    $cerSha = (Get-FileHash -LiteralPath (Join-Path $payloadDir 'BetterNativeAPPs.cer') -Algorithm SHA256).Hash.ToLowerInvariant()

    $metaObj = [ordered]@{
        schemaVersion = 1
        package       = [ordered]@{
            name         = $expectedName
            publisher    = $expectedPublisher
            version      = $version
            architecture = 'x64'
            relativePath = "payload/$msixFileName"
            sha256       = $msixSha
        }
        certificate   = [ordered]@{
            subject      = $cert.Subject
            thumbprint   = $cert.Thumbprint.ToUpperInvariant()
            relativePath = 'payload/BetterNativeAPPs.cer'
            sha256       = $cerSha
        }
        dependencies  = @(
            [ordered]@{
                name               = $depName
                publisher          = $depPub
                version            = $frameworkVersion
                declaredMinVersion = $depMinVer
                architecture       = 'x64'
                relativePath       = "payload/$frameworkFileName"
                sha256             = $frameworkSha
            }
        )
    }

    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $metaPath = Join-Path $deliveryDir 'release-artifacts.json'
    [IO.File]::WriteAllText($metaPath, ($metaObj | ConvertTo-Json -Depth 6) + "`r`n", $utf8NoBom)
    $metaSha = (Get-FileHash -LiteralPath $metaPath -Algorithm SHA256).Hash.ToLowerInvariant()

    $utf8Bom = New-Object System.Text.UTF8Encoding($true)
    $localReleaseSrc = Join-Path $PSScriptRoot 'local-release'
    Copy-Item -LiteralPath (Join-Path $localReleaseSrc '安装 ZhihuFluent.cmd') -Destination (Join-Path $deliveryDir '安装 ZhihuFluent.cmd') -Force
    $trustText = Get-Content -LiteralPath (Join-Path $localReleaseSrc 'Trust-Certificate.ps1') -Encoding UTF8 -Raw
    [IO.File]::WriteAllText((Join-Path $deliveryDir 'Trust-Certificate.ps1'), $trustText, $utf8Bom)

    $wizardText = Get-Content -LiteralPath (Join-Path $localReleaseSrc 'Install-ZhihuFluent.ps1') -Encoding UTF8 -Raw
    $wizardText = $wizardText.Replace('__MANIFEST_SHA256__', $metaSha)
    [IO.File]::WriteAllText((Join-Path $deliveryDir 'Install-ZhihuFluent.ps1'), $wizardText, $utf8Bom)

    $zipPath = Join-Path $out "$deliveryName.zip"
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    [IO.Compression.ZipFile]::CreateFromDirectory($deliveryDir, $zipPath, [IO.Compression.CompressionLevel]::Optimal, $false)
    Write-Host "Delivery ZIP: $zipPath (release-artifacts.json SHA-256: $metaSha)"
}

if ($Install) {
    if ($Unsigned) { throw '-Install requires a signed build.' }
    Write-Host 'Installing MSIX package...'
    Get-Process ZhihuFluent -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 300
    $alreadyDep = @(Get-AppxPackage -Name $depName -ErrorAction SilentlyContinue | Where-Object {
        ([string]$_.Architecture) -ieq 'x64' -and ([version]$_.Version) -ge ([version]$frameworkVersion)
    })
    if ($alreadyDep.Count -gt 0) {
        Add-AppxPackage -Path $msixPath -ForceApplicationShutdown -ErrorAction Stop
    } else {
        Add-AppxPackage -Path $msixPath -DependencyPath $frameworkOut -ForceApplicationShutdown -ErrorAction Stop
    }
    $pkg = Get-AppxPackage -Name $expectedName | Select-Object -First 1
    Write-Host "Installed: $($pkg.PackageFullName)"
    Write-Host "FamilyName: $($pkg.PackageFamilyName)"
}
