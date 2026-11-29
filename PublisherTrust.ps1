# Shared certificate validation. No private-key imports, trust changes or signing.
Set-StrictMode -Version Latest

function Get-BRDCertificateSha256($Certificate) {
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { ([BitConverter]::ToString($algorithm.ComputeHash($Certificate.RawData))).Replace('-', '') }
    finally { $algorithm.Dispose() }
}

function Assert-BRDCertificatePin($Certificate, [string]$ExpectedSha256) {
    if ($ExpectedSha256 -notmatch '^[a-fA-F0-9]{64}$' -or (Get-BRDCertificateSha256 $Certificate) -ne $ExpectedSha256) {
        throw 'Certificate SHA-256 does not match the independently verified public certificate pin.'
    }
}

function Read-BRDPublicCertificate([string]$Path, [string]$ExpectedSha256) {
    $bytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Path).Path)
    if ([Security.Cryptography.X509Certificates.X509Certificate2]::GetCertContentType($bytes) -ne [Security.Cryptography.X509Certificates.X509ContentType]::Cert) {
        throw 'Supply one public DER .cer certificate, never a PFX, private key or certificate bundle.'
    }
    $certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($bytes)
    if ($certificate.HasPrivateKey) { throw 'Deployment certificates must contain public keys only.' }
    Assert-BRDCertificatePin $certificate $ExpectedSha256
    return $certificate
}

