#Requires -Version 7.4
[CmdletBinding(DefaultParameterSetName = 'Release')]
param(
    [Parameter(Mandatory)][string]$KeyName,
    [Parameter(Mandatory,ParameterSetName = 'Key')][switch]$CreateKey,
    [Parameter(Mandatory,ParameterSetName = 'Release')][ValidateSet('viewer','service')][string]$Component,
    [Parameter(Mandatory,ParameterSetName = 'Release')][ValidateRange(1,[long]::MaxValue)][long]$Sequence,
    [Parameter(Mandatory,ParameterSetName = 'Release')][string]$Package,
    [Parameter(Mandatory,ParameterSetName = 'Release')][string]$OutputDirectory,
    [Parameter(ParameterSetName = 'Release')][ValidateRange(1,90)][int]$ValidityDays = 30
)

$ErrorActionPreference = 'Stop'
$provider = [Security.Cryptography.CngProvider]::MicrosoftSoftwareKeyStorageProvider
$key = if ($CreateKey) {
    $settings = [Security.Cryptography.CngKeyCreationParameters]::new()
    $settings.Provider = $provider
    $settings.ExportPolicy = [Security.Cryptography.CngExportPolicies]::None
    $settings.KeyUsage = [Security.Cryptography.CngKeyUsages]::Signing
    [Security.Cryptography.CngKey]::Create([Security.Cryptography.CngAlgorithm]::ECDsaP256,$KeyName,$settings)
} else { [Security.Cryptography.CngKey]::Open($KeyName,$provider) }

try {
    $signer = [Security.Cryptography.ECDsaCng]::new($key)
    try {
        if ($signer.KeySize -ne 256) { throw 'Use a P-256 BiRD release key.' }
        if ($CreateKey) {
            [Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo())
            return
        }
        $artifact = Get-Item -LiteralPath $Package
        $extension = if ($Component -eq 'viewer') { '.exe' } else { '.zip' }
        if ($artifact.PSIsContainer -or $artifact.Extension -ine $extension -or $artifact.Length -le 0 -or $artifact.Length -gt 250MB) {
            throw "Expected a $Component update package of up to 250 MiB."
        }
        $destination = [IO.Path]::GetFullPath((Join-Path $OutputDirectory $Component))
        [IO.Directory]::CreateDirectory($destination) | Out-Null
        $lock = [IO.File]::Open((Join-Path $destination 'publish.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
        try {
            $manifest = Join-Path $destination 'manifest.json'
            if (Test-Path -LiteralPath $manifest -PathType Leaf) {
                $prior = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
                $priorBytes = [Convert]::FromBase64String($prior.payload)
                if (!$signer.VerifyData($priorBytes,[Convert]::FromBase64String($prior.signature),[Security.Cryptography.HashAlgorithmName]::SHA256)) {
                    throw 'The prior manifest was signed by a different key.'
                }
                $priorRelease = [Text.Encoding]::UTF8.GetString($priorBytes) | ConvertFrom-Json
                if ($priorRelease.component -ne $Component -or $Sequence -le $priorRelease.sequence) { throw 'Use a higher release sequence.' }
            }
            $digest = (Get-FileHash -LiteralPath $artifact.FullName -Algorithm SHA256).Hash
            $asset = Join-Path $destination ($digest + $extension)
            if (!(Test-Path -LiteralPath $asset -PathType Leaf)) {
                $pending = $asset + '.pending'
                try {
                    [IO.File]::Copy($artifact.FullName,$pending,$true)
                    if ((Get-FileHash -LiteralPath $pending -Algorithm SHA256).Hash -ne $digest) { throw 'The package changed while publishing.' }
                    [IO.File]::Move($pending,$asset)
                } finally { [IO.File]::Delete($pending) }
            }
            if ((Get-FileHash -LiteralPath $asset -Algorithm SHA256).Hash -ne $digest) { throw 'The stored package does not match its digest.' }
            $release = [ordered]@{ component=$Component; sequence=$Sequence; expires=[DateTimeOffset]::UtcNow.AddDays($ValidityDays).ToString('O'); length=$artifact.Length; sha256=$digest }
            $payload = [Text.Encoding]::UTF8.GetBytes(($release | ConvertTo-Json -Compress))
            $signature = $signer.SignData($payload,[Security.Cryptography.HashAlgorithmName]::SHA256)
            $json = @{ payload=[Convert]::ToBase64String($payload); signature=[Convert]::ToBase64String($signature) } | ConvertTo-Json -Compress
            $pendingManifest = $manifest + '.pending'
            try {
                [IO.File]::WriteAllText($pendingManifest,$json)
                [IO.File]::Move($pendingManifest,$manifest,$true)
            } finally { [IO.File]::Delete($pendingManifest) }
            [pscustomobject]@{ Component=$Component; Sequence=$Sequence; Manifest=$manifest; Package=$asset; Sha256=$digest }
        } finally { $lock.Dispose() }
    } finally { $signer.Dispose() }
} finally { $key.Dispose() }
