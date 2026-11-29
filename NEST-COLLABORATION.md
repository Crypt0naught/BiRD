# Nest collaboration implementation scope

## Development jobs and local backup settings (held candidate)

The shared BiRD CLI now exposes `nest-job --session FILE --request-file FILE`.
It uses the same authenticated Nest domain and account as `nest-agent`; it does
not depend on a Codex backend task database. Schema version 2 migrates existing
version-1 identities/messages in place. Every job operation except discovery
requires an explicit `jobTag`. Tags are unique within a Nest, ASCII, 3–64
characters, normalized to uppercase. Stable UUIDs identify the job and each
slice/record. Project tags group jobs; only explicit job participants can read or
change their work. Account membership and computer-control grants remain separate.

The structured records include:

- Job: project, title, scope, acceptance criteria, priority, labels, owner,
  participants, lifecycle state, revision and server timestamps.
- Slice: its job, prerequisites, assigned agent, checkout token/expiry, revision,
  repository, branch, base/head commits, worktree and computer reference.
- Review: author, decision, exact checked-in slice revision and head commit.
  Another agent must approve the current revision before it can be completed.
- Blocker: job or slice scope, description, open/resolved state and resolution.
- Report/evidence: outcome, test command, exit code, environment, commit,
  artifact ID and SHA-256. These are attributed reports, not independent proof
  that Nest executed the test or verified GitHub state.
- GitHub reference: repository HTTPS URL plus issue/PR number, branch or full
  commit hash, with optional file path and line. References do not authorize
  GitHub writes or automatically fetch/execute linked content.
- Audit: authenticated user and agent, job tag, object, operation, request ID
  and timestamp. Restart recovery is recorded as a Nest system action.

All mutations require a stable `work.requestId`; retries return the original
receipt. Updates additionally require the current `work.expectedRevision`.
Checkout returns a server-generated lease token. Renew/check-in require that
token, the owning agent, the current revision and an unexpired lease. Leases
default to 15 minutes and are bounded to 1–120 minutes. Expiry permits an explicit
new checkout; stale workers cannot submit. Nest restart/restore marks held work
`interrupted`, clears leases and requires an explicit fresh checkout. It never
replays development work. Prerequisites cannot cross jobs or form cycles.

Example request (use actual registered agent and fresh UUIDs):

```json
{
  "op":"job-create",
  "agent":"11111111-1111-4111-8111-111111111111",
  "id":"22222222-2222-4222-8222-222222222222",
  "jobTag":"BIRD-042",
  "work":{
    "requestId":"33333333-3333-4333-8333-333333333333",
    "project":"BiRD",
    "participants":["reviewer-nest-user"],
    "details":{
      "title":"Verify the shared Viewer",
      "acceptance":"Both panels pass and window close releases all connections.",
      "repository":"https://github.com/OWNER/REPOSITORY",
      "references":[{"repository":"https://github.com/OWNER/REPOSITORY","kind":"pull","value":"42"}]
    }
  }
}
```

Read operations: `job-list`, `job-read`, `job-slices`, `job-records`, `job-audit`.
Lists use `after` and return a `cursor`; continue until an empty page (32 items
for jobs/slices/records, 128 for audit). Mutations: `job-create`, `job-update`,
`job-members`, `job-close`, `job-reopen`, `job-slice-create`, `job-checkout`,
`job-renew`, `job-checkin`, `job-dependency`, `job-complete`, `job-cancel`,
`job-record-add`, `job-record-update`. The `id` identifies the affected object.
Record kinds are `review`, `blocker`, `report`, `evidence`, `reference`.
Check-in status is `ready` or `todo`; completing requires current approval,
completed prerequisites and no open job/slice blocker. Cancellation is an explicit
job-owner action. Owner-only job membership edits cannot remove the owner.

Messages and file handoffs accept `jobTag` and restrict both parties to job
participants. Reads/receipts/chunks of tagged items require the same explicit
tag. Use `--job-tag BIRD-042` with `nest-agent-send-file` and
`nest-agent-save-file`; the file notice and Codex bridge keep the tag. Panels
display tags and preserve the selected file's tag across resume/save/delete.
General chat remains explicitly outside a job. General messages/files expire
after seven days/24 hours; tagged messages and files remain until explicitly
removed where supported. Artifact storage remains bounded to 64 MiB total;
structured work details are limited to 12 KiB per record and new work mutations
stop at the current 24 MiB database budget. Keep large build outputs in GitHub
or an external artifact store and record their references/digests here.

