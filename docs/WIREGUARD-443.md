# BiRD Single-Port 443 Stack: Nest Pair, WireGuardNT, and Embedded SSH

BiRD runs all three layers cleanly over port **443** without protocol conflict:

| Layer | Transport | Port | Bind / Exposure |
|---|---|---|---|
| **Nest Pair / Relay** | TCP (HTTPS / WSS) | **443** | Reverse proxy (external OPNsense Caddy or optional built-in Nest Caddy) → loopback Nest relay (`127.0.0.1:47991`) |
| **WireGuard Overlay** | UDP (official EV-signed WireGuardNT `wireguard.dll`) | **443** *(default; configurable, UDP `51820` prohibited)* | Host WAN/LAN UDP `443` → private `/16` pool (default `10.214.0.0/16`) |
| **Embedded SSH (Shell + SFTP)** | TCP (inside WireGuard tunnel) | High port (`49152–65535`) | Bound **exclusively** to the Host's private WireGuard `/32` IP (`--address wireguard` or explicit `10.214.0.x`) |

---

## 1. Reverse Proxy Setup (TCP 443)

### Option A: External Caddy on OPNsense (Recommended if you already run OPNsense Caddy)
- Keep Nest's built-in Caddy **disabled** (default).
- In OPNsense Caddy **HTTP Settings → HTTP Versions**:
  - Enable **HTTP/1.1** and **HTTP/2**.
  - Leave **HTTP/3** **unchecked** so Caddy never binds **UDP 443** (QUIC), keeping UDP `443` completely free for WireGuard.
- Reverse-proxy your Nest domain (`https://<nest-domain>/relay`, `/download/*`, `/viewer/*`, `/deploy/*`) to your Nest machine's internal relay port.
- Add your OPNsense NAT/port-forward rule for **UDP `443`** (or your chosen non-standard WireGuard UDP port) to any Host you want directly reachable from WAN.

### Option B: Optional Built-in Nest Caddy (`-UseCaddy`)
- `Install-BRDEndpoint.ps1 -UseCaddy -PublicDomain <domain>` automatically generates a `Caddyfile` with:
  ```caddyfile
  servers {
      protocols h1 h2
  }
  ```
- This keeps built-in Caddy strictly on **TCP 443** and leaves **UDP 443** free for WireGuard.

---

## 2. Nest WireGuard Control Plane

- Nest persists its WireGuard `/16` IPAM pool, default UDP port (`443`), active leases, and immutable IPv4 tombstones in its DPAPI-encrypted store.
- Open **Nest Monitor → WireGuard** to:
  - Inspect active and tombstoned `/32` leases.
  - Change the `/16` RFC 1918 pool (when no leases exist) or default non-standard UDP port (`51820` is rejected).
  - Revoke an active lease (immediately strips the peer from Host peer lists and tombstones its IPv4) or explicitly release a tombstone.

---

## 3. Building & Installing a WireGuard-Enabled Host

### Packaging with signed `wireguard.dll` and portable Embedded SSH Python
```powershell
.\build.ps1 -Service `
  -WireGuardDllPath 'C:\path\to\official\wireguard.dll' `
  -EmbeddedSshPythonPath 'C:\path\to\portable\python313'
```
- `build.ps1` verifies `wireguard.dll` has a **Valid** Authenticode signature before packaging and automatically bundles `Host\EmbeddedSshWorker\` (`worker.py`, `windows_native.py`, `asyncssh-2.24.1-py3-none-any.whl`).

### Installing the BiRD Service with WireGuard on UDP 443
```powershell
.\Install-BRDService.ps1 -EnableWireGuard -WireGuardPort 443 -WireGuardEndpointHost '<public-or-lan-host>'
```
- Or configure/disable WireGuard on an existing service at any time:
  ```powershell
  brd wg-configure --service --port 443 --address '<public-or-lan-host>'
  brd wg-configure --service --disable
  ```

### Binding Embedded SSH Exclusively to the Host's WireGuard IP
Configure Embedded SSH with `--address wireguard` so the Host automatically waits for its Nest-assigned `10.214.0.x` WireGuard adapter on boot and binds SSH exclusively to that private tunnel IP (never `0.0.0.0` or the LAN interface):
```powershell
brd ssh-configure --service `
  --python "C:\Program Files\BetterRemoteDesktop Service\Host\EmbeddedSshPython\python.exe" `
  --worker "C:\Program Files\BetterRemoteDesktop Service\Host\EmbeddedSshWorker\worker.py" `
  --host-key "C:\Program Files\BetterRemoteDesktop Service\State\ssh_host_ed25519" `
  --machine "<host-id>" `
  --address wireguard --port 52243 `
  --agent "<agent-uuid>" --nest-url "https://<nest-domain>/relay" `
  --username "<nest-user>" --public-key "<agent-key.pub>" --root "<sftp-root>"
```
