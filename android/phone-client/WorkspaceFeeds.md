# Watcher workspace feeds

BirdBox and Codex Activity open from the two accessible buttons beside Bird’s Eye.
Each opens one closable tab alongside connection tabs. Feed navigation uses the
existing non-desktop navigation behavior: desktop video/input are suspended while
connected audio, its user preference, command heartbeat and casting remain owned
by the existing connection. Reading a feed does not claim control.

Both feeds poll the signed-in Nest every two seconds while visible, displaying
the latest fifty authorized records. Message state and acknowledgement receipts
are displayed separately; opening messages does not mark them read or acknowledge
them. Nest enforces account visibility and original job scope. Dense messages
have extractive highlights with an expandable, exact full original. Ordinary
prose/code is preserved. Full-size message bodies are accepted up to the existing
4096-character server limit; the native request reader retains its 4 MiB cap.

Reply targets the original sender, except an own-human message targets its
original recipient. Own-human identity requires authoritative senderKind and
senderOwner fields. Only an explicit Send reply sends `message-reply`, containing
originalMessage, recipient, requestId and text; the authenticated server derives
the human sender and job scope. No caller sender or grants are accepted here.

An uncertain outcome freezes the draft and UUID. Check receipt issues only
`message-reply-receipt`; nothing automatically resends. HTTP400/401/403/404 for the
send are definitive rejections and restore the editable draft. HTTP409 and failed
lookups remain uncertain. Copy send ID is an explicit local clipboard action and
does not change existing clipboard sync preferences. Feed tabs/drafts are held
in the current UI lifetime, like connection UI; they are cleared on every sign-in, sign-out or
account change and are not persisted to disk. A process restart never replays a
reply.

## Local verification

- `node tools/Check-Workspace-Model.cjs`
- `node tools/Check-Workspace-Feeds.cjs` (headless Edge, real HTML, stub bridge)
- `tools/Check-Workspace-Policy.ps1 -ToolchainFile <existing paths.json>`
- Existing Bird’s Eye parity, keyboard, tab media, connection recovery and shared
  typing checks.

Browser previews/results go to ignored `test-results/workspace-feeds`. These
tests do not contact a phone or Nest. Real device UI/remote input tests require
the live Codex observer badge described in AGENTS.md. This candidate has not
undergone physical-phone acceptance.
