$ErrorActionPreference = 'Stop'
$source = Join-Path (Split-Path $PSScriptRoot -Parent) 'Install-BRDBirdboxAlerts.ps1'
$parseErrors = $null
$tokens = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($source, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) { throw $parseErrors[0] }
$functions = $ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
    $node.Name -in @('Get-BirdboxWatcherHealth', 'Set-BirdboxStatusFile', 'Get-BirdboxRuntimeHash') }, $true)
foreach ($function in $functions) { . ([ScriptBlock]::Create($function.Extent.Text)) }
$folder = Join-Path ([IO.Path]::GetTempPath()) ('bird-supervisor-health-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($folder)
try {
    $path = Join-Path $folder 'health.json'
    [IO.File]::WriteAllBytes($path, @())
    if ((Get-BirdboxRuntimeHash -Path $path) -ne 'E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855') {
        throw 'Runtime hashing failed.'
    }
    Write-Output 'PASS: runtime hashing is independent of PowerShell module discovery'
    Set-BirdboxStatusFile -Path $path -Value @{ state = 'starting' }
    Set-BirdboxStatusFile -Path $path -Value @{ state = 'watching' }
    if ((Get-Content -Raw -LiteralPath $path | ConvertFrom-Json).state -ne 'watching') {
        throw 'Atomic status replacement failed.'
    }
    Write-Output 'PASS: supervisor replaces existing status atomically'
    $agent = [guid]::NewGuid()
    $thread = [guid]::NewGuid()
    $now = [DateTimeOffset]::UtcNow
    $data = @{ processId = 1234; agent = $agent.ToString('D'); thread = $thread.ToString('D')
        updated = $now.ToString('O'); lastPollAttempt = $now.ToString('O'); state = 'waiting-for-nest'
        lastError = 'poll:NameResolutionError'; lastErrorAt = $now.ToString('O') }
    $data | ConvertTo-Json | Set-Content -LiteralPath $path
    $result = Get-BirdboxWatcherHealth -Path $path -WatcherPid 1234 -Agent $agent -Thread $thread -Now $now
    if ($result.state -ne 'waiting-for-nest' -or $result.lastError -ne 'poll:NameResolutionError') {
        throw 'The supervisor ignored the current watcher error.'
    }
    Write-Output 'PASS: supervisor reports current watcher failures'
    $data.lastPollAttempt = $now.AddSeconds(-60).ToString('O')
    $data | ConvertTo-Json | Set-Content -LiteralPath $path
    $result = Get-BirdboxWatcherHealth -Path $path -WatcherPid 1234 -Agent $agent -Thread $thread -Now $now
    if ($result.state -ne 'watcher-unresponsive') { throw 'Fresh status concealed a stalled poll loop.' }
    Write-Output 'PASS: fresh status cannot conceal a stalled poll loop'
    $result = Get-BirdboxWatcherHealth -Path $path -WatcherPid 9999 -Agent $agent -Thread $thread -Now $now
    if ($result.state -ne 'invalid-watcher-health') { throw 'A different process supplied the health snapshot.' }
    Write-Output 'PASS: stale process identity cannot supply watcher health'
} finally { Remove-Item -LiteralPath $path -ErrorAction SilentlyContinue; [IO.Directory]::Delete($folder) }
