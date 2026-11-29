# Automatic text focus development checkpoint

This implements optional host metadata, the Android motion policy, and the
existing keyboard icon/preview wiring for the November 10 automatic text focus
handoff. It preserves the keyboard and shared preview stream. This source
checkpoint is not a public release. Limited physical acceptance is recorded
below. The candidate falls back to manual zoom for ambiguous editability.

## Wire contract

An unrestricted real Host advertises `textFocus: 1` in the authenticated hello.
A supporting viewer opts in with `textFocus: true` on `control-state`. Other
requests retain their existing serialization and response fields. Presentation
and administrator-panel connections retain their existing operation restrictions.
No video subscription, image stream, input lease or account is created.

The optional `textFocus` reply has version 1, a random connection-local `session`,
increasing `sequence`, `desktopGeneration`, `focusedEditable`, `caretValid`,
`desktop`, optional `caret`, `source`, `verifiedEditableCaret` and `validForMs`.
Rectangles use physical
host desktop pixels, including negative origins; they are independent of encoded
frame dimensions and encoder alignment padding. Coordinates can be applied
directly to the existing shared typing rectangle/ManualPreview source space.
No text, control values, window handles or clipboard data are included.

Only a verified caret inside the viewer's selected capture bounds reports usable
availability; an off-monitor caret never promises an automatic target. Unknown editable controls
use the ordinary icon and existing last-click/manual fallback. Password contents
are never queried; the existing UIA password exclusion remains in place.

The reader uses immediate Win32 geometry and the existing dedicated desktop UIA
worker. At most one UIA request can remain outstanding, including a hung provider.
Cache age starts when the request was issued, never when it was collected.
Cached results are scoped to foreground window, focus HWND and desktop revision.
The UIA element must still be focused after the provider calls. Native Edit and
RichEdit carets can qualify through Win32. A focused XAML TextBox requires
explicit writable text and value attributes. Chromium's UIA Edit and editable
combo controls require matching IAccessible2 editable state from the same
focused control. IAccessible2 can also supply a narrow insertion rectangle when
UIA returns the whole control. Password, unavailable and ambiguous controls use
manual zoom. No provider path reads field text.

The Host marks `verifiedEditableCaret` after checking editability, geometry and
freshness. The Android native decoder consumes that verification with the same
coordinate contract for all providers. For older Hosts without the verification
field, the decoder still requires the original Win32 source. WinEvent refresh,
direct accessibility lookup and Win32 share the existing bridge. OCR remains
deferred.
Results over 500 ms old expire. The wire carries the *remaining* age budget so
the viewer cannot renew an already old observation on receipt.

## Focus and caret events

Authenticated optional focus requests now activate a Host-owned WinEvent
listener. Its dedicated, windowless message-pump thread is separate from the
potentially hung UIA worker. Out-of-context foreground, focus, caret lifetime,
location, selection, state and scroll events invalidate cached coordinates
immediately. A leading-edge 32 ms debounce schedules a real bounded reader call
to prime UIA lookup; the callback does not merely refresh a timestamp. Native
caret geometry remains a live, identity-checked read rather than a reusable
event rectangle. Existing bounded demand refresh also remains a fallback for
providers that omit events and for expiration of the conservative age budget.
Text-selection changes include `EVENT_OBJECT_TEXTSELECTIONCHANGED` (`0x8014`)
for the active target; unrelated selection notifications are ignored. This
event is documented in Microsoft's [event constant source](https://github.com/MicrosoftDocs/win32/blob/docs/desktop-src/WinAuto/event-constants.md).

The listener attaches only to an accessible `Default` input desktop in the Host
process's session; a service console worker must also match the active console
session. It never attaches to the secure desktop. Desktop/revision loss removes
hooks and clears queued work. Registrations, partial-install cleanup and removal
stay on the installation thread, with the managed callback rooted until removal.
The thread creates no windows and restores its startup desktop at shutdown.
No requests for two seconds removes hooks and stops provider work; Host shutdown
joins the message pump and releases its resources. Registration failure retries
with backoff; message-pump failure degrades to the ordinary bounded reader.

Microsoft documents the [message-loop and callback-thread contract](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setwineventhook),
[same-thread hook removal](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-unhookwinevent),
and [desktop attachment restrictions](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setthreaddesktop).
The listener has simulated lifecycle coverage and a real Windows owned-process
probe. Service-worker startup/session transitions and protected-desktop refusal
still require acceptance; the probe does not instrument the service's hooks.

## Android integration boundary

`AutomaticTextFocus` is a pure production controller using `ManualPreview.Box`.
`TextFocusMetadata` decodes the optional versioned JSON state strictly; absent,
malformed or unsupported metadata clears availability without breaking input.
It rejects old connections, other server scopes, reordered replies and older
desktop generations. Pass the control request's local monotonic **start** time
and the host's `validForMs` to `receive`; network transit consumes that budget.
Do not calculate freshness from wall clocks or the receipt time alone.

