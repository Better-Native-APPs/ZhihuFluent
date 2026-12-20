[CmdletBinding()]
param(
    [switch]$NonInteractive
)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

# ZhihuFluent 一键安装向导（由同目录的“安装 ZhihuFluent.cmd”调用）。
# 1. 校验 release-artifacts.json 中声明的安装包、框架依赖与公钥证书的 SHA-256；
# 2. 若本机尚未信任 Better Native APPs 证书，仅针对证书导入步骤通过 UAC 提权写入 LocalMachine\TrustedPeople（绝不写入 Root）；
# 3. 以普通用户身份部署离线 WindowsAppRuntime 框架与 ZhihuFluent MSIX。
$EmbeddedManifestSha256 = '__MANIFEST_SHA256__'
$root = $PSScriptRoot

function Write-Step([string]$Text) { Write-Host ''; Write-Host ('==> ' + $Text) -ForegroundColor Cyan }
function Write-Info([string]$Text) { Write-Host ('    ' + $Text) }
function Write-Ok([string]$Text) { Write-Host ('    [OK] ' + $Text) -ForegroundColor Green }
function Write-Warn([string]$Text) { Write-Host ('    [!] ' + $Text) -ForegroundColor Yellow }
function Write-Fail([string]$Text) { Write-Host ('    [X] ' + $Text) -ForegroundColor Red }

function Get-FileSha256([string]$Path) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash([System.IO.File]::ReadAllBytes($Path)))).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function Test-Elevated {
    $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    try { return (New-Object System.Security.Principal.WindowsPrincipal($identity)).IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator) }
    finally { $identity.Dispose() }
}

function Test-CertificateTrusted([string]$Thumbprint) {
    $store = New-Object System.Security.Cryptography.X509Certificates.X509Store('TrustedPeople', 'LocalMachine')
    try {
        $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadOnly)
        foreach ($candidate in $store.Certificates) {
            if ($candidate.Thumbprint.ToUpperInvariant() -ceq $Thumbprint.ToUpperInvariant()) {
                return $true
            }
        }
        return $false
    } finally {
        $store.Close()
    }
}

