[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory = $true)][string]$CertificatePath,
    [Parameter(Mandatory = $true)][string]$CertificateSha256,
    [ValidateSet('CurrentUser', 'LocalMachine')][string]$StoreLocation = 'CurrentUser',
    [string]$TestRootCertificatePath,
    [string]$TestRootSha256,
    [switch]$TrustTestRoot,
    [switch]$Install
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PublisherTrust.ps1')

if ($TrustTestRoot -ne (![string]::IsNullOrWhiteSpace($TestRootCertificatePath)) -or
    $TrustTestRoot -ne (![string]::IsNullOrWhiteSpace($TestRootSha256))) {
    throw 'To enroll a private testing CA, supply TrustTestRoot, TestRootCertificatePath and its independently verified TestRootSha256 together.'
}
$publisher = Read-BRDPublicCertificate $CertificatePath $CertificateSha256
Assert-BRDCodeSigningCertificate $publisher
$root = $null
if ($TrustTestRoot) {
    $root = Read-BRDPublicCertificate $TestRootCertificatePath $TestRootSha256
    Assert-BRDCodeSigningCertificate $root -TestRoot
}
Assert-BRDPublisherChain $publisher $root
if ($Install -and $StoreLocation -eq 'LocalMachine') {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Machine-wide trust requires an elevated PowerShell window.' }
}

$plan = @()
if ($root) { $plan += [pscustomobject]@{ Certificate = $root; Store = 'Root' } }
$plan += [pscustomobject]@{ Certificate = $publisher; Store = 'TrustedPublisher' }
foreach ($entry in $plan) {
    $pin = Get-BRDCertificateSha256 $entry.Certificate
    $target = "Cert:\$StoreLocation\$($entry.Store)"
    [pscustomobject]@{ Subject = $entry.Certificate.Subject; Sha256 = $pin; Store = $target; Requested = [bool]$Install }
    if (!$Install) { continue }
    if ($PSCmdlet.ShouldProcess("$target ($pin)", 'Add the pinned public BiRD testing certificate')) {
        $store = [Security.Cryptography.X509Certificates.X509Store]::new($entry.Store, $StoreLocation)
        try {
            $store.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
            $store.Add($entry.Certificate)
        }
        finally { $store.Close() }
    }
}
if (!$Install) { Write-Output 'Validation only. No trust changed. Use -Install to request enrollment, or -Install -WhatIf to preview it.' }
