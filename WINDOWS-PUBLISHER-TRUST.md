# Windows publisher trust for testing builds

BiRD's signed update feed authenticates releases inside BiRD. It is not a Windows
Authenticode publisher certificate. Do not convert the update public key into a
certificate or distribute its private key. The scripts below are opt-in tools;
the regular build does not yet produce Authenticode-signed packages.

## Choose a publisher identity

For broadly distributed builds, use a real code-signing certificate or managed
signing service with a Windows-trusted chain. Keep its signing key on the
publisher's protected signing workstation, hardware token or signing service.
The certificate subject is the publisher name Windows can display. Installing a
certificate does not add a signature to an unsigned EXE.

For a small, explicitly managed testing fleet, a private testing CA can be used.
This tooling requires a separate, non-CA publisher leaf with the code-signing EKU
and digital-signature key usage. The optional testing root must be a self-issued
CA, restricted to the code-signing EKU, with key-cert-sign usage and a zero path
length constraint (no intermediate CAs). The optional creation workflow below
provisions exactly that restricted testing identity after explicit opt-in.

Only public DER `.cer` files and independently verified SHA-256 certificate pins
belong on test workstations. Never deliver a PFX or any private key. A root trust
decision still trusts code signed by certificates that CA can issue; limit that
root to the intended test devices and remove it when testing ends.

## Optional: create a private testing publisher

`New-BRDTestPublisher.ps1` removes the need to acquire an external certificate for
this private testing fleet. It creates a separate test CA and publisher with RSA
3072/SHA-256, code-signing EKU only, and signing-only non-exportable Windows CNG
keys. It exports only two public DER certificates and a JSON pin manifest.
It never imports anything into Root or TrustedPublisher and never signs a build.

First review a concrete plan on the intended signing workstation:

```powershell
.\New-BRDTestPublisher.ps1 -OutputDirectory 'C:\BiRD-Publisher\Public-Test-Identity'
```

The parent folder must already exist; the output folder must be new. No files,
keys or certificates are created without `-Create`. Use `-Create -WhatIf` to
preview the creation request. Once reviewed, run the same command with `-Create`
and approve its one creation action. Do not rerun creation for each build: keep
using the manifest's publisher thumbprint and SHA-256 pin across test releases.
The script rejects existing subjects and output folders to avoid accidental
replacement. `-PublisherSubject` and `-RootSubject` can set owner-reviewed names;
the defaults clearly identify a private BiRD testing identity.

Choose the key scope **before creation**. These non-exportable keys cannot later
be migrated to another Windows account, publisher workstation or machine store:

| Scope | Intended use | Private-key access |
| --- | --- | --- |
| `-StoreLocation CurrentUser` (default) | Offline or interactive publisher running as that Windows account | That user and SYSTEM only |
| `-StoreLocation LocalMachine` | A controlled publisher machine with a future SYSTEM signing service | SYSTEM and Administrators only; creation and interactive signing require elevation |

For a planned SYSTEM publisher, preview the machine scope explicitly:

```powershell
.\New-BRDTestPublisher.ps1 -OutputDirectory 'C:\BiRD-Publisher\Public-Test-Identity' `
    -StoreLocation LocalMachine -Create -WhatIf
