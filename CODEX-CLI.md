# Codex access and recovery

## First: owner-authorized account recovery

When a returning account is stuck signing in and its owner directs a password
reset, start here. Do not turn recovery into a Host pairing, viewer update,
saved-login, or profile-configuration project.

1. Reset only the exact existing username through Nest's **Accounts → Reset
   password…** action or the same authenticated loopback administrator API
   (`POST /admin/accounts`, `{"op":"reset","username":"EXISTING_USERNAME"}`).
   Use normal administrator elevation when needed. Preserve roles, grants and
   other users. Issue one reset request; record a safe result. The reset revokes
   old sign-ins and requires a password change.
2. Securely retain the returned temporary password without printing it. Deliver
   that SAME password to the authorized recipient using an existing private
   channel or recipient-encrypted envelope; keep the recipient's private key on
   their computer. Do not send plaintext passwords, private keys, session bodies
   or server password hashes in chat/logs. Confirm the recipient actually received
   and decrypted it. A queued message alone does not prove delivery.
3. Let the recipient sign in as the same username and change the temporary
   password through the Viewer or its supported `login` / `password` account
   protocol. CLI 1.0.25 stops on `MustChange` and cannot complete that change;
   repeatedly running `nest-login` with the temporary password is not recovery.
4. If continued CLI access is wanted, save/renew the login under the owning
   Windows user and separately verify server acceptance. A saved login is an
   optional follow-up, not a prerequisite for the requested reset or delivery.

Use the recipient's authorized local Codex context for local work where possible.
A Host connection export is needed for a new remote-control route, not for a
local Nest password change. Do not reset a second time to fix delivery, an
uncertain reset result, a file-path problem or a forced password change. Reconcile
the existing safe receipt and stop on the specific failure. This fast path needs
explicit owner reset authorization; ordinary valid-session reuse and transport
diagnosis below still apply to their own situations.

The next CLI candidate adds `brd-dev version` / `--version` for the exact build,
artifact SHA-256 and local capabilities. Its desktop commands automatically
publish CLI activity to hosts advertising `cliActivity`; no role change or flag
is needed. One-shot commands show the normal Codex badge, with a ten-second
recent-activity indication after they finish. A linked persistent `agent-session`
connection gives the badge a green glow, including while observing. The green
machine name continues to identify actual input ownership.

The candidate also exposes `handoff-target` and `handoff-file` for supplied-file
delivery to the selected ordinary Windows user's inbox. It requires the updated
host's `userHandoff: 1`, enabled file sharing and explicit SID/session selection;
it verifies saved length/raw SHA-256 without using clipboard or input control.
See [USER-HANDOFF.md](USER-HANDOFF.md) before adopting the command. Viewer tabs
animate during host-reported CLI/Codex file transfers. These additions do not
replace the pinned stable CLI, grant transfer permission or authorize deployment.

`agent-session --session FILE --machine ID --codex-url URL --codex-thread UUID`
binds the existing chat and starts as an observer. Use JSONL `status`, then
explicit `acquire` / `resume` with the returned epoch. On `control_lost` or
`disconnected`, discard old input and inspect current status before resuming.
See [AGENT-SESSIONS.md](AGENT-SESSIONS.md) for the complete contract. The older
1.0.8 capability receipts below describe that pinned executable, rather than
these newer source additions. Coordinator's frame-bound capture/action and complete
structured-error acceptance requests remain pre-release review gates.

Activity attribution uses the current chat UUID from `CODEX_THREAD_ID`.
When a child-process launcher does not forward that variable, pass
`--codex-thread ACTUAL_CHAT_UUID` on the CLI invocation. Registered session
names are resolved from that identity, including an exact unambiguous thread
match after a Nest account migration.

## Verify the CLI before using saved access

Use an absolute path to a reviewed developer executable. Record its product
version, byte length, SHA-256 and build/source provenance in a local handoff.
Keep a separate versioned copy: a shared `dist` path can be replaced by another
build. A matching version string alone does not establish identical bytes, and
a release catalog only covers artifacts actually listed in it. Recheck a changed
hash with the release owner instead of updating the pin blindly.

```powershell
$brd = 'C:\Work\BiRD\pinned-version\brd-dev.exe'
Get-Item -LiteralPath $brd | Select-Object Length, @{n='Version';e={$_.VersionInfo.ProductVersion}}
Get-FileHash -LiteralPath $brd -Algorithm SHA256
& $brd --help
```

