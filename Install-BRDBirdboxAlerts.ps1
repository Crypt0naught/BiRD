#Requires -Version 5.1
param(
    [string]$SessionFile,
    [guid]$AgentId,
    [guid]$CodexThread,
    [string]$BrdPath = (Join-Path $PSScriptRoot 'brd.exe'),
    [string]$ShortcutName,
    [switch]$NativeQueue,
    [string]$CodexCliPath,
    [switch]$Run,
    [string]$Configuration
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Get-BirdboxRuntimeHash {
    param([string]$Path)
    $stream = [IO.File]::OpenRead($Path)
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '') }
    finally { $hash.Dispose(); $stream.Dispose() }
}

function Get-BirdboxWatcherHealth {
    param([string]$Path, [int]$WatcherPid, [guid]$Agent, [guid]$Thread, [DateTimeOffset]$Now)
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
    try {
        $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
        try {
            if ($stream.Length -gt 16384) { throw 'Oversized health snapshot.' }
            $reader = New-Object IO.StreamReader($stream)
            try { $health = $reader.ReadToEnd() | ConvertFrom-Json }
            finally { $reader.Dispose() }
        } finally { $stream.Dispose() }
        if ($health.processId -ne $WatcherPid -or [guid]$health.agent -ne $Agent -or [guid]$health.thread -ne $Thread) {
            throw 'The health snapshot belongs to another watcher.'
        }
        $updated = [DateTimeOffset]::Parse($health.updated, [Globalization.CultureInfo]::InvariantCulture)
        $poll = [DateTimeOffset]::Parse($health.lastPollAttempt, [Globalization.CultureInfo]::InvariantCulture)
        if ($updated -gt $Now.AddSeconds(10) -or $poll -gt $Now.AddSeconds(10)) { throw 'Invalid health timestamp.' }
        if (($Now - $updated).TotalSeconds -gt 45 -or ($Now - $poll).TotalSeconds -gt 45) {
            $health.state = 'watcher-unresponsive'
            $health.lastError = 'health-stale'
            $health.lastErrorAt = $Now.ToString('O')
        }
        return $health
    } catch {
        return [pscustomobject]@{ state = 'invalid-watcher-health'; lastError = 'health-invalid'; lastErrorAt = $Now.ToString('O') }
    }
}

function Set-BirdboxStatusFile {
    param([string]$Path, $Value)
    $temporary = $Path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        [IO.File]::WriteAllText($temporary, ($Value | ConvertTo-Json))
        if (Test-Path -LiteralPath $Path) { [IO.File]::Replace($temporary, $Path, [NullString]::Value) }
        else { [IO.File]::Move($temporary, $Path) }
    } finally { Remove-Item -LiteralPath $temporary -ErrorAction SilentlyContinue }
}

