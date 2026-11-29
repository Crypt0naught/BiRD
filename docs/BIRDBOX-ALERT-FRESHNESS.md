# BiRD Call freshness

The watcher refreshes the authenticated waiting set immediately before dispatch.
It includes messages which arrived while reconnecting delivery, and drops handled
messages without marking any receipt. A failed refresh does not checkpoint the
batch as delivered.

A native Codex queue item can still wait until the current turn ends. **Set up
BiRD for Codex** and `Install-BRDMcp.ps1` automatically prepare the supported
`UserPromptSubmit` freshness hook in the selected Codex user's home. Repeating
setup repairs a missing hook even if the MCP adapter is already current. The
hook uses the complete, persistent installed BiRD runtime, so Host Only's
multi-file runtime retains its dependencies. Setup preserves unrelated hooks and
backs up changed configuration; unchanged hooks are left byte-for-byte intact.
The user reviews and trusts the hook through Codex Settings > Hooks. Setup never
writes hook trust, enables messaging for another chat, or acknowledges messages.

`Install-BRDBirdboxGuard.ps1 -BrdPath <published single-file brd.exe>` remains
available for a standalone guard installation with a content-addressed runtime.
New Nest packages include these setup paths, but installing the Nest service
does not modify remote users' Codex profiles. Run BiRD's Codex setup on each
workstation running Codex. Changed hook definitions require Codex review again.

The guard accepts only an exact BiRD-generated notification matching the current
hook session UUID, native-queue binding, authenticated Nest account and current
agent registration, and a confirmed dispatch in the local journal. It checks the
current read-only inbox status. If none of the notification's IDs remains waiting,
it blocks this obsolete prompt. That is not a claim that every message was ACKed:
an expired/revoked scope can also make a message no longer actionable. Mixed
batches with any waiting ID pass. Ordinary prompts, unknown journals, uncertain
queue outcomes, malformed input and lookup failures all pass. It does not read
transcripts or send messages or acknowledgments.

The supported hook does not expose authenticated queue-origin metadata. A human
who submits byte-for-byte the same journaled alert in the same chat will also get
the obsolete-alert decision. Quoting, adding any text, or ordinary prompts pass.

Validation commands: `birdboxalertguardselftest`, `inboxalertfreshnessselftest`,
`nativeinboxqueueselftest`, `inboxalerthealthselftest` and
`inboxalertenrollmentselftest`. Fixture tests and direct live Nest lookups establish
guard decisions, but do not establish that the installed Codex desktop routes its
native queue through this hook. A trusted-hook live queue test is required for
that claim. Until then, already-enqueued alerts can still surface.

Official protocol: <https://learn.chatgpt.com/docs/hooks>.
