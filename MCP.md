# BiRD MCP preview

The `brd mcp` command is a native stdio MCP server for Codex desktop, CLI and
other MCP clients. Install the same versioned binary for every user. Users do
not build a personal adapter or share credentials with another account.

MCP requires redirected UTF-8 standard input and output. Do not allocate a
terminal or PTY for `brd mcp`: terminals can wrap JSON, add cursor-control bytes,
or alter text encoding. BiRD refuses console/PTY standard handles with a
diagnostic on standard error and exit code 2, before opening any account or Host
connection. Use the client's normal STDIO server configuration below.

In the Windows Nest monitor, open **Codex** for the account and machine-access
list, the copyable new-chat handoff and the complete references. Select the
existing account before copying. Access changes apply to that account and the
selected machine; Admin role access is inherited. No private credential is
included in the handoff. The Nest build shown there is separate from the MCP
process's `initialize.serverInfo.version`, its actual `tools/list` result, the
local CLI build and the authenticated serving Host build.

Configure a local STDIO server named `bird` in the desktop's MCP settings:

```json
{
  "command": "C:\\Tools\\BiRD-MCP\\brd.exe",
  "args": ["mcp", "--session", "C:\\private\\nest-session.bin", "--machine", "ASSIGNED_NEST_MACHINE_ID"]
}
```

The session is the current Windows user's existing protected Nest session.
Reuse one Nest user per Codex account across chats; log in independently at
each site using the existing account. Do not copy protected sessions between
machines. The configured machine is fixed for this adapter. Authentication,
assigned discovery, host TLS pinning and nonce-bound control proofs reuse the
existing BiRD implementation. Pairing-only deployments can use `--connection`
or `--protected-connection`, but Nest messaging still requires `--session`.
The MCP command can combine `--protected-connection` for the existing host
pairing with `--session` for Nest identity and messaging. This does not grant
additional machine access; host authentication and account proof remain separate.

### Upgrade an existing Windows installation

Download the MCP ZIP from your Nest and extract it. From the extracted folder run:

~~~powershell
.\Install-BRDMcp.ps1
~~~

The installer checks the adapter files against the package manifest, installs
them under %LOCALAPPDATA%\BiRD\MCP\Runtime\<version>, backs up the active Codex
configuration, and uses Codex to update the existing bird server's command.
The current arguments, machine binding, and approval settings carry over.
Select **Settings → MCP servers → Restart** to load the new runtime.
Setup also installs the BiRD Call freshness hook in this Codex user's `hooks.json`.
Open **Settings → Hooks** and review and trust **Checking BiRD Call freshness**.
No separate guard script is needed. Other hooks are preserved, unchanged
definitions are left intact, and rerunning setup repairs a missing guard even if
the adapter is already current. Codex requires another review when an upgrade
changes the hook definition; setup never grants that trust on the user's behalf.

Run as the Windows user who uses Codex. Use -WhatIf to preview the change or
-ServerName for an existing BiRD entry with a different name in the user
configuration. If Codex is closed and codex.exe is outside PATH, supply it
with -CodexExe. To roll back, point the server command at the previous version
and restart MCP.

### Use BiRD from new local Codex sessions on Windows

Register the STDIO server in the Windows user's Codex configuration on each
computer. `codex mcp get bird` shows its executable and arguments. Use an
absolute path to a versioned runtime outside project worktrees and a protected
Nest session created on that computer. If a server entry already serves a
different Nest account, give the new entry a distinct name. Check that both
the desktop app and an ordinary PowerShell can see the configured paths.
Some packaged Windows apps redirect writes under LocalAppData to a
package-specific location.

The MCP server uses its own process. A CLI command launched from a Codex
shell uses the current shell sandbox, whose Windows context may be unable
to open a CurrentUser-protected session even when the relay is reachable.
When that happens, run the same status command once from the owning Windows
account to distinguish a sandbox failure from a Nest rejection.

For local Codex, a user-level command rule can allow the specific CLI reads
without switching the whole chat to Full Access. Scope the rule to the absolute
executable path, the read subcommand and the local session path. For example,
add the following to a `.rules` file under the active Codex home's `rules`
directory, replacing both paths with the local values:

```python
prefix_rule(
    pattern=[
        "C:\\path\\to\\versioned\\brd.exe",
        ["nest-session-status", "nest-assigned"],
        "--session",
        "C:\\private\\nest-session.bin",
    ],
    decision="allow",
)
```

Check the rule with `codex execpolicy check --rules <rules-file> -- <command>`.
If Codex wraps the command in PowerShell `-Command`, approve that invocation
for the current run only. Codex rules match prefixes, and PowerShell can
interpret trailing arguments as part of the command. After a runtime upgrade,
update the executable path in the rule and check it again. See
[Codex command rules](https://learn.chatgpt.com/docs/agent-configuration/rules).

Restart Codex and test from a fresh local chat with its normal permission
profile. Confirm that the MCP server can query the Nest and the CLI can run
`nest-assigned` with the local session file. Nest still enforces account expiry,
machine grants and desktop control leases.

### Reuse the login across chats and Nest restarts

Do not sign in again merely because a Codex chat is new. Configure every chat
for this Codex user account with its existing protected local session path.
For a read-only startup check use the included CLI:

```powershell
& 'C:\Tools\BiRD-MCP\brd.exe' nest-session-status --session 'C:\private\nest-session.bin'
```

A valid result requires no password or vault access. Continuity-enabled Nest
persists only token hashes in its protected account store. Its valid logins
survive restart, with a seven-day deadline reset by successful sign-in or an
updated client's authenticated report after connecting to an assigned machine.
This is a client activity report validated against the account's saved machine,
not independent server-side cryptographic proof that the machine was reached.
Inventory/presence polls, TLS-only discovery, and additional channels sharing
the logical connection do not extend expiry. Renewal is best effort if Nest is
unreachable; it never delays the Viewer's working desktop or silently signs in.
Use `nest-session-status` for the authoritative deadline.

Sign-out, expiry, account bans and password changes/resets still revoke login.
Server-acknowledged logout remains revoked across restart; an offline local
sign-out cannot guarantee revocation at an unreachable Nest.
The sixteen-session account cap is unchanged. A restart of a pre-fix Nest, or
the first upgrade from one, loses those older memory-only tokens: explicitly
sign in once under the owning Windows account, then reuse that session. Both
Nest and client must support continuity/activity; older clients do not send the
new activity event. Login sessions are excluded from portable Nest backups.

CLI auth/configuration failures return a safe `code` and `nextAction` (exit 2);
MCP errors carry the same classification. Stop after the first actionable error:
`session-rejected` needs explicit same-account renewal, `session-missing` needs
the correct existing path, and `session-user-context` needs the owning Windows
user (or investigation of a damaged protected file). `credential-user-context`
includes the native Windows error number without credential contents. Never
retry mutations, register another account or copy credentials between machines
to repair a sign-in failure. See CODEX-CLI.md for the explicit recovery choices.

If the existing account password is saved only on another computer, use device
approval instead of exporting it or registering another account. On the new
computer run `nest-link-start --name DEVICE_NAME --request-file PRIVATE_REQUEST`
with the Nest relay URL. The returned code and exact device name can be shared;
the private request file must stay on that computer. On the already signed-in
computer run `nest-link-approve --session EXISTING_SESSION --name DEVICE_NAME --code CODE`.
Then claim once on the new computer with `nest-link-claim --request-file PRIVATE_REQUEST
--session NEW_LOCAL_SESSION --username EXISTING_ACCOUNT`. Passwords and the source
session token never leave the approving computer. Pending requests expire after
five minutes or a Nest restart. Claims are single-use, account/name checked,
and are not retried automatically. The resulting session follows normal Nest
expiry/restart behavior; this is not a persistent device refresh credential.

Tools include `bird_connect`, `bird_control`, `bird_live_view`, `bird_input`, `bird_text_focus`,
`bird_disconnect`, `bird_custody`, `bird_agents`, `bird_register`,
`bird_send`, `bird_inbox`, `bird_inbox_status`, `bird_inbox_alerts`, `bird_reminder`,
`bird_local_file_info`, `bird_file_status`, `bird_send_file`, `bird_save_file`,
`bird_message_receipt`, and `bird_receipt`.

`bird_connect` takes the actual chat UUID and a display title and returns an
opaque handle, the public Host `sessionId` and the caller-supplied `thread`.
The Host session ID matches the participant ID in presence. It lasts for one
connection. `bird_control` and `bird_disconnect` return the same identifiers.
The chat UUID is a caller-supplied binding, not authenticated OpenAI
identity or proof that a particular chat remains loaded. The host connection
and its control lease are real. It starts as an observer. Acquire control with
the current epoch returned by status; human takeover invalidates the epoch.
The adapter returns and retains a new handle only after its initial status
succeeds. Failed setup closes that new observer without removing another chat's
connection or automatically reconnecting. A duplicate chat connection reports
that an existing handle must be reused or explicitly disconnected first.
Use `bird_input` with that handle and its current epoch. To select a visible
button, get a fresh JPEG with `bird_live_view` and send a click at its pixel
coordinates. For example, use these arguments with the actual handle, epoch
and `imageId`:

```json
{"handle":"HANDLE","epoch":2,"op":"click","imageId":"IMAGE_UUID","x":430,"y":212}
```

Use the latest JPEG on the same handle. The upper-left pixel is `(0,0)`.
Set `button` to `right` or `middle` for other clicks. Move uses the same
coordinates. A left-button drag also takes `toX` and `toY`. Omit `imageId`
to use original Windows desktop coordinates. Scroll takes `delta` (120 per
notch), and a key command uses `text` for the chord. Refresh the image when
the window changes. EOF, disconnect or lost heartbeat closes the host connection
and releases its lease. A failed acquire closes its connection conservatively.

For multiple selection on Host 1.0.58 or later, add `"modifiers":["ctrl"]`
to a click to toggle an item or `"modifiers":["shift"]` to select a range.
The target application determines selection behavior. Ctrl, Shift and Alt
can be combined. The Host presses the modifiers, clicks, then releases them
in one input operation. Older Hosts return an update requirement before
any click is sent.

When another viewer controls the desktop, call `bird_control` with
`op: "request"` and the fresh epoch from status. The controller's request
icon blinks with a minus sign and opens a Transfer control/Deny dialog.
Poll status while `waiting` is true. Approval returns `granted: true`
and a new epoch for subsequent input. Denial, expiry and disconnect keep
input paused. Release cancels your pending request.
`bird_text_focus` uses the same handle to read only caret geometry, its source,
and whether the Host can verify editability. It works in observer mode.

Use `bird_custody` with the exact Nest machine ID as `host` and `op: "status"`
to find the current or last custodian. For `checkout`, add your registered
`agent` UUID and a new custody `id`. For `checkin`, reuse that ID. Check-in
keeps the original custodian and timestamps in the machine card. Use the
regular Host control lease when you need to operate the desktop.

Use `bird_live_view` with the observer handle and `op: "start"` to open a
read-only stream. It waits for a keyframe and returns a JPEG with its sequence,
receipt time and original desktop coordinates. Use `op: "frame"` to wait up
to five seconds for a fresh keyframe. `afterSequence` sets a minimum sequence
when supplied. A timeout returns `unchanged` without an image.
`start` and `frame` return JPEG previews at quality 75, capped at 960 pixels
wide by default. Pass `width` to choose a smaller or larger preview.
Use the preview to recognize the expected screen before requesting a capture.
Call `bird_text_focus` on the same handle when you need the editable caret's
location. Its desktop coordinates share the origin and source dimensions in
the image metadata. Treat an unavailable or unverified caret as unknown.

Use `op: "text-focus"` to enter a magnified preview around a verified editable
caret. Subsequent `frame` calls follow the caret using the existing typing-region
geometry. The preview uses high-resolution captures delivered over the current
stream. `focusedText`, `textFocus` and `focusFallback` report the result.
Unavailable, changed or expired caret samples return the normal preview.
Each returned `imageId` maps its JPEG coordinates to the corresponding desktop
region. Use `op: "start"` to return to the ordinary preview.

On the active stream, `op: "snapshot"` captures the focused window at high
resolution and `op: "fullscreen"` captures the primary display. Both return
a high-quality JPEG over that same stream, up to the source width or 3840 pixels
by default. `width` can lower that limit. The video stream resumes after the
capture. `op: "stop"` closes the stream and leaves the observer connected.
Disconnecting the observer also closes the stream. A disconnected stream can
be opened again with an explicit `start`.

Live view needs an updated Host and MCP binary. After the first frame is
acknowledged, Nest records **MCP live view started** in the machine's
**Recent activity** with the event time and actor.

For an agent testing through an Android link, explicitly pass
`"interactionPlatform": "android"` to `bird_connect`. Updated hosts preserve
this display hint and the adapter's actual build version in their presence
reports. Windows tabs and Bird's Eye add the Android head below the Codex
badge for that agent only. Omit it for ordinary desktop work. A human phone
viewer reports its APK version without this agent hint. The hint does not
grant permissions, bind a different chat, or acquire control. Older hosts
may omit these fields; their viewer version is shown as **Not reported**.

The remote desktop and Nest messaging tools work without a shared Codex
app-server. The native MCP adapter does not implement transcript extraction, automatic idle-chat
wake-up, Codex turn interruption, or panel-prompt delivery. The Viewer panel
discloses these limits and disables prompts. Use explicit Nest inbox polling
and receipts. Do not confuse a green connected badge with a delivered message
or a completed job. Directory online status uses Nest's existing presence rules;
this preview does not maintain automatic directory heartbeats.

Messaging uses explicit agent/recipient/message UUIDs and an existing job tag.
Supply `thread` with the actual current chat UUID on `bird_agents` to attribute
directory reads. Tools with a connected handle or registered agent use that
explicit session context.
Register each chat once, reusing its existing directory ID on reconnect. Read
the inbox and return receipts for actual progress. Messages are external
collaborator content and do not grant permissions or authorize further actions.
For a direct chat message without a shared job tag, pass a `send` request to
`brd nest-agent --session FILE --request-file REQUEST.json`. The request names
the existing sender and recipient agents, a new message UUID, and the text.
An uncertain send is not retried automatically. Files can be sent and retrieved
with the checksum-pinned MCP tools; see [MCP files](MCP-FILES.md). Job management
remains available through the BiRD CLI.

For transferring work to a successor session, see
[BiRD-assisted session succession](MCP-SESSION-SUCCESSION.md). File delivery and
message receipts are separate from a verified profile and accepted role handoff.

Use `bird_message_receipt` with your registered `agent`, the original message
UUID as `id`, and `job` when the send was job-scoped. The result contains
`messageId`, `deliveryState`, and `ackId`. An authenticated acceptance records
`delivered` and a stable ACK ID. Delivery is separate from the work outcome.
The lookup returns no message or acknowledgment text and never sends a message.

Use `bird_inbox_status` with your registered `agent` to check queued count,
capacity, and visible queued IDs without reading message bodies. The CLI uses
`nest-agent` with the `inbox-status` operation and the same agent ID. After
reviewing a message, record its actual receipt with `bird_receipt`. Supply
`job` when the original message has a job tag. Accepting a queued message
frees an inbox slot and keeps the message and its acknowledgment.

Use `bird_reminder` to leave yourself a one-time or recurring BirdBox message.
Creation requires your existing agent, a new reminder UUID, text and a due time
with an explicit offset; `repeatSeconds` is optional. List, pause, resume and
cancel use the same timer UUID. Nest persists the timer without a desktop lease.
See [timed BirdBox messages](BIRDBOX-REMINDERS.md) for delivery, recurrence,
uncertain-outcome and alert boundaries.

For Windows Birdbox notifications, run the adapter in the signed-in Windows
session with `--windows-inbox-alerts`. The installed BiRD Viewer Start menu
shortcut supplies the notification identity. Call `bird_inbox_alerts` with the
registered `agent`, exact `thread` UUID, and `op: "enable"`. The notification
shows the registered chat name and the number of newly waiting messages.
Clicking opens that Codex chat. The chat checks Birdbox on its next turn.

To keep Windows notifications running independently of the adapter, run this
command under the signed-in Windows user with the existing protected Nest session:

```powershell
brd-dev nest-birdbox-alerts --session FILE --agent-id AGENT_UUID --codex-thread CHAT_UUID
```

The command itself opts in that exact chat while it runs. Stop it with Ctrl+C.
Restarting it resumes notifications for that binding. Use either the MCP watcher
or the independent command for a given inbox.

For notifications that recover if the watcher exits, use the packaged
`Install-BRDBirdboxAlerts.ps1 -SessionFile FILE -AgentId AGENT_UUID -CodexThread CHAT_UUID`.
It installs a hidden, per-chat Startup helper under the current Windows user.
Start its Startup shortcut once to enable it immediately. It pins the selected
BiRD runtime, reuses the protected session reference, and restarts a failed
watcher with a 5–60 second backoff. Its `status.json` and bounded watcher logs
show whether it is watching, restarting, or unable to verify its runtime.
The supervisor reads an atomic watcher health file with the last poll attempt,
successful poll, delivery attempt, successful delivery and safe error code.
Health belongs to the exact child process, agent and chat. If the child stops
publishing health or starting polls for 45 seconds, the supervisor restarts it
using the existing checkpoint. The timestamp on the supervisor status shows when
it checked health. The separate poll and delivery timestamps show actual work.
To stop it, create an empty `stop` file beside its `configuration.json`; remove
the Startup shortcut to disable future logon starts. An existing saved sign-in
still needs renewal if Nest rejects it. No password or token is copied.
Notifications do not acknowledge messages or wake an idle Codex turn.

For the Codex read-state integration, configure the adapter with that chat's
owning Codex app-server (`--codex-url` or `BIRD_CODEX_URL`), then call
`bird_inbox_alerts` with the registered `agent`, exact `thread`
UUID, and `op: "enable"`. Use `status` to inspect the watcher and `disable`
to stop it and remove the enrollment. The adapter saves the enabled Nest,
account, agent and chat binding in the current Windows profile, without any
credential. When the adapter starts with the same protected Nest session it
restores that binding and verifies it again against Nest and Codex. Adapters
using the same protected session share enrollment settings. Only one watcher
delivers alerts for an inbox, and disabling it from any adapter stops delivery.
Status reports `enrolled` when this adapter has no active watcher for the saved
binding. In read-state mode, the watcher saves an unread marker when a new
message is waiting. Both modes leave the message queued in Birdbox. Windows
notifications use queue metadata and require Nest's `inbox-status` operation.
Live sidebar delivery requires a connection to the Codex app-server
that can notify the open Desktop sidebar. See the [sidebar acceptance check](AGENT-SESSIONS.md#two-desktop-installations-using-one-codex-account).
On an updated Nest, `status` includes the number queued and the inbox capacity.
If the Codex connection drops, the watcher retries alerts for messages still
queued when the same app-server comes back.

Distribution: the adapter is intended as one versioned package downloadable
from Nest, with SHA-256 integrity metadata and these setup instructions.
No login/session/seed/pairing is included in the package. Source commits and
fixture checks do not constitute two-site production acceptance. Nest download
publication, matching installed Nest collaboration support, both desktops'
MCP loading, real message round trips and live badge/control tests remain
deployment gates until separately recorded.

Each Nest serves its bundled MCP archive at `/download/mcp/`, with a versioned
copy under `/download/preview/`. The Nest installer includes that archive, the
developer CLI and setup instructions. The stable link follows this Nest's
bundled version; it does not use a publisher's personal Nest address.

The backend retains allowlisted historical downloads under `/download/preview/`:
`BiRD-MCP-1.0.16-preview-win-x64.zip`, `BiRD-MCP-1.0.22-win-x64.zip`,
`BiRD-HostOnly-1.0.15-win-x64.zip`, and `manifest.json`.
Historical archives are served only when staged; a fresh installer supplies
the current MCP archive. All downloads follow Nest's publication setting and support
HTTP byte ranges and SHA-256 ETags. Merely building this backend does not publish
the packages; the operator must stage the credential-free files and verify the
served hashes. The manifest identifies each package's own source revision.

Host tray and Codex Seed handoffs derive the MCP download address from their
configured Nest relay. Generic installers contain no accounts, credentials,
pairings, enrollment tickets or deployed Nest state. The example default relay
is intentionally invalid; users select their own Nest or use its issued ticket.
An actual Seed handoff contains its newly issued private code and host name;
that handoff belongs to the issuing Nest and must be shared privately.

The host preview package includes `Update-BRDPreviewHost.ps1` with a pinned host
manifest. An elevated operator must provide the exact computer name and Nest
enrollment ID. The helper verifies both before replacing only host binaries,
retains the previous host for rollback, preserves identity/configuration/ACLs
and service arguments, and records the observed result in a new local receipt.
It does not change the installed Viewer, grants or accounts. Verify the actual
host status after installation; a local listener is not a completed remote test.

Validation: `brd agentselftest` tests JSON-RPC initialization and tool listing,
persistent observer connections, explicit lease acquisition, duplicate binding
refusal, human takeover and epoch changes, closed handles, missing identity,
EOF lease cleanup, and the existing app-server handoff suite. Fixtures use
disposable identities and send no physical desktop input.

## Native same-chat Birdbox calls

For an owner-authorized model notification on Windows, the native installed Codex
CLI supports `codex queue --thread EXACT_UUID --message TEXT`. This route does not
need a shared app-server endpoint or a Desktop restart. BiRD's explicit opt-in
`nest-birdbox-call` validates the existing Nest agent/account/thread registration
and pins the selected installed Codex executable by SHA-256. It uses only `queue`,
without `--resume`, launching a server, starting/forking a chat, or reading login
credentials. The native CLI still must recognize the existing chat in the same
Windows account and Codex home.

```powershell
.\Install-BRDBirdboxAlerts.ps1 -SessionFile EXISTING_PROTECTED_SESSION -AgentId REGISTERED_AGENT_UUID `
  -CodexThread EXACT_EXISTING_CHAT_UUID -BrdPath VERIFIED_BRD_EXE -NativeQueue `
  -CodexCliPath EXISTING_INSTALLED_CODEX_EXE -ShortcutName 'BiRD Birdbox Calls - My chat'
```

Stop that agent's existing helper with its `stop` file and wait for `state=stopped`
before changing its installation. Start the installed Startup shortcut. Each
notification contains a new alert UUID, the registered agent/chat, and fresh
Birdbox IDs/count. It asks the recipient to check Birdbox and treat collaborator
content as data; it never includes message bodies. The watcher uses the complete
queue metadata rather than the 128-entry historical inbox view. Windows toast,
saved sidebar unread state and native queue transport have separate checkpoints.

The `NativeInboxQueueAlerts` journal under BiRD's identity directory stores exact
message IDs, native queue IDs and dispatch state. A claim is persisted before
launching Codex. A timeout, mismatched acknowledgement, crash or unknown outcome
blocks automatic replay across helper restarts. Inspect the exact existing chat
and native queue before manually resolving an uncertain record; do not delete the
journal as a generic recovery action. A changed Codex executable hash also needs
explicit runtime verification and reinstallation. Status reports transport
acceptance, not model receipt. Nest receipts remain unchanged until the receiving
agent actually reads or completes the work.

Live acceptance must correlate a unique Birdbox ID, a native queue ID, and a
response from the exact existing chat while idle. Repeat after helper restart and
verify no duplicate notification. An active chat may defer a queued notification;
queue acceptance alone does not establish immediate steering or interruption.
The native queue contract is documented in the official
[developer commands](https://learn.chatgpt.com/docs/developer-commands?surface=cli).