if ($Run) {
    $config = Get-Content -LiteralPath $Configuration -Raw | ConvertFrom-Json
    $root = Split-Path $Configuration -Parent
    $agent = [guid]$config.agent
    $thread = [guid]$config.thread
    $mutex = New-Object Threading.Mutex($false, ('Local\BiRD.BirdboxSupervisor.' + $agent.ToString('N')))
    $owned = $false
    $child = $null
    function Save-Status($state, $exitCode, $health = $null) {
        $script:lastState = $state
        if ($health) { $script:watcherHealth = $health }
        if ($health.lastError) {
            $script:lastError = $health.lastError
            $script:lastErrorAt = $health.lastErrorAt
        }
        $status = [ordered]@{ state = $state; agent = $agent; thread = $thread; supervisorPid = $PID
            delivery = $config.delivery
            watcherPid = $(if ($child -and !$child.HasExited) { $child.Id } else { $null })
            healthUpdated = $script:watcherHealth.updated
            lastPollAttempt = $script:watcherHealth.lastPollAttempt
            lastPollSuccess = $script:watcherHealth.lastPollSuccess
            lastDeliveryAttempt = $script:watcherHealth.lastDeliveryAttempt
            lastDeliverySuccess = $script:watcherHealth.lastDeliverySuccess
            lastError = $script:lastError
            lastErrorAt = $script:lastErrorAt
            lastExitCode = $exitCode; updated = [DateTimeOffset]::UtcNow.ToString('O') }
        Set-BirdboxStatusFile -Path (Join-Path $root 'status.json') -Value $status
    }
    try {
        try { $owned = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $owned = $true }
        if (!$owned) { return }
        $delay = 5
        while (!(Test-Path -LiteralPath (Join-Path $root 'stop'))) {
            if (!(Test-Path -LiteralPath $config.executable -PathType Leaf) -or
                (Get-BirdboxRuntimeHash -Path $config.executable) -ne $config.sha256) {
                Save-Status 'runtime-verification-failed' $null
                return
            }
            $script:watcherHealth = $null
            Save-Status 'starting' $null
            $healthPath = Join-Path $root 'watcher.health.json'
            Remove-Item -LiteralPath $healthPath -ErrorAction SilentlyContinue
            $watchCommand = if ($config.delivery -eq 'native-queue') { 'nest-birdbox-call' } else { 'nest-birdbox-alerts' }
            $arguments = $watchCommand + ' --session "' + $config.session + '" --agent-id ' + $agent +
                ' --codex-thread ' + $thread + ' --alert-health-file "' + $healthPath + '"'
            if ($config.delivery -eq 'native-queue') {
                $arguments += ' --accept-messages --codex-cli-path "' + $config.codexCliPath + '" --codex-cli-sha256 ' + $config.codexCliSha256
            }
            $out = Join-Path $root 'watcher.stdout.log'
            $err = Join-Path $root 'watcher.stderr.log'
            $started = [DateTimeOffset]::UtcNow
            try {
                $child = Start-Process -FilePath $config.executable -ArgumentList $arguments -WindowStyle Hidden -PassThru `
                    -RedirectStandardOutput $out -RedirectStandardError $err
                while (!$child.WaitForExit(1000)) {
                    if (Test-Path -LiteralPath (Join-Path $root 'stop')) {
                        Stop-Process -Id $child.Id -ErrorAction SilentlyContinue
                        return
                    }
                    $state = 'starting'
                    $health = Get-BirdboxWatcherHealth -Path $healthPath -WatcherPid $child.Id -Agent $agent -Thread $thread -Now ([DateTimeOffset]::UtcNow)
                    if ($health) { $state = $health.state }
                    elseif (([DateTimeOffset]::UtcNow - $started).TotalSeconds -gt 45) {
                        $state = 'watcher-unresponsive'
                        $health = [pscustomobject]@{ lastError = 'health-startup-timeout' }
                    }
                    Save-Status $state $null $health
                    if ($state -in @('watcher-unresponsive', 'invalid-watcher-health')) {
                        Stop-Process -Id $child.Id -ErrorAction SilentlyContinue
                        [void]$child.WaitForExit(5000)
                        break
                    }
                }
                $exitFailure = [pscustomobject]@{ lastError = 'watcher-exited'
                    lastErrorAt = [DateTimeOffset]::UtcNow.ToString('O') }
                Save-Status 'waiting-to-restart' $child.ExitCode $exitFailure
                if (Test-Path -LiteralPath $out) { Copy-Item -LiteralPath $out -Destination (Join-Path $root 'watcher.previous.stdout.log') -Force }
                if (Test-Path -LiteralPath $err) { Copy-Item -LiteralPath $err -Destination (Join-Path $root 'watcher.previous.stderr.log') -Force }
            } catch {
                $failure = [pscustomobject]@{ lastError = 'supervisor:' + $_.Exception.GetType().Name
                    lastErrorAt = [DateTimeOffset]::UtcNow.ToString('O') }
                Save-Status 'waiting-to-restart' $null $failure
            }
            finally { if ($child) { $child.Dispose(); $child = $null } }
            if (([DateTimeOffset]::UtcNow - $started).TotalSeconds -ge 60) { $delay = 5 }
            for ($i = 0; $i -lt $delay; $i++) {
                if (Test-Path -LiteralPath (Join-Path $root 'stop')) { return }
                Start-Sleep -Seconds 1
            }
            $delay = [Math]::Min(60, $delay * 2)
        }
    } finally {
        if ($child) {
            if (!$child.HasExited) { Stop-Process -Id $child.Id -ErrorAction SilentlyContinue }
            $child.Dispose()
        }
        if ($owned) {
            if ($script:lastState -ne 'runtime-verification-failed') { Save-Status 'stopped' $null }
            $mutex.ReleaseMutex()
        }
        $mutex.Dispose()
    }
    return
}
if (!$SessionFile -or $AgentId -eq [guid]::Empty -or $CodexThread -eq [guid]::Empty) {
    throw 'Supply the existing protected session file, registered agent ID and exact chat UUID.'
}
$SessionFile = [IO.Path]::GetFullPath($SessionFile)
$BrdPath = [IO.Path]::GetFullPath($BrdPath)
if ($NativeQueue) {
    if (!$CodexCliPath) { throw 'Select the existing installed Codex CLI for native same-chat notifications.' }
    $CodexCliPath = [IO.Path]::GetFullPath($CodexCliPath)
    if (!(Test-Path -LiteralPath $CodexCliPath -PathType Leaf)) { throw 'The selected installed Codex CLI is unavailable.' }
    $codexDigest = Get-BirdboxRuntimeHash -Path $CodexCliPath
}
if (!(Test-Path -LiteralPath $SessionFile -PathType Leaf) -or !(Test-Path -LiteralPath $BrdPath -PathType Leaf)) {
    throw 'The protected session reference or verified BiRD executable is unavailable.'
}
if (!$ShortcutName) { $ShortcutName = 'BiRD Birdbox Alerts - ' + $AgentId.ToString('D') }
if ($ShortcutName -match '[\\/:*?"<>|\r\n]') { throw 'Use a plain shortcut name.' }
$root = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) ('BiRD\BirdboxAlerts\' + $AgentId.ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
$digest = Get-BirdboxRuntimeHash -Path $BrdPath
$runtime = Join-Path (Split-Path $root -Parent) ('Runtime\' + $digest)
[void][IO.Directory]::CreateDirectory($runtime)
$installedBrd = Join-Path $runtime 'brd.exe'
if (!(Test-Path -LiteralPath $installedBrd -PathType Leaf)) {
    Copy-Item -LiteralPath $BrdPath -Destination $installedBrd
}
if ((Get-BirdboxRuntimeHash -Path $installedBrd) -ne $digest) { throw 'Installed BiRD runtime integrity check failed.' }
$helper = Join-Path $root 'Start-BirdboxAlerts.ps1'
Copy-Item -LiteralPath $PSCommandPath -Destination $helper -Force
$configFile = Join-Path $root 'configuration.json'
@{ session = $SessionFile; executable = $installedBrd; sha256 = $digest
    delivery = $(if ($NativeQueue) { 'native-queue' } else { 'windows' })
    codexCliPath = $CodexCliPath; codexCliSha256 = $codexDigest
    agent = $AgentId.ToString('D'); thread = $CodexThread.ToString('D') } | ConvertTo-Json | Set-Content -LiteralPath $configFile
Remove-Item -LiteralPath (Join-Path $root 'stop') -ErrorAction SilentlyContinue
$shell = New-Object -ComObject WScript.Shell
$shortcutPath = Join-Path ([Environment]::GetFolderPath('Startup')) ($ShortcutName + '.lnk')
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
$command = "& '" + $helper.Replace("'", "''") + "' -Run -Configuration '" + $configFile.Replace("'", "''") + "'"
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
$shortcut.Arguments = '-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy RemoteSigned -EncodedCommand ' + $encoded
$shortcut.WorkingDirectory = $root
$shortcut.WindowStyle = 7
$shortcut.Description = 'BiRD notifications for this registered chat, with watcher recovery.'
$shortcut.Save()
Write-Output ('Installed Birdbox alert recovery. Start the Startup shortcut to enable it now. Status: ' + (Join-Path $root 'status.json'))