try {
    Write-Host '============================================================'
    Write-Host '                 ZhihuFluent 安装向导'
    Write-Host '============================================================'
    Write-Host '本向导将为当前 Windows 用户安装 ZhihuFluent：'
    Write-Host '  1. 校验安装包、框架依赖与发行商证书的 SHA-256 完整性；'
    Write-Host '  2. 如本机尚未信任 Better Native APPs 证书，弹出一次 UAC 确认，'
    Write-Host '     仅把公钥证书加入「本地计算机\受信任的人」(TrustedPeople)；'
    Write-Host '  3. 以当前普通用户身份安装应用与离线框架依赖。'

    Write-Step '步骤 1/4：检查运行环境与文件完整性'
    if (Test-Elevated) {
        Write-Fail '检测到当前以管理员身份运行。请直接双击“安装 ZhihuFluent.cmd”（不要选择“以管理员身份运行”）。'
        exit 1
    }
    if (-not [Environment]::Is64BitOperatingSystem -or -not [Environment]::Is64BitProcess) {
        Write-Fail 'ZhihuFluent 仅支持 64 位 Windows（x64），并需在 64 位 PowerShell 中运行。'
        exit 1
    }

    $manifestPath = Join-Path $root 'release-artifacts.json'
    $trustHelper = Join-Path $root 'Trust-Certificate.ps1'
    foreach ($required in @($manifestPath, $trustHelper)) {
        if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
            Write-Fail "缺少文件 $(Split-Path $required -Leaf)，请先把整个 ZIP 完整解压到普通文件夹后再运行。"
            exit 1
        }
    }

    if ($EmbeddedManifestSha256 -cmatch '^[0-9a-f]{64}$') {
        $actualManifestSha = Get-FileSha256 $manifestPath
        if ($actualManifestSha -cne $EmbeddedManifestSha256) {
            Write-Fail "release-artifacts.json SHA-256 校验失败（期望 $EmbeddedManifestSha256，实际 $actualManifestSha）。"
            exit 1
        }
    }

    $meta = (Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8) | ConvertFrom-Json
    $pkgPath = Join-Path $root ([string]$meta.package.relativePath)
    $cerPath = Join-Path $root ([string]$meta.certificate.relativePath)
    if ((Get-FileSha256 $pkgPath) -cne ([string]$meta.package.sha256)) {
        Write-Fail '主安装包 SHA-256 校验失败，请重新下载。'
        exit 1
    }
    if ((Get-FileSha256 $cerPath) -cne ([string]$meta.certificate.sha256)) {
        Write-Fail '发行商证书 SHA-256 校验失败，请重新下载。'
        exit 1
    }

    $neededDeps = New-Object System.Collections.Generic.List[string]
    foreach ($dep in @($meta.dependencies)) {
        $depFull = Join-Path $root ([string]$dep.relativePath)
        if (-not (Test-Path -LiteralPath $depFull -PathType Leaf)) {
            Write-Fail "缺少离线框架依赖: $($dep.relativePath)"
            exit 1
        }
        if ((Get-FileSha256 $depFull) -cne ([string]$dep.sha256)) {
            Write-Fail "离线框架依赖 SHA-256 校验失败: $($dep.relativePath)"
            exit 1
        }
        $already = @(Get-AppxPackage -Name ([string]$dep.name) -ErrorAction SilentlyContinue | Where-Object {
            ([string]$_.Architecture) -ieq ([string]$dep.architecture) -and
            ([version]$_.Version) -ge ([version]([string]$dep.version))
        })
        if ($already.Count -eq 0) {
            $neededDeps.Add($depFull)
        }
    }
    Write-Ok "完整性校验通过。待安装版本：ZhihuFluent $($meta.package.version)（发布者：$($meta.package.publisher)）"

    Write-Step '步骤 2/4：检查发行商签名证书信任状态'
    $thumb = [string]$meta.certificate.thumbprint
    if (Test-CertificateTrusted $thumb) {
        Write-Ok "本机已信任 Better Native APPs 证书（$thumb），无需管理员权限。"
    } else {
        Write-Info "本机尚未信任 Better Native APPs 证书（指纹 $thumb）。"
        Write-Info '接下来将弹出 Windows UAC 确认框，请点击「是」将公钥证书加入「本地计算机\受信任的人」；点击「否」将中止安装。'
        $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $argList = @(
            '-NoProfile', '-ExecutionPolicy', 'Bypass',
            '-File', ('"' + $trustHelper + '"'),
            '-CertPath', ('"' + $cerPath + '"'),
            '-ExpectedSha256', ([string]$meta.certificate.sha256),
            '-ExpectedThumbprint', $thumb,
            '-ExpectedSubject', ('"' + [string]$meta.certificate.subject + '"')
        )
        $proc = Start-Process -FilePath $psExe -ArgumentList $argList -Verb RunAs -Wait -PassThru
        if ($proc.ExitCode -ne 0 -and $proc.ExitCode -ne 10) {
            Write-Fail "证书信任步骤未完成（退出码 $($proc.ExitCode)），已取消安装。"
            exit 1
        }
        if (-not (Test-CertificateTrusted $thumb)) {
            Write-Fail '证书导入后未能验证信任状态，已中止安装。'
            exit 1
        }
        Write-Ok '已信任 Better Native APPs 发行商证书。'
    }

    Write-Step '步骤 3/4：部署应用与离线框架依赖'
    Get-Process ZhihuFluent -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 300

    # 如果之前安装过不同发布者签名的旧测试包（PackageFullName 冲突但 Publisher 不同），先提醒并移除旧测试包以避免 0x80073CF3 冲突。
    $existing = @(Get-AppxPackage -Name ([string]$meta.package.name) -ErrorAction SilentlyContinue)
    foreach ($old in $existing) {
        if ($old.Publisher -cne ([string]$meta.package.publisher)) {
            Write-Warn "检测到不同发布者签名的旧测试包（$($old.PackageFullName)），正在卸载以切换到正式版..."
            Remove-AppxPackage -Package $old.PackageFullName -ErrorAction Stop
        }
    }

    if ($neededDeps.Count -gt 0) {
        Add-AppxPackage -Path $pkgPath -DependencyPath $neededDeps.ToArray() -ForceApplicationShutdown -ErrorAction Stop
    } else {
        Add-AppxPackage -Path $pkgPath -ForceApplicationShutdown -ErrorAction Stop
    }

    Write-Step '步骤 4/4：验证安装结果'
    $installed = Get-AppxPackage -Name ([string]$meta.package.name) | Select-Object -First 1
    if (-not $installed) {
        Write-Fail '安装后未检测到 ZhihuFluent 包。'
        exit 1
    }
    Write-Ok "安装完成：$($installed.PackageFullName)"
    Write-Info '现在可在 Windows「开始」菜单搜索 ZhihuFluent 启动；Windows 11 已启用原生 App Installer 自动更新。'
    exit 0
} catch {
    Write-Fail $_.Exception.Message
    exit 1
}
