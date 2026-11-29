#Requires -Version 5.1
[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidatePattern('^[A-Za-z0-9_-]+$')][string]$ServerName = 'bird',
    [string]$CodexExe
)

$ErrorActionPreference = 'Stop'
$utf8 = New-Object Text.UTF8Encoding($false)

function Invoke-ConfigRpc($Id, $Method, $Parameters) {
    $request = @{ id = $Id; method = $Method; params = $Parameters }
    $inputWriter.WriteLine(($request | ConvertTo-Json -Depth 12 -Compress))
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $remaining = $deadline - [DateTime]::UtcNow
        if ($remaining.TotalMilliseconds -le 0) { break }
        $read = $codex.StandardOutput.ReadLineAsync()
        if (!$read.Wait($remaining) -or $null -eq $read.Result) { break }
        $reply = $read.Result | ConvertFrom-Json
        if ($reply.id -ne $Id) { continue }
        if ($reply.error) {
            throw "Codex $Method failed (RPC $($reply.error.code)). Check your Codex version and configuration, then rerun the installer."
        }
        return $reply.result
    } while ($true)
    throw "Codex did not answer $Method. Check that the selected Codex executable supports app-server configuration."
}

function Get-Adapter($Configuration) {
    $Configuration.mcp_servers.PSObject.Properties |
        Where-Object Name -CEQ $ServerName |
        Select-Object -ExpandProperty Value -First 1
}

function Get-Sha256([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha256.ComputeHash($stream)).Replace('-', '') }
    finally { $sha256.Dispose(); $stream.Dispose() }
}

function Test-PackageFiles([string]$Directory) {
    foreach ($file in $executables) {
        $path = Join-Path $Directory $file.name
        $item = Get-Item -LiteralPath $path -ErrorAction SilentlyContinue
        if (!$item -or $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $item.Length -ne $file.length -or (Get-Sha256 $path) -ine $file.sha256) {
            throw "BiRD runtime file failed verification: $($file.name). Use an intact release package."
        }
    }
}

function Install-BirdboxGuard([string]$RuntimeDirectory, [string]$CodexDirectory) {
    # Use the manifest-verified runtime, including on otherwise-idempotent reruns.
    # The hook references this persistent complete runtime; Codex owns hook trust.
    $guardRuntime = Join-Path $RuntimeDirectory 'brd.exe'
    $output = & $guardRuntime install-birdbox-guard --path $guardRuntime --out $CodexDirectory
    if ($LASTEXITCODE -ne 0) {
        throw 'The BiRD adapter is configured, but its BirdBox freshness hook could not be installed. Review hooks.json and rerun setup.'
    }
    $result = $output | ConvertFrom-Json
    if (!$result.ok -or !$result.data.installed) { throw 'BiRD did not confirm the BirdBox freshness hook installation.' }
    Write-Output 'BirdBox freshness hook installed. In Codex, open Settings > Hooks and review and trust Checking BiRD Call freshness.'
}

function Invoke-CodexServer([scriptblock]$Action, [string]$IsolatedConfigDirectory) {
    $launch = New-Object Diagnostics.ProcessStartInfo
    $launch.FileName = $CodexExe
    $launch.Arguments = 'app-server --stdio'
    $launch.UseShellExecute = $false
    $launch.CreateNoWindow = $true
    $launch.RedirectStandardInput = $true
    $launch.RedirectStandardOutput = $true
    $launch.RedirectStandardError = $true
    $launch.StandardOutputEncoding = $utf8
    $launch.StandardErrorEncoding = $utf8
    if ($IsolatedConfigDirectory) { $launch.EnvironmentVariables['CODEX_HOME'] = $IsolatedConfigDirectory }
    $codex = [Diagnostics.Process]::Start($launch)
    try {
        $null = $codex.StandardError.ReadToEndAsync()
        $inputWriter = [IO.StreamWriter]::new($codex.StandardInput.BaseStream, $utf8, 1024, $true)
        $inputWriter.AutoFlush = $true
        $null = Invoke-ConfigRpc 1 'initialize' @{ clientInfo = @{ name = 'bird_mcp_install'; version = '1.0' } }
        $inputWriter.WriteLine('{"method":"initialized"}')
        & $Action
    } finally {
        if ($inputWriter) { $inputWriter.Dispose() }
        $codex.StandardInput.Close()
        if (!$codex.WaitForExit(1500)) { $codex.Kill(); $codex.WaitForExit() }
        $codex.Dispose()
    }
}

$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'manifest.json') -Raw | ConvertFrom-Json
if ($manifest.version -notmatch '^\d+\.\d+\.\d+$') { throw 'The BiRD package has an invalid version.' }
$executables = foreach ($name in 'brd.exe', 'brd-dev.exe') {
    $entries = @($manifest.files | Where-Object Name -CEQ $name)
    if ($entries.Count -ne 1 -or $entries[0].length -le 0 -or $entries[0].sha256 -notmatch '^[A-Fa-f0-9]{64}$') {
        throw "The BiRD package manifest is missing a valid $name entry."
    }
    $entries[0]
}
Test-PackageFiles $PSScriptRoot

