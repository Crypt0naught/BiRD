[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Path,
    [Parameter(Mandatory = $true)][string]$CertificateThumbprint,
    [Parameter(Mandatory = $true)][string]$CertificateSha256,
    [Parameter(Mandatory = $true)][string]$SignToolPath,
    [Parameter(Mandatory = $true)][uri]$TimestampServer,
    [ValidateSet('CurrentUser', 'LocalMachine')][string]$StoreLocation = 'CurrentUser'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PublisherTrust.ps1')
if ($CertificateThumbprint -notmatch '^[a-fA-F0-9]{40}$') { throw 'Supply the exact signing-store certificate thumbprint.' }
if (!$TimestampServer.IsAbsoluteUri -or $TimestampServer.Scheme -notin @('https', 'http') -or $TimestampServer.UserInfo -or $TimestampServer.Fragment) {
    throw 'Supply the publisher-approved RFC 3161 timestamp server HTTP(S) URL.'
}
$artifact = (Resolve-Path -LiteralPath $Path).Path
$ext = [IO.Path]::GetExtension($artifact).ToLowerInvariant()
if ($ext -notin @('.exe', '.dll', '.ps1')) { throw 'Only a final Windows EXE, DLL, or PS1 script can be signed.' }
if ($ext -ne '.ps1') { $signTool = (Resolve-Path -LiteralPath $SignToolPath).Path }
$certificate = Get-Item -LiteralPath "Cert:\$StoreLocation\My\$CertificateThumbprint"
Assert-BRDCertificatePin $certificate $CertificateSha256
Assert-BRDCodeSigningCertificate $certificate
if (!$certificate.HasPrivateKey) { throw 'The protected publisher signing key must be available on the signing workstation.' }
if ((Get-AuthenticodeSignature -LiteralPath $artifact).Status -ne 'NotSigned') { throw 'Supply an unsigned final artifact; this tool does not replace existing signatures.' }

# Work beside the original; only a successfully signed and verified final file
# replaces it. No signing key or PFX is accepted as an argument or copied out.
$pending = Join-Path ([IO.Path]::GetDirectoryName($artifact)) (([IO.Path]::GetFileNameWithoutExtension($artifact)) + '.' + [guid]::NewGuid().ToString('N') + '.signing' + $ext)
try {
    Copy-Item -LiteralPath $artifact -Destination $pending
    if ($ext -eq '.ps1') {
        $psSig = Set-AuthenticodeSignature -FilePath $pending -Certificate $certificate -HashAlgorithm SHA256 -TimestampServer $TimestampServer.AbsoluteUri
        if ($psSig.Status -ne 'Valid') { throw "PowerShell Authenticode signing failed ($($psSig.StatusMessage))." }
    }
    else {
        $arguments = @('sign', '/fd', 'SHA256', '/sha1', $CertificateThumbprint, '/s', 'My', '/tr', $TimestampServer.AbsoluteUri, '/td', 'SHA256')
        if ($StoreLocation -eq 'LocalMachine') { $arguments += '/sm' }
        & $signTool @arguments $pending
        if ($LASTEXITCODE -ne 0) { throw 'Authenticode signing or RFC 3161 timestamping failed.' }
        & $signTool verify /pa /all /tw $pending
        if ($LASTEXITCODE -ne 0) { throw 'Windows Authenticode verification failed; the original artifact was preserved.' }
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $pending
    if ($signature.Status -ne 'Valid' -or !$signature.SignerCertificate -or !$signature.TimeStamperCertificate) { throw 'The final file must have a valid timestamped Windows publisher signature.' }
    Assert-BRDCertificatePin $signature.SignerCertificate $CertificateSha256
    Move-Item -LiteralPath $pending -Destination $artifact -Force
    Get-FileHash -LiteralPath $artifact -Algorithm SHA256
}
finally { if (Test-Path -LiteralPath $pending) { Remove-Item -LiteralPath $pending -Force } }
