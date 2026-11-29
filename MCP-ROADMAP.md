# Desktop MCP acceptance and development feedback

Preview downloads and their manifest/length/ETag checks are implemented. Device
sign-in, MCP lifecycle, download and existing account/signing fixtures pass. Device
approval supports an existing account on another computer without exporting its
password or source session; it does not add persistent device refresh or a new
MCP authentication tool. Revocation cancels pending approvals and publication of
new private files is atomic without overwrite.

Live desktop observer/acquire/release behavior and both Viewer badge views have
been validated without native input. This does not establish account-linked
MCP adoption, human takeover or two-site messaging acceptance. Those remaining
deployment checks are tracked separately; operational machine identities and
detailed live-test records remain in the private deployment journal.

The following requirements come from development use. They are not all completed
capabilities and do not authorize replay of retained operations.

| Priority | Addition | Acceptance |
| --- | --- | --- |
| 1 | Read-only health, identity, grants and capabilities | Distinguish adapter unavailable, transport blocked, sign-in required, grant missing, unsupported capability and host offline. Report only safe identity/version/capability metadata. Confirm actual installed tools and effective runtime access; never infer a user's profile from source or fixtures. |
| 1 | Existing-account renewal | Reuse the user's stored account and protected credential through a supported native path. Return typed SignInRequired or username/expiry success; never expose passwords, tokens or protected file contents. No registration, reset or additional grants as an expiry workaround. |
| 1 | Native credential diagnostics | Include the safe Windows error code and supported execution-context guidance when the native credential API fails. A matching Windows username or SID alone does not establish credential-vault availability. Diagnose without printing credentials or repeatedly attempting sign-in. |
| 1 | Typed result and progress envelopes | Preserve MCP framing; provide structured errors, phase and uncertainty separately from human text. Reject arrays where an object is required. Preserve opaque IDs exactly, including uppercase TargetId. No shell JSON interpolation. |
| 1 | Operation budgets and finalization | Expose appropriate operation/deadline semantics and sticky failures. A native request timeout and a child process/drain timeout are different. For child wrappers support the selected 25s/5s budget where required, finalize output and record partial state. Never silently retry a mutation. |
| 1 | Stable operation and custody receipts | Persist operation IDs, expected prior states and observed outcomes. Chat rotation must reuse an existing receipt rather than replaying payload or reconstructing a caller. MCP transport ownership is not retained PowerShell-process custody. |
| 2 | Exact file handoff through MCP | Reuse the tested CLI transfer implementation with explicit recipient, job, operation UUID, byte length, SHA-256 and receiver verification. Preserve uncertain outcomes and require status reconciliation before retry. |
| 2 | Host/runtime/OS/actor capabilities | Use read-only, credential-free metadata. Distinguish originating computer, assigned target, Windows execution identity, Nest user and caller-supplied chat binding. Do not overload assignment fields with site metadata. |
| 2 | Host LAN configuration | Provide supported administrator inspection and configuration of the installed listener, advertised direct address and scoped firewall rule while preserving enrollment, identity and rollback. A saved loopback address cannot provide remote LAN access. Ordinary host upgrades preserve the listener; changing Viewer routing alone does not enable a host's LAN listener. |
| 2 | Directory presence and idle delivery | Distinguish a live MCP process from a loaded/working chat. Test heartbeat expiry and reconnect. Automatic idle-chat wake-up or Codex turn interruption requires a supported verified route; current inbox polling does not provide either. |

The original retained caller and completed handoff IDs remain untouched. CRS
build admission, account grants, service updates and operation allocation are
separate authorities. No roadmap item changes them.
