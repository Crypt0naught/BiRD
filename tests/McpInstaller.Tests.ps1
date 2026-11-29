#Requires -Version 7
param([Parameter(Mandatory)][string]$PackageDirectory)

$ErrorActionPreference = 'Stop'
$installer = (Resolve-Path -LiteralPath (Join-Path $PackageDirectory 'Install-BRDMcp.ps1')).Path
$codexExe = (Get-Command codex.exe -CommandType Application).Source
$ps51 = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
$tempRoot = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path.TrimEnd('\')
$fixture = Join-Path $tempRoot ('bird-mcp-test-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $fixture
$config = Join-Path $fixture 'config.toml'
$localAppData = Join-Path $fixture 'local-app-data'
$null = New-Item -ItemType Directory -Path $localAppData
$checks = 0

function Check([bool]$Passed, [string]$Description) {
    if (!$Passed) { throw $Description }
    $script:checks++
    Write-Output "PASS $Description"
}

function Invoke-Installer([string]$Name, [switch]$Preview, [switch]$ExpectFailure) {
    $launch = [Diagnostics.ProcessStartInfo]::new($ps51)
    $launch.UseShellExecute = $false
    $launch.CreateNoWindow = $true
    $launch.RedirectStandardOutput = $true
    $launch.RedirectStandardError = $true
    # Start an independent Codex instance with its own configuration.
    $launch.Environment['CODEX_HOME'] = $fixture
    $launch.Environment['LOCALAPPDATA'] = $localAppData
    $null = $launch.Environment.Remove('PSModulePath')
    foreach ($arg in @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $installer, '-CodexExe', $codexExe, '-ServerName', $Name)) {
        $launch.ArgumentList.Add($arg)
    }
    if ($Preview) { $launch.ArgumentList.Add('-WhatIf') }
    $process = [Diagnostics.Process]::Start($launch)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000)) { $process.Kill($true); throw 'Installer test timed out.' }
        if ($ExpectFailure) { return $process.ExitCode -ne 0 }
        if ($process.ExitCode) { throw $stderr.Result }
        return $stdout.Result
    } finally { $process.Dispose() }
}