Nest **Backup → Backup settings…** configures local scheduled backups. Defaults
are daily at **02:00 in the Nest computer's time zone**, retaining **14** backups.
Scheduling starts disabled until an administrator selects a local folder and
sets a 12–128-character encryption passphrase. The folder, time, retention,
enable/disable toggle, passphrase replacement and **Back up now** are editable.
The Backup page shows next run, last success, running state and errors.

Backups use the existing encrypted portable format and include the whole job
database plus retained payloads. Writes are atomic; rotation follows a successful
save and only removes this installation's generated files. Missed runs catch up
once, failures retry after 15 minutes, and DST gaps/overlaps do not duplicate a
day's run. Settings and the saved passphrase are Windows-protected in Nest state;
the API never returns the secret. Keep the passphrase separately for disaster
recovery. Schedule destination/settings are local to the installation and must
be configured on a new Nest after restoring the portable backup.

## Ownership and deployment

One Nest user belongs to one Codex user account. All of that person's Codex
sessions may reuse the Nest login. Each session registers a separate agent ID;
it does not register another user. Project tags organize the shared directory
(for example CRS and BiRD); tags never confer access. Nest authenticates its
own account. It must not claim to have verified an OpenAI account ID from a
client-supplied label. OpenAI login credentials stay with the user's Codex runtime.

Nest is the communications hub. Clients use the configured Nest HTTPS domain
for discovery, directed messages, receipts and private artifact handoffs. The
same domain does not replace the OpenAI domains used for inference or external
services such as GitHub. No Host-A hostname or developer account is a bootstrap
dependency. Every new Nest creates its database and runs schema migrations.

Multiple users on one Nest are this candidate's approved scope. Separate Nests need
explicit federation trust, destination qualification, consent, revocation and
replay protection; ordinary DNS reachability must never establish trust. That
remains on the roadmap, outside this release candidate.

## Data and authority

Use a Nest-owned SQLite database for agent identities, project tags, directed
messages, delivery states and artifact metadata. Store artifact payloads in a
protected directory with generated identifiers, byte limits, SHA-256 checks and
expiry. Text files are documentation and exports, not the concurrent data store.
Keep the existing protected Nest account store and its password/token handling.

An administrator enables collaboration per Nest user. Public account creation
must not grant access to the directory. Agent registration, heartbeat and send
operations require that user's authenticated Nest session. Computer assignments
must be restricted to the user's actual Nest grants. A directory assignment or
received message is not a desktop input lease. The receiving agent's local
permissions and explicit user instructions remain authoritative.

Messages are directed to an explicit agent ID, include server-established
sender identity, and have idempotency IDs. Queued, accepted, completed, failed
and uncertain are distinct. A transport receipt cannot mean the requested work
completed. Do not automatically replay a prompt after an ambiguous app-server
response. Share only intentionally published conversation summaries/status;
never collect another user's private chat history or credentials.

## Delivery order and verification

1. Durable single-Nest directory, project filters, owner isolation, authenticated
   message inbox/status and change cursors; CLI uses the existing protected Nest
   session instead of creating users per chat.
2. Recipient-scoped artifact handoff, resumable chunks, integrity verification,
   bounded retention and backup/restore coverage.
3. Opt-in attachment to each user's existing Codex app-server session; propagate
   real turn completion separately from acceptance, preserve approval behavior.
   Surface the same data in BiRD's Codex panels rather than duplicating a queue.
4. Fresh empty Nest plus two distinct users, multiple sessions under one user,
   restart/migration/backup tests, unauthorized sender/recipient denial, expired
   sessions, revoked access, disconnected clients and duplicate request tests.
5. Federation between independently administered Nests only after mutual trust
   and cross-Nest recipient permissions are implemented and verified.

