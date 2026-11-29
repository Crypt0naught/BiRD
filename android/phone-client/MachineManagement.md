# Watcher machine management

Sign in to Watcher with a Nest Admin account, then select **Manage machines**
under the Nest header or **Machine management** in the BiRD menu. A machine's
connection settings also have **Manage user access**. Nest 1.0.71 or later is
required; the Watcher update is 0.1.43 / versionCode 44.

**Requests** lists pending Host enrollment requests. Approve or Deny opens an
explicit confirmation for the selected request. An expired, replaced or changed
request must be refreshed before review. Approval does not assign other users.

**Machines** lists enrolled machines and opens their cards. Cards show status,
enrollment, check-in and Host version, then the accounts with access. Select an
existing account to add access, or Remove beside a direct assignment. Admin
access is inherited and cannot be removed on one machine. Worker accounts are
not offered for a machine marked Not For Codex.

Older shared-pairing assignments are labeled **Saved pairing**. Removing one
clears its Nest assignment; a previously exported shared pairing remains usable
until revoked at the Host. Watcher explains this limitation before removal.
Managed Nest grants support per-user revocation and closure of their relay
connections.

The panel refreshes while visible, pauses refresh during confirmation or a
pending change, and keeps the existing connection audio and casting lifecycle.
Every read and change is fenced to the original Nest sign-in. Stale requests,
machine changes, user changes and server restarts require a fresh review. An
unconfirmed change is never retried automatically: inspect its exact card or
request with Refresh. Opening a different card cannot clear that uncertainty.
Account replacement clears the panel and ignores previous-account responses.

The WebView receives only public management metadata. Nest derives the acting
administrator from its current authenticated account and enforces authorization.
Host credentials, pairing endpoints and account secrets are not returned.

## Verification

- `node tools/Check-Machine-Management-UI.cjs`: headless real HTML, stub bridge.
- `tools/Check-Machine-Management.ps1 -ToolchainFile <existing paths.json>`:
  production Java request, projection and account-fence tests.
- Nest `machine-management-selftest`: isolated account/config stores and an
  authenticated HTTP handler; no production users or enrollments are changed.
- Existing menu, Bird's Eye, workspace feeds, host update, media and recovery
  regressions cover navigation alongside the new panel.

These checks do not establish physical phone acceptance. Device UI tests require
the live observer badge described in AGENTS.md.
