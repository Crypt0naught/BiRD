# Deploying `bird-relay` for CRS (`relay.example.com`)

## 1. OPNsense Caddy Route (No new domain/cert required!)
Under your existing **`relay.example.com`** domain in **OPNsense → Services → Caddy Web Server → Reverse Proxy → HTTP Handlers**, add ONE handler:
- **Domain:** `relay.example.com`
- **Handle Path:** `/relay`
- **Upstream Domain:** `172.21.1.200`
- **Upstream Port:** `47991`
- **TLS:** Off (plain HTTP over LAN between OPNsense and `172.21.1.200`, matching your existing CRS handler)
- **WebSockets:** Caddy v2 automatically proxies WebSocket upgrades (`Upgrade` / `Connection` headers) and passes `X-Forwarded-For` + `X-Forwarded-Proto: https`.

Equivalent Caddyfile block (if inspecting generated Caddyfile):
```caddyfile
relay.example.com {
    handle /relay {
        reverse_proxy 172.21.1.200:47991 {
            flush_interval -1
        }
    }
    # existing CRS handler for everything else -> 172.21.1.200:8787
}
```
> Note: `bird-relay` verifies `X-Forwarded-Proto: https` from `--trusted-proxy <OPNsense_LAN_IP>` and rejects plain non-loopback `ws://` connections with `403`. Set `--trusted-proxy` in `bird-relay.service` to OPNsense's actual LAN IP on the `172.21.1.x` subnet (verify via `ip route` on `172.21.1.200`).

## 2. Ubuntu `172.21.1.200` Sidecar Setup
```bash
sudo useradd --system --no-create-home --shell /usr/sbin/nologin --gid itapp bird-relay || true
sudo mkdir -p /opt/bird-relay /var/lib/bird-relay
sudo chown bird-relay:itapp /var/lib/bird-relay
sudo chmod 0750 /var/lib/bird-relay

# Copy published linux-x64 bird-relay binary into /opt/bird-relay/bird-relay
sudo chmod 0755 /opt/bird-relay/bird-relay

# Generate shared loopback control key readable only by root/itapp/bird-relay
sudo /opt/bird-relay/bird-relay --init-key /etc/itapp/bird-relay.key
sudo chown root:itapp /etc/itapp/bird-relay.key
sudo chmod 0640 /etc/itapp/bird-relay.key

# Install and start systemd service
sudo cp bird-relay.service /etc/systemd/system/bird-relay.service
sudo systemctl daemon-reload
sudo systemctl enable --now bird-relay.service

# Verify loopback control API
KEY=$(sudo cat /etc/itapp/bird-relay.key)
curl -sf -H "Authorization: Bearer $KEY" http://127.0.0.1:47992/control/health
```
