[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$CertPath,
    [Parameter(Mandatory)] [string]$ExpectedSha256,
    [Parameter(Mandatory)] [string]$ExpectedThumbprint,
    [string]$ExpectedSubject = 'CN=Better Native APPs'
)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

# 提权证书助手：唯一写操作是把经过 SHA-256 与主题校验的 Better Native APPs 公钥证书导入 LocalMachine\TrustedPeople。
# 不写入 Root、不处理私钥、不修改系统策略。
$fullPath = [System.IO.Path]::GetFullPath($CertPath)
if (-not [System.IO.File]::Exists($fullPath)) {
    throw "证书文件不存在: $fullPath"
}

$bytes = [System.IO.File]::ReadAllBytes($fullPath)
$sha = [System.Security.Cryptography.SHA256]::Create()
try {
    $actualSha = ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant()
} finally {
    $sha.Dispose()
}
if ($actualSha -cne $ExpectedSha256.ToLowerInvariant()) {
    throw "证书 SHA-256 校验失败: 期望 $ExpectedSha256，实际 $actualSha"
}

$cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 (, $bytes)
try {
    if ($cert.HasPrivateKey) {
        throw '拒绝包含私钥的证书文件。'
    }
    if ($cert.Subject -cne $ExpectedSubject) {
        throw "证书主题不匹配: 期望 '$ExpectedSubject'，实际 '$($cert.Subject)'"
    }
    if ($cert.Thumbprint.ToUpperInvariant() -cne $ExpectedThumbprint.ToUpperInvariant()) {
        throw "证书指纹不匹配: 期望 $ExpectedThumbprint，实际 $($cert.Thumbprint)"
    }

    $store = New-Object System.Security.Cryptography.X509Certificates.X509Store('TrustedPeople', 'LocalMachine')
    try {
        $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
        foreach ($existing in $store.Certificates) {
            if ($existing.Thumbprint.ToUpperInvariant() -ceq $cert.Thumbprint.ToUpperInvariant()) {
                exit 10
            }
        }
        $store.Add($cert)
        exit 0
    } finally {
        $store.Close()
    }
} finally {
    $cert.Reset()
}
