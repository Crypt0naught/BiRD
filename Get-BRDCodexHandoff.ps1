#Requires -Version 5.1
[CmdletBinding(DefaultParameterSetName = 'Auto')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Inventory')]
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_.:-]{0,127}$')]
    [string]$VmId,

    [Parameter(Mandatory, ParameterSetName = 'Physical')]
    [switch]$Physical,

    [Parameter(Mandatory, ParameterSetName = 'Worker')]
    [switch]$Worker,

    [Parameter(Mandatory, ParameterSetName = 'Worker')]
    [string]$NestUrl,

    [Parameter(ParameterSetName = 'Worker')]
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_.-]{2,31}$')]
    [string]$Username,

    [Parameter(ParameterSetName = 'Worker')]
    [switch]$ExistingAccount,

    [Parameter(ParameterSetName = 'Worker')]
    [string]$SessionFile,

    [Parameter(ParameterSetName = 'Worker')]
    [string]$CliPath,

    [Parameter(ParameterSetName = 'Worker')]
    [ValidatePattern('^[A-Fa-f0-9]{64}$')]
    [string]$CliSha256
)

function Get-McpGuide([uri]$Relay) {
    $download = New-Object UriBuilder $Relay
    $download.Scheme = if ($Relay.Scheme -eq 'wss') { 'https' } else { 'http' }
    $download.Port = $Relay.Port
    $download.Path = '/download/mcp/'
    @"
BiRD CLI & MCP download: $($download.Uri.AbsoluteUri)
Download and extract the ZIP locally (includes brd.exe and full docs: MCP.md,
CODEX-CLI.md, USER-HANDOFF.md, AGENT-SESSIONS.md, NEST-COLLABORATION.md).

1. CREATE A NEW LOGIN (OR REUSE AN EXISTING SESSION)
- New account (one Nest login per local Windows user; ask an admin to grant machine access):
    brd.exe nest-register --session ABSOLUTE_PRIVATE_SESSION_PATH --username NEW_USERNAME --windows-credential --nest-url $($Relay.AbsoluteUri)
- Reuse an existing login without reading credentials:
    brd.exe nest-session-status --session ABSOLUTE_PRIVATE_SESSION_PATH
- Sign in to an existing account (or renew an expired login):
    brd.exe nest-login --session ABSOLUTE_PRIVATE_SESSION_PATH --username EXISTING_USERNAME --windows-credential --nest-url $($Relay.AbsoluteUri)
- Optional local STDIO MCP server (name: bird):
    brd.exe mcp --session ABSOLUTE_PRIVATE_SESSION_PATH --machine ASSIGNED_NEST_MACHINE_ID

2. AVAILABLE CAPABILITIES (run "brd.exe --help" for exact flags)
- Desktop View & Control (MCP & CLI): bird_connect / bird_live_view / bird_control / bird_input / bird_text_focus / bird_disconnect; CLI screenshot, click, key, text, drag, scroll. Sessions start as observers and pause immediately if a human takes control.
- Files & User Inbox Handoffs (CLI): handoff-target, handoff-file, send-file, save-file, list-files, read-file, write-file.
- Messaging, BirdBox & Reminders: bird_agents, bird_register, bird_send, bird_inbox, bird_inbox_status, bird_inbox_alerts, bird_receipt, bird_message_receipt; CLI nest-agents, nest-agent, nest-agent-watch, nest-reminder. (BiRD does not wake idle chats or interrupt active turns.)
- Jobs, Custody & Reservations: bird_custody; CLI nest-machines, nest-assigned, nest-job, nest-custody, nest-reserve, nest-release.
- SSH, SFTP & WireGuard Mesh (CLI): ssh-shell, ssh-exec, sftp-get, sftp-put, wg-register, wg-status, wg-connect.
- Diagnostics: nest-session-file-diagnostic, video-check.

Never copy credentials or DPAPI session files between users or computers.
"@
}

