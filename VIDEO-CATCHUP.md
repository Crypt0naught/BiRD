# Shared video catch-up

When a subscriber falls behind the 12-packet shared H.264 history, the Host
resumes that subscriber at the newest retained IDR access unit. If none remains,
it requests an IDR from the existing encoder and resumes there. It does not
restart the encoder, increment its epoch, reconnect the subscriber or change
another viewer's profile. Frame IDs can jump; wire receipt sequence numbers
remain contiguous.

Only Annex-B IDR packets with current-generation SPS and PPS qualify. Parameter
sets are reset on encoder replacement and bounded to 64 KiB. Ordinary predicted
frames are never used as catch-up points. Requests are coalesced and limited to
two forced keyframes per second. Existing write/receipt deadlines still protect
against a genuinely stalled connection. A codec that does not support forcing
keyframes retains the existing lagging-subscriber reconnect fallback, without
disconnecting a healthy subscriber that happens to advance the encoder.

The codec request uses Microsoft's documented
[CODECAPI_AVEncVideoForceKeyFrame](https://learn.microsoft.com/en-us/windows/win32/medfound/codecapi-avencvideoforcekeyframe)
with VT_UI4 for the next input frame. No protocol or Viewer update is required.

Validation: `h264randomaccessselftest` checks parameter-set generation isolation,
dependent-frame rejection, malformed framing and bounds. `sharedcatchupselftest`
uses two disposable authenticated loopback TLS streams with real H.264 decoders,
delays one subscriber beyond the retained history, and verifies skipped frame
IDs, an unchanged encoder epoch, continued decoding and receipt ordering on
both original connections. `fwzselftest` exercises shared profiles, crop and
decoder transitions; `typingpreviewselftest` preserves independent caret video.
These tests use synthetic desktop pixels, without live desktop input.
