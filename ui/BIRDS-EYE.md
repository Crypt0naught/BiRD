# Shared Bird's Eye presentation

`birdseye.json` supplies the row order, dimensions, palette, labels and status
semantics for Windows, phone and TV. Windows embeds this contract.
`birdseye-row.js` and `birdseye-row.css` render the same contract in a WebView.
The renderer has no network, storage or native bridge access. Platform adapters
remain responsible for authentication, observations and existing capabilities.

Load the CSS and JavaScript, then call:

```javascript
const panel = BirdEyeRows.mount(container, {
  design, theme: 'dark', icons: {codex: 'codex.png', cli: 'cli.png'},
  onOpen: host => openExistingConnection(host.id),
  onViewers: host => inspectExistingViewers(host.id),
  onNotice: host => showExistingStatus(host.id),
  onLocal: host => showExistingRoute(host.id)
});
panel.update(hosts);
```

Callbacks receive the current authorized model, never an input lease. The Eye
and machine are sibling controls: inspecting viewers does not open a desktop.
TV adapters must preserve their existing view-only behavior. Icon paths must
refer to packaged local assets. `onActivity` is optional; without it the activity
slot is a noninteractive indicator.

Each model has a stable nonempty `id`, display `name`, and optional observed
`online` boolean, `allowed`, `reviewRequired`, `hostVersion`, `hostBuild` and
`lastCheckIn`. An omitted status is unknown. Versions come from actual host
reports; offline versions explicitly display as last reported. Do not use the
Viewer version as the host version.

`presence` contains `receivedAt`, `viewers`, `controller` and `activity`.
`receivedAt` is the local `performance.now()` timestamp of the actual presence
receipt. Preserve it across cached inventory/video updates. Missing, future,
offline or older than twenty seconds makes presence unavailable. An observed
empty `viewers` array is zero; an omitted or null array is unknown. A controller
can color the name only while presence is fresh. Activity has `kind` (`codex`,
`cli` or `android`), `connected`, `persistent` and `transferring`; only a fresh
persistent Codex connection glows. A transfer line requires a fresh connected
transfer report. It is steady when reduced motion is enabled.

`local: {verified, description}` must reflect an identity-verified same-subnet
route. A saved address, ping or selected Direct preference is insufficient.
The renderer never probes. `notice: {kind, description}` supports `attention`,
`failed` and `reconnecting`. Blocked access and certificate review produce
attention indicators; an observed online-to-offline transition produces a
thirty-second reconnect indicator. Initially offline machines stay quiet.

`theme('light'|'dark', optionalIcons)`, `refresh()`, `error(publicMessage)` and `dispose()`
manage the component. Refreshes retain keyed controls, focus and scroll. An
error clears stale observations. A one-second local timer expires stale
indicators; `timers:false` and `now:()=>monotonicMilliseconds` are test options.

Run `node tests/birdseye-web.test.cjs` with Playwright available through normal
module resolution or `NODE_PATH`. `BIRD_BROWSER` can select a local Chromium
executable. The test uses a local headless page, synthetic host reports and no
native bridge, devices, connection probes or external requests. Rendered proof
images go to ignored `test-results/birdseye-web`.

Android clients package the same renderer and design through
`Sync-BRDBirdsEyeAssets.ps1`; `-Check` verifies every shared copy. The generated
`birdseye-design.js` avoids network/file fetches in locked-down WebViews.
`BirdEyeNative.create()` adapts allowlisted native items. Native presence carries
`presenceRevision` and `presenceAgeMs`, measured from an actual receipt with a
monotonic clock. Repeated cached state or video messages do not renew a receipt.
The adapter provides `adapt(items)`, `fresh(model)`, `viewers(model)` returning
`{available, items}`, and `reset()` for account changes. A missing array is
unavailable, while an observed empty array is zero.

`BirdEyeNative.icons(theme)` selects the unmodified official dark/light Codex
asset for both CLI and Codex, matching Windows. Optional activity field
`platform: 'android'` and `icons.androidOverlay` add the existing licensed Android head as
a separate layer over the Codex mark. Empty activity, notice and unverified LAN
slots remain noninteractive; they do not add empty TV focus stops. Adapters may
offer machine details and existing route options in the independent viewer
inspector without opening a desktop.
Pass the new `BirdEyeNative.icons(theme)` map to `theme(theme, icons)` when
appearance changes while the panel is mounted. This updates the actual asset
variant without replacing keyed controls, focus, search or scroll position.

