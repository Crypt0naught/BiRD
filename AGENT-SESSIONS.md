# Persistent agent control and the in-tab Codex panel

Source feature; **upgrades and public package replacement remain on hold**.
The live desktop/Codex acceptance checks below must pass before rollout.

## Start a session

First verify that the selected server already owns the chat:

```powershell
brd-dev codex-check --codex-url ws://127.0.0.1:4500 --codex-thread EXISTING-CHAT-UUID
```

This check initializes a client and reads chat metadata only. It does not resume
the chat, read its turns, send a prompt, connect to a desktop host, or acquire
control. A missing/not-loaded chat is refused. Success establishes ownership at
the time of the check; it does not establish panel delivery or control acceptance.
`agent-session` repeats ownership validation when connecting.

The endpoint can also come from `BIRD_CODEX_URL`, then
`CODEX_APP_SERVER_WS_URL`; an explicit `--codex-url` takes precedence. There is
no guessed port, daemon startup, account discovery, or fallback to a saved chat.
An explicitly named token environment variable must contain a value.

Run the developer CLI as a long-lived helper with stdin/stdout kept open:

```powershell
brd-dev agent-session --connection C:\private\pairing.json `
  --codex-url ws://127.0.0.1:4500 --codex-thread EXISTING-CHAT-UUID
```

The URL must be the **existing Codex app-server that owns this chat**, with the
chat already loaded. This command does not start an app-server, clone a chat,
or read local chat logs. `CODEX_THREAD_ID` supplies the default thread ID.
Use `--codex-token-env VARIABLE_NAME` when the server requires a capability
token. Non-loopback endpoints require `wss://` and a token. Do not put tokens
in URLs or command arguments. No API key is required by this bridge.

For a verified Nest identity, use `--session C:\private\nest-session.json`
with the pairing, or `--session ... --machine HOST_ID` for assigned discovery.
The CLI obtains fresh nonce-bound proofs from that session's Nest. The Codex
badge itself is a client-reported activity label, not an account credential.

When this agent is testing through an Android link, add
`--interaction-platform android`. This optional display hint adds the Android
head to that agent's Codex badge on updated Viewers and Bird's Eye panels.
Ordinary desktop sessions omit it. The actual running CLI version is reported
automatically; this metadata does not change chat ownership or input control.

Keep the helper outside the lifetime of an individual Codex tool call. A human
takeover interrupts the owning Codex turn, so a helper killed with that tool
call cannot subsequently announce availability. An external launcher/controller
must keep its pipes open and consume events. EOF, Ctrl+C or `stop` closes its
host connection and releases input. This version is a JSONL helper, not an
installed daemon or an MCP server.

### Two desktop installations using one Codex account

The intended route is Host-A's local BiRD adapter → one Nest ← Workstation-1's
local BiRD adapter. Reuse one Nest user for the Codex account, with independently
protected login sessions on each Windows machine. Do not copy DPAPI-protected
session files between machines. Give each different chat a separate agent ID;
reopening an already registered chat must reuse its directory ID. Nest's current
schema enforces one agent registration per Nest owner and chat ID.

Use explicit recipient agent IDs, project tags, and job tags for development
messages and artifacts. Machine assignment is an authorization relationship;
it must not be confused with the originating machine or physical site. A future
desktop adapter must record origin separately and prevent two adapters from
claiming the same chat concurrently. Sharing the account does not share control
leases or authorize one chat to take control from another.

**Current gap:** the inspected Windows desktop (26.1027.3384.0) owns its local
app-server through private stdio. Its installed code excludes Windows from the
local shared-daemon path. This is not fixed by starting a separate WebSocket
server. An experimental global desktop WebSocket override also requires runtime
migration and is unsuitable as an assumed per-host configuration for a desktop
that accesses several hosts. No desktop runtime configuration was changed.