Opening the existing keyboard calls `open`, then `apply` with the current preview
model and selected monitor bounds (`plan` is also available for pure geometry).
The adapter preserves the saved zoom and fits the full preview width on screen,
even when the old last-click region had been clipped at the desktop's right edge.
Use `remaining` to expire the icon, without renewing metadata on UI repaint.
For geometry-only consumers, call `plan` with the current preview
and selected monitor bounds. Loss of confirmed editability leaves the current
preview region and zoom available for manual adjustment. The first usable
target after a new opening or an unavailable sample is centered until the user
adjusts the view. Subsequent unadjusted targets move the rectangle only outside
a horizontal 15% / vertical 20% inset.
Manual pan/zoom calls `manual` immediately to pause tracking during the gesture.
Completing the adjustment calls `resume`, preserving the new zoom and the view's
offset from the latest verified caret. Later caret movement carries that offset,
bounded to the selected capture area. Canceling restores the prior adjustment.
If reliable metadata is unavailable at completion, the first fresh verified
target anchors the adjusted region and later movement follows it.
`close` ends the opening.
`connect` resets all state for the new connection epoch; background/disconnect
and control boundaries must clear state and fence in-flight work in Engine.

Engine requests metadata only for the actively viewed desktop (200 ms cadence),
keeping the existing 2-second control heartbeat for other tabs and older hosts.
It applies replies only after authentication, connection and view epoch checks,
expires the icon with a local timer during network stalls, and commits changed
planned rectangles through the existing ordered shared `typing-focus` path.
The HTML uses a phone-local expiry deadline to reject delayed UI messages and
removes the glow while the existing keyboard active state is shown. Never open
the keyboard because a field acquired focus, create a separate preview video,
acquire control on the user's behalf, or undo manual pan/zoom.

The parallel viewer-workflow checkpoint `2bb0c89` was merged before editing
Engine/app.html, after that chat released their ownership. Its tab media,
screenshot toggles, compact layout and ten-event history changes are preserved.
MainActivity required no changes. The branch also includes canonical `78f9adc`
with the lead's download compatibility and LAN installer fixes.

## Verification

Run with the existing .NET 10 SDK:

```powershell
dotnet run --project tests/TextFocus -c Release
dotnet run --project tests/TextFocusWire -c Release
dotnet run --project tests/TypingCaretProvider -c Release
dotnet run --project tests/TextFocusEvents -c Release
dotnet build src/BetterRemoteDesktop/BetterRemoteDesktop.csproj -c Release
```

Use the explicitly selected existing Java toolchain:

```powershell
./android/phone-client/tools/Check-Automatic-Text-Focus.ps1 -ToolchainFile <existing-paths.json>
node ./android/phone-client/tools/Check-Text-Focus-UI.cjs
```

Verified: 21 host cache/geometry checks, 10 production handler/JSON checks,
22 fake COM/provider and native editability checks, 28 Android controller/manual-adapter checks,
23 strict metadata checks, 14 actual HTML/bridge checks, and 38 event lifecycle,
debounce, scope, failure and cache-fence checks (156 focus checks).
Existing keyboard, manual preview, viewport, shared typing custody/source guards
and tab media policy checks also pass. Host, Windows Viewer and Nest endpoint
build with zero warnings/errors; complete phone source also compiles against the
existing Android API35 SDK. These tests never query the human desktop,
launch a UI fixture, contact a phone, start a service or change an account.
Java fixtures require normal Windows compiler access on this machine; the
restricted compiler exits with `Cannot close compiler resources`.

## Limited physical acceptance

A reversible local Host pilot and the retained-signer phone candidate passed
native writable field/caret and password-geometry checks, Chromium input,
textarea and contenteditable checks, and eight real-phone checks: passive glow
without control, tap-to-target, Tab focus, typing/wrapping/arrows, manual pan,
manual zoom, keyboard reopen and clearing on non-text focus. The observed phone
preview retained its ordinary shared video generation. These checks do not
establish performance or compatibility beyond the tested fields and device.

An additional native read-only field exposed a false editable indicator in
source `2480683`. The Host-only correction separates editability from geometry
and adds native style and UIA attribute/resource-ownership regression coverage.
The phone APK is unchanged. The read-only correction passed independent source
review; a second pilot stopped before UI testing because a human Viewer owned
Control, and the regular Host was restored.

After the human released Control, a third reversible pilot tested reviewed source
`b000fab`. Four native phone checks passed: writable availability, a located
read-only caret without editable availability, restoring the same field to
writable, and non-text fallback. All eight phone tracking/manual/shared-stream
checks passed again. Browser input and textarea fields passed writable,
read-only and restored transitions. An editable document with matching explicit
`aria-readonly` also passed all three transitions, for nine browser cases.

A separate bounded probe exercised the exact production event source and Windows
backend in an owned process, with zero text-focus polling requests. It observed
natural `0x8005` focus delivery and an explicitly generated provider `0x8014`
notification, each followed by a real reader lookup; idle removal, negative
ownership-guard refusal and owner-thread shutdown also passed. These five checks
do not prove service-process hook telemetry, real secure-desktop refusal or
end-to-end latency. The explicit provider notification is not evidence that every
application naturally generates that event.