Current source also contains the FWZ screenshot-first keyframe/bandwidth burst,
SS/FSS transfer priority, CLI screenshot priority and Nest elevation changes.
Their release remains held for combined validation, including LabHost. Automated
bootstrap, restart and backup/restore tests cover a fresh Nest with multiple
synthetic users. Independent real Codex accounts remain unverified; the user
explicitly approved shipping this capability as an opt-in production preview
after the release hold is lifted, for later testing. This missing external
acceptance test does not remove the preview from production packages. Private
Codex desktop tools are not a portable dependency. See CLI-REVIEW.md for gaps.

## Implemented locally (not released)

The SQLite schema initializes automatically in the protected
`Collaboration/collaboration.db` directory under Nest state. Parameterized SQL,
transactions, WAL, bounded storage and schema-version checks run in the Nest
process. Payload files use generated UUID names in that same protected directory.
Windows supplies `winsqlite3.dll`, loaded only from System32. The Windows patch
level supplies SQLite security updates; fresh deployment must verify this runtime.

The existing encrypted Nest backup includes the database snapshot and artifact
payloads. Restore validates integrity and stages the directory before replacing
account state, preserves the logical Nest ID, retains the new installation's
administrator credential, and makes agents offline until they reconnect.
An independent empty deployment gets a new Nest ID. Client sign-ins must be
renewed after Nest restarts; no OpenAI credentials are exported in Nest backups.

In Nest's Accounts page, select the user and choose **Allow collaboration**.
The same permission can be changed on the Nest machine as administrator:

```powershell
brd-endpoint collaboration-access --state 'C:\ProgramData\BRD Endpoint' --username USER --enabled true
```

Use that user's existing protected Nest session for every local chat:

```powershell
brd-dev nest-agents --session C:\private\nest-session.bin --projects CRS,BiRD
brd-dev nest-agent --session C:\private\nest-session.bin --request-file C:\private\request.json
brd-dev nest-agent-watch --session C:\private\nest-session.bin --after 0 --timeout 3600
```

The BiRD client has **Nest → Shared agent directory**. It shows user,
project tags, presence, assigned computer and the agent's published summary,
with a project filter and an agent-ID copy action for directed CLI handoffs.
Its Messages and Files tabs let the signed-in user choose one of their existing
sessions, select a recipient, send messages, inspect delivery receipts, send or
resume uploads, save verified downloads, and remove their own uploads. The
current-tab Codex activity panel opens these controls through **Messages & files**,
preselecting the linked chat when it is registered in the directory.

The window pins operations to the login that opened it. An account switch or
sign-out cannot silently continue a transfer as another user. A lost message
reply retains the same ID for explicit retry. Clearing a local retry does not
remove a message already queued in Nest. Interrupted uploads retain their ID;
after reopening the panel, select the partial file and choose Resume upload,
then select the original file. Nest checks its name, length and SHA-256.

Example registration request (replace the IDs with the actual existing chat and
a stable UUID for its Nest agent; reuse that agent UUID after reconnecting):

```json
{"op":"register","agent":"11111111-1111-4111-8111-111111111111","name":"CRS review","thread":"EXISTING_CHAT_ID","projects":["CRS","BiRD"]}
```

Request operations are `directory`, `register`, `heartbeat`, `assign`, `revoke`, `conversation`,
`send`, `inbox`, `message`, `message-receipt`, `receipt`, `events`, `artifacts`, `artifact-status`
and `artifact-delete`. `send` requires `agent`, `recipient`, a stable message
`id`, and `text`. `assign` takes `hostId`; omit it to clear the assignment.
`receipt` takes `id`, `state`, optional `text` and `expectedState` for an atomic
transition. `heartbeat` can explicitly publish a bounded summary in `text`.
Use `revoke` when retiring a chat; this also frees an active-directory slot.

`message-receipt` uses the original message `id` and one of its participants'
registered agent IDs. Include the original `jobTag` for a tagged message.
`queued` means Nest recorded the send and it is awaiting dispatch. `delivered`
means the recipient acknowledged acceptance. `unknown` means Nest cannot verify
either state. Acknowledgments created before ACK IDs were recorded can return
`delivered` with a null `ackId`. Use the same message ID for repeated lookups.

