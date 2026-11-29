# Service connection diagnostics

The service console worker records authenticated connection failures in
`State/connection-diagnostics.jsonl`, retaining one previous file. Each file is
limited to 128 KiB. A bounded queue holds at most 32 records; logging never waits
on a desktop connection. Repeated channel/exception/reason combinations are
limited to once per two seconds, except independently correlated media failures.
Each correlated TCP channel already records only its first failure. At most eight
records per second are written overall; no per-nonce dictionary is retained.
Dropped or suppressed records are not a count of all failures.

Records contain UTC time, fixed channel/exception/reason enums, numeric HResult
and an optional numeric native error. They contain no raw exception messages,
request strings, account names, tokens, network addresses or file paths. Unknown
values use fixed `Other`/`Unspecified` enums. The general Host text logger remains
disabled for the installed service. Preauthentication probes and cancellation
before successful authentication do not produce records.

The shared-history lag failure also snapshots the current capture cadence,
encoded dimensions, retained frame count and missed-frame distance. These are
numeric stream measurements, with no viewer identity or route information.
The history limit, timeout values and reconnect behavior are unchanged.

`Cancellation` alone does not prove a video receipt timeout; the existing timeout
paths can throw the same cancellation exception. An authenticated peer closing a
short-lived channel can also produce `EndOfStream` without a fault. Correlate
timestamps and the `Video`/`TypingPreview` channel with observed interruption.
This is diagnostic instrumentation, not a disconnect fix or physical acceptance.

The service records only the first observed failure for a TCP channel. Phase
values identify `Capture` (including shared packet preparation), `FormatWrite`,
`PayloadWrite`, `ReceiptRead`, `AuthValidation`, or the outer `Connection` catch.
Receipt failures are recorded before completing the sender's receipt channel.
`DeadlineExpired` means that operation's existing local deadline expired while
the connection was otherwise active. Service shutdown and connection cancellation
have separate fixed stop causes. Authorization checks still run every three
seconds and fail closed immediately; rejected validation and unavailable
validation are recorded before cancellation. No grace period or timeout changes
are introduced.

The successful authentication hello includes `diagnosticId`, a fresh 32-character
lowercase hexadecimal nonce for that TCP connection. Failure records include the
same `DiagnosticId`; it confers no access and is independent of viewer links,
credentials, account names and machine identities. Unrecognized hello properties
remain optional for existing clients. Correlating the client and Host nonce can
identify the affected connection without exporting private identity fields.

Run `brd.exe host-connection-diagnostics-selftest` for synthetic classification,
privacy, retention and rate-limit checks without GPU, desktop or network access.

## Live audio comparison

The signed Host update includes the existing 12-second Windows capture and
Opus comparison recorder. The manual service updater lets a Windows
administrator arm the recorder for a specific Nest account.

```powershell
.\Update-BRDService.ps1 -AudioDiagnosticsAccount codex
```

Use `-AudioDiagnosticsHostId` when the Host has more than one Nest enrollment.
The grant expires after two hours. On an already updated Host, use the installed
`brd.exe service-audio-diagnostics --op arm --username codex` from an
administrator shell. The same command supports `--op status` and
`--op disarm`.

While Opus audio is playing, use the authorized account's saved Nest session.

```powershell
brd audio-compare --session <protected-session-file> --machine <host-id> --out comparison.zip
```

Each request saves one comparison ZIP through the authenticated BiRD connection.
The grant stays armed for repeat captures during the test window. Captures use
the live Opus stream without taking control, changing the Windows audio output,
or opening a Windows admin prompt. Keep the ZIP private because it contains the
Host's playback audio.