The earlier pilot exposed a provider limitation: a custom `role="textbox"` retaining
`tabindex="0"` but lacking `aria-readonly` continued to report editable through
UIA after `contenteditable` became false. A separate metadata-only reproduction
confirmed the false positive; setting the accessible read-only state made the
same transitions pass. This is retained as an unreliable-provider/custom-control
compatibility issue. The current candidate keeps such fields in manual zoom.

All owned windows, probe listeners, phone input custody, debugging forward and
observer were cleaned up; the phone returned signed in at Bird's Eye. The lead
restored and independently verified the regular Host after cleanup. No screenshots or field
contents were logged in the third pilot; private receipts remain outside source
control.

## Paired read-only measurements and release behavior

The V6 owned Edge fixture completed all twelve measurements. Both
`TextRange.IsReadOnly` and `ValuePattern.CurrentIsReadOnly` matched the fixture in
eleven cases. For the custom textbox with editing disabled and no
`aria-readonly`, both returned false while the focused element remained stable.
Adding `aria-readonly` made both report the read-only state. The six custom cases
also completed in a separate run. The earlier probe stop did not recur and its
original error was lost by the parent reporter.

The two Boolean properties can share the same provider state. The candidate
therefore requires verified native editability to trigger automatic zoom. For
UIA geometry, true read-only rules out editing and a writable claim remains
unknown. The Host sends `focusedEditable: false` for either case. The Android
viewer also checks the native source so older Host claims fall back to manual
zoom. Losing certainty clears availability and stops following, while manual
pan and zoom can continue from the current region.

## Original handoff gap assessment

The six-page handoff distinguishes confirmed product behavior, proposed design
recommendations, release criteria and later broadening. The event-driven design
was the remaining source architecture gap; it is implemented and has bounded
owned-process delivery proof, with service/session acceptance still outstanding.
The following are still release gates, not optional polish:

| Requirement | Current evidence | Remaining release check |
| --- | --- | --- |
| Existing icon, no dialog/automatic opening, first target and manual authority | Model/HTML checks and eight repeated third-pilot phone checks | Stale-on-open fallback and broader endpoint acceptance |
| Editable focus is distinct from caret geometry | Native style/UIA regressions, independent review, four native phone checks and nine browser transitions with matching accessible state | Verify native-to-ambiguous transitions and continued manual zoom on the current candidate |
| Event-driven refresh, bounded providers and safe lifecycle | 38 simulated event checks, hung-provider/cache tests, and five real Windows owned-process probe checks without focus polling | Service-worker startup/session boundaries, real protected-target refusal and delayed/reconnected endpoints |
| Physical desktop-to-stream mapping | Negative-origin geometry and selected-monitor model checks; one device/display pilot | Mixed DPI, negative monitor origins, capture crop, resize/rotation and phone orientation |
| Freshness and old endpoint compatibility | Typed optional decoder, sequence/scope/TTL tests and production legacy JSON checks | Delayed/reordered/reconnected real endpoints; old Host fallback and no stale jumps |
| Responsive fallback and privacy | No value/text reads; fake hung providers; native password geometry only | Protected/inaccessible targets clear availability safely; typing/input stays responsive |
| Ordinary shared video and manual custody | Existing source guards and repeated third-pilot tracking/manual checks with the same video generation | Confirm custody with another viewer |

The existing fast, validated native caret path is retained ahead of asynchronous
UIA where native editability is known. The handoff's cascade is a recommendation,
not a requirement to wait for UIA before accepting verified native geometry.
For uncertain precision the ordinary icon/manual fallback is the expressly
allowed design choice. No weaker indicator, OCR, new video transport or
secure-desktop text inspection is required for this implementation.

After those gates, broaden reported support to Electron, WPF/WinUI, Office and
custom-rendered controls; tune glow, margins, transitions and the freshness budget
from measured behavior. Inaccessible controls must already fall back safely,
even before broader application support is added. OCR is explicitly optional;
typing on secure desktops and additional multi-user session support remain
product decisions, separate from the mandatory safe refusal there. No claimed
performance figure follows from these synthetic checks.

## Watcher 0.1.20 release verification

The combined candidate was tested on a Samsung Mobile-Test-Device and the Host-A
Windows Host service. Watcher passed four legacy checks on Host 1.0.33 and nine
device checks on Host 1.0.34. Verified native fields tracked at the same zoom
and on the same video stream through Tab navigation. Native read-only and the
ambiguous Edge textbox both preserved the preview for manual adjustment. A
reconnect required fresh native focus before automatic zoom became available.
The phone released control while other viewers remained connected.

Host loopback regressions cover delayed cleanup, controller handoff, lease
expiry, desktop revocation and reconnect that cannot displace another
controller. The focus and Android UI suites cover stale metadata, display
mapping, and manual fallback. The physical run covered one Windows display,
passive co-viewers and ordinary reconnect. Physical mixed-DPI mapping,
protected desktops, induced network stalls and contested human takeover
remain outside the device evidence.
