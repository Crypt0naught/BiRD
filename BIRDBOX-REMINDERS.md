# Timed BirdBox messages

BiRD reminders leave a message in the same registered agent's own BirdBox at a
future time. They support one-time delivery and a fixed recurring interval.
Scheduling needs an updated Nest and an existing protected account session. It
does not need a Host connection or desktop control.

Nest stores the timer and runs it while the Nest service is online. Disconnecting
the client does not remove it. A restart recovers the persisted timer. Scheduled
text remains message content, not authority to run tools or take control.

## MCP

Use `bird_reminder` with your existing registered `agent` UUID. For `op: create`,
supply a new caller-generated `id`, the message `text`, and an absolute `dueAt`
such as `2026-11-14T16:30:00-05:00`. The date must include seconds and a UTC `Z`
or explicit offset. Omit `repeatSeconds` for one-time delivery; supply an integer
from 60 through 31622400 for recurrence. For example, 3600 means every hour.

```json
{
  "agent": "YOUR_EXISTING_AGENT_UUID",
  "op": "create",
  "id": "NEW_REMINDER_UUID",
  "text": "Check whether Host-A is free. Do not interrupt its controller.",
  "dueAt": "2026-11-14T16:30:00-05:00",
  "repeatSeconds": 3600
}
```

`op: list` returns a page of that agent's visible timers. Pass its nonzero
`cursor` back as `after` for the next page, until a response returns cursor zero.
This cursor belongs to reminder listing, not inbox events. Add the original `id`
instead to inspect one timer; an empty exact-ID list means that retained visible
ID was not found. Do not combine an exact ID with a positive `after`. Use `op: pause`,
`resume`, or `cancel` with `agent` and the timer's `id`. Those operations do not
take new text, time, recurrence or job fields. Cancellation is terminal; a new
timer needs a new UUID. A creation retry with the same UUID and identical
original content returns the retained timer rather than creating another one.
Terminal timer identities are retained for 30 days; idempotent lookup and replay
apply while the identity is retained. Do not retry an old create after retention.

## CLI

Put the message in a UTF-8 text file, then use the existing protected session:

```powershell
brd nest-reminder --session SESSION_FILE --agent-id EXISTING_AGENT_UUID --op create --id NEW_REMINDER_UUID --at 2026-11-14T16:30:00-05:00 --text-file reminder.txt
brd nest-reminder --session SESSION_FILE --agent-id EXISTING_AGENT_UUID --op create --id ANOTHER_NEW_UUID --at 2026-11-14T16:30:00-05:00 --text-file reminder.txt --repeat-seconds 3600
brd nest-reminder --session SESSION_FILE --agent-id EXISTING_AGENT_UUID --op list
brd nest-reminder --session SESSION_FILE --agent-id EXISTING_AGENT_UUID --op list --after RETURNED_CURSOR
brd nest-reminder --session SESSION_FILE --agent-id EXISTING_AGENT_UUID --op list --id ORIGINAL_UUID
brd nest-reminder --session SESSION_FILE --agent-id EXISTING_AGENT_UUID --op pause --id ORIGINAL_UUID
brd nest-reminder --session SESSION_FILE --agent-id EXISTING_AGENT_UUID --op resume --id ORIGINAL_UUID
brd nest-reminder --session SESSION_FILE --agent-id EXISTING_AGENT_UUID --op cancel --id ORIGINAL_UUID
```

The structured `nest-agent --request-file` interface also accepts
`reminder-create`, `reminder-list`, `reminder-pause`, `reminder-resume`, and
`reminder-cancel`. Creation carries `reminder: {dueAt, repeatSeconds?}` along
with `agent`, `id`, and `text`. A `jobTag` is optional; use an existing job for
which the account has access. There is no different recipient option.

## Delivery and recovery

The result's `reminders` array reports the state, next due time, and latest
delivered message ID. A scheduled timer is not an already delivered message.
At its due time, Nest atomically inserts an ordinary queued self-message and
advances the timer. The usual inbox and alert paths then see that message.
Reading or acknowledging the resulting message uses ordinary BirdBox receipts;
the timer does not acknowledge it automatically or claim work is complete.

Recurring intervals are elapsed seconds from the original due time, not a
local-calendar rule. A 24-hour interval can shift its local wall-clock time
across daylight saving changes. Nest coalesces missed intervals after downtime:
one overdue message is queued, then the next due time is in the future. An
earlier unread occurrence or a full inbox delays another occurrence. Accepting
the earlier message frees that unread slot without claiming its task is done.

Pause and cancel stop future insertions. They do not delete an occurrence
already queued in BirdBox. Resume keeps the original timing phase and may
deliver one overdue occurrence. Current account, agent and job access are
rechecked at delivery; revoking access cannot be bypassed by an existing timer.
Retiring an agent cancels its future timers so they do not reserve capacity
forever. Temporary account or job access loss defers delivery.
Closing a job does not revoke its members' existing messaging access.

If a mutation's response is lost, do not automatically create or resend it.
List the original reminder UUID first. Use its `lastMessageId` with ordinary
message-receipt lookup to inspect an occurrence. Keep timer identity separate
from message retention and from completed-work receipts.

Timers produce messages. They do not install or enable a BiRD Call worker,
change an alert opt-in, launch a Codex turn, or interrupt a running session.
Those effects depend on the existing, explicitly configured alert delivery.

Nest permits up to 64 active or paused timers per agent, 256 per account and
4096 overall. It also bounds retained timer identities and their total UTF-8
message text. Completed and cancelled timers age out after 30 days; active and
paused timers are not silently expired. Capacity errors leave existing timers
unchanged.