if (!$CodexExe) {
    $found = Get-Command codex.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (!$found) {
        $found = Get-Process -Name codex -ErrorAction SilentlyContinue | Where-Object Path | Select-Object -First 1
        if ($found) { $CodexExe = $found.Path }
    } else { $CodexExe = $found.Source }
    if (!$CodexExe) { throw 'Open Codex or supply the path to its codex.exe with -CodexExe.' }
}
$CodexExe = (Resolve-Path -LiteralPath $CodexExe).Path
$read = Invoke-CodexServer { Invoke-ConfigRpc 2 'config/read' @{ includeLayers = $true } }
$key = "mcp_servers.$ServerName.command"
$effective = Get-Adapter $read.config
$origin = $read.origins.PSObject.Properties[$key].Value
$exeName = [IO.Path]::GetFileName([string]$effective.command)
if ($exeName -notin @('brd.exe', 'brd-dev.exe') -or @($effective.args)[0] -cne 'mcp') {
    throw "Configure the existing BiRD STDIO server '$ServerName' in Codex before upgrading."
}
if ($origin.name.type -cne 'user' -or !$origin.version) {
    throw "Codex does not report a writable user configuration for '$ServerName'."
}
$config = (Resolve-Path -LiteralPath $origin.name.file).Path
$configDirectory = Split-Path -Parent $config
$runtimeRoot = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'BiRD\MCP\Runtime'))
$runtime = Join-Path $runtimeRoot $manifest.version
$target = Join-Path $runtime $exeName.ToLowerInvariant()

if ($effective.command -ieq $target) {
    Test-PackageFiles $runtime
    if (!$PSCmdlet.ShouldProcess($configDirectory, 'Prepare the BiRD Call freshness hook for Codex review')) { return }
    Install-BirdboxGuard $runtime $configDirectory
    Write-Output "BiRD $($manifest.version) is already configured as '$ServerName'."
    return
}
if (!$PSCmdlet.ShouldProcess($config, "Install BiRD $($manifest.version) and update the '$ServerName' command")) { return }

if (!(Test-Path -LiteralPath $runtime)) {
    $null = New-Item -ItemType Directory -Path $runtimeRoot -Force
    $stage = Join-Path $runtimeRoot ('.stage-' + [Guid]::NewGuid().ToString('N'))
    if ((Split-Path -Parent ([IO.Path]::GetFullPath($runtime))) -ine $runtimeRoot -or
        (Split-Path -Parent ([IO.Path]::GetFullPath($stage))) -ine $runtimeRoot) {
        throw 'Unexpected BiRD runtime path.'
    }
    $null = New-Item -ItemType Directory -Path $stage
    try {
        foreach ($file in $executables) {
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file.name) -Destination $stage
        }
        Test-PackageFiles $stage
        try { [IO.Directory]::Move($stage, $runtime) }
        catch [IO.IOException] {
            if (!(Test-Path -LiteralPath $runtime -PathType Container)) { throw }
            Test-PackageFiles $runtime
        }
    } finally {
        if (Test-Path -LiteralPath $stage -PathType Container) {
            foreach ($file in $executables) {
                $path = Join-Path $stage $file.name
                if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
            }
            Remove-Item -LiteralPath $stage
        }
    }
}
Test-PackageFiles $runtime

# Codex edits the TOML in isolation. ReplaceFile preserves the live file's ACL
# and keeps the original file as a rollback copy.
$token = [Guid]::NewGuid().ToString('N')
$configStage = Join-Path $configDirectory ".bird-stage-$token"
$stagedConfig = Join-Path $configStage 'config.toml'
$backup = "$config.bird-$token.bak"
$null = New-Item -ItemType Directory -Path $configStage
try {
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $owner = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        $owner, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    Set-Acl -LiteralPath $configStage -AclObject $acl
    [IO.File]::WriteAllBytes($stagedConfig, [IO.File]::ReadAllBytes($config))
    $originalHash = Get-Sha256 $stagedConfig
    Invoke-CodexServer -IsolatedConfigDirectory $configStage -Action {
        $write = Invoke-ConfigRpc 2 'config/value/write' @{
            keyPath = $key
            value = $target
            mergeStrategy = 'replace'
            expectedVersion = $origin.version
        }
        if ($write.status -cne 'ok') { throw 'Codex reports that another layer overrides the adapter command.' }
        $staged = Invoke-ConfigRpc 3 'config/read' @{}
        if ((Get-Adapter $staged.config).command -ine $target) { throw 'Codex did not select the staged BiRD runtime.' }
    }
    $updatedHash = Get-Sha256 $stagedConfig
    if ((Get-Sha256 $config) -cne $originalHash) { throw 'Codex configuration changed during the upgrade. Run the installer again.' }
    [IO.File]::Replace($stagedConfig, $config, $backup)
    if ((Get-Sha256 $backup) -cne $originalHash) {
        if ((Get-Sha256 $config) -ceq $updatedHash) { [IO.File]::Replace($backup, $config, (Join-Path $configStage 'rejected.toml')) }
        throw 'Codex configuration changed during replacement. Review the configuration and run the installer again.'
    }
} finally {
    $stageItem = Get-Item -LiteralPath $configStage
    if ($stageItem.FullName -ieq $configStage -and (Split-Path -Parent $stageItem.FullName) -ieq $configDirectory -and
        !($stageItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        for ($attempt = 0; $attempt -lt 4; $attempt++) {
            try {
                Remove-Item -LiteralPath $stageItem.FullName -Recurse -Force
                break
            } catch {
                if ($attempt -eq 3) { Write-Warning "Could not remove the private staging directory: $configStage" }
                else { Start-Sleep -Milliseconds 250 }
            }
        }
    }
}
Write-Output "Original Codex configuration backup: $backup"
Install-BirdboxGuard $runtime $configDirectory
Write-Output "BiRD $($manifest.version) is configured as '$ServerName'. In Codex, select Settings > MCP servers > Restart to load it."
