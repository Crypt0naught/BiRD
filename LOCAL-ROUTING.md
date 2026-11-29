# Local routes and downloads

BiRD uses the actual prefix length on each active adapter. It never assumes
`/24`, enumerates a subnet, broadcasts discovery packets, or guesses nearby
addresses. A `/12`, `/16`, non-byte IPv4 mask, or IPv6 prefix uses the same
comparison. Both reported subnets must contain the peer's address. A private
address or a shared public IP alone is insufficient.

## Host indicator

Fresh Host Only deployments bind a LAN listener on workgroup and domain PCs.
Installer-created TCP and ICMPv4 echo rules admit only the local subnet on
Private/Domain profiles. Public profiles stay closed; explicit Cloud Only and
the settings of existing upgrades are preserved. No live machine is reconfigured
by these source changes.
An existing loopback host can opt in through **Enable local connections during
update** in Host Only setup (`--enable-local` for explicit scripted deployment).
The transaction preserves its identity, enrollment, Viewer and stopped/running
state; failures attempt to restore the previous listener and remove newly created
rules. Diagnostics never enables the network option.

An enrolled host includes its local interface addresses and masks with its
normal Nest check-in. Nest supplies hints only for an allowed, online desktop
host with a recent report and approved certificate. A loopback listener is not
advertised as reachable on a physical adapter. Older hosts without masks show
no verified LAN indication until updated; normal Cloud access remains usable.

Bird's Eye stages each check:

1. Inspect local adapter information and the authenticated Nest hints locally.
2. Pick one advertised address on a mutually matching subnet. Send one 8-byte
   ICMP echo with a 350 ms limit. No reply means unknown reachability, not offline.
3. On a reply, perform a TLS handshake against the saved certificate fingerprint.
   Send no BiRD authentication token or application request. No desktop, video,
   screenshot, input lease, or viewer registration is opened by this check.
4. Show **LAN** only after the certificate matches. A later desktop connection
   repeats its normal certificate and access checks before opening video.

All callers in the process share the cache and probe gate. The aggregate limit
is one new address probe per second; one pass checks at most one address.
Successes last five minutes. Failures back off from 30 seconds to 15 minutes;
a certificate mismatch waits 30 minutes. Adapter changes invalidate cached
network eligibility. A configured mandatory proxy disables direct probing.
Cloud-only preferences remain Cloud-only. Local-first connections use verified
advertised candidates when available. Legacy pairings retain their saved route.

## Automatic downloads for each deployment

The Nest download panel publishes `/download/get/client`, `/download/get/viewer`,
and `/download/get/host`. `/download/get/mcp` is also available. These return a
Windows launcher bound automatically to that Nest's configured HTTPS origin and
one fixed package type. No account, token, State, or publisher-specific hostname
is embedded. The launcher uses the bundled standalone Viewer as its template;
its initial download has the Viewer's size. Existing users can skip that initial
download through **Nest → Download from this Nest** in the updated Viewer.
The Viewer launcher installs the verified package for the current Windows user
and creates or replaces the **BiRD** desktop and Start menu shortcuts.

The downloader obtains a small, bounded interface/prefix advertisement over the
Nest's existing HTTPS address, cached for 15 minutes. It considers only mutually
matching local subnets. The subsequent HTTPS connection goes to a candidate LAN
address while retaining the original URL, Host header, SNI and normal certificate
validation. It does not weaken TLS, rewrite DNS, modify the hosts file, or ask a
router to change its configuration. Configured proxies retain their route.

A failed local connection falls back to the public address. The package
downloader also restarts an interrupted LAN body once over the public route.
HTTPS metadata supplies a strong SHA-256 ETag and bounded length; an If-Match
request fixes the selected package, and its full bytes are hashed before the
destination is replaced. A mismatch preserves the previous destination.
Downloads save files without executing or installing them.

Nest distinguishes actual local peers using its adapter masks after processing
one forwarded hop from the explicitly configured reverse proxy. Local downloads
use LAN bandwidth rather than the WAN viewer-protection budget. A loopback proxy
with missing forwarding data, an arbitrary private IP, and untrusted forwarded
headers do not establish locality. The response reports `X-BiRD-Route` as
`local` or `external`. Existing raw `/download/`, `/viewer/`, `/deploy/` and
`/download/mcp/` links remain usable for compatibility and programmatic clients.

The normal Nest build bundles the matching Viewer template, so new deployments
get these routes and per-Nest bindings automatically. No live services are
changed by building the source. Real LAN/WAN throughput and interoperability
with a site's proxy, firewall and certificates require deployment acceptance.
