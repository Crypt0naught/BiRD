[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [string]$PublisherSubject = 'CN=BiRD Private Testing Publisher',
    [string]$RootSubject = 'CN=BiRD Private Testing Code Signing CA',
    [ValidateRange(1, 365)][int]$PublisherValidityDays = 180,
    [ValidateRange(2, 730)][int]$RootValidityDays = 365,
    [ValidateSet('CurrentUser', 'LocalMachine')][string]$StoreLocation = 'CurrentUser',
    [switch]$Create
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PublisherTrust.ps1')

if ($PublisherValidityDays -ge $RootValidityDays) { throw 'The testing publisher must expire before its testing CA.' }
foreach ($subject in @($PublisherSubject, $RootSubject)) {
    if ([string]::IsNullOrWhiteSpace($subject) -or $subject.Length -gt 512 -or $subject -match '[\x00-\x1f\x7f]') { throw 'Supply a valid explicit certificate subject.' }
    $null = [Security.Cryptography.X509Certificates.X500DistinguishedName]::new($subject)
}
if ($PublisherSubject -eq $RootSubject) { throw 'The CA and publisher must have different subjects.' }
if (![IO.Path]::IsPathRooted($OutputDirectory)) { throw 'Supply an absolute local output directory.' }
$output = [IO.Path]::GetFullPath($OutputDirectory)
if ($output.StartsWith('\\') -or ![IO.Path]::IsPathRooted($output)) { throw 'Choose a new local output directory for the public certificate bundle.' }
if (Test-Path -LiteralPath $output) { throw 'Choose a new output directory; an existing bundle must never be overwritten.' }
$parentDirectory = Split-Path $output -Parent
if (!(Test-Path -LiteralPath $parentDirectory -PathType Container)) { throw 'The output directory parent must already exist.' }
$signingStore = "Cert:\$StoreLocation\My"
foreach ($existing in @(Get-ChildItem -LiteralPath $signingStore)) {
    if ($existing.Subject -in @($PublisherSubject, $RootSubject)) { throw 'A certificate with this identity already exists. Reuse its protected signing key; do not create a new testing identity for each release.' }
}
$now = Get-Date
$rootExpires = $now.AddDays($RootValidityDays)
$publisherExpires = $now.AddDays($PublisherValidityDays)
[pscustomobject]@{
    Mode = if ($Create) { 'Creation requested' } else { 'Preview only' }
    PublisherSubject = $PublisherSubject; RootSubject = $RootSubject
    PrivateKeyStore = $signingStore; Provider = 'Microsoft Software Key Storage Provider'
    KeyAlgorithm = 'RSA 3072 / SHA256'; KeyPolicy = 'Signing only; non-exportable'
    PrivateKeyAccess = if ($StoreLocation -eq 'LocalMachine') { 'SYSTEM and Administrators only; requires elevation' } else { 'Current Windows user and SYSTEM only; interactive publisher' }
    RootConstraints = 'Code-signing EKU only; CA=true; path length zero'
    PublisherConstraints = 'Code-signing EKU only; CA=false; digital signature'
    PublisherExpires = $publisherExpires; RootExpires = $rootExpires
    PublicOutputDirectory = $output; TrustInstallation = 'None'
}
if (!$Create) { Write-Output 'Preview only. No keys, certificates, output directory or trust entries created. Use -Create -WhatIf to preview the explicit creation request.'; return }
if (!$PSCmdlet.ShouldProcess($signingStore + ' and ' + $output, 'Create a private BiRD testing CA and publisher with non-exportable signing keys; export public certificates and pins only')) { return }
if ($StoreLocation -eq 'LocalMachine') {
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Machine signing-key provisioning requires an elevated PowerShell window.' }
}

# Deliberately no Root/TrustedPublisher import, PFX/password export,
# exportable key fallback, signing operation, or generic-purpose CA creation.
$created = @()
$outputCreated = $false
$completed = $false
try {
    $common = @{
        Type = 'Custom'; CertStoreLocation = $signingStore
        Provider = 'Microsoft Software Key Storage Provider'; KeyAlgorithm = 'RSA'; KeyLength = 3072
        HashAlgorithm = 'SHA256'; KeyExportPolicy = 'NonExportable'; KeyUsageProperty = 'Sign'
        NotBefore = $now.AddMinutes(-5)
        SecurityDescriptor = Get-BRDSigningKeySecurity $StoreLocation
    }
    $codeSigning = [Security.Cryptography.OidCollection]::new()
    $null = $codeSigning.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.3'))
    $eku = [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($codeSigning, $true)
    $root = New-SelfSignedCertificate @common -Subject $RootSubject -FriendlyName 'BiRD private testing CA (code signing only)' `
        -KeyUsage CertSign,CRLSign -NotAfter $rootExpires `
        -Extension @([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($true, $true, 0, $true), $eku)
    $created += $root
    Assert-BRDCodeSigningCertificate $root -TestRoot
    Assert-BRDProtectedSigningKey $root $StoreLocation
    $publisher = New-SelfSignedCertificate @common -Subject $PublisherSubject -FriendlyName 'BiRD private testing publisher' `
        -Signer $root -KeyUsage DigitalSignature -NotAfter $publisherExpires `
        -Extension @([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($false, $false, 0, $true), $eku)
    $created += $publisher
    Assert-BRDCodeSigningCertificate $publisher
    Assert-BRDProtectedSigningKey $publisher $StoreLocation
    Assert-BRDPublisherChain $publisher $root

    $null = New-Item -ItemType Directory -Path $output -ErrorAction Stop
    $outputCreated = $true
    $rootFile = Join-Path $output 'BiRD-TestRoot.cer'
    $publisherFile = Join-Path $output 'BiRD-TestPublisher.cer'
    [IO.File]::WriteAllBytes($rootFile, $root.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
    [IO.File]::WriteAllBytes($publisherFile, $publisher.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
    $manifest = [ordered]@{
        Format = 1; Purpose = 'BiRD private fleet testing only'; CreatedUtc = [DateTime]::UtcNow.ToString('o')
        SigningStore = $signingStore; KeyExportPolicy = 'NonExportable'; TrustInstalled = $false
        Root = [ordered]@{ File = 'BiRD-TestRoot.cer'; Subject = $root.Subject; Sha256 = Get-BRDCertificateSha256 $root; Thumbprint = $root.Thumbprint; ExpiresUtc = $root.NotAfter.ToUniversalTime().ToString('o') }
        Publisher = [ordered]@{ File = 'BiRD-TestPublisher.cer'; Subject = $publisher.Subject; Sha256 = Get-BRDCertificateSha256 $publisher; Thumbprint = $publisher.Thumbprint; ExpiresUtc = $publisher.NotAfter.ToUniversalTime().ToString('o') }
    }
    $manifestPath = Join-Path $output 'BiRD-TestPublisher.json'
    [IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
    # Verify the exported public files through the same recipient-side pin and
    # constraint checks before reporting a usable bundle.
    $publicRoot = Read-BRDPublicCertificate $rootFile $manifest.Root.Sha256
    $publicPublisher = Read-BRDPublicCertificate $publisherFile $manifest.Publisher.Sha256
    try { Assert-BRDCodeSigningCertificate $publicRoot -TestRoot; Assert-BRDCodeSigningCertificate $publicPublisher; Assert-BRDPublisherChain $publicPublisher $publicRoot }
    finally { if ($publicRoot) { $publicRoot.Dispose() }; if ($publicPublisher) { $publicPublisher.Dispose() } }
    $completed = $true
    [pscustomobject]$manifest
    Write-Output "Created a testing identity and public-only bundle: $manifestPath. No workstation trust was installed. Reuse this identity for later releases; enroll the reviewed public certificates separately."
}
finally {
    if (!$completed) {
        # Remove only keys created by this invocation. Never touch an existing
        # identity or a trust store. Failure is not a request to retain a new CA.
        foreach ($certificate in $created) {
            if ($certificate.Thumbprint -match '^[a-fA-F0-9]{40}$') {
                $certificatePath = $signingStore + '\' + $certificate.Thumbprint
                if (Test-Path -LiteralPath $certificatePath) { Remove-Item -LiteralPath $certificatePath -DeleteKey -Force }
            }
        }
        if ($outputCreated) {
            foreach ($name in @('BiRD-TestRoot.cer','BiRD-TestPublisher.cer','BiRD-TestPublisher.json')) {
                $file = Join-Path $output $name
                if (Test-Path -LiteralPath $file -PathType Leaf) { Remove-Item -LiteralPath $file -Force }
            }
            # Nonrecursive: unexpected files cannot be erased by cleanup.
            Remove-Item -LiteralPath $output -ErrorAction Continue
        }
    }
    foreach ($certificate in $created) { $certificate.Dispose() }
}