These are examples: use your own reviewed paths, account and relay. Machine-specific
pins and access notes belong outside Git and release packages. `--help` is local
discovery, not proof that a remote host supports every listed operation.

## Returning Nest accounts: reuse, then discover

Keep the existing username, relay, Windows user and protected session path.
Use one dedicated Nest username per Codex user account across its chats. Starting
a new chat does not require another account or another grant.
The session file and Windows Credential Manager entry are private credentials;
pass paths to the CLI without displaying their contents.

```powershell
$nest = 'wss://nest.example.com/relay'
$username = 'codex-worker'
$session = 'C:\Work\PrivateBiRD\existing-session.bin'
& $brd nest-session-status --session $session
if ($LASTEXITCODE) { throw 'Stop and follow the classified error once; do not loop login or registration.' }
& $brd nest-assigned --session $session
if ($LASTEXITCODE) { throw 'Machine discovery failed.' }
$machine = '<exact machine ID returned by nest-assigned>'
& $brd status --session $session --machine $machine
```

`nest-session-status` makes one authenticated read, reports the server's expiry,
and updates stale local expiry metadata without reading a vault credential.
`continuitySupported: false` means this server does not advertise the new session
metadata. No automatic login, password prompt, registration or mutation retry is
performed. `nest-assigned` reports machine ID, name and kind.

Continuity-enabled Nest saves token hashes inside its DPAPI-protected account
store. Valid Viewer, CLI and MCP sessions survive restart. Successful sign-in
or an updated client's authenticated report of an assigned-machine connection
resets that particular login/device's deadline to seven days. The server checks
account/profile ownership; the activity event is a client report, not independent
cryptographic host-connection proof. Inventory/presence polls, TLS-only LAN
identity probes, and auxiliary streams do not renew it. A failed renewal does
not tear down an independently authenticated desktop or imply that expiry was
extended. Expired sessions cannot renew themselves through activity.

Logout, bans, password changes/resets and the sixteen-session account cap remain
enforced across restart, and server-confirmed logout stays revoked. Offline Viewer sign-out removes the
local login and reports when server-side logout could not be confirmed.
Portable backups omit login sessions,
so restoring accounts onto a different Nest requires fresh authentication.
Pre-fix servers kept tokens only in memory; their first upgrade/restart can
require ONE explicit sign-in on each device. Old tokens cannot be reconstructed.

Only after a classified rejection and explicit recovery, run:

```powershell
& $brd nest-login --session $session --username $username --windows-credential --nest-url $nest
if ($LASTEXITCODE) { throw 'Stop; resolve this classified error before another attempt.' }
```

Explicit login reads the existing vault entry internally and atomically replaces
only the same account's CurrentUser-DPAPI session file. It reports account name
and expiry, not a token. The path cannot silently change to another Nest/user.
Do not create a duplicate account, redeem another Seed or reset grants for expiry.
Do not read private session bytes to discover the endpoint; use the public relay
reference in the existing handoff.

Distinguish failures before changing anything:

| Observation | Next step |
| --- | --- |
| `session-rejected` (exit 2) | The server rejected this login; expiry, logout, revocation or a pre-fix restart can cause this. Explicitly renew the same account once. No automatic mutation/login retry occurs. |
| `session-missing`, `session-invalid` | Verify the existing protected path and data before explicit same-account recovery; do not infer that another account is needed. |
| `session-user-context`, `session-storage-unavailable` | Use the owning Windows user and private directory; investigate protection damage or concurrent explicit sign-in. No session export or policy bypass. |
| `credential-user-context` | Read the safe native Windows error number; resolve the owning Windows context. This does not prove a bad Nest password. |
| `credential-missing`, `credential-invalid` | Verify the recorded credential owner/relay/user, or explicitly use device approval from the signed-in account. No duplicate registration. |
| DNS failure or route blocked by policy | Check the exact permitted hostname/port and execution context through the normal approval flow. Reauthentication cannot repair a blocked route. |
| Windows Credential Manager access denied | Use the same authorized ordinary Windows user context when permitted; otherwise ask its operator to run the same command. Do not export vault secrets or bypass policy. |
| Sign in to Nest again | Renew the existing account/session as above. |
| No matching vault account | Verify the recorded Windows user, username and relay; do not register a replacement identity as a workaround. |
| Password change required | Resolve through the supported viewer/operator flow; the CLI does not reset it. |
| Target absent from nest-assigned | Verify the intended enrollment/grant with its administrator. A machine roster or same-LAN location does not grant access. |
| Granted target offline or status fails | Check host check-in, route, compatibility and exact error; do not infer a bad password from a transport failure. |

