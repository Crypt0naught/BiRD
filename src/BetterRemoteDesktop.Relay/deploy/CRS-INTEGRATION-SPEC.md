# CRS + Embedded BiRD Relay Integration Spec (Phase 1 Locked Contract)

## 1. Loopback Control API (`http://127.0.0.1:47992`)
- **Binding:** Strictly `127.0.0.1:47992` (never bound to non-loopback; rejects non-loopback peers with `403`; control routes return `404` on public port `47991`).
- **Authentication:** `Authorization: Bearer <secret>` read from `/etc/itapp/bird-relay.key` (mode `0640`, owner `root:itapp`, never committed/logged). Missing header → `401`, wrong key → `403`.
- **Content-Type:** `application/json` (camelCase), `Cache-Control: no-store`.

### Endpoints
1. `GET /control/health`
   - `200`: `{"ok":true,"service":"bird-relay","version":"...","enrolledHosts":N,"onlineHosts":M,"activeTickets":K,"activeTunnels":T}`
2. `POST /control/hosts/enroll`
   - Request: `{"hostId":"<optional 8-100 char [A-Za-z0-9_-]; generated 32-hex if omitted>","label":"DESKTOP-123","rotateKey":true}`
   - `200`: `{"ok":true,"hostId":"<32-hex>","hostKey":"<64-hex>","label":"DESKTOP-123","enrolledAt":"<ISO8601>"}`
   - Security: `bird-relay` persists only `SHA-256(hostKey)` in `/var/lib/bird-relay/hosts.json` (mode `0600`). Plaintext `hostKey` is returned once to CRS to hand to the enrolling client.
3. `GET /control/hosts` and `GET /control/hosts/{hostId}`
   - `200`: `{"ok":true,"hosts":[{"hostId":"...","label":"...","online":true,"standbyChannels":8,"activeTunnels":0,"enrolledAt":"...","lastSeenAt":"...","remoteIp":"..."}]}`
   - Single host: `{"ok":true,"host":{...}}` (or `404`).
4. `DELETE /control/hosts/{hostId}`
   - Removes host, revokes all tickets for that host, and immediately severs all active host & viewer WebSocket tunnels.
   - `200`: `{"ok":true,"hostId":"...","disconnectedPeers":N}`
5. `POST /control/tickets`
   - Request: `{"hostId":"...","actor":"tech@org.com","conversationId":"123","scope":"desktop","resourceId":null,"ttlSeconds":300,"maxSessionSeconds":14400,"maxChannels":12}`
   - `scope` is `"desktop"` (default) or `"resource"` (requires `resourceId`).
   - Strict relay channel isolation: `"desktop"` tickets pair ONLY with `traffic: null|"audio"` and are rejected (`403`) on `traffic: "resource"`; `"resource"` tickets pair ONLY with `traffic: "resource"` and are rejected (`403`) on `traffic: null|"audio"`.
   - `200`: `{"ok":true,"ticketId":"<uuid>","hostId":"...","ticketKey":"<64-hex>","scope":"desktop","resourceId":null,"createdAt":"...","expiresAt":"...","sessionHardDeadline":"...","hostOnline":true}`
   - Security: Held in memory only (SHA-256 indexed, never written to disk). Multiple channels for one viewer session (control + audio + brief reconnects) share the ticket up to `maxChannels` within `ttlSeconds`; active tunnels are hard-terminated at `sessionHardDeadline`.
6. `GET /control/tickets`
   - `200`: `{"ok":true,"tickets":[{"ticketId":"...","hostId":"...","actor":"...","conversationId":"...","createdAt":"...","expiresAt":"...","sessionHardDeadline":"...","activeTunnels":1}]}`
7. `DELETE /control/tickets/{ticketId}`
   - Immediately revokes ticket and terminates all active WebSocket tunnels for that ticket.
   - `200`: `{"ok":true,"ticketId":"...","disconnectedTunnels":N}`
8. `POST /control/tickets/revoke-by-actor`
   - Request: `{"actor":"suspended-tech@org.com"}`
   - Immediately revokes all tickets and severs all active tunnels for that IT staff member (for CRS suspended-staff / role-revocation enforcement).
   - `200`: `{"ok":true,"actor":"...","revokedTickets":K,"disconnectedTunnels":N}`

---

