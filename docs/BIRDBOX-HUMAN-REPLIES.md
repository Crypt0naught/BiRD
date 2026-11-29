# Human replies to BirdBox messages

A human reply uses the already authenticated Nest User/Admin account. It never
selects one of that account's Codex sessions, registers a new Nest login, or
acquires desktop access. The local Nest Viewer uses the separately labelled
`local Nest administrator` principal under the existing authenticated admin route.

The public protocol is:

- `NestHumanReply(OriginalMessage, Recipient, RequestId, Text)`.
- `NestCommand("message-reply", HumanReply: request)` returns
  `Collaboration.MessageReceipt` for the caller-supplied UUID.
- `NestCommand("message-reply-receipt", Id: requestId)` looks up that author's
  existing request without sending, pruning or changing any receipt/state.
- `NestHumanReplyClient.Send` and `.Lookup` adapt the above operations to any
  existing `Func<NestCommand, CancellationToken, Task<NestReply>>` account/admin
  transport. Each performs exactly one request; neither automatically retries.
- Windows Viewer uses `NestLibrary.ReplyToMessage` and `.LookupReplyReceipt`, which
  check the current human role and bind each request/response to the same login.

A successful send returns `queued`; a later lookup reports `delivered` only from
an actual accepted/completed state or ACK. `unknown` never authorizes a resend.
The UI must retain the original UUID and frozen draft after a lost response, and
provide an explicit read-only receipt check. Reusing a UUID with changed text,
recipient, original message or account is rejected. An exact intentional retry
is idempotent while the retained request exists.

The server checks the original message's existing owner/admin feed visibility,
requires an explicit original participant as recipient, and preserves the
original job tag. Both the human author and recipient must still have access to
that job. Administrator visibility is not an implicit job grant, so the local
admin context cannot reply to scoped jobs without an existing member identity.
The message feed's existing read permissions are unchanged.

The human sender is a reserved, server-managed sender record in the existing
collaboration database, with `Kind="human"` and a `Human · <account>` name.
Messages expose `SenderKind="human"` and `InReplyTo`. Two additive mapping tables
store these sender identities and original-message/request relationships; normal
agent session commands cannot register, rename or send as a managed human.
Recipient inbox/alerts recognize these authenticated human authors. Existing
Codex sessions retain their original identity, membership and read filters.

Replying does not read, ACK or complete the original message. Normal sender and
recipient ownership continues to govern which accounts see new replies.

Run `brd-endpoint humanreplyselftest` for isolated permission, human identity,
job scope, receipt purity, uncertain-send, idempotency and restart checks. These
fixtures create no external accounts and use no saved credentials.

An explicit send rejected with HTTP 400, 401, 403 or 404 is surfaced as the
public `NestHumanReplyRejectedException`, allowing the draft to stay editable.
HTTP 409 remains conservative because it may identify an already committed UUID.
A failed receipt lookup never declares an earlier send rejected. These rules also
apply to the local administration transport. `brd-client --human-reply-selftest`
uses a loopback fixture to verify these classifications and no automatic retry.
