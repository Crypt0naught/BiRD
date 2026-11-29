param([string]$DotnetPath, [string]$RestoreConfigFile)
$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
. (Join-Path $repository 'PublisherTrust.ps1')
if (!$DotnetPath) { $DotnetPath = (Get-Command dotnet -ErrorAction Stop).Source }
$temporary = Join-Path ([IO.Path]::GetTempPath()) ('bird-publisher-test-' + [guid]::NewGuid().ToString('N'))
if (![IO.Path]::GetFullPath($temporary).StartsWith([IO.Path]::GetFullPath([IO.Path]::GetTempPath()), [StringComparison]::OrdinalIgnoreCase) -or
    [IO.Path]::GetFileName($temporary) -notmatch '^bird-publisher-test-[a-f0-9]{32}$') { throw 'Invalid disposable test directory.' }
$null = New-Item -ItemType Directory -Path $temporary
$passed = 0
function Check-Rejected([scriptblock]$Action, [string]$Label) {
    $rejected = $false
    try { & $Action | Out-Null } catch { $rejected = $true }
    if (!$rejected) { throw "Expected rejection: $Label" }
    $script:passed++; Write-Output "PASS $Label"
}
try {
    # CertificateRequest creates disposable in-memory test keys. Nothing is
    # persisted to a Windows certificate/key store, and no private key is exported.
    Add-Type -TypeDefinition @'
using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
public static class BirdPublisherTestCertificates {
    static CertificateRequest Request(RSA key, string subject, bool ca, bool codeSigning) {
        var r = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        r.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, ca, 0, true));
        r.CertificateExtensions.Add(new X509KeyUsageExtension(ca ? X509KeyUsageFlags.KeyCertSign : X509KeyUsageFlags.DigitalSignature, true));
        var oids = new OidCollection(); oids.Add(new Oid(codeSigning ? "1.3.6.1.5.5.7.3.3" : "1.3.6.1.5.5.7.3.1"));
        r.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(oids, true));
        return r;
    }
    public static byte[][] Create() {
        using (var rootKey = RSA.Create(2048)) using (var leafKey = RSA.Create(2048)) {
            var before = DateTimeOffset.UtcNow.AddMinutes(-5); var after = before.AddDays(2);
            using (var root = Request(rootKey, "CN=BiRD disposable test CA", true, true).CreateSelfSigned(before, after))
            using (var leaf = Request(leafKey, "CN=BiRD disposable test publisher", false, true).Create(root, before, after, new byte[] {1}))
            using (var tls = Request(leafKey, "CN=BiRD invalid TLS publisher", false, false).Create(root, before, after, new byte[] {2}))
            using (var self = Request(leafKey, "CN=BiRD invalid self-signed publisher", false, true).CreateSelfSigned(before, after))
            using (var badRoot = Request(rootKey, "CN=BiRD invalid TLS CA", true, false).CreateSelfSigned(before, after))
                return new[] {root.RawData, leaf.RawData, tls.RawData, self.RawData, badRoot.RawData};
        }
    }
}
'@
    $bytes = [BirdPublisherTestCertificates]::Create()
    $names = @('root', 'publisher', 'tls', 'self', 'bad-root')
    $certificates = @()
    for ($i = 0; $i -lt $bytes.Length; $i++) {
        [IO.File]::WriteAllBytes((Join-Path $temporary ($names[$i] + '.cer')), $bytes[$i])
        $certificates += [Security.Cryptography.X509Certificates.X509Certificate2]::new($bytes[$i])
    }
    $root = $certificates[0]; $publisher = $certificates[1]
    Assert-BRDCodeSigningCertificate $root -TestRoot
    Assert-BRDCodeSigningCertificate $publisher
    Assert-BRDPublisherChain $publisher $root
    $passed++; Write-Output 'PASS pinned code-signing-only test CA and publisher validate without enrollment'
    Check-Rejected { Read-BRDPublicCertificate (Join-Path $temporary 'publisher.cer') ('0' * 64) } 'incorrect public certificate pin'
    # Even a public-only PFX is forbidden by the enrollment format contract.
    [IO.File]::WriteAllBytes((Join-Path $temporary 'public-only.pfx'), $publisher.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx))
    Check-Rejected { Read-BRDPublicCertificate (Join-Path $temporary 'public-only.pfx') (Get-BRDCertificateSha256 $publisher) } 'PFX input even when it contains no private key'
    Check-Rejected { Assert-BRDCodeSigningCertificate $certificates[2] } 'TLS certificate as code publisher'
    Check-Rejected { Assert-BRDCodeSigningCertificate $certificates[3] } 'self-signed leaf as publisher'
    Check-Rejected { Assert-BRDCodeSigningCertificate $publisher -TestRoot } 'publisher leaf in root store'
    Check-Rejected { Assert-BRDCodeSigningCertificate $certificates[4] -TestRoot } 'test CA without code-signing-only EKU'
    Check-Rejected { Assert-BRDPublisherChain $publisher $certificates[4] } 'different root than pinned chain'
    Check-Rejected { & (Join-Path $repository 'Install-BRDTestPublisher.ps1') -CertificatePath (Join-Path $temporary 'publisher.cer') -CertificateSha256 (Get-BRDCertificateSha256 $publisher) -TestRootCertificatePath (Join-Path $temporary 'root.cer') } 'test root missing explicit opt-in and root pin'
    $enrollment = @{
        CertificatePath = Join-Path $temporary 'publisher.cer'; CertificateSha256 = Get-BRDCertificateSha256 $publisher
        TestRootCertificatePath = Join-Path $temporary 'root.cer'; TestRootSha256 = Get-BRDCertificateSha256 $root; TrustTestRoot = $true
    }
    $before = @(Get-ChildItem Cert:\CurrentUser\Root,Cert:\CurrentUser\TrustedPublisher | ForEach-Object { $_.Thumbprint } | Sort-Object)
    & (Join-Path $repository 'Install-BRDTestPublisher.ps1') @enrollment | Out-Null
    & (Join-Path $repository 'Install-BRDTestPublisher.ps1') @enrollment -Install -WhatIf | Out-Null
    $after = @(Get-ChildItem Cert:\CurrentUser\Root,Cert:\CurrentUser\TrustedPublisher | ForEach-Object { $_.Thumbprint } | Sort-Object)
    if (Compare-Object $before $after) { throw 'Validation or WhatIf changed workstation trust.' }
    $passed++; Write-Output 'PASS validation-only and WhatIf enrollment leave Windows trust unchanged'

    $sources = @('ExecutableOverlay', 'DeploymentEnvelope', 'PublicHostBootstrap', 'DownloadBootstrap') | ForEach-Object {
        '<Compile Include="' + [Security.SecurityElement]::Escape((Join-Path $repository "src/BetterRemoteDesktop/$_.cs")) + '" />'
    }
    [IO.File]::WriteAllText((Join-Path $temporary 'OverlayTests.csproj'), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup>' + ($sources -join '') + '</ItemGroup></Project>')
    @'
using System.Buffers.Binary;
using System.Text.Json;
using BetterRemoteDesktop;
namespace BetterRemoteDesktop { public static class Wire { public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }; } }
class Test {
    static int passed;
    static void Check(bool ok, string label) { if (!ok) throw new Exception(label); passed++; }
    static void Reject(Action action) { try { action(); } catch (InvalidDataException) { passed++; return; } throw new Exception("Expected rejection"); }
    static MemoryStream Image(bool pe64, int extra) {
        var file = new MemoryStream(); file.SetLength(512 + extra);
        file.Position = 0; file.Write("MZ"u8); file.Position = 60; file.Write(BitConverter.GetBytes(64));
        file.Position = 64; file.Write("PE\0\0"u8); file.Position = 84; file.Write(BitConverter.GetBytes((ushort)240));
        file.Position = 88; file.Write(BitConverter.GetBytes((ushort)(pe64 ? 0x20b : 0x10b)));
        file.Position = 88 + (pe64 ? 108 : 92); file.Write(BitConverter.GetBytes(16)); file.Position = file.Length; return file;
    }
    static void AddCertificateTable(MemoryStream file, bool pe64) {
        while ((file.Length & 7) != 0) file.WriteByte(0);
        int offset = (int)file.Length;
        file.Write(BitConverter.GetBytes(16)); file.Write(BitConverter.GetBytes((ushort)0x200)); file.Write(BitConverter.GetBytes((ushort)2)); file.Write(new byte[8]);
        file.Position = 88 + (pe64 ? 112 : 96) + 32;
        file.Write(BitConverter.GetBytes(offset)); file.Write(BitConverter.GetBytes(16)); file.Position = file.Length;
    }
    static void Main() {
        var config = new PublicHostBootstrap(1, "wss://nest.example.invalid/relay");
        foreach (bool pe64 in new[] {false, true}) for (int padding = 0; padding < 8; padding++) {
            using var host = Image(pe64, padding); config.Append(host); AddCertificateTable(host, pe64);
            Check(PublicHostBootstrap.Read(host) == config, "signed public host metadata survives certificate-table alignment");
            Check(DeploymentEnvelope.Read(host) == null, "public metadata remains distinct from private ticket");
            Reject(() => config.Append(host)); Reject(() => DeploymentEnvelope.Append(host, "ticket"u8));
            using var ticket = Image(pe64, padding); DeploymentEnvelope.Append(ticket, "ticket"u8); AddCertificateTable(ticket, pe64);
            Check(DeploymentEnvelope.Read(ticket)!.AsSpan().SequenceEqual("ticket"u8), "signed private ticket remains readable");
            using var download = Image(pe64, padding); var launcher = new DownloadBootstrap("https://nest.example.invalid/", "host");
            launcher.Append(download); AddCertificateTable(download, pe64);
            var path = Path.GetTempFileName();
            try { File.WriteAllBytes(path, download.ToArray()); Check(DownloadBootstrap.Read(path) == launcher, "signed downloader retains configuration"); }
            finally { File.Delete(path); }
            Reject(() => launcher.Append(download));
            download.Position = download.Length; download.WriteByte(1); Reject(() => ExecutableOverlay.ContentLength(download));
        }
        using var unsigned = Image(true, 0); config.Append(unsigned); Check(PublicHostBootstrap.Read(unsigned) == config, "unsigned footer compatibility");
        using var invalid = Image(true, 0); invalid.Position = 88 + 112 + 32; invalid.Write(BitConverter.GetBytes(128)); invalid.Write(BitConverter.GetBytes(8)); Reject(() => ExecutableOverlay.ContentLength(invalid));
        Console.WriteLine($"PASS {passed} executable-overlay checks (PE32/PE32+, every signing alignment, signed-footer reads, post-sign mutation rejection)");
    }
}
'@ | Set-Content -LiteralPath (Join-Path $temporary 'Program.cs')
    $properties = @('-p:NuGetAudit=false')
    if ($RestoreConfigFile) { $properties += "-p:RestoreConfigFile=$RestoreConfigFile" }
    & $DotnetPath run --project (Join-Path $temporary 'OverlayTests.csproj') @properties
    if ($LASTEXITCODE) { throw 'Signed executable overlay checks failed.' }
    Write-Output "PASS $passed certificate enrollment checks; no persistent certificate/private-key changes"
}
finally { Remove-Item -LiteralPath $temporary -Recurse -Force }
