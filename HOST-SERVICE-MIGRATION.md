# Migrate an existing desktop registration to a Windows service

An older enrollment can remain registered as `desktop` after its computer moves
to the official Windows service Host. Cloud connections can work while inventory
reports fail the intentional desktop/service type guard, leaving Host version
and last check-in unknown. Reinstalling the same Host files does not change this
Nest registration.

The local Nest administrator endpoint supports an explicit migration:

```json
{
  "op": "host-promote-service",
  "hostId": "EXACT_EXISTING_ENROLLMENT_ID",
  "target": {
    "host": "EXACT_REGISTERED_ADDRESS",
    "port": 47990,
    "fingerprint": "EXACT_REGISTERED_CERTIFICATE_SHA256"
  }
}
```

Submit through `/admin/seeds` on the loopback administrator listener with the
existing local administrator key. Inspect `/admin/seeds` with `grant-options`
first, and independently verify that the intended installed Host is now running
in service mode with the same pinned identity. Keep keys out of logs and chat.
Normal account sessions, including an account with the Admin role, cannot call
this operation; the public relay listener cannot expose it.

The action requires an approved, allowed enrollment, its exact current address,
port and certificate, and no pending certificate review. It changes only an
existing `desktop` registration to `service`. The enrollment ID, relay, account
credentials, saved profiles/routes, grants and login sessions remain unchanged.
An exact repeated request is a no-op; an unknown or changed target is rejected.
It cannot approve a new certificate, convert a runner, or downgrade a service.
Normal Host reports retain their existing type guard.

After migration, let the real Host's normal report loop supply version and
activity metadata. Verify its next check-in through the administrator enrollment
inventory. Do not fabricate a report, remove/recreate the enrollment, or modify
the private account store directly.

Validation commands: `hostmigrationselftest` (18 synthetic protected-state checks),
`hostmigrationhttpselftest` (7 loopback HTTP checks), and `sessionselftest`
(29 existing login-continuity checks). This implementation checkpoint does not
itself migrate a live enrollment or publish/install a new Nest package.
