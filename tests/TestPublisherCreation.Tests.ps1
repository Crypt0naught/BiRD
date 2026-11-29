$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
. (Join-Path $repository 'PublisherTrust.ps1')
$temporary = Join-Path ([IO.Path]::GetTempPath()) ('bird-publisher-creation-test-' + [guid]::NewGuid().ToString('N'))
if (![IO.Path]::GetFullPath($temporary).StartsWith([IO.Path]::GetFullPath([IO.Path]::GetTempPath()), [StringComparison]::OrdinalIgnoreCase) -or
    [IO.Path]::GetFileName($temporary) -notmatch '^bird-publisher-creation-test-[a-f0-9]{32}$') { throw 'Invalid disposable test directory.' }
$null = New-Item -ItemType Directory -Path $temporary
$passed = 0
function Check([bool]$Condition, [string]$Label) { if (!$Condition) { throw $Label }; $script:passed++; Write-Output "PASS $Label" }
function Reject([scriptblock]$Action, [string]$Label) {
    $rejected = $false
    try { & $Action | Out-Null } catch { $rejected = $true }
    Check $rejected $Label
}
function Snapshot-Stores {
    @(foreach ($scope in @('CurrentUser','LocalMachine')) {
        foreach ($store in @('My','Root','TrustedPublisher')) {
            Get-ChildItem -LiteralPath "Cert:\$scope\$store" | ForEach-Object { "$scope/$store/$($_.Thumbprint)" }
        }
    }) | Sort-Object
}
try {
    $before = @(Snapshot-Stores)
    $preview = Join-Path $temporary 'preview'
    $plan = @(& (Join-Path $repository 'New-BRDTestPublisher.ps1') -OutputDirectory $preview)
    Check (!(Test-Path -LiteralPath $preview) -and $plan[0].PrivateKeyStore -eq 'Cert:\CurrentUser\My') 'default creation preview leaves no output and selects interactive CurrentUser scope'
    $plan = @(& (Join-Path $repository 'New-BRDTestPublisher.ps1') -OutputDirectory $preview -StoreLocation LocalMachine -Create -WhatIf)
    Check (!(Test-Path -LiteralPath $preview) -and $plan[0].PrivateKeyStore -eq 'Cert:\LocalMachine\My') 'machine-scope WhatIf requires no key creation, enrollment or elevation'
    Reject { & (Join-Path $repository 'New-BRDTestPublisher.ps1') -OutputDirectory $temporary } 'existing output bundle is never overwritten'
    Reject { & (Join-Path $repository 'New-BRDTestPublisher.ps1') -OutputDirectory $preview -PublisherValidityDays 365 -RootValidityDays 180 } 'publisher validity must fit strictly within CA validity'
    Reject { & (Join-Path $repository 'New-BRDTestPublisher.ps1') -OutputDirectory $preview -PublisherSubject 'CN=Same' -RootSubject 'CN=Same' } 'CA and publisher identities must differ'
    Reject { & (Join-Path $repository 'New-BRDTestPublisher.ps1') -OutputDirectory $preview -PublisherSubject "CN=BiRD`nInvalid" } 'control characters in identity are rejected'
    foreach ($scope in @('CurrentUser','LocalMachine')) {
        $acl = Get-BRDSigningKeySecurity $scope
        $raw = [Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(), 0)
        Assert-BRDSigningKeySecurity $raw $scope
        Check ($raw.DiscretionaryAcl.Count -eq 2) "$scope private-key ACL has exactly the owner and SYSTEM, without inheritance"
        $wide = [Security.AccessControl.FileSecurity]::new()
        $wide.SetSecurityDescriptorBinaryForm($acl.GetSecurityDescriptorBinaryForm())
        $wide.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new('S-1-1-0'), 'Read', 'Allow'))
        $bad = [Security.AccessControl.RawSecurityDescriptor]::new($wide.GetSecurityDescriptorBinaryForm(), 0)
        Reject { Assert-BRDSigningKeySecurity $bad $scope } "$scope key ACL rejects Everyone read access"
    }

    # Public-only fixture certificates exercise issuance/export flow without
    # calling Windows provisioning. The test adapter explicitly substitutes
    # private-key validation; production's private-key checks remain mandatory.
    Add-Type -TypeDefinition @'
