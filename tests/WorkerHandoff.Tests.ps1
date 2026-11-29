#Requires -Version 5.1
$ErrorActionPreference='Stop'
$generator=Join-Path $PSScriptRoot '..\Get-BRDCodexHandoff.ps1'
$checks=0
function Check([bool]$Passed,[string]$Description) {
    if (!$Passed) { throw $Description }
    $script:checks++; Write-Output "PASS $Description"
}
$first=(& $generator -Worker -NestUrl 'wss://first.example.invalid:9443/relay') -join "`n"
$second=(& $generator -Worker -NestUrl 'wss://second.example.invalid/relay') -join "`n"
Check ($first.Contains('https://first.example.invalid:9443/download/mcp/') -and !$first.Contains('second.example.invalid')) 'first Nest handoff derives its own MCP HTTPS address and port'
Check ($second.Contains('https://second.example.invalid/download/mcp/') -and !$second.Contains('first.example.invalid')) 'another deployment never inherits the first Nest address'
Check ($first.Contains('STDIO') -and $first.Contains('job-tagged') -and $first.Contains('observers') -and $first.Contains('included CLI')) 'worker guidance explains MCP setup and capabilities'
Check ($first.Contains('After registering a first-time entry') -and $first.Contains('automatically prepares the BiRD Call') -and
    $first.Contains('Settings > Hooks') -and $first.Contains("Do not grant hook trust on the human's behalf")) 'new-user handoff includes automatic guard setup and the human trust step'
Check ($first.Contains('does not wake') -and $first.Contains('loaded tool list')) 'worker guidance states MCP capability limits'
Check ($first.Contains('bird_register') -and $first.Contains('bird_inbox_alerts') -and $first.Contains('nest-codex-alerts') -and $first.Contains('owning Codex app-server') -and $first.Contains('read the BiRD inbox directly')) 'worker guidance covers registration, both alert helpers and inbox fallback'
Check ($first.Contains('ACCOUNT SELECTION REQUIRED') -and $first -notmatch '(?m)^\s*&.+\s+nest-register\s') 'generic handoffs never create a per-chat account'
Check (!$first.Contains($env:COMPUTERNAME) -and !$first.Contains($env:USERNAME)) 'generic worker handoff contains no build-computer or Windows-user identity'
$local=(& $generator -Worker -NestUrl 'ws://127.0.0.1:47991/relay') -join "`n"
Check ($local.Contains('http://127.0.0.1:47991/download/mcp/')) 'local test Nest keeps its own HTTP port'
$existing=(& $generator -Worker -NestUrl 'wss://first.example.invalid/relay' -ExistingAccount -Username fixture_user -SessionFile 'C:\Private\existing-session.bin') -join "`n"
Check ($existing.Contains('nest-login') -and !$existing.Contains('nest-register') -and $existing.Contains('C:\Private\existing-session.bin')) 'returning users retain their selected account and protected local session path'
Check ($existing.Contains('nest-session-status') -and $existing.IndexOf('nest-session-status') -lt $existing.IndexOf('nest-login') -and $existing.Contains('No automatic login')) 'returning handoffs validate the existing session before explicit credential recovery'
Check ($first.Contains('seven-day') -and $first.Contains('Idle polling') -and $existing.Contains('ONE explicit sign-in')) 'packaged guidance explains sliding activity and the older-server upgrade boundary'
$new=(& $generator -Worker -NestUrl 'wss://first.example.invalid/relay' -Username fixture_new) -join "`n"
Check ($new.Contains('nest-register') -and $new.Contains('Explicitly selected first-time account setup')) 'first-time registration is emitted only after explicit account selection'
foreach ($invalid in @('wss://user:synthetic@first.example.invalid/relay','wss://first.example.invalid/relay?token=synthetic')) {
    $refused=$false
    try { $null=& $generator -Worker -NestUrl $invalid } catch { $refused=$true }
    Check $refused 'credential-bearing relay addresses are refused before handoff generation'
}
Write-Output "Worker handoff tests passed: $checks. No network, account, vault or clipboard operations performed."