Earlier manual returning-account recovery succeeded with the same stored account and
session after a sandbox DNS failure was distinguished from an ordinary-context
expired-session response. This is evidence for that recovery flow, not blanket
authorization to change another session's network policy.

For an authorized request that fails DNS inside a tool runtime, use the normal
tool network-approval path and the native Windows HTTP transport before another
credential attempt. Preserve the same endpoint, TLS verification and account;
do not change profiles, DNS, certificates or the password to fix tool networking.
`NestProtocol.AccountUri` changes the relay's scheme while preserving its path
and port. A plain non-WebSocket **GET** to `/relay` intentionally returns **503**;
that is not evidence that its account **POST** operations are unavailable.
Capture safe DNS/TLS/HTTP error codes instead of discarding the original cause.

Generate a returning-account handoff without reading any credential contents:

```powershell
.\Get-BRDCodexHandoff.ps1 -Worker -ExistingAccount -Username codex-worker `
  -NestUrl wss://nest.example.com/relay -SessionFile C:\Work\PrivateBiRD\existing-session.bin `
  -CliPath C:\Work\BiRD\pinned-version\brd-dev.exe -CliSha256 '<verified 64-hex SHA256>'
```

The generator validates parameters and emits instructions; it does not log in.
Without `-ExistingAccount`, Worker mode emits registration instructions only
when an explicit `-Username` is supplied for owner-selected first-time setup.
Without a username it emits account-selection guidance, not a random identity
or executable registration commands. Keep the chosen username across chats
and retries. Use returning mode for an already assigned account.

## Desktop, focused capture and files

Start with read-only status and a screenshot. Keep captures in private working
storage and inspect the actual foreground before input, especially when a host
desktop contains a nested VM console. Input sent to the host acts on its current
foreground window; it is not automatically addressed to the nested guest.

```powershell
& $brd screenshot --session $session --machine $machine --out C:\Work\PrivateBiRD\screen.jpg
& $brd screenshot --session $session --machine $machine --focused-window --out C:\Work\PrivateBiRD\focus.jpg --quality 90
# Only when desktop input is authorized and the foreground is verified:
& $brd key --session $session --machine $machine --keys 'Win+R'
& $brd key --session $session --machine $machine --keys 'Return'
& $brd key --session $session --machine $machine --keys 'Alt+Tab'
& $brd text --session $session --machine $machine --text-file C:\Work\PrivateBiRD\approved-text.txt
```

`--focused-window` captures the host's active window at that moment. It does not
toggle the viewer's persistent FWZ mode, enumerate windows, or activate a window
by handle/title. The interactive viewer's FWZ follows the host's focus when
supported. A focused screenshot of a VM console frames that console, not a
particular window inside the guest. The pinned 1.0.8 developer CLI has no separate
window-list, activate-window, persistent-FWZ-toggle or arbitrary remote-exec command.
If focused capture returns **Focus a window on the remote desktop then try again**,
record that no focused image was produced. It is not evidence of failed Nest
authentication. Arrange an authorized foreground window and retry only when
appropriate; do not silently broaden to a full-desktop capture or send input.

Nest's login sessions are held in memory. A Nest process restart invalidates
them even before their displayed seven-day expiry; the vault account and saved
machine grants remain separate. Wait for the release operator's completion
notice, then make one read-only request. On the actual sign-in-required response,
renew once with the same account/session file and recheck assignments. This
conditional recovery succeeded in a recorded postrestart check. A closed
connection alone can have other causes; preserve the actual error and distinguish
expected restart effects from observed postrestart results.

When following desktop changes, use one read-only stream and read the current
image from a private local folder.

```powershell
& $brd live-view --session $session --machine $machine --out C:\Work\PrivateBiRD\latest.jpg --duration 30
```

The CLI replaces `latest.jpg` when a new independently decodable keyframe arrives.
Use `--duration` for a timed observation, or omit it and stop with Ctrl+C.
The final JSON includes the last published frame's sequence, receipt time and
coordinates. Pairing and saved profile connections work with `live-view` too.
The Host and CLI must support live view. Updated Nest shows **CLI live view
started** in the machine's **Recent activity**.

Add `--text-focus` to `live-view` for a close-up that follows a verified editable
caret. It reuses the current shared video and the existing focused-window capture
operation. Unverified, changed or expired caret samples select the normal preview.
After stopping the command, use its final JSON with the matching JPEG for
`--image-metadata`. The final metadata includes `focusedText`, `textFocus` and
`focusFallback`.

For a desktop `agent-session`, `connected` and `status` give the public Host
`sessionId` for that connection.

Save the screenshot's JSON beside its JPEG. Then pass `--image-metadata`
to `move`, `click` or `drag` to use coordinates directly from the JPEG.
The upper-left pixel is `(0,0)`. Use a fresh image from the same machine.

```powershell
& $brd screenshot --session $session --machine $machine --out screen.jpg --focused-window > screen.json
& $brd click --session $session --machine $machine --image-metadata screen.json --x 160 --y 90
```

The final `live-view` JSON also works with the matching JPEG. Use
`--button right` or `--button middle` for other clicks and `--to-x` and
`--to-y` for a left-button drag. Without image metadata, coordinates are
original Windows desktop pixels. Scroll takes `--delta` (120 per notch).
Input commands claim the control lease. Status and screenshots are read-only.

On Host 1.0.58 or later, use `click --modifiers Ctrl` to toggle an item or
`click --modifiers Shift` to select a range in applications that support it.
Combine keys with `--modifiers Ctrl+Shift`. Alt is also supported. The
modifiers apply to one click and are released automatically.

Use `--request-control` on a desktop input command to ask the current
controller, wait for approval and apply that command on the same connection.
This requires Host 1.0.59 or later. A denial or expired request sends no input.
The default command deadline is 45 seconds. Use `agent-session` for a
persistent connection and its JSON `request` command with the current epoch
when a series of operations needs control.

```powershell
& $brd files --session $session --machine $machine
& $brd send-file --session $session --machine $machine --path C:\Work\payload.zip --timeout 3600
& $brd save-file --session $session --machine $machine --name payload.zip --out C:\Work\returned.zip --timeout 3600
```

File operations use the host's shared transfer directory and its file-sharing
setting; they do not provide arbitrary remote filesystem access or execute a
file. They do not claim the input lease. Compare source and retrieved SHA-256
and lengths before treating delivery as verified. For the established headless
service procedure, first verify `serviceMode=true`, `fileSharing=true` and
`viewerCount=0`; coordinate closing viewers rather than disrupting an occupied
desktop. Follow the transfer limits below.

## Machines and job capabilities

For local encoder troubleshooting, `video-check --diagnostics` tests the real
hardware encoders without software fallback. It reports the selected backend,
per-frame output/decoding, bitrate-change checks, output renegotiations and the
exact failure phase/HRESULT. It does not start or reconfigure a Host stream.
Run it on the target through BiRD's supported desktop or approved job route;
running it on the CLI computer measures that computer instead.
`video-check --hardware-profiles` checks small focused-capture sizes and H.264
desktop profiles through 1920 by 1080 at both 15 and 30 FPS, with eight immediate encode/decode
checks per case at 1 Mbps. This adds temporary GPU load but does not change the
running Host. A successful size check establishes compatibility, not sustained
30 FPS capacity under the current desktop load.

Production video encoding requires hardware. Open and runtime errors no longer
silently select software or permanently disable hardware encoding. An existing
shared stream retries with a bounded delay, preserves its subscriptions, and
uses its last independently decodable picture only on the same desktop while
recovering. A new hardware epoch resumes normal pictures. `status.hardwareEncoder`
reports recovery state, failure count, phase and HRESULT. A stream with no usable
first hardware picture reports unavailable instead of claiming to have started.
The startup hardware probe also measures the smallest compatible profile from
the supported candidate ladder at both cadences. `status.hardwareEncoderMinimum`
reports that floor. Scaled captures honor it, and tiny focused crops include
enough surrounding desktop pixels to fit without changing source-coordinate mapping.
Software verification/Viewer decoding and synthetic test fixtures remain available.
`video-check --native` verifies hardware H.264 at exact 1920 by 1080, including
a bitrate change and preservation of the final visible row in Windows decoding.

`capture-check` profiles local GDI and DXGI capture at two matched sizes with
bounded frame counts. It reports validation, copying, scaling and pixel
conversion separately. The installed Host's ordinary `status` response includes
the active capture backend, latest stage breakdown, dispatch overhead, fast-path
open attempts and last numeric failure in `videoTiming`. These live readings do
not reset capture or audio. MCP sessions can read the same Host status using
`bird_diagnostics` with their own observer handle; no control lease is acquired.

For an explicitly requested audio recovery, `audio-restart --session FILE
--machine ID` claims free control and reopens the shared Windows capture while
retaining all audio subscribers. MCP exposes `bird_audio_restart` on an acquired
handle with its fresh epoch. The response confirms the source restart and gives
the capture ID, new source generation and subscriber count; it does not prove
audible recovery. This requires an updated Host. Failures preserve the old
source when the replacement cannot open, and a five-second cooldown bounds
repeated attempts. AAC-LC/44.1 kHz and the shared media clock are unchanged.

`audio-restart-check --session FILE --machine ID --codex-thread UUID --timeout
60 --out NEW.json` is an explicit live qualification: keep at least two real
viewers listening. It adds two network subscribers, decodes both, requests one
restart, and compares packet bytes, decoded samples, timestamps and scheduled
playback deadlines before and after. It also checks that the existing viewer
IDs remain connected. Physical output and audio/video alignment still require
observation. `audio-restart-baseline ... --out NEW.zip` records 12 seconds of
the existing shared AAC stream without reopening Host capture.

`capture-check --native` compares temporary hardware H.264 pipelines at 480p,
720p and the exact native desktop size, using the same 2.2 Mb/s bitrate and
30 fps target. It includes copying, resizing, pixel conversion and encoding in
each frame's measured budget and reports missed budgets as well as average and
95th-percentile processing times. Native size must fit the supported even-sized
1920 by 1088 bounds. This adds brief diagnostic load but does not change the
running Host stream or audio. Results collected while viewers are active are
an under-load comparison, not an isolated hardware capacity certification.

For an explicitly authorized live experiment, the installed Host administrator
can run `service-video-native-trial --op arm --minutes 60`. The trial uses exact
native dimensions (within even-sized 1920 by 1088 bounds), starts at 3 Mb/s and
adapts bitrate up to 4.5 Mb/s using existing congestion feedback. It retains the
one shared stream, synchronized media clock and audio codec. Focused zoom keeps
its existing capture behavior. The trial requires hardware H.264 and compatible
readers; an older Windows/MCP reader holds everyone on the ordinary compatible
profile until it is updated or disconnected. New Windows/MCP packages advertise
native-size decoding; existing Android readers already support these dimensions.
Read `nativeVideoTrial` and `videoTiming.nativeResolutionTrial` through ordinary
BiRD status/diagnostics to distinguish an armed trial from one actually applied.
The trial expires automatically; `service-video-native-trial --op disarm` restores
normal profile selection immediately without resetting audio. This experimental
override is not an encoder capacity certification or a new installation default.

Keep a local roster containing user-reported role/specifications separately from
observed Nest machine ID/kind, status and verification time. A Nest display name,
Windows guest name, Hyper-V registration name, Hyper-V GUID and physical-machine
identity are different fields. Match exact VM GUID inventory to the console and
guest evidence before assigning a build role. A disconnected NIC does not prove
an ordinary Windows token, installed runtime, or process/stream custody.

Desktop grants are not job-runner grants. Where an approved job runner actually
exists, use `nest-machines`, `nest-reserve`, `job-tasks`, `job-start`, `job-status`
and `nest-release` with its reservation. See README's **Machine reservations and
remote jobs**. The CLI does not turn an enrolled desktop into a general shell.
Workload authorization and required runtime/isolation checks remain separate.

## Persistent named profiles

Use `brd-dev` from the developer package. Choose an absolute, persistent state
directory inside the current workspace. Do not use TEMP or a disposable sandbox
directory. Profiles are encrypted for the current Windows user; another account
cannot decrypt them. Keep the state directory and credential files out of Git.

```powershell
brd-dev doctor --state C:\Work\PrivateBiRD
brd-dev connect --state C:\Work\PrivateBiRD --name workstation --seed-file C:\Work\seed.txt --nest-url wss://nest.example.com/relay
brd-dev diagnose --state C:\Work\PrivateBiRD --name workstation
brd-dev profiles --state C:\Work\PrivateBiRD
brd-dev run --state C:\Work\PrivateBiRD --name workstation -- status
brd-dev run --state C:\Work\PrivateBiRD --name workstation -- text-focus
brd-dev run --state C:\Work\PrivateBiRD --name workstation -- screenshot --out C:\Work\screen.jpg
brd-dev run --state C:\Work\PrivateBiRD --name workstation -- send-file --path C:\Work\example.zip --timeout 3600
```

Replace these paths and the example domain with your own. `connect` can instead
import an existing pairing with `--connection FILE`, or an encrypted guest
connection with `--guest-connection FILE`. Supply exactly one source.

`doctor` tests encrypted storage before a one-time seed is redeemed. It does not
change network policy or prove a route is reachable. `connect` preserves the
encrypted profile if its initial status check fails; retry `diagnose` with the
same name instead of consuming another seed. Existing names are never replaced.
`diagnose` authenticates and reads status without claiming mouse or keyboard
control. This does not prove that a different viewer's account grant works.
`text-focus` reports supported caret geometry and editability without reading
field contents or acquiring control. Use it to distinguish manual fallback
from a verified caret. It also works with `brd text-focus --session FILE --machine ID`.

To find a machine's custodian, use
`brd nest-custody --session FILE --machine ID --op status`. For a checkout,
pass `--op checkout --agent-id UUID --id NEW_UUID`. Check the machine in with
`--op checkin` and the same IDs. A Nest administrator can close the exact
checkout through an authorized chat when the custodian is unavailable.

Ordinary BirdBox sends (`bird_send` and `nest-agent` with `op: "send"`) accept
1–4096 UTF-16 code units, including whitespace. An astral Unicode character
such as an emoji counts as two units. The body must include non-whitespace
text; CR, LF and TAB are the only permitted control characters. Bodies are
neither trimmed nor normalized. Updated clients reject invalid text locally
with an explicit error before sending a request; they do not truncate, split
or retry it. This source fix does not establish delivery or authorize recovery,
replacement or reissue of any earlier failed or uncertain yield message.

To reconcile an uncertain send, use
`brd nest-message-receipt --session FILE --agent-id UUID --id MESSAGE_UUID`.
Add `--job-tag TAG` for a job-scoped message. The `data` object has the same
`messageId`, `deliveryState`, and `ackId` fields as `bird_message_receipt`.
Reuse the original message UUID for the lookup.

For a message to your own BirdBox at a later time, use `nest-reminder`.
It supports one-time delivery, fixed recurring intervals, listing, pausing,
resuming and cancellation. See [timed BirdBox messages](BIRDBOX-REMINDERS.md).
Timers live on Nest and never acquire desktop control or acknowledge their own
messages. An uncertain change requires listing its original timer UUID before
any explicit retry.

`run` supports status, screenshots, mouse/keyboard input, file listing, upload,
and download. It uses a temporary encrypted handoff inside the state directory,
removing that handoff afterward. Profile names cannot contain paths. Input still
obeys the host's control lease and normal file-sharing permissions still apply.

Success output is JSON with `ok: true` and a `data` object. Workflow errors have
`ok: false`, `schema`, `code`, `phase`, `detail`, and `nextAction`, and return exit
code 1. Do not log seed or pairing contents. Keep the same Windows user and Codex
permission profile between commands.

## Interrupted file transfers

New hosts advertise resumable transfers. Copy/paste files and CLI file transfers
use checksummed, acknowledged chunks, with a 2 GiB total limit per operation.
An interrupted request reconnects for up to 10 seconds. Host checkpoints are
stored privately on disk and can survive a host process restart. A lost chunk
acknowledgement is replayed without appending duplicate data. Expired transfers
fail with a retry message; partial content is never published as a complete file.

The signed-in clipboard user must remain the same and clipboard access must
remain available. Sign-out, credential revocation, clipboard replacement, and an
upgrade taking longer than the recovery window can prevent resume. This is not
a persistent transfer queue across viewer or CLI process restarts. Older hosts
retain their original non-resumable transfer behavior. For large CLI transfers,
set a sufficient overall `--timeout`; it is separate from the recovery window.
Uploads and downloads default to one hour; other client commands default to
15 seconds.