if ($Worker) {
    if ($ExistingAccount -and (!$Username -or !$SessionFile -or ![IO.Path]::IsPathRooted($SessionFile))) {
        throw 'Returning accounts require -Username and the absolute existing protected -SessionFile path.'
    }
    if ($SessionFile -and !$ExistingAccount) { throw '-SessionFile is for -ExistingAccount renewal.' }
    if ($CliPath -and ![IO.Path]::IsPathRooted($CliPath)) { throw 'Use an absolute -CliPath.' }
    if ($CliSha256 -and !$CliPath) { throw 'A pinned hash requires -CliPath.' }
    $relay = $null
    if (![uri]::TryCreate($NestUrl, [UriKind]::Absolute, [ref]$relay) -or
        ($relay.Scheme -ne 'wss' -and !($relay.Scheme -eq 'ws' -and $relay.IsLoopback)) -or
        $relay.UserInfo -or $relay.Query -or $relay.Fragment) {
        throw 'Use a wss:// Nest relay URL, or ws:// on loopback for a test.'
    }
    if (!$Username) {
        @"
NEST RELAY: $($relay.AbsoluteUri)

ACCOUNT SELECTION REQUIRED
Use one dedicated Nest username per Codex user account, shared across that
user's chats. A new chat is not a new account. Retrieve the existing username
and protected session path from the private onboarding handoff without reading
credential contents. Run Get-BRDCodexHandoff.ps1 -Worker -ExistingAccount with
that -Username, -SessionFile and this -NestUrl to generate renewal instructions.

Only when the owner has selected first-time account setup and no existing account
is being reused, rerun -Worker with an explicit -Username and this -NestUrl.
No username is generated and no registration commands are emitted until account
selection is explicit. See CODEX-CLI.md for pinned CLI discovery and recovery.

$(Get-McpGuide $relay)
"@
        return
    }
    $handoff = @'
NEST RELAY: <NEST_RELAY>

Use the BiRD CLI on the Windows computer running this Codex session under
the owner's existing authorization. Keep the same Windows user and permitted
network context. Never print vault credentials, session bytes, or pairings.
ACCOUNT MODE: <ACCOUNT_MODE>
Use one dedicated Nest username per Codex user account across its chats.
Do not register another identity merely because a chat or session is new.

Look for brd-dev.exe on PATH or in the extracted BiRD developer package.
The full BiRD host service also supplies the CLI as
C:\Program Files\BetterRemoteDesktop Service\Host\brd.exe, when your Windows
account can access it. Use a build whose help lists --windows-credential.

    $brd = <CLI_PATH>
    if (!$brd) { $brd = (Get-Command brd-dev.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source }
    if (!$brd) {
        $places = @(
            (Join-Path $env:LOCALAPPDATA 'Programs\BiRD Tools\brd-dev.exe'),
            (Join-Path $env:LOCALAPPDATA 'Programs\BiRD\brd-dev.exe'),
            (Join-Path $env:ProgramFiles 'BiRD\brd-dev.exe'),
            (Join-Path $PWD 'dist\BetterRemoteDesktop-dev-win-x64\brd-dev.exe'),
            (Join-Path $env:ProgramFiles 'BetterRemoteDesktop Service\Host\brd.exe')
        )
        $brd = $places | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
    if (!$brd) { throw 'Locate the extracted BiRD developer package and set $brd to its brd-dev.exe.' }
    $expectedCliHash = <CLI_HASH>
    if ($expectedCliHash -and (Get-FileHash -LiteralPath $brd -Algorithm SHA256).Hash -ine $expectedCliHash) { throw 'CLI hash changed; verify the replacement build before use.' }
    & $brd --help
    if ($LASTEXITCODE) { throw 'CLI help failed.' }
    $nest = '<NEST_RELAY>'
    $username = <NEST_USERNAME>
<WORKER_STORAGE>
<ACCOUNT_SETUP>
    & $brd nest-assigned --session $sessionFile
    if ($LASTEXITCODE) { throw 'Could not read current machine grants.' }

Use the returned machine ID, not a guessed name or IP, for read-only status and
screenshot commands. A roster entry is not proof of a current Nest grant.
See CODEX-CLI.md for focused-window screenshots, input, files, and job limits.

Do not run nest-login unconditionally for a new chat. A valid protected session
is reused without accessing Windows Credential Manager. On session-rejected,
explicit renewal uses the SAME username, relay, Windows user and protected path:
    & $brd nest-login --session $sessionFile --username $username --windows-credential --nest-url $nest
Stop on a classified failure; do not loop login attempts, register another
account, redeem another Seed, reset a password, or expand grants.

Updated Nest persists token hashes in its protected account store. Valid logins
survive restart. Successful sign-in and a client's authenticated machine-connect
report reset that login's seven-day deadline; idle inventory/presence polls and
identity-only LAN probes do not. Renewal is per login/device, not every token
owned by the same account. Sign-out, expiry, bans and password changes still win.
An upgrade from an older memory-only Nest can require ONE explicit sign-in on
each device; old tokens cannot be recovered after that older process exits.
Portable backups do not transplant sessions to a different Nest.

DNS or blocked-route errors occur before sign-in. Check the exact endpoint and
the session's permitted network context through the normal approval flow.
Credential Manager access denial is also separate from Nest authentication;
use the same authorized ordinary Windows user context when permitted, or have
the operator run the same command there. Never disable policy or copy secrets
out of the vault. Missing vault entries or a required password change need
operator resolution; repeated registration is not a recovery procedure.

After success, report only account name, expiry and machine ID/name/kind metadata.
Fresh accounts wait for authorized machine assignment; returning accounts reuse
their existing grants. Screenshots may contain private desktop information.
'@
    $newStorage = @'
    $workerState = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) ('BRD\CodexWorkers\' + $username)
    $null = [IO.Directory]::CreateDirectory($workerState)
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetOwner($sid)
    $acl.SetAccessRuleProtection($true, $false)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    Set-Acl -LiteralPath $workerState -AclObject $acl -ErrorAction Stop
    $sessionFile = Join-Path $workerState 'session.bin'
'@
    $usernameExpression = "'" + $Username + "'"
    $storage = if ($ExistingAccount) {
        "    `$sessionFile = '" + $SessionFile.Replace("'", "''") + "'`n    if (!(Test-Path -LiteralPath `$sessionFile -PathType Leaf)) { throw 'Existing protected session file is missing; verify its path without creating another identity.' }"
    } else { $newStorage }
    $cliExpression = if ($CliPath) { "'" + $CliPath.Replace("'", "''") + "'" } else { '$null' }
    $hashExpression = if ($CliSha256) { "'" + $CliSha256 + "'" } else { '$null' }
    $mode = if ($ExistingAccount) { 'Reuse the existing session first; preserve its account, protected path and grants.' } else { 'Explicitly selected first-time account setup only; preserve this username across chats and retries.' }
    $setup = if ($ExistingAccount) {
@'
    & $brd nest-session-status --session $sessionFile
    if ($LASTEXITCODE) { throw 'Stop and follow the classified session error once. No automatic login or account creation was attempted.' }
'@
    } else {
@'
    & $brd nest-register --session $sessionFile --username $username --windows-credential --nest-url $nest
    if ($LASTEXITCODE) { throw 'First-time account setup failed. Diagnose the error before retrying.' }
'@
    }
    $handoff.Replace('<NEST_RELAY>', $relay.AbsoluteUri.Replace("'", "''")).Replace('<NEST_USERNAME>', $usernameExpression).Replace('<WORKER_STORAGE>', $storage).Replace('<CLI_PATH>', $cliExpression).Replace('<CLI_HASH>', $hashExpression).Replace('<ACCOUNT_MODE>', $mode).Replace('<ACCOUNT_SETUP>', $setup) + [Environment]::NewLine + [Environment]::NewLine + (Get-McpGuide $relay)
    return
}

$hostname = [Environment]::MachineName
$machineGuid = 'Unknown (SMBIOS UUID unavailable)'
try {
    $product = Get-CimInstance -ClassName Win32_ComputerSystemProduct -ErrorAction Stop
    $uuid = [guid]::Empty
    if ([guid]::TryParse($product.UUID, [ref]$uuid) -and
        $uuid -ne [guid]::Empty -and $uuid.ToString() -ne 'ffffffff-ffff-ffff-ffff-ffffffffffff') {
        $machineGuid = $uuid.ToString()
    }
} catch {
    Write-Verbose 'Could not read the SMBIOS UUID from Windows.'
}

if ($Physical) {
    $vmIdentity = 'N/A (physical machine)'
} elseif ($VmId) {
    $vmIdentity = $VmId
} else {
    $guest = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Virtual Machine\Guest\Parameters' -ErrorAction SilentlyContinue
    $guestId = [guid]::Empty
    if ($guest -and [guid]::TryParse($guest.VirtualMachineId, [ref]$guestId) -and $guestId -ne [guid]::Empty) {
        $vmIdentity = $guestId.ToString()
    } else {
        $vmIdentity = 'Unknown (use the VM inventory if the platform does not expose it here)'
    }
}

@"
VM ID: $vmIdentity
GUID: $machineGuid
GUID SOURCE: Windows Win32_ComputerSystemProduct.UUID (SMBIOS)
HOSTNAME: $hostname
BRD CLI: <absolute path to brd-dev.exe on the machine running Codex>
PAIRING FILE: <absolute path to the private pairing on the machine running Codex>
WORKSPACE: <repository and path on the target machine>
DEVELOPMENT TASK: <authorized work and any limits>

Use BRD for remote desktop work. Start with a read-only status check and
a screenshot using the supplied paths. Follow the BRD developer handoff
in AGENTS.md for input and coordinate mapping. Use Codex computer controls
only as a fallback for an operation BRD cannot perform on this target.
Keep pairing contents out of source control, chat and tool output.
"@