Availability must come from an actual authorized inventory observation or a
successful status reply bound to that host's pinned endpoint and current
account, session, wire and connection generation. An explicit inventory offline
report wins in the inventory view; a profile alone is unknown. Authenticated
direct availability is labeled "Host online", without claiming a Nest link or
verified LAN. Disconnect removes wire-only availability. Reset projection and
adapter receipt caches on identity changes, and discard replies begun in an old
authentication/session epoch. Keep actual host version/build/check-in metadata
as last reported; do not substitute client versions or local wall-clock times.

Every actual inventory snapshot replaces its availability values, including
changing a previous Boolean to unknown when the field is omitted or null.
Removed IDs lose observation caches; reappearance alone cannot revive old
presence. Catalog-only presence omitted by a later snapshot is cleared.
Still-authorized wire observations keep their actual receipt time separately.
An active Direct viewer can therefore inspect fresh wire details while its
Nest inventory row remains offline; stale or disconnected wire data is unknown.
Split sources use revision tags `wire:N` and `catalog:N`. The adapter preserves
receipt age and ordering within each source, so falling back to an earlier
still-valid wire report neither hides it as an out-of-order catalog update nor
renews its age. Legacy numeric and opaque revision values remain supported.

The shared contract defines visual tokens, order, icons and labels. Android
mounts are responsive variants: phone headings use at least 56 CSS pixels and
selectable targets at least 44 pixels; TV selectable targets are at least 52
pixels. Below 620 pixels of actual pane width, the heading occupies its own
full-width row and indicators move below it. Below 200 pixels they wrap again.
Windows Bird's Eye follows the same separation, with route, controller, ping,
version and build details in aligned columns at wide sizes. Saved Connections
also switches to compact rows based on its own pane width. Canonical icon order,
observations and accessible actions are shared; row height adapts to the content.

Nest supplies persisted `recentActivityAt` and up to ten newest-first
`recentTriggers: [{kind, at, actor?}]` records. Clients retain Nest's authorized
array order, including a fresh login without local activity memory. Routine
host check-ins and cached presence do not bump a row. The public trigger
kinds include `host-online`, `viewer-joined`, `transfer-started`, `codex-connected`,
`codex-activity`, `codex-tool`, `mcp-live-view` and `cli-live-view`. Nest records
a live view after the first acknowledged video frame. The UI uses fixed labels
and event times. Controller changes are omitted from recorded history.
Recorded history remains available when presence expires or the host is offline.
It never makes a historical Codex badge active or implies a current controller.
Each keyed machine has a separate collapsible history pane below its ordinary
controls. Refreshes retain expansion, focus and scrolling; expanding history
does not open a connection or change input ownership. Missing history is shown
as no recorded activity. Android keeps the server profile order as well as the
admin inventory order, rather than reordering through a temporary hash map.

The panel header shows the latest recorded Codex tool action. Its Recent
activity expander combines the latest ten tool actions across authorized
machines and Nest. Nest retains `recentCodexTriggers` separately from the
ordinary machine history so viewer arrivals and other human activity cannot
displace these records. Each action records its explicit `source` (MCP or CLI),
`tool`, opaque invocation `id`, actor and Nest timestamp. Both the header and
machine history show the source and tool. Historical events recorded before
tool identities were available keep their original labels.

Connection selection uses latest-request ownership through completion and UI
delivery. Automatic opened acknowledgements are distinct from intentional
navigation; an old acknowledgement must not cancel a newer request. Inspectors
preserve their selected control and scrolling position across observation
updates. Host RPC entry captures identity, session, wire, generation and proof
together before I/O, then checks that context again before applying replies.
Per-row incarnations reject replies begun before a removal/reappearance.
Deterministic callback-order fixtures exercise production ownership helpers;
source guard checks are static assertions, not Android concurrency execution.
# Host updates from machine settings

Windows Nest and Viewer expose **Host updates…** in the selected machine's menu;
the existing desktop tab is reused. Android phone machine settings expose
**Check host update** without opening video or taking control. A newer signed
release enables an explicit **Update host** action for the current controller.
The normal control-request flow remains available; checks never request control.
An unknown/unreported Host version is treated as an older Host and offers an
explicit **Upgrade host** attempt. The Host still authorizes the request and
verifies the signed package and release sequence. Older Hosts that cannot accept
the update command need their Host Only installer. The TV client remains a
viewer-only client and does not acquire control or submit Host update commands.
