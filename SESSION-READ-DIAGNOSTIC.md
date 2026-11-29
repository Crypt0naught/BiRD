# Local session-file diagnostic: source candidate

This candidate is prepared for independent review. Its Release build and 20
synthetic privacy checks pass. Another 25 checks pass using disposable protected
test files and stage fault injection in the actual shared reader. It has not
read a real account's session or been deployed. It does not authorize another
operator attempt or reuse any consumed helper intent.

`brd nest-session-file-diagnostic --session ABSOLUTE_FILE` reads through the same
`ReadSessionCore` and `PrivateNestFile.Read` used by normal Nest CLI commands.
It opens and decrypts the protected session in memory. It never contacts Nest,
reads a credential vault, signs in, writes a session, or claims that the server
accepts the token. Ordinary login output and error classifications are preserved.

The output contains only `schema`, `localReadable`, `stage`, `outcome`,
`nativeErrorCode`, and three fixed false values: `serverValidated`,
`loginAttempted`, `credentialRead`. It excludes paths, path hashes, identity,
tokens, relay URLs, expiry, raw exceptions, stacks and decrypted content.
Exit 0 means only local readability; exit 2 means local diagnosis stopped.

Relative references stop at `preflight` before any file access. Read stages are `attributes`, `reader-entry`, `exists`, `open`, `length`, `read`,
`decrypt`, `json`, and `validate`. The decrypt call has a no-inline boundary
so a missing ProtectedData dependency is reported in the decrypt region.
A stage identifies the active operation, not the cause. For example,
`file-not-found` at `decrypt` does not prove that the session path is missing.
Only a bounded Win32 error integer is retained; cryptographic HRESULTs are
not mislabeled as Win32 errors. Unknown exception types become `other-failure`.

The shared file reader still holds one open stream through its length check
and bounded read, uses CurrentUser DPAPI, and clears the decrypted byte buffer.
The existing public two-argument reader method remains compatible.

The pure self-test uses only injected stage callbacks and synthetic exceptions.
The separate disposable fixture verifies real CurrentUser DPAPI readability,
corrupt data, invalid JSON/models, and injected file-not-found failures at each
stage while the synthetic file still exists. It clears its unique test directory.
No real account, protected session, vault or network is required for these tests.

Any real diagnosis needs separate selection of the exact existing reference and
ordinary Windows user/computer, an independently reviewed pinned binary, a new
one-use intent and sanitized receipt. Stop after one selected diagnostic. Do not
infer human/agent process parity from equal SIDs, and do not retry login or reset
an account because this command reports a file-read failure.
