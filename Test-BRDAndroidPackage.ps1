param(
    [Parameter(Mandatory)][string]$ApkPath,
    [string]$SourceDirectory = (Join-Path $PSScriptRoot 'android/phone-client'),
    [string]$Aapt2Path,
    [switch]$AllowDebuggable
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead((Get-Item -LiteralPath $ApkPath).FullName)
try {
    if (!$archive.GetEntry('classes.dex') -or !$archive.GetEntry('AndroidManifest.xml')) { throw 'Android package is incomplete.' }
    $assetRoot = (Get-Item -LiteralPath (Join-Path $SourceDirectory 'assets')).FullName
    $count = 0
    foreach ($asset in Get-ChildItem -LiteralPath $assetRoot -Recurse -File) {
        $relative = $asset.FullName.Substring($assetRoot.Length + 1).Replace('\','/')
        $entry = $archive.GetEntry('assets/' + $relative)
        if (!$entry) { throw "Android package is missing current asset: $relative" }
        $inputStream = $entry.Open()
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $actual = [BitConverter]::ToString($sha.ComputeHash($inputStream)).Replace('-','') }
        finally { $sha.Dispose(); $inputStream.Dispose() }
        if ($entry.Length -ne $asset.Length -or $actual -cne (Get-FileHash -LiteralPath $asset.FullName -Algorithm SHA256).Hash) {
            throw "Android package contains a stale asset: $relative. Build and stage the current package before publishing."
        }
        $count++
    }
} finally { $archive.Dispose() }
if (!$AllowDebuggable) {
    $resolvedAapt2 = $Aapt2Path
    if (!$resolvedAapt2) {
        $candidatePaths = @(
            (Join-Path $PSScriptRoot 'android/BiRD-Watcher-Android/.tools/paths.json'),
            (Join-Path $PSScriptRoot 'android/tv-client/.tools/paths.json')
        )
        foreach ($pf in $candidatePaths) {
            if (Test-Path -LiteralPath $pf -PathType Leaf) {
                $t = Get-Content -LiteralPath $pf -Raw | ConvertFrom-Json
                $cand = Join-Path $t.BuildTools 'aapt2.exe'
                if (Test-Path -LiteralPath $cand -PathType Leaf) { $resolvedAapt2 = $cand; break }
            }
        }
    }
    if ($resolvedAapt2 -and (Test-Path -LiteralPath $resolvedAapt2 -PathType Leaf)) {
        $badging = & $resolvedAapt2 dump badging $ApkPath 2>&1
        if ($LASTEXITCODE -ne 0) { throw "aapt2 dump badging failed for $ApkPath." }
        if ($badging -match '(?m)^application-debuggable\b') {
            throw "Refusing release Android package with android:debuggable=true: $ApkPath"
        }
    }
}
Write-Output "Android APK matches all $count current source assets."
