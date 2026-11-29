#Requires -Version 5.1
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory)][string]$File,
    [Parameter(Mandatory)][ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$ExpectedSha256
)
$ErrorActionPreference = 'Stop'
$item = Get-Item -LiteralPath $File -Force
if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Choose one ordinary downloaded file, not a folder or link.'
}
function Assert-Checksum {
    if ((Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash -ine $ExpectedSha256) {
        throw 'The file does not match the independently verified release checksum. Nothing was unblocked.'
    }
}
Assert-Checksum
if ($PSCmdlet.ShouldProcess($item.FullName, 'Remove the downloaded-file mark from this verified file')) {
    Assert-Checksum
    Unblock-File -LiteralPath $item.FullName
    Write-Output 'Downloaded-file mark removed. The file was not launched and Windows security settings were not changed.'
}
# This removes Zone.Identifier only. It creates no Defender exclusion and does
# not override Smart App Control, organization policy or malware detections.