function Assert-BRDCodeSigningCertificate($Certificate, [switch]$TestRoot) {
    $now = Get-Date
    if ($now -lt $Certificate.NotBefore -or $now -gt $Certificate.NotAfter) { throw 'Certificate is not currently valid.' }
    $basic = @($Certificate.Extensions | Where-Object { $_.Oid.Value -eq '2.5.29.19' })
    $eku = @($Certificate.Extensions | Where-Object { $_.Oid.Value -eq '2.5.29.37' })
    $usage = @($Certificate.Extensions | Where-Object { $_.Oid.Value -eq '2.5.29.15' })
    if ($basic.Count -ne 1 -or $eku.Count -ne 1 -or $usage.Count -ne 1) { throw 'Explicit basic constraints, key usage and code-signing EKU are required.' }
    $oids = @($eku[0].EnhancedKeyUsages | ForEach-Object { $_.Value })
    if ($oids.Count -ne 1 -or $oids[0] -ne '1.3.6.1.5.5.7.3.3') { throw 'Only certificates restricted to the code-signing EKU are accepted.' }
    if ($TestRoot) {
        if (!$basic[0].CertificateAuthority -or !$basic[0].HasPathLengthConstraint -or $basic[0].PathLengthConstraint -ne 0 -or
            $Certificate.Subject -ne $Certificate.Issuer -or
            !($usage[0].KeyUsages -band [Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyCertSign)) {
            throw 'The optional test root must be a self-issued CA restricted to signing end-entity code-signing certificates (path length zero).'
        }
    }
    elseif ($basic[0].CertificateAuthority -or $Certificate.Subject -eq $Certificate.Issuer -or
        !($usage[0].KeyUsages -band [Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature) -or
        ($usage[0].KeyUsages -band [Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyCertSign)) {
        throw 'The publisher must be a CA-issued end-entity code-signing certificate, not a root CA or self-signed leaf.'
    }
}

function Assert-BRDPublisherChain($Certificate, $TestRoot) {
    $chain = [Security.Cryptography.X509Certificates.X509Chain]::new()
    try {
        $null = $chain.ChainPolicy.ApplicationPolicy.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.3'))
        $chain.ChainPolicy.UrlRetrievalTimeout = [TimeSpan]::FromSeconds(15)
        if ($TestRoot) {
            $null = $chain.ChainPolicy.ExtraStore.Add($TestRoot)
            $chain.ChainPolicy.VerificationFlags = [Security.Cryptography.X509Certificates.X509VerificationFlags]::AllowUnknownCertificateAuthority
            # Isolated test CA has no online revocation service. No public chain
            # validation is weakened by this explicit, pinned test-root path.
            $chain.ChainPolicy.RevocationMode = [Security.Cryptography.X509Certificates.X509RevocationMode]::NoCheck
            if ($chain.ChainPolicy.PSObject.Properties.Name -contains 'DisableCertificateDownloads') { $chain.ChainPolicy.DisableCertificateDownloads = $true }
        }
        if (!$chain.Build($Certificate)) { throw 'Publisher certificate chain validation failed.' }
        if ($TestRoot -and ($chain.ChainElements.Count -ne 2 -or
            (Get-BRDCertificateSha256 $chain.ChainElements[1].Certificate) -ne (Get-BRDCertificateSha256 $TestRoot))) {
            throw 'The publisher must chain directly to the exact pinned test root.'
        }
    }
    finally { $chain.Dispose() }
}

function Get-BRDSigningKeySecurity([ValidateSet('CurrentUser', 'LocalMachine')][string]$StoreLocation = 'CurrentUser') {
    $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $owner = if ($StoreLocation -eq 'LocalMachine') { [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544') } else { [Security.Principal.WindowsIdentity]::GetCurrent().User }
    $security = [Security.AccessControl.FileSecurity]::new()
    $security.SetOwner($owner)
    $security.SetAccessRuleProtection($true, $false)
    foreach ($sid in @($owner, $system)) {
        $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, [Security.AccessControl.FileSystemRights]::FullControl, [Security.AccessControl.AccessControlType]::Allow))
    }
    return $security
}

function Assert-BRDProtectedSigningKey($Certificate, [ValidateSet('CurrentUser', 'LocalMachine')][string]$StoreLocation = 'CurrentUser') {
    if (!$Certificate.HasPrivateKey) { throw 'A protected Windows publisher-side private key is required.' }
    $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($Certificate)
    try {
        if ($key -isnot [Security.Cryptography.RSACng] -or $key.KeySize -lt 3072 -or
            $key.Key.Provider.Provider -ne 'Microsoft Software Key Storage Provider' -or
            $key.Key.ExportPolicy -ne [Security.Cryptography.CngExportPolicies]::None -or
            $key.Key.KeyUsage -ne [Security.Cryptography.CngKeyUsages]::Signing -or $key.Key.IsMachineKey -ne ($StoreLocation -eq 'LocalMachine')) {
            throw 'The testing identity requires an RSA 3072+ signing-only CNG key with a non-exportable Software KSP policy in the selected Windows scope.'
        }
        # NCrypt's OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION is 5.
        # This retrieves only the public access-control descriptor, never key
        # material. The raw flags pass through CngKey to NCryptGetProperty.
        $property = $key.Key.GetProperty('Security Descr', [Security.Cryptography.CngPropertyOptions]5)
        $descriptor = [Security.AccessControl.RawSecurityDescriptor]::new($property.GetValue(), 0)
        Assert-BRDSigningKeySecurity $descriptor $StoreLocation
    }
    finally { if ($key) { $key.Dispose() } }
}

function Assert-BRDSigningKeySecurity($Descriptor, [ValidateSet('CurrentUser', 'LocalMachine')][string]$StoreLocation = 'CurrentUser') {
    $expected = Get-BRDSigningKeySecurity $StoreLocation
    $expectedDescriptor = [Security.AccessControl.RawSecurityDescriptor]::new($expected.GetSecurityDescriptorBinaryForm(), 0)
    $allowed = @($expectedDescriptor.DiscretionaryAcl | ForEach-Object { $_.SecurityIdentifier.Value })
    $seen = @()
    if (!$Descriptor.DiscretionaryAcl -or !($Descriptor.ControlFlags -band [Security.AccessControl.ControlFlags]::DiscretionaryAclProtected)) { throw 'The signing key must have an explicit protected access-control list.' }
    foreach ($ace in $Descriptor.DiscretionaryAcl) {
        if ($ace.AceType -ne [Security.AccessControl.AceType]::AccessAllowed -or $ace.SecurityIdentifier.Value -notin $allowed -or
            ($ace.AccessMask -band [int][Security.AccessControl.FileSystemRights]::FullControl) -ne [int][Security.AccessControl.FileSystemRights]::FullControl) {
            throw 'The private signing key ACL must grant full access only to the selected owner and SYSTEM.'
        }
        $seen += $ace.SecurityIdentifier.Value
    }
    if (@($allowed | Where-Object { $_ -notin $seen }).Count -ne 0 -or $Descriptor.Owner.Value -ne $expectedDescriptor.Owner.Value) {
        throw 'The private signing key owner or required SYSTEM/owner access is incorrect.'
    }
}