```

Then run without `-WhatIf` from an elevated publisher PowerShell window after
review. Both keys stay in the chosen `My` store. The Microsoft Software Key
Storage Provider handles them; the script sets a protected ACL with only the
listed principals, then checks actual scope, provider, size, usage, export policy
and key ACL. It refuses an exportable-key fallback. Keys created by a failed
invocation are removed along with any incomplete public bundle. Root and
TrustedPublisher stores are never touched by creation.

The default CA lifetime is 365 days and leaf lifetime is 180 days. Parameters can
change these within the script's testing limits, but the publisher must expire
before the CA. There is no public revocation endpoint or private-key backup
export. If the protected profile/machine or a key is lost, create a separately
reviewed replacement identity and re-enroll its public certificates. A renewed
leaf also needs new public-pin review. Treat software non-exportability and ACLs
as Windows account protection, not a hardware/HSM guarantee.

The public output is:

- `BiRD-TestRoot.cer`: constrained CA public certificate.
- `BiRD-TestPublisher.cer`: CA-issued publisher public certificate.
- `BiRD-TestPublisher.json`: subjects, expiry dates, SHA-256 DER pins and SHA-1
  signing-store thumbprints; it contains no private key or password.

Use that reviewed manifest for the separate enrollment and signing commands
below. The signing workstation also needs the public test chain enrolled before
`Sign-BRDWindowsArtifact.ps1` can verify a valid Windows signature. Scope the
trust enrollment to the signer/device that needs it. Recipients receive only the
public bundle and independently verified pins.

Choosing `LocalMachine` does **not** yet enable Nest signing. A future Nest
integration must prepare routing/tickets, sign and timestamp each final artifact,
verify its signer and bootstrap data, then cache/serve those exact bytes. Do not
put a private testing CA on general recipient workstations, grant Everyone key
access, or advertise the present dynamic launchers as Authenticode-signed.

## Validate and optionally enroll a test workstation

Obtain each certificate's SHA-256 fingerprint through a separately trusted
channel, not from the same unverified download. The fingerprint here is SHA-256
over the complete DER certificate, not its SHA-1 store thumbprint or SPKI key.

Run from the folder containing `Install-BRDTestPublisher.ps1` and
`PublisherTrust.ps1`. With an already Windows-trusted public chain:

```powershell
.\Install-BRDTestPublisher.ps1 -CertificatePath .\BiRD-Publisher.cer `
    -CertificateSha256 '<64 hex digits>'
```

This validates the leaf, its pin, dates, EKU and chain and shows the proposed
store. **It changes no trust by default.** To enroll, add `-Install`; use
`-Install -WhatIf` to preview. Enrollment adds only the leaf to Trusted
Publishers. A CA-issued leaf never goes into Root.

For the constrained private test CA, explicitly supply all three root options:

```powershell
.\Install-BRDTestPublisher.ps1 -CertificatePath .\BiRD-TestPublisher.cer `
    -CertificateSha256 '<publisher SHA-256>' `
    -TrustTestRoot -TestRootCertificatePath .\BiRD-TestRoot.cer `
    -TestRootSha256 '<root SHA-256>' -Install -WhatIf
```

The pinned leaf must chain directly to that exact root. Private test roots have
no assumed online revocation service; this explicit test path validates the
chain without online revocation. Public chains use normal Windows revocation
validation. Certificate pinning does not replace revocation or key rotation.

The default scope is `CurrentUser`. Use `-StoreLocation LocalMachine` from an
elevated PowerShell window for trust shared by machine services and other users.
The command describes each trust change and requests confirmation. Managed
fleets can distribute the same reviewed public certificates through policy.
When retiring the test identity, remove exactly its recorded certificate
thumbprints from Root and TrustedPublisher in the selected scope. Do not remove
unrelated roots. A renewed publisher leaf needs new pin review and enrollment.

## Prepare, sign and verify the final executable

`Sign-BRDWindowsArtifact.ps1` selects one existing certificate in the signing
workstation's `My` store by SHA-1 store thumbprint **and** pinned DER SHA-256. It
requires access to that certificate's protected private key, a Windows SDK
`signtool.exe`, and the publisher's RFC 3161 timestamp URL. It never accepts a
PFX/password argument. The signing workstation must trust the publisher chain
for verification. A managed/HSM service can instead sign the same prepared
bytes with its own integration.

```powershell
.\Sign-BRDWindowsArtifact.ps1 -Path .\BiRD-HostOnly-ForMyNest.exe `
    -CertificateThumbprint '<40 hex digit store thumbprint>' `
    -CertificateSha256 '<publisher SHA-256>' `
    -SignToolPath 'C:\Program Files (x86)\Windows Kits\10\bin\<SDK>\x64\signtool.exe' `
    -TimestampServer '<publisher-approved timestamp URL>'
