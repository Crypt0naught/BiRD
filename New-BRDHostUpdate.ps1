#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$SigningKey,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('brd.exe', 'brd-client.exe')][string]$Target,
    [switch]$CreateSigningKey
)

$ErrorActionPreference = 'Stop'
$Executable = (Resolve-Path -LiteralPath $Executable).ProviderPath
$SigningKey = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($SigningKey)
$sourceName = Split-Path -Leaf $Executable
if ($sourceName -cnotin @('brd.exe', 'brd-client.exe')) { throw 'Choose the published BRD executable.' }
if (!$Target) { $Target = $sourceName }
$versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($Executable)
$release = [version]::new($versionInfo.FileMajorPart, $versionInfo.FileMinorPart, $versionInfo.FileBuildPart, $versionInfo.FilePrivatePart)
$rsa = [Security.Cryptography.RSA]::Create(3072)
try {
    if ($CreateSigningKey) {
        $keyDirectory = Split-Path -Parent $SigningKey
        if (Test-Path -LiteralPath $keyDirectory) { throw 'Choose a new directory for the private release key.' }
        $acl = [Security.AccessControl.DirectorySecurity]::new()
        $acl.SetAccessRuleProtection($true, $false)
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        try {
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($identity.User,
                'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow'))
        }
        finally { $identity.Dispose() }
        [IO.FileSystemAclExtensions]::CreateDirectory($acl, $keyDirectory) | Out-Null
        $secret = [IO.File]::Open($SigningKey, 'CreateNew', 'Write', 'None')
        try {
            $writer = [IO.StreamWriter]::new($secret)
            try { $writer.Write($rsa.ExportPkcs8PrivateKeyPem()) }
            finally { $writer.Dispose() }
        }
        finally { $secret.Dispose() }
    }
    else {
        if (-not ('BrdReleaseKey' -as [type])) {
            Add-Type -TypeDefinition @'
using System.Security.Cryptography;
public static class BrdReleaseKey
{
    public static void Import(RSA key, string pem) => key.ImportFromPem(pem);
}
'@
        }
        [BrdReleaseKey]::Import($rsa, [IO.File]::ReadAllText($SigningKey))
    }

    $output = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
    $package = Join-Path $output ('{0}-{1}.brdupdate' -f [IO.Path]::GetFileNameWithoutExtension($target), $release)
    $source = [IO.File]::OpenRead($Executable)
    try {
        $manifest = [ordered]@{
            format = 'host-update-v1'
            target = $target
            version = $release.ToString()
            length = $source.Length
            sha256 = (Get-FileHash -InputStream $source -Algorithm SHA256).Hash
        }
        $source.Position = 0
        $encoded = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Compress))
        $signature = $rsa.SignData($encoded, [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $header = [Text.Encoding]::UTF8.GetBytes((@{
            manifest = [Convert]::ToBase64String($encoded)
            signature = [Convert]::ToBase64String($signature)
        } | ConvertTo-Json -Compress))
        $temporary = $package + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
        try {
            $stream = [IO.File]::Open($temporary, 'CreateNew', 'Write', 'None')
            $bundle = [IO.BinaryWriter]::new($stream)
            try {
                $bundle.Write([int]$header.Length)
                $bundle.Write([byte[]]$header)
                $source.CopyTo($bundle.BaseStream)
            }
            finally { $bundle.Dispose() }
            [IO.File]::Move($temporary, $package, $true)
        }
        finally { [IO.File]::Delete($temporary) }
    }
    finally { $source.Dispose() }
    [IO.File]::WriteAllText((Join-Path $output 'brd-update-public.pem'), $rsa.ExportSubjectPublicKeyInfoPem())
    Write-Output $package
}
finally { $rsa.Dispose() }