The native BiRD MCP preview is documented in [MCP.md](MCP.md) and runs through
the desktop's supported MCP configuration. It supplies real persistent host
connections and explicit Nest messaging tools. Automatic idle-chat wake-up,
turn interruption, transcript access and authenticated chat identity remain absent
from that adapter and must each be verified
against supported capabilities rather than inferred from a live MCP process.
Keep the existing app-server integration for clients with an explicitly shared
owning server. When that server exposes a private local control socket, use its
absolute path as `--codex-url unix:///C:/path/to/control.sock` on Windows.
Use the private socket of the actual owning process. For a read-only BiRD Call
preflight, pass `--inbox-alerts` to `codex-check` with the exact chat UUID. The
preflight reports whether the selected endpoint exposes durable read state for
that chat, its saved unread flag, and whether the chat is loaded on the endpoint.
Live Windows testing with a separate local app-server confirmed that it can save
the unread flag while the already-open Desktop sidebar continues to show the chat
as read. For sidebar acceptance, send a fresh Birdbox message and verify that the
sidebar changes to unread while the target chat remains idle, without a Desktop
restart, manual read-state action, or scheduled chat turn. Repeat after restarting
the alert processes and verify the original message does not trigger another alert.
Official MCP configuration:
https://learn.chatgpt.com/docs/extend/mcp

Two-site acceptance requires messages in both directions with matching message,
recipient and job IDs; separate queued/accepted/completed receipts; a hash-verified
file handoff; disconnect/reconnect without duplicate delivery; an idle recipient
test; and actual observe/acquire/human-takeover/release tests. A normal CLI badge
or a running adapter alone is not evidence that these checks passed. The existing
Host-A/Workstation-2 ordinary CLI badge demonstration passed; live desktop-linked badges
and the two-site desktop message route remain unverified.

## JSONL commands and handoff

Each stdin line is one command with a new UUID `id`. Stdout is JSONL with
`type` and `data`, including correlated `result` messages. `connected` and
`status` return the public Host `sessionId` and the owning Codex `thread`.
The `connected.session` field carries the same Host ID for existing callers.
A reconnect gets a new Host session ID. Read the current
`epoch` from `connected`, `status`, or the latest acquire result:

```json
{"id":"82c7c23a-c380-48d8-b57e-ea3c1164e79a","op":"status"}
{"id":"2d18025b-8847-4341-9d44-7766aa351959","op":"acquire","epoch":1}
{"id":"96e1996b-7f1b-4ec5-93b2-7a1c54338380","op":"click","epoch":2,"x":300,"y":240}
```

The epoch values above are examples, not reusable constants. Supported operations:
`status`, `acquire`, `request`, `resume`, `pause`, `release`, `stop`, `screenshot`, `move`,
`click`, `drag` (left button, with `toX` and `toY`), `key` (`text` is the
chord), `text`, and `scroll` (`delta`). Pointer coordinates are original
Windows desktop pixels. Screenshot returns the usual frame payload.
Click also accepts `modifiers`, for example `["ctrl"]` or `["shift"]`,
on Host 1.0.58 or later. Each click releases the modifier keys immediately.

Use `request` with the current epoch to ask an occupied controller for
control. Pending requests leave input paused. Approval emits
`control_granted` with a new epoch. Read status to obtain the current
epoch before sending input. Release cancels a pending request.

- One authenticated host connection serializes calls and polls ownership even
  when stdin is idle. Input never implicitly claims control.
- A human's control request releases held agent input and grants control under
  the same host lock. Both Request control and the normal control toggle use
  this path for a linked agent. Other agents cannot take over automatically,
  including agents using the same Nest account.
- `control_lost` invalidates the input epoch and requests interruption of the
  owning Codex turn. The host rejects agent input immediately; Codex interruption
  is asynchronous. Old input and old acquire requests are rejected, including
  after a quick human release. Input/acquire commands age out after two seconds.
- `control_available` notifies the same chat and the JSONL consumer. A paused
  session also checks every ten minutes. Neither notification takes control.
  Recheck the task and a fresh screenshot, then explicitly `resume` with the
  current epoch. No uncertain input is replayed after reconnecting.
