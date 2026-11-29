# Windows workspace feeds

Bird's Eye in the Windows Viewer and Nest Viewer has two icons next to its title:
BirdBox (message bubble) and Codex Activity (Codex badge). Each opens a normal
workspace tab alongside desktop connections. Opening an existing feed focuses it;
closing it disposes its refresh timer and cancels its pending request. Both can
be reopened. Feed selection prevents desktop input. Signed-in ordinary Viewer
accounts can also open their feeds from the Nest menu.

BirdBox displays the latest 50 retained messages by creation time, with sender
and recipient session names, content, local creation/update time, current state,
and the existing acknowledgment. It refreshes every two seconds while visible,
including state changes on existing messages. `No read receipt` is intentional:
fetching a queued message has never established that a person read it. Older
accepted/completed messages without an acknowledgment ID are labelled as legacy
receipts. Opening or refreshing BirdBox never invokes inbox, receipt, completion,
pruning, or any message write transaction.

Nest authenticates account feed requests through the existing account endpoint.
An ordinary account sees only messages sent or received by sessions owned by that
account; Admin accounts see all retained messages. The already authenticated local
administration route supplies Nest Viewer's administrator view. No new database
schema or receipt is introduced. Existing seven-day retention for unscoped
messages remains in effect. The account boundary is applied before the 50-row
limit. Changing or signing out of the Viewer account disposes its open feeds.

Codex Activity combines host and Nest MCP/CLI tool observations, deduplicates by
call ID, retains recorded machine/session names, and shows the latest 50 actions
with source, tool and local date/time. Ordinary accounts receive only their own
account activity and verified host observations attributed to their account.
Administrator views include all accounts. This feed does not display commands,
arguments, credentials or message contents.

## Local verification

Build Core, Client and Endpoint with the installed .NET 10 SDK and configured
package cache. These checks use isolated fixtures and do not control remote hosts:

- Core: `brd workspace-feed-selftest --out test-results/workspace-feeds`
- Endpoint: `brd-endpoint workspacefeedselftest`
- Viewer: `brd-client --workspace-feed-selftest test-results/workspace-feeds`
- Nest Viewer: `brd-endpoint workspacefeedpreview --out test-results/workspace-feeds`
- Sidebar regression: `brd birdseye-ui-selftest --out test-results/workspace-feeds/regression`

The new checks cover bounded/deduplicated feeds, server-side account authorization,
unchanged database bytes while monitoring, honest receipts after an inbox fetch,
real acknowledgment and state changes, no monitor-triggered pruning, live UI
refresh, tab focus/close/reopen, and desktop input isolation. Preview commands
write PNG evidence for the actual Windows Viewer and Nest Viewer frames.

Both desktop applications and Nest require this source update for the new feed
operations. These changes do not publish or alter release packages.