try {
    $toml = @'
# Preserve comments and unusual formatting.
[mcp_servers."bird-test"]
command = 'C:\BiRD Fixture\brd.exe' # old adapter
args = [
    'mcp',
    '--session',
    'C:\Fixture\café.bin',
    '--machine',
    'fixture-machine',
]
enabled = true
default_tools_approval_mode = 'prompt'

[mcp_servers."bird-test".tools.bird_send]
approval_mode = 'prompt'

[unrelated]
message = """
[mcp_servers.bird]
command = 'keep this text'
"""
'@
    [IO.File]::WriteAllText($config, $toml, [Text.UTF8Encoding]::new($false))
    $acl = Get-Acl -LiteralPath $config
    $acl.SetAccessRuleProtection($true, $true)
    Set-Acl -LiteralPath $config -AclObject $acl
    $originalAcl = (Get-Acl -LiteralPath $config).Sddl
    $originalHash = (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
    $lines = [IO.File]::ReadAllLines($config)

    $preview = Invoke-Installer 'bird-test' -Preview
    Check ($preview -match 'What if' -and (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -ceq $originalHash -and
        !(Test-Path -LiteralPath (Join-Path $localAppData 'BiRD'))) 'dry run leaves config and runtime untouched'
    Check (Invoke-Installer 'missing-bird' -ExpectFailure) 'unknown alias is refused'

    $null = Invoke-Installer 'bird-test'
    $manifest = Get-Content -LiteralPath (Join-Path $PackageDirectory 'manifest.json') -Raw | ConvertFrom-Json
    $runtime = Join-Path $localAppData "BiRD\MCP\Runtime\$($manifest.version)"
    foreach ($name in 'brd.exe', 'brd-dev.exe') {
        $entry = $manifest.files | Where-Object name -ceq $name
        Check ((Get-FileHash -LiteralPath (Join-Path $runtime $name) -Algorithm SHA256).Hash -ceq $entry.sha256) "installed $name matches the release manifest"
    }
    $actual = [IO.File]::ReadAllLines($config)
    $hooksPath = Join-Path $fixture 'hooks.json'
    $hooks = Get-Content -LiteralPath $hooksPath -Raw | ConvertFrom-Json
    $guardHooks = @($hooks.hooks.UserPromptSubmit)
    Check ($guardHooks.Count -eq 1 -and $guardHooks[0].hooks[0].statusMessage -eq 'Checking BiRD Call freshness' -and
        $guardHooks[0].hooks[0].command.Contains((Join-Path $runtime 'brd.exe')) -and
        $guardHooks[0].hooks[0].command.EndsWith(' nest-birdbox-alert-guard"')) 'setup prepares one hook against the complete verified persistent runtime'
    $hooksHash = (Get-FileHash -LiteralPath $hooksPath).Hash
    $changes = @(for ($i = 0; $i -lt [Math]::Max($lines.Length, $actual.Length); $i++) {
        if ($lines[$i] -cne $actual[$i]) { $i }
    })
    Check ($changes.Count -eq 1 -and $changes[0] -eq 2 -and $actual[2] -match 'Runtime.*brd\.exe.*# old adapter') 'only the adapter command changes in custom TOML'
    $backup = @(Get-ChildItem -LiteralPath $fixture -Filter 'config.toml.bird-*.bak' -File)
    Check ($backup.Count -eq 1 -and (Get-FileHash -LiteralPath $backup[0].FullName -Algorithm SHA256).Hash -ceq $originalHash) 'backup is byte-identical'
    Check ((Get-Acl -LiteralPath $config).Sddl -ceq $originalAcl -and (Get-Acl -LiteralPath $backup[0].FullName).Sddl -ceq $originalAcl) 'updated config and backup retain original ACL'

    $updatedHash = (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
    $again = Invoke-Installer 'bird-test'
    Check ($again -match 'already configured' -and (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -ceq $updatedHash -and
        @(Get-ChildItem -LiteralPath $fixture -Filter 'config.toml.bird-*.bak' -File).Count -eq 1) 'reinstall is idempotent'
    Check ((Get-FileHash -LiteralPath $hooksPath).Hash -ceq $hooksHash -and
        @(Get-ChildItem -LiteralPath $fixture -Filter 'hooks.json.birdbox-*.bak' -File).Count -eq 0) 'repeat setup preserves the exact hook definition without new trust or backup churn'
    Remove-Item -LiteralPath $hooksPath
    $null = Invoke-Installer 'bird-test' -Preview
    Check (!(Test-Path -LiteralPath $hooksPath)) 'already-configured dry run does not recreate a missing hook'
    $null = Invoke-Installer 'bird-test'
    Check ((Test-Path -LiteralPath $hooksPath) -and (Get-FileHash -LiteralPath $config).Hash -ceq $updatedHash) 'already-configured setup repairs a missing hook without changing the MCP config'
    [IO.File]::WriteAllText($hooksPath, '{ invalid existing hooks')
    Check (Invoke-Installer 'bird-test' -ExpectFailure) 'invalid existing hooks are reported rather than overwritten'
    Check ([IO.File]::ReadAllText($hooksPath) -ceq '{ invalid existing hooks' -and
        (Get-FileHash -LiteralPath $config).Hash -ceq $updatedHash) 'hook failure preserves existing hooks and adapter configuration'
    Write-Output "BiRD MCP installer checks passed: $checks."
} finally {
    $resolved = Get-Item -LiteralPath $fixture
    if ((Split-Path -Parent $resolved.FullName) -ieq $tempRoot -and $resolved.Name -match '^bird-mcp-test-[a-f0-9]{32}$' -and
        !($resolved.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $resolved.FullName -Recurse -Force
    }
}
