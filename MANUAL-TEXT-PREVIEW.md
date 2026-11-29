# Manual phone text preview

## Shared FWZ keyboard focus (source candidate)

Phone 0.1.13 and Host 1.0.28 replace the separate preview stream with the existing
shared FWZ H.264 stream. The controlling phone commits its selected text rectangle
through its authenticated primary input connection using `typing-focus`. Every
viewer receives the same encoded crop. Opening the keyboard does not open another
video subscription, capture path, PNG stream or encoder. Hosts advertise
`typingSharedFocus:1`; both the phone and Host need the updated implementation.

Joystick movement and +/− remain local. Releasing the joystick commits one shared
region and requests the ordinary FWZ screenshot-sourced first keyframe. Tiny text
boxes receive native capture padding to satisfy the supported phone's hardware
AVC decoder minimum of 96×96 and 16-pixel alignment; the phone clips that padding
from its text row. A 555×77 selection therefore uses a 560×96 shared capture. The crop
contains the original selected rectangle instead of stretching a small source
into a larger encoding surface. No automatic caret tracking or OCR is involved.

Only the current controller can set or replace this shared target. Every keyboard
opening has a UUID scope, echoed as `typingFocusId` with `typingPreview:true` in
shared frame metadata. A delayed close cannot clear a newer scope or another
controller's target. Keyboard dismissal restores the prior regular FWZ setting.
Control handoff clears the outgoing override; release, expiry, primary disconnect
and desktop revocation follow the existing shared-FWZ cleanup rules. Invalidated
display bounds clear the override before selecting a capture/encoding profile.

The source candidate passes 41 synthetic checks using authenticated loopback TLS,
two decoded H.264 subscribers with identical encoded access units/epochs,
controller and scope rejection, first-keyframe behavior, tiny crops, prior FWZ
restoration, actual handoff/release/expiry/disconnect/revocation paths and four
unused legacy typing slots. Existing `fwzselftest` also passes. These checks do not
capture the real desktop, send input, establish physical phone acceptance or
measure CPU/network savings. Legacy preview protocols remain for old clients;
the updated keyboard path does not use them.

## Released phone 0.1.12 behavior

Phone 0.1.12 and Host 1.0.27 provide a manual preview above the phone keyboard.
Click the desktop at the start of the text you want to enlarge, then open the
keyboard. The clicked point sits 50 desktop pixels inside the preview's left
edge before zoom. Desktop boundaries and exceptionally narrow captures limit
that inset so the point remains visible. The joystick is on the left and stacked +/− buttons are on the
right, leaving the middle for readable text.

Drag the joystick to position a new region. Movement while held uses the cached
reference at no more than half a preview height per second, scaled to zoom and
deflection without hold acceleration; release commits one new region. Cancel commits nothing. A center tap
commits once. +/− changes local magnification without requesting another snapshot
or restarting the preview stream. Zoom saves immediately per connection and
survives keyboard reopening, app restart and subsequent desktop clicks.

The Host advertises `typingManualPreview:1`; the authenticated phone opens
`typing-manual-v1`. Frames use native PNG, with a 4 MiB packet limit and exact
requested-origin/dimension validation before decoding. The path does not track
the caret or run OCR. Opening, zooming or panning the preview grants no control;
ordinary desktop input still requires the phone's explicit control lease.
Closing the keyboard restores the normal desktop stream. Other viewers retain
their own video and focus settings.

Initial phone 0.1.10 verification covered 42 authenticated manual Host checks, 22 existing automatic
preview checks and 123 local phone checks. A physical Samsung phone then passed
native Android decoding, readable text, click anchoring, local-only zoom,
release/cancel behavior and saved zoom after a complete app restart. Its signed
replacement install retained data and Nest sign-in. The prior zoom, normal
desktop and control state were restored, and the test observer was disconnected.
This is one-device acceptance; bandwidth savings were not measured.

The follow-up inset and slower panning passed 35 model/preferences checks and
16 preview UI checks. Signed versions 0.1.11 and 0.1.12 were installed on the same
paired Samsung with matching installed-APK readbacks; the user accepted 0.1.12.
These follow-ups required no automated remote input. The published updater
manifest and complete 0.1.12 download were independently verified against its
198,323-byte APK and SHA-256. This does not extend acceptance to other devices.

The phone APK, manifest and source provenance are retained under `android/`.
The public source excludes signing keys, personal captures and operational
device helpers. See [Android installation](ANDROID-INSTALL.md) for publication
and the phone's `DEVELOPMENT.txt` for source build and test instructions.
