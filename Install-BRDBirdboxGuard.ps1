#Requires -Version 5.1
param(
    [string]$BrdPath = (Join-Path $PSScriptRoot 'brd.exe'),
    [string]$CodexHome = (Join-Path $env:USERPROFILE '.codex'),
    [string]$GuardDirectory = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'BiRD\BirdboxAlerts\Guard')
)
$ErrorActionPreference = 'Stop'
$BrdPath = [IO.Path]::GetFullPath($BrdPath)
if (Test-Path -LiteralPath (Join-Path (Split-Path $BrdPath -Parent) 'brd.dll') -PathType Leaf) {
    throw 'Standalone guard setup needs the published single-file MCP brd.exe. For a multi-file Host runtime, use Set up BiRD for Codex.'
}
$digest = (Get-FileHash -LiteralPath $BrdPath -Algorithm SHA256).Hash
$runtime = Join-Path ([IO.Path]::GetFullPath($GuardDirectory)) $digest
[void][IO.Directory]::CreateDirectory($runtime)
$installed = Join-Path $runtime 'brd.exe'
if (!(Test-Path -LiteralPath $installed -PathType Leaf)) { Copy-Item -LiteralPath $BrdPath -Destination $installed }
if ((Get-FileHash -LiteralPath $installed -Algorithm SHA256).Hash -ne $digest) { throw 'Guard runtime integrity check failed.' }

$CodexHome = [IO.Path]::GetFullPath($CodexHome)
$output = & $installed install-birdbox-guard --path $installed --out $CodexHome
if ($LASTEXITCODE -ne 0) { throw 'BiRD could not prepare the guard. Review hooks.json and use a current MCP package.' }
$result = $output | ConvertFrom-Json
if (!$result.ok -or !$result.data.installed) { throw 'BiRD did not confirm the freshness hook installation.' }
Write-Output ('Prepared BiRD Call freshness guard: ' + (Join-Path $CodexHome 'hooks.json'))
Write-Output 'Codex requires review and trust of this exact hook. Open Settings > Hooks or Review hooks before testing queued alerts.'
Write-Output 'No hook trust, inbox receipt or existing message was changed.'
