# Phone typing preview

The next source candidate uses the [shared FWZ keyboard focus](MANUAL-TEXT-PREVIEW.md)
instead of either dedicated preview protocol below. Its controlling phone keeps
one ordinary shared H.264 subscription, commits a scoped text rectangle through
`typing-focus`, and every viewer follows the same encoded crop. No additional
preview stream or encoder is created by that keyboard path. Physical acceptance
and measured savings remain separate release checks.

Phone 0.1.10 uses the [manual text preview](MANUAL-TEXT-PREVIEW.md) with Host
1.0.27. That path uses a clicked region, local zoom and PNG frames. The automatic
caret protocol below remains for older-client compatibility; it is separate
from the physically accepted manual preview.

The host advertises `typingPreview: 1` in its authenticated hello. A supporting
phone opens `typing-preview-v1` with the primary viewer's authenticated
`viewerLink` and `typingAspect` (the display row width divided by its height).
This stream grants no input lease. Normal typing retains the existing control
rules. Older hosts keep the phone's existing desktop stream and text preview.

The host reads the foreground text caret through Win32, with TextPattern2 UI
Automation as a fallback. It reads geometry, never text strings. A single
background UIA request prevents a slow provider from blocking desktop input or
creating an unbounded task queue. Apps that expose no usable caret report an
unavailable preview instead of stale text pixels. Secure desktop capture is
refused using the existing desktop checks.

The UIA path first tries an active TextPattern2 caret. If that interface is
unavailable or inactive, it accepts one collapsed TextPattern selection from
the focused non-password control. This supports Chromium editors that expose
the original text pattern. A noncollapsed or disjoint selection remains
unavailable because its active endpoint is ambiguous. Character expansion uses
a private clone and compares endpoints to place an end-of-text caret at the
trailing edge. It never calls GetText, Select, or changes keyboard focus.

`tests/TypingCaretProvider` links the production reader into a fake COM provider
harness. Its 11 checks cover both text interfaces, inactive/newer fallback,
collapsed/noncollapsed/disjoint selections, COM error ownership, and leading
and trailing character endpoints. No desktop, video or input is used by that
harness. A read-only same-foreground comparison against the user's selected
Codex field found no caret with the old reader and a 1x27 caret with the fixed
reader; neither selection nor text was changed. Installed-service and physical
phone acceptance remain required after integrating this fix into the current
host pilot, preserving its later video catch-up changes.

Service context: the console worker deliberately starts on Winlogon. Its normal
capture dispatcher attaches Default, while ordinary pool threads retain the
startup desktop. UIA now runs through one lazy dedicated ConsoleDesktop worker,
which checks for the normal input desktop, attaches before COM initialization,
and checks again before the callback. The existing single pending request
prevents a hung provider from growing the queue or blocking capture/input.
Process-wide and shared pool-thread desktop bindings are unchanged. Secure
desktop, foreground and host-generation checks remain in place.
`tests/TypingCaretDesktop` starts one hidden child on a disposable non-input
desktop and verifies four properties: a pool thread retains that startup
desktop, the production UIA callback attaches Default, it uses a separate
thread, and subsequent calls reuse that thread. The test never switches the
visible desktop, queries a UIA provider, reads text, sends input or runs video.

Each viewer owns a small independent H.264 encoder and capture region. It uses
the existing screenshot keyframe and dirty-region capture machinery, a 350 kbps
encoding target, at most 15 fps and a bounded four-stream host limit. The phone
stops its full desktop stream while the supported preview is open and restarts
it when the keyboard closes. Other viewers' full desktop streams and shared
focused-window state are unchanged. Bandwidth savings depend on the content;
350 kbps is an encoder target, not a measured session total.

The caret fills the preview row height. Horizontal capture remains fixed while
the caret fits the visible row, including when encoder alignment adds padding.
It pans at the visible edge and follows vertical caret changes such as Enter,
Shift+Enter, arrow movement or text wrapping reported by the application.

After the initial success reply, the stream uses the existing video metadata,
packet header and receipt sequence. Metadata adds `typingPreview: true` and
`caret: { x, y, width, height }` in desktop coordinates. A changed capture region
starts a new epoch and independently decodable keyframe. No caret produces an
`available: false` metadata object and zero-length packet, periodically retried.
The phone clears the prior preview in that state. Socket cancellation, stalled
receipts, disconnect, backgrounding and keyboard dismissal dispose the stream.

Validation: a clean Release build and `typingpreviewselftest` pass 19 checks.
These include real loopback TLS and H.264 encoding/decoding with synthetic
capture, viewer-link rejection, horizontal edge behavior, new rows, unavailable
caret handling and a simultaneous full-desktop viewer. No real desktop input or
user text is read in those checks. Physical phone tests against the upgraded
host and app-specific caret providers remain release acceptance checks.
