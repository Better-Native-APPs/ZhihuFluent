[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Path,
    [Parameter(Mandatory)] [string]$Version
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $Path)) {
    return ''
}

$lines = Get-Content -LiteralPath $Path -Encoding UTF8
$headerPattern = '^##\s+\[' + [regex]::Escape($Version) + '\](\s|$)'
$collecting = $false
$body = New-Object System.Collections.Generic.List[string]

foreach ($line in $lines) {
    if (-not $collecting) {
        if ($line -match $headerPattern) {
            $collecting = $true
        }
        continue
    }
    if ($line -match '^##\s+') {
        break
    }
    $body.Add($line)
}

return ($body -join "`n").Trim()