```

The helper signs a temporary copy with SHA-256, timestamps it, verifies with
Windows Authenticode policy, checks the actual signer pin, and replaces the
original only after success. It reports the final SHA-256. Generate archive
hashes and BiRD update manifests **after** signing, so they identify the actual
served bytes. Sign payload EXEs/DLLs before embedding them in an installer; sign
the outer installer after its payload and routing configuration are complete.
Keep the same publisher identity across testing upgrades.

### Nest routing metadata must precede signing

Nest currently creates `/download/get/{package}` launchers by appending downloader
configuration, and can append public Host routing to a generic Host Only EXE.
Private deployment exports also append their enrollment tickets. These are new
executables: signing a generic build is not sufficient for these final files.
Do not place a publisher key on Nest merely to enable these downloads.

For a signed public Host Only download, prepare an **unsigned** installer with
its chosen Nest before signing:

```powershell
.\BiRD-HostOnly.exe --prepare-public-deployment --nest-relay wss://your-nest.example/relay `
    --out .\BiRD-HostOnly-ForMyNest.exe
```

Then sign that prepared file, run its `--verify-public-deployment` and
`--verify-payload` checks, and deploy those exact bytes as the matching Nest's
public Host template. Nest's public Host route can serve an already configured
matching template unchanged. Generic signed templates cannot receive new routing
or private tickets; that operation fails closed. Dynamic downloaders/private
exports still need a separate final-artifact signing design before they can be
advertised as publisher signed. Use a direct prepared download for a signed test.

BiRD footer readers now locate metadata before the PE certificate table and its
alignment padding, so signing a prepared installer does not hide its routing or
ticket. The layout parser does not verify Authenticode; use Windows signature
verification on the final served file as well. Do not add configuration after
signing, inject it into certificate padding or disable Windows signature checks.

After deployment, download each final EXE and verify its signature, signer pin,
timestamp, application metadata and SHA-256 again. Re-run these checks after
any routing or package change. A signed outer installer does not automatically
sign its embedded payload.

## What this changes for Windows prompts

A valid Authenticode signature with a trusted chain can show the certificate's
publisher identity. Trusted Publishers is an additional publisher trust choice,
not a replacement for a valid chain. Normal Windows elevation can still be
required for installation and service updates. SmartScreen reputation and
Smart App Control are separate decisions; private fleet trust does not promise
to remove internet-download or policy warnings. No Windows protection is disabled
by these scripts.

## Verification

```powershell
.\tests\PublisherTrust.Tests.ps1 -DotnetPath '<dotnet 10 path>' `
    -RestoreConfigFile '<optional offline NuGet configuration>'
.\tests\TestPublisherCreation.Tests.ps1
```

The tests create disposable in-memory certificates, validate opt-in/pinning/EKU
and chain failures, confirm validation/WhatIf leave certificate stores unchanged,
and exercise PE32/PE32+ overlay readers across all eight signing alignments and
post-sign mutation rejection. They do not install trust or require a real
publisher key. An actual SignTool signing/timestamping and final-download check
remain required when the publisher certificate is available.

Creation tests verify preview/WhatIf and input failures, restricted user/machine
ACLs, CA/leaf provisioning parameters, public-only bundle exports and pins, and
failure handling. Windows certificate provisioning is replaced by disposable
in-memory public fixtures in that suite; no persistent keys or certificates are
created. The first actual opt-in provisioning must also pass the script's native
key-policy/ACL checks, followed by a real signing/timestamping verification.

Microsoft references:

- [Authenticode identity and code integrity](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/authenticode)
- [Executable signatures, excluded PE fields and metadata injection risks](https://learn.microsoft.com/en-us/windows/win32/secbp/understanding-pe-signatures)
- [PE certificate table and alignment](https://learn.microsoft.com/en-us/windows/win32/debug/pe-format#the-attribute-certificate-table-image-only)
- [SignTool signing and verification](https://learn.microsoft.com/en-us/windows/win32/seccrypto/signtool)
- [Authenticode timestamping](https://learn.microsoft.com/en-us/windows/win32/seccrypto/time-stamping-authenticode-signatures)
- [Windows signing options and reputation boundaries](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/code-signing-options)
- [Trusted Publishers and public certificate deployment](https://learn.microsoft.com/en-us/microsoft-365-apps/security/trusted-publisher)
- [New-SelfSignedCertificate key export, usage, provider and private-key security options](https://learn.microsoft.com/en-us/powershell/module/pki/new-selfsignedcertificate)
- [NCrypt security-descriptor retrieval](https://learn.microsoft.com/en-us/windows/win32/api/ncrypt/nf-ncrypt-ncryptgetproperty)