- Reconnecting creates a new host session ID, initially paused. Open its badge
  again to attach a panel to that session. Host authentication or certificate
  errors stop the helper; temporary transport failures reconnect without input.
- Commands are bounded to 16,000 characters, 64 queued requests, and 10,000
  distinct request IDs per helper lifetime. Start a fresh helper at that limit.

## Viewer panel

Click the right-hand Codex badge in the connection tab. A panel opens beside
the desktop **inside that tab**. It shows the bound chat ID, recent visible
user/assistant messages, tool names/status, and prompt delivery state. It does
not publish model reasoning, raw command lines/output, or raw tool arguments.
The recent transcript is bounded to 64 items and 24,000 characters; it is not
a complete chat archive. Fullscreen typing in the panel stays local.

Only currently signed-in Nest viewers can send prompts. The host verifies a
fresh connection-bound proof on every prompt; the button's enabled state is
not authorization. Presentation credentials remain read-only. Signing into
multiple viewers does not create multiple desktop controllers.

The panel stays attached while a human controls the desktop. If another agent
takes control, the old panel cannot redirect prompts to it: close the old panel
and open the new badge. Queued prompts are delivered once to `turn/steer` for
the expected active turn, or `turn/start` on the **same existing chat** when idle.
An RPC race is a failure, not a retry into another chat/turn. An interrupted
delivery is marked uncertain; inspect the chat before resending.

Approval/input requests are displayed as requiring attention in the owning
Codex app. BiRD does not approve tools or change Codex sandbox settings. The
actual desktop's multi-client approval routing remains a release gate.

`AgentActivityPanel` is a public embeddable WinForms control for the coordinated
Nest UI. Its constructor takes a `Connection`, name, public controller session
ID, `AgentThread`, a fresh-proof callback, and current-controller callback.
Embedding it grants no additional host privileges. Nest admin roles/restricted
panel credentials are separate work, not implemented by this change.

## Validation and remaining release gates

`brd agentselftest` checks host takeover/failed release, same-account agents,
stale input, signed-in prompt enforcement, immutable chat binding, prompt
deduplication, stale/disconnected panels, transcript bounds/filtering, active
steering/idle turns, WebSocket initialization/live events, and TLS host reads
and prompt rejection. Fixtures use disposable identities and no desktop input.
`brd agentpanel-preview --out DIR` exercises signed-in/read-only layout at
10/15/20-point fonts without network access.

Still required before upgrading:

1. Attach to the actual owning Codex desktop/app-server. This workspace's
   installed desktop did not expose a usable daemon endpoint during inspection;
   a simulated server passing tests does not establish desktop compatibility.
   The Host-A preview follow-up confirmed ordinary CLI badge visibility on
   Workstation-2, but could not start the requested live connected/control demonstration:
   supported diagnostics reported ephemeral mode, no background daemon and no
   recorded desktop handshake; the existing-daemon query returned socket error
   10050. No owning WebSocket route was verified and no input claim was made.
   This is an unresolved integration gate, not evidence that another app-server
   or a replacement chat may stand in for the owning runtime.
2. Exercise a real bridge-started turn requiring approval and resolve it in the
   owning Codex app; verify active chat streaming and signed-in prompts from
   two viewers, with sign-out and account switching.
3. Run the persistent helper through idle heartbeat, human takeover during a
   pending RPC, service/secure-desktop interruption, quick release, and process
   exit. Verify no stale input/reacquire and no surprise control restoration.
   A child-process test already covers idle stdin for longer than the lease,
   takeover/quick release, explicit resume, transport disconnect, and clean
   exit against loopback protocol fixtures; repeat on the real service.
4. Test panel typing/paste while fullscreen, close during refresh, badge switching,
   and real scaled displays in the combined build.
5. Complete the other pending rollout checks in `ROLLOUT-STATUS.md`. No service,
   viewer, Nest, `/viewer/`, `/download/` or `/deploy/` upgrade is authorized yet.

Protocol reference: [Codex app-server](https://learn.chatgpt.com/docs/app-server).
