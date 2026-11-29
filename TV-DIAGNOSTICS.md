# TV diagnostics candidate

The TV 0.1.2 candidate keeps 0.1.1's About updater and selected-tab X, with the
same nine connected-view buttons. Speedometer adds the actual **Video route**
beside the existing input Connection route. Media sockets choose their own
route, so a direct input connection can coexist with cloud video.

Public, reproducible Java source lives in `android/tv-client`. Builds accept an
external verified toolchain and the existing TV signer. Private signing keys,
accounts, captures, SDKs and build intermediates are excluded.

`BiRDVideo` emits fixed JSON with phase, actual media route, encoded dimensions,
epoch, receipt attempt, packet bytes, elapsed milliseconds, numeric errno/codec
status and transient/recoverable flags. A strictly validated optional 32-hex
`diagnosticId` comes only from that media channel's authenticated hello and is
public correlation data, with no access authority. Host versions that omit it
remain supported. Invalid nonce strings become null. No viewerLink, token,
host/account identity, endpoint, certificate pin, exception message/stack or
WebSocket reason text is serialized. Logs distinguish received numeric relay
close, TLS close, outer EOF, generic EOF, socket timeout, decoder stall and codec
failure. Expected local stops are distinct. A bounded 32-record memory ring
retains recent entries; no extra UI/export permission is introduced.

## Proposed bounded device procedure — review before execution

1. Select only the existing paired Chromecast serial
   `adb-2B071HFGN3G6FA-K85CPX._adb-tls-connect._tcp`. No auto-pair, server reset,
   discovery-based installation, or fallback to a different device. Check its
   state, compare its serial in memory to the expected Chromecast, confirm the
   leanback feature and SDK >= 29, and extract only the installed TV package
   version/code. Do not dump device settings or endpoint/account data.
2. Verify the candidate APK length, SHA-256, package/code and existing TV signer
   against the immutable handoff. Reject downgrade or a changed candidate.
3. After the release chat selects installation, use the selected serial with
   `install -r` only. Keep app data and sign-in; no uninstall, permission grant,
   downgrade, pairing changes or modification of Nest 25's sealed TV payload.
   Updating restarts the TV app and its viewing connections. Relaunch the TV
   app only as part of that selected procedure; reopen its machines normally.
4. Resolve only this package's current PID. Read at most 128 recent log entries
   for that PID and the `BiRDVideo` tag, with an eight-second command limit and
   bounded captured output. Do not clear logcat. Parse records in memory and
   output only the exact reviewed schema, rejecting other JSON keys/types or
   arbitrary prefix text. Correlate valid diagnosticId values with the host's
   sanitized diagnostics. No broad logcat/dumpsys, desktop input, extra observer,
   screenshots or phone activity is required by this read.

No TV device read, installation, live Nest change or host service operation was
performed when preparing this source candidate.