## 2. Public Relay Endpoint & OPNsense Caddy Route
- **Linux Sidecar:** `bird-relay.service` listening on `0.0.0.0:47991` (relay) + `127.0.0.1:47992` (control).
- **Public URL:** `wss://relay.example.com/relay`
- **OPNsense Caddy:** Add ONE HTTP Handler under existing domain `relay.example.com`:
  - Handle Path: `/relay`
  - Upstream: `http://172.21.1.200:47991` (plain HTTP on LAN; Caddy handles TLS + WebSocket upgrade + `X-Forwarded-Proto: https` + `X-Forwarded-For`).
  - Set `--trusted-proxy <OPNsense_LAN_IP>` in `/etc/systemd/system/bird-relay.service`.

---

## 3. Bundled Windows Runtime (`BiRD\brd.exe`) CLI Contract
- **Runtime Layout:** **ONE single-file, self-contained, compressed executable**: `BiRD\brd.exe` (~50 MB, zero external DLLs, serves BOTH Host and IT Viewer!).
- **State Directory (per-user, zero UAC):** `%LOCALAPPDATA%\CRS.ITMessenger\BiRD\State`

### Auto-Enroll (run on first CRS sign-in, or if not yet enrolled for this PC)
1. `CRS.ITMessenger.exe` calls CRS `POST /api/bird/enroll/begin` (authenticated user session) → CRS calls `bird-relay` `POST /control/hosts/enroll` → returns `{ hostId, hostKey, relayUrl: "wss://relay.example.com/relay" }`.
2. `CRS.ITMessenger.exe` runs (no UAC, `CreateNoWindow=true`):
   ```
   BiRD\brd.exe crs-enroll --state "%LOCALAPPDATA%\CRS.ITMessenger\BiRD\State" --relay "wss://relay.example.com/relay" --host-id <hostId> --host-key <hostKey> --name CRS
   ```
   Stdout JSON:
   ```json
   {"ok":true,"error":null,"data":{"hostId":"...","relay":"wss://relay.example.com/relay","fingerprint":"<64-hex>","hostToken":"<64-hex>","machineName":"DESKTOP-123","stateDir":"..."}}
   ```
3. `CRS.ITMessenger.exe` sends `{ hostId, fingerprint, hostToken, machineName, osVersion }` to CRS `POST /api/bird/enroll/complete` → CRS persists `fingerprint` + encrypted-at-rest `hostToken` linked to the signed-in user (and optionally `it_devices`).

### Background Host Daemon (supervised by `CRS.ITMessenger.exe`)
- Spawn once enrolled (zero UAC, binds ephemeral `127.0.0.1:0` so it never collides with port `47990` or triggers Windows Firewall; auto-exits if `CRS.ITMessenger.exe` exits):
  ```
  BiRD\brd.exe crs-host --state "%LOCALAPPDATA%\CRS.ITMessenger\BiRD\State" --parent-pid <CRS_PID> --allow-local-input
  ```

### IT Direct-Connect Viewer (launched from Technical Support chat)
1. IT staff clicks **Remote Connect** → CRS validates live session + use-agreement + active IT Department staff membership → calls `bird-relay` `POST /control/tickets` → returns ephemeral `Connection` JSON + `ticketId` + `sessionId` to `CRS.ITMessenger.exe`.
2. `CRS.ITMessenger.exe` spawns:
   ```
   BiRD\brd.exe view --connection-stdin --title "CRS Support — <User> (<Host>)"
   ```
   Pipes the ephemeral `Connection` JSON to **stdin** (never written to disk, never in CLI args!) and closes stdin:
   ```json
   {
     "host": "127.0.0.1",
     "port": 47990,
     "fingerprint": "<64-hex host TLS cert pin>",
     "token": "<64-hex hostToken>",
     "route": "cloud",
     "cloud": [
       {
         "name": "CRS",
         "url": "wss://relay.example.com/relay",
         "hostId": "<hostId>",
         "key": "<64-hex short-lived ticketKey>"
       }
     ]
   }
   ```
3. When the viewer exits or IT clicks **End Remote Session** (or IT staff membership is suspended), CRS calls `DELETE /control/tickets/{ticketId}` (or `POST /control/tickets/revoke-by-actor`) to terminate immediately and logs to CRS `audit`.
