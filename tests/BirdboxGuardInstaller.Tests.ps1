#Requires -Version 5.1
param([Parameter(Mandatory)][string]$BrdPath)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('bird-guard-installer-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
try {
    $binary = [IO.Path]::GetFullPath($BrdPath)
    $codex = Join-Path $root 'codex'
    $guard = Join-Path $root 'guard'
    [void][IO.Directory]::CreateDirectory($codex)
    $path = Join-Path $codex 'hooks.json'
    $ordinary = @{ type = 'command'; command = 'preserved command'; timeout = 2 }
    @{ description = 'existing configuration'; hooks = @{ Stop = @(@{ hooks = @($ordinary) })
        UserPromptSubmit = @(@{ hooks = @($ordinary) }) } } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $path
    $installer = Join-Path (Split-Path $PSScriptRoot -Parent) 'Install-BRDBirdboxGuard.ps1'
    & $installer -BrdPath $binary -CodexHome $codex -GuardDirectory $guard | Out-Null
    $firstHash = (Get-FileHash -LiteralPath $path).Hash
    $firstBackups = @(Get-ChildItem -LiteralPath $codex -Filter 'hooks.json.birdbox-*.bak').Count
    & $installer -BrdPath $binary -CodexHome $codex -GuardDirectory $guard | Out-Null
    if ((Get-FileHash -LiteralPath $path).Hash -cne $firstHash -or
        @(Get-ChildItem -LiteralPath $codex -Filter 'hooks.json.birdbox-*.bak').Count -ne $firstBackups) {
        throw 'Standalone repeat rewrote an unchanged hook or created extra backups.'
    }
    $result = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    if ($result.description -ne 'existing configuration' -or $result.hooks.Stop[0].hooks[0].command -ne 'preserved command' -or
        @($result.hooks.UserPromptSubmit).Count -ne 2 -or $result.hooks.UserPromptSubmit[0].hooks[0].command -ne 'preserved command') {
        throw 'Existing hooks were not preserved or guard installation duplicated.'
    }
    $installed = $result.hooks.UserPromptSubmit[1].hooks[0]
    if ($installed.timeout -ne 6 -or $installed.command -ne $installed.commandWindows -or
        $installed.command -notmatch ' nest-birdbox-alert-guard"$') { throw 'Unexpected supported hook definition.' }
    $installed.timeout = 9
    $result | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath $path
    & $installer -BrdPath $binary -CodexHome $codex -GuardDirectory $guard | Out-Null
    $custom = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    if (@($custom.hooks.UserPromptSubmit).Count -ne 3 -or $custom.hooks.UserPromptSubmit[1].hooks[0].timeout -ne 9) {
        throw 'Standalone setup removed a customized BiRD-looking hook.'
    }
    $before = '{ invalid untouched JSON'
    [IO.File]::WriteAllText($path, $before)
    $failed = $false
    try { & $installer -BrdPath $binary -CodexHome $codex -GuardDirectory $guard | Out-Null } catch { $failed = $true }
    if (!$failed -or [IO.File]::ReadAllText($path) -cne $before) { throw 'Invalid existing config was overwritten.' }
    Write-Output 'PASS: installer preserves existing hooks, avoids duplicates, pins runtime and rejects invalid configuration without overwrite.'
} finally {
    $resolved = [IO.Path]::GetFullPath($root)
    $temporary = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    if (!$resolved.StartsWith($temporary, [StringComparison]::OrdinalIgnoreCase)) { throw 'Fixture cleanup path outside TEMP.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