using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
public static class BirdCreationPublicFixtures {
    static CertificateRequest Request(RSA key, string subject, bool ca) {
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, ca, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(ca ? X509KeyUsageFlags.KeyCertSign : X509KeyUsageFlags.DigitalSignature, true));
        var eku = new OidCollection(); eku.Add(new Oid("1.3.6.1.5.5.7.3.3"));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, true)); return request;
    }
    public static byte[][] Create() {
        using (var rootKey = RSA.Create(3072)) using (var publisherKey = RSA.Create(3072)) {
            var before = DateTimeOffset.UtcNow.AddMinutes(-5); var after = before.AddDays(2);
            using (var root = Request(rootKey, "CN=BiRD Private Testing Code Signing CA", true).CreateSelfSigned(before, after))
            using (var publisher = Request(publisherKey, "CN=BiRD Private Testing Publisher", false).Create(root, before, after, new byte[] {1}))
                return new[] { root.RawData, publisher.RawData };
        }
    }
}
'@
    $fixtures = [BirdCreationPublicFixtures]::Create()
    $publicOnly = [Security.Cryptography.X509Certificates.X509Certificate2]::new($fixtures[1])
    Reject { Assert-BRDProtectedSigningKey $publicOnly } 'real protected-key validator rejects a public-only certificate'
    $publicOnly.Dispose()
    $global:__BRDPublisherCreationFixture = @{ Bytes = $fixtures; Requests = [Collections.Generic.List[object]]::new(); FailOn = 0 }
    function New-SelfSignedCertificate {
        [CmdletBinding()]
        param($Type,$CertStoreLocation,$Provider,$KeyAlgorithm,$KeyLength,$HashAlgorithm,$KeyExportPolicy,$KeyUsageProperty,$NotBefore,
            $SecurityDescriptor,$Subject,$FriendlyName,$KeyUsage,$NotAfter,$Extension,$Signer)
        $fixture = $global:__BRDPublisherCreationFixture
        $request = @{} + $PSBoundParameters
        $request['SignerSubject'] = if ($Signer) { $Signer.Subject } else { $null }
        $fixture.Requests.Add($request)
        if ($fixture.FailOn -eq $fixture.Requests.Count) { throw 'Injected test issuance failure.' }
        return [Security.Cryptography.X509Certificates.X509Certificate2]::new($fixture.Bytes[$fixture.Requests.Count - 1])
    }
    $adapter = Join-Path $temporary 'adapter'
    $null = New-Item -ItemType Directory -Path $adapter
    Copy-Item -LiteralPath (Join-Path $repository 'New-BRDTestPublisher.ps1') -Destination $adapter
    $helperPath = (Join-Path $repository 'PublisherTrust.ps1').Replace("'", "''")
    [IO.File]::WriteAllText((Join-Path $adapter 'PublisherTrust.ps1'), @"
. '$helperPath'
function Assert-BRDProtectedSigningKey(`$Certificate, `$StoreLocation) {
    # Test adapter: fixtures are public-only and never written into a store.
    if (`$Certificate.HasPrivateKey) { throw 'Unexpected private key in a public test fixture.' }
}
"@)
    $bundle = Join-Path $temporary 'public-bundle'
    & (Join-Path $adapter 'New-BRDTestPublisher.ps1') -OutputDirectory $bundle -Create -Confirm:$false | Out-Null
    $requests = $global:__BRDPublisherCreationFixture.Requests
    Check ($requests.Count -eq 2) 'creation requests exactly one CA and one distinct publisher'
    foreach ($request in $requests) {
        Check ($request.CertStoreLocation -eq 'Cert:\CurrentUser\My' -and $request.KeyExportPolicy -eq 'NonExportable' -and
            $request.KeyUsageProperty -eq 'Sign' -and $request.KeyLength -eq 3072 -and $request.HashAlgorithm -eq 'SHA256' -and
            $request.Provider -eq 'Microsoft Software Key Storage Provider') 'issuance enforces protected non-exportable RSA3072/SHA256 signing keys in My'
        $descriptor = [Security.AccessControl.RawSecurityDescriptor]::new($request.SecurityDescriptor.GetSecurityDescriptorBinaryForm(), 0)
        Assert-BRDSigningKeySecurity $descriptor
    }
    $rootBasic = @($requests[0].Extension | Where-Object { $_.Oid.Value -eq '2.5.29.19' })[0]
    $leafBasic = @($requests[1].Extension | Where-Object { $_.Oid.Value -eq '2.5.29.19' })[0]
    Check ($rootBasic.CertificateAuthority -and $rootBasic.HasPathLengthConstraint -and $rootBasic.PathLengthConstraint -eq 0 -and
        !$leafBasic.CertificateAuthority -and $requests[1].SignerSubject -eq 'CN=BiRD Private Testing Code Signing CA') 'CA cannot issue subordinate CAs; leaf is signed by the separate constrained CA'
    $manifest = Get-Content -LiteralPath (Join-Path $bundle 'BiRD-TestPublisher.json') -Raw | ConvertFrom-Json
    Check (!$manifest.TrustInstalled -and @(Get-ChildItem -LiteralPath $bundle).Count -eq 3) 'bundle contains exactly two public certificates and pin manifest, with no trust installation'
    foreach ($entry in @($manifest.Root,$manifest.Publisher)) {
        $certificate = Read-BRDPublicCertificate (Join-Path $bundle $entry.File) $entry.Sha256
        Check (!$certificate.HasPrivateKey -and $certificate.Thumbprint -eq $entry.Thumbprint) 'exported certificate pins and store thumbprints identify public DER only'
        $certificate.Dispose()
    }
    $global:__BRDPublisherCreationFixture.Requests.Clear()
    $machineOutput = Join-Path $temporary 'machine-public-bundle'
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        & (Join-Path $adapter 'New-BRDTestPublisher.ps1') -OutputDirectory $machineOutput -StoreLocation LocalMachine -Create -Confirm:$false | Out-Null
        $machineRequests = $global:__BRDPublisherCreationFixture.Requests
        Check ($machineRequests.Count -eq 2 -and $machineRequests[0].CertStoreLocation -eq 'Cert:\LocalMachine\My' -and $machineRequests[1].CertStoreLocation -eq 'Cert:\LocalMachine\My') 'elevated machine workflow targets only the machine My store'
        foreach ($request in $machineRequests) {
            Assert-BRDSigningKeySecurity ([Security.AccessControl.RawSecurityDescriptor]::new($request.SecurityDescriptor.GetSecurityDescriptorBinaryForm(), 0)) 'LocalMachine'
        }
        $machineManifest = Get-Content -LiteralPath (Join-Path $machineOutput 'BiRD-TestPublisher.json') -Raw | ConvertFrom-Json
        Check ($machineManifest.SigningStore -eq 'Cert:\LocalMachine\My' -and !$machineManifest.TrustInstalled) 'machine public manifest records signing scope without installing trust'
    }
    else {
        Reject { & (Join-Path $adapter 'New-BRDTestPublisher.ps1') -OutputDirectory $machineOutput -StoreLocation LocalMachine -Create -Confirm:$false } 'non-elevated machine provisioning is rejected'
        Check ($global:__BRDPublisherCreationFixture.Requests.Count -eq 0 -and !(Test-Path -LiteralPath $machineOutput)) 'machine elevation gate runs before any certificate issuance or output'
    }
    $global:__BRDPublisherCreationFixture.Requests.Clear()
    $global:__BRDPublisherCreationFixture.FailOn = 2
    $failedOutput = Join-Path $temporary 'failed-bundle'
    Reject { & (Join-Path $adapter 'New-BRDTestPublisher.ps1') -OutputDirectory $failedOutput -Create -Confirm:$false } 'second-certificate issuance failure is reported'
    Check (!(Test-Path -LiteralPath $failedOutput)) 'issuance failure exposes no incomplete public bundle'
    $after = @(Snapshot-Stores)
    Check (!(Compare-Object $before $after)) 'all creation workflow tests leave both user and machine certificate/trust stores unchanged'
    Write-Output "PASS $passed test-publisher creation checks; Windows provisioning was never called"
}
finally {
    Remove-Item Function:\New-SelfSignedCertificate -ErrorAction SilentlyContinue
    Remove-Variable __BRDPublisherCreationFixture -Scope Global -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $temporary -Recurse -Force
}
