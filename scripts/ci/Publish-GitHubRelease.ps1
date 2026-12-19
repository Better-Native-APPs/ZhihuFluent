[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Tag,
    [Parameter(Mandatory)] [string]$Title,
    [Parameter(Mandatory)] [string]$Version,
    [Parameter(Mandatory)] [string[]]$Assets,
    [string]$ManifestSha256,
    [switch]$Prerelease
)

$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$repo = $env:GITHUB_REPOSITORY
if (-not $repo) { throw 'GITHUB_REPOSITORY is not set.' }
foreach ($asset in $Assets) {
    if (-not (Test-Path -LiteralPath $asset -PathType Leaf)) {
        throw "Release asset not found: $asset"
    }
}

function Invoke-Gh([string[]]$GhArgs) {
    & gh @GhArgs
    if ($LASTEXITCODE) { throw "gh $($GhArgs -join ' ') failed ($LASTEXITCODE)" }
}

$changelogNotes = & (Join-Path $PSScriptRoot 'Get-ChangelogNotes.ps1') -Path (Join-Path $root 'CHANGELOG.md') -Version $Version
$zipName = Split-Path ($Assets | Where-Object { $_ -like '*.zip' } | Select-Object -First 1) -Leaf

$notesParts = @()
if ($Prerelease) {
    $notesParts += "> [!WARNING]`n> 这是由 ``main`` 分支自动构建的**预发布版**，可能不稳定。正式版请使用标记为 Latest 的 Release。"
}
if (-not [string]::IsNullOrWhiteSpace($changelogNotes)) {
    $notesParts += $changelogNotes
}

$installGuide = @"
## 安装与自动更新

### 首次安装（或离线安装 / 手动更新）
1. 下载 ``$zipName``，右键 →「全部解压」到一个普通文件夹（不要在压缩包内直接运行）。
2. 双击 **``安装 ZhihuFluent.cmd``**，按窗口中的中文提示操作。
   - 首次安装会弹出一次 UAC（管理员）确认，仅把 **Better Native APPs** 的公钥证书（``BetterNativeAPPs.cer``）加入「本地计算机\受信任的人」（不导入根证书颁发机构 `Root`）；
   - 信任该统一发行商证书后，后续安装与更新 `Better Native APPs` 发布的 MSIX 应用均无需再次信任；
   - 应用本身以当前普通用户身份安装，无需管理员权限。
3. 安装完成后，在「开始」菜单搜索 **ZhihuFluent** 启动。

### Windows 原生在线安装与自动更新
- **Windows 11 自动更新**：安装包内已嵌入 Windows 原生 **App Installer（``Update.appinstaller``）** 更新通道，且清单内声明了微软原签 ``Microsoft.WindowsAppRuntime.2`` 框架依赖。后续新正式版发布时，Windows 会在应用启动及系统后台自动检查签名并静默升级，无需再次下载离线 ZIP。
- **已信任证书的 Windows 11 用户（最轻量在线安装）**：直接下载本页附件中的 **``Update.appinstaller``**（不到 2 KB）双击即可在线安装。
- **Windows 10 / 离线环境**：请下载上面的离线压缩包 ``$zipName`` 解压后双击 ``安装 ZhihuFluent.cmd``。

> 若提示「已是最新版本」，说明当前已安装相同版本号（$Version）。
"@

$notesParts += $installGuide
$notes = ($notesParts | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) -join "`n`n"
if ($ManifestSha256) {
    $notes += "`n`n``release-artifacts.json`` SHA-256: ``$ManifestSha256``"
}

$notesFile = Join-Path $(if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }) 'zhihufluent-release-notes.md'
[IO.File]::WriteAllText($notesFile, $notes, (New-Object System.Text.UTF8Encoding($false)))

& gh release view $Tag --repo $repo --json tagName 1>$null 2>$null
if ($LASTEXITCODE -eq 0) {
    Write-Host "Release $Tag exists; updating assets and metadata."
    Invoke-Gh (@('release', 'upload', $Tag) + $Assets + @('--repo', $repo, '--clobber'))
    Invoke-Gh @('release', 'edit', $Tag, '--repo', $repo, '--title', $Title, '--notes-file', $notesFile, ('--prerelease=' + $Prerelease.IsPresent.ToString().ToLowerInvariant()))
} else {
    $createArgs = @('release', 'create', $Tag) + $Assets + @('--repo', $repo, '--title', $Title, '--notes-file', $notesFile)
    if ($Prerelease) {
        $createArgs += @('--target', $env:GITHUB_SHA, '--prerelease', '--latest=false')
    } else {
        $createArgs += @('--verify-tag', '--latest')
    }
    Invoke-Gh $createArgs
}

Write-Host "Published GitHub Release $Tag"