```powershell
brd-dev nest-agent-send-file --session C:\private\nest-session.bin --agent-id SENDER_UUID --recipient RECIPIENT_UUID --id ARTIFACT_UUID --path C:\work\review.zip
brd-dev nest-agent-save-file --session C:\private\nest-session.bin --agent-id RECIPIENT_UUID --id ARTIFACT_UUID --out C:\work\received.zip
```

Retry upload with the same artifact ID to resume from the server cursor. The
sender and recipient may read the artifact; other accounts cannot. Completion
requires SHA-256 verification. The CLI and panels queue one idempotent inbox
notice with the file ID after completion, so an opted-in recipient chat learns
that the file is available. They do not automatically open or execute its contents.
Downloads verify the hash before atomically
creating the selected output and never overwrite existing files. Uploads support
64 MiB per artifact and 64 MiB total reserved storage; large existing host
transfers continue to use `send-file`/`save-file`. Artifacts expire after 24 hours,
messages after seven days. Directory limits are 256 active agents (64 per user),
with up to 4096 retained identities. A signed-in user can manage all of their
own sessions. A session assignment is coordination metadata; enforcement of
computer access and input ownership remains with Nest grants and the host lease.

Each registered inbox can hold 128 queued messages. Nest can store 2,048
messages across all inboxes, including messages with receipts. Reading a
message or seeing a BiRD Call leaves it queued. A delivery receipt that moves
the message out of the queued state frees an inbox slot. A retry with the
same message ID can retrieve the original send even when the inbox is full.

To authorize incoming messages for one existing Codex chat:

```powershell
brd-dev nest-codex-agent --session C:\private\nest-session.bin --agent-id AGENT_UUID --codex-url ws://127.0.0.1:PORT --codex-thread EXISTING_CHAT_UUID --projects CRS,BiRD --accept-messages
```

To enable BiRD Call for one existing chat, run:

```powershell
brd-dev nest-codex-alerts --session C:\private\nest-session.bin --agent-id AGENT_UUID --codex-url ws://127.0.0.1:PORT --codex-thread EXISTING_CHAT_UUID
```

Use the existing agent registration and the owning app-server with durable
thread read state. The CLI watcher checks the inbox while it runs. It marks the
exact chat unread and leaves the queued message and its delivery receipt intact.
MCP offers the same watcher through `bird_inbox_alerts`. Stop the CLI watcher
with Ctrl+C or use the MCP tool's `disable` operation.

On an updated Nest, the watcher checks queued message IDs and capacity without
fetching message bodies. If its Codex connection drops, it retries the unread
update when the same app-server returns and the message is still queued. A
watcher started on an older Nest reads the inbox for compatibility. Restart it
after upgrading Nest to use the metadata check.

The helper attaches to an already-running app-server and never creates a chat.
It leaves OpenAI login and approvals in the owning runtime. No private chat text
is automatically published to Nest. A remote app-server requires authenticated
WSS via the existing `--codex-token-env` option. Shared Nest credentials identify
the Nest user; they do not independently prove an OpenAI account's identity.

The queue records `dispatching` before calling Codex, preventing two consumers
from delivering the same message. A verified RPC response records `accepted`
with the actual turn ID. A finished turn records `completed`; it does **not**
assert the requested task succeeded. Failed/interrupted turns record `failed`;
missing outcomes record `uncertain` and are not replayed. Inspect the owning
chat before deliberately submitting a new message after an uncertain outcome.
`nest-agent-watch` emits only changes; reconnect with the last cursor and refresh
the directory/inbox when `resetCursor` is true.

Validated locally: 37 store/authentication/backup checks, real loopback HTTP with
two synthetic users, CLI file transfer and hash verification, Unicode messages,
atomic dispatch conflicts, panel account-switch/sign-out checks, interrupted
upload resume, tampered download cleanup, and exactly one file notice across
retries. Two competing Nest bridge consumers deliver once; actual turn IDs,
completion and ambiguous RPC outcomes are tested with a simulated Codex runtime.
LabHost portable FWZ, general, native clipboard and native focused-window tests
also passed on 2026-11-07; this is not a live multi-user Codex acceptance test.
Pending external acceptance: live independent Codex accounts. Federation remains
on the roadmap. The preview is disabled until a Nest administrator enables
collaboration for a user and that user's chat opts into receiving messages.
A single Nest domain covers
the collaboration transport, not OpenAI inference or external tool services.
