# BiRD Host Only for Windows

Opening Host Only on a signed-in desktop first offers **Collect diagnostics**,
**Install/update host**, and **Cancel**. Collect diagnostics is the default:
choose it before changing a host that is not working. Select an unused local
JSON report filename and approve the administrator prompt. The report stays at
the selected location when temporary diagnostic files are removed. It includes
service, runtime, listener and enrollment metadata with redacted errors; it
does not upload data or update the host. Some sections can report collection
errors, so a saved report does not establish that every diagnostic succeeded.
Diagnostics also record service exit codes, up to 120 recent `service.log`
lines without keyword filtering, and matching Service Control Manager events
from the past two hours. Metadata records the scan and output limits, omitted
older lines or events, and shortened messages. Earlier service-log rotation is
unknown; the report is not a complete service history.

From an elevated shell, diagnostics can also run without an installation:

```powershell
.\BiRD-HostOnly.exe --diagnostics --expected-computer YOUR-COMPUTER --out C:\LocalReports\host.json --quiet
```

The output folder must exist and the report filename must be unused. The
report is restricted to its collecting Windows user, administrators and
LocalSystem. Explicit `--install` selects installation; `--quiet` and deployment
ticket options retain the existing unattended installation flow.
An upgrade preserves a stopped service's state. After updating a stopped host,
explicitly start **Better Remote Desktop** (`BetterRemoteDesktop`) in Windows
Services, or run `Start-Service -Name BetterRemoteDesktop` from an elevated
PowerShell window. Confirm the machine stays connected in Nest afterward;
installation completion alone is not a Cloud connection check.

The Host Only package installs the BiRD Windows service as LocalSystem with
automatic startup and file sharing enabled. Fresh installs on workgroup and
domain computers accept Direct connections on Private and Domain networks,
through a TCP rule restricted to the host executable and local subnet. A scoped
ICMPv4 echo rule supports the staged local identity check. Public networks are
excluded. Use `--cloud-only` for an explicitly loopback-only fresh installation.
Normal upgrades preserve the existing listener, firewall policy and enrollment;
they do not silently widen an existing Cloud Only or legacy loopback setup.
To update an existing host and enable Direct LAN access, select **Enable local
connections during update**, then **Install/update host**. The installer updates
the host first, then changes only its listener and scoped firewall rules. It
keeps the pairing, certificate, Nest enrollment and installed Viewer. An already
stopped service remains stopped. From an elevated deployment shell the same
explicit selection is `BiRD-HostOnly.exe --install --enable-local --quiet`.
If the network change fails, the helper attempts to restore the previous listener
and running state and removes only the firewall rules created by that attempt;
it reports any recovery failure. Reconnect the Viewer after installation so Nest
can supply the refreshed route. No Direct connection is claimed until verified.
The service also connects outbound to Nest for enrollment and Cloud fallback.
The service starts independently of a signed-in user.

On the signed-in desktop, the host pauses the local mouse and keyboard by
default while a BiRD client has control. Use **Pause local input during remote
control** in the Host Only tray to change the setting for future control
leases. Press **Ctrl+Alt+Del** on the host to take back control immediately.

### Connect Codex on this computer

After Nest enrollment, Host Only detects Codex Desktop or the Codex CLI on
the signed-in Windows user's PATH, including npm installations. Open **Set up BiRD for Codex** from the
Host Only tray and sign in with the Nest account that should have access
to this host. You can also choose that user's existing protected BiRD
session. Setup automatically reuses the current BiRD Viewer's saved sign-in
for this Nest on the same Windows account, or a valid session already saved
by this setup. Nest admins automatically add this enrolled host to their
own account during setup.

Once the Nest confirms the machine grant, setup registers a user-level
BiRD MCP server for this host and installs direct CLI rules for
`nest-session-status` and `nest-assigned`. Existing MCP entries and
approval settings stay in place. A PowerShell `-Command` wrapper still
uses Codex's per-run approval flow. Setup also prepares the BiRD Call freshness
hook automatically, using the complete installed runtime. Restart Codex to load
the changes, then open **Settings → Hooks** and review and trust **Checking BiRD
Call freshness**. Other hooks and their settings stay in place. Rerunning setup
repairs a missing guard; a changed hook definition requires Codex review again.

Nest advertises the host's actual interface prefixes and approved certificate;
updated Viewers verify the identity before showing a LAN indicator. No manual
address entry is needed for fresh LAN-enabled deployments. See
[local routes and downloads](LOCAL-ROUTING.md).

## Prepare Nest

In Nest, open **Downloads → Deployment → Deployment settings**. Give the Nest a name and
enter its public domain or HTTPS relay address. The setup shows the detected
public IP. Use **Test** to check the HTTPS certificate and verify that the
address reaches this Nest. Then choose **Create Host Only** to export a private
EXE with its enrollment ticket built in, or **Create client bundle**
to export the viewer with this Nest preselected for sign-in.

The generic installer has no preselected owner's Nest. Download it from your
Nest's `/deploy/` link and use a deployment ticket issued by that Nest, or export
the private Host Only installer described above. A fresh interactive generic
install asks you to select that ticket. Existing installs retain their enrollment.
For a host awaiting approval in Nest, choose **Enrollment Requests**, select the
machine, and choose **Approve**. No approval code is required. Double-click a
request or choose **Preview connection** to inspect it using a temporary,
ten-minute administrator connection before approving. A preview receives no
ordinary account access and is excluded from worker discovery. Approval keeps
the same host identity; rejection revokes its preview access.
After the service checks in, grant access to the technician's Nest account.
A Nest administrator can also issue a separate ticket for the generic installer
from elevated PowerShell. This example
authorizes up to 120 workstations for 72 hours and sets the relay capacity to
512 channels as a safety ceiling for the planned workload of up to 20
simultaneous sessions.

```powershell
& 'C:\Program Files\BRD Endpoint\App\brd-endpoint.exe' deployment-ticket `
  --state 'C:\ProgramData\BRD Endpoint' `
  --url wss://nest.example.com/relay --devices 120 --hours 72 `
  --machine-kind physical --capacity 512 --out 'D:\Deployment\bird-ticket.json'
```

The optional `--capacity` change takes effect after restarting Nest. Nest
adjusts spare relay channels as more hosts or viewers connect and favors
active sessions. Each Cloud session normally needs separate input and video
channels, with extra capacity for audio and file transfers. Direct sessions
send media over the LAN. For VM deployments, issue a ticket with
`--machine-kind vm`. Nest prints the ticket ID and expiration. Keep the ticket
file on a deployment share readable only by the computer accounts targeted
for deployment and writable only by deployment administrators.

## Deploy the host

For a LAN push, use **Downloads → Deployment**. Enter the target IPv4 address,
an administrator username and password, choose Physical or VM, and select
**Push and install Host Only**. Nest creates a one-machine enrollment ticket,
copies the installer through ADMIN$, verifies its SHA-256, launches `--quiet`
through Windows RPC/WMI, and verifies that the host service is running. Status
shows connection, transfer, installation and completion separately. Credentials
are used through a private process-input pipe and are not saved or logged.

The target must already permit remote administration for the supplied account.
BiRD does not change remote UAC policy or firewall rules to obtain access.
Canceling stops the local push; an installation already started remotely may
still finish. Check the target before retrying after a cancellation or timeout.
Existing deployment tools can also run the installer with `--quiet` as LocalSystem
or from an elevated shell without end-user interaction.

Put the private Host Only EXE on the deployment share. Run this command as
LocalSystem through your deployment tool or as a Group Policy **computer**
startup script. You can also run it from an elevated 64-bit PowerShell session
inside a VM.

```powershell
$setup = Start-Process -FilePath '\\fileserver\BiRD\BiRD-HostOnly-deployment.exe' -ArgumentList '--quiet' -Wait -PassThru
exit $setup.ExitCode
```

The service retries when Nest is unreachable during startup. A repeated install
preserves the machine identity, existing assignment, and sharing setting.
On a signed-in Windows desktop, the Host Only tray shows the service status,
host version, and enrollment details. Use **Copy Codex Nest handoff** to copy
the account creation and assignment instructions for that machine's Nest.
To bootstrap a Codex session without a Nest account, open **View BiRD SEED**
from the tray and approve the Windows administrator prompt. Select
**Generate New**, then **Copy Codex Handoff**. Generating a new Codex Seed
revokes the earlier code and disconnects its active session. The new code can
be claimed once within ten minutes and provides up to one hour of desktop
control. The handoff includes the account setup and assignment steps.
The generic EXE also reads `bird-ticket.json` beside it or accepts `--ticket <path>`.
Use `--cloud-only` for a loopback-only install. Non-domain computers use
loopback by default. For routed technician networks, use
`Install-BRDHostOnly.ps1` from the script package and pass the authorized CIDR
ranges to `-LanSubnet` instead of the default `LocalSubnet`.
To replace an expired ticket for a pending installation, run the same command
with a fresh ticket for that Nest and machine type. Create VM templates before
enrolling them so each clone creates its own identity.

## Assign machines

Look under **New Enrollments** in Nest. Select a checked-in machine, click
**Grant access**, and choose the technician's Nest username. The technician
can create the account from their own viewer. Their connection syncs after
the grant.

To issue a Bird Seed at the service host, open **Nest icon → Server settings**
in the Windows viewer and choose **Create service Bird Seed**. On a headless
Host Only install, use an elevated PowerShell window.

```powershell
& 'C:\Program Files\BetterRemoteDesktop Service\Host\brd.exe' seed-create `
  --state 'C:\Program Files\BetterRemoteDesktop Service\State' `
  --address $env:COMPUTERNAME --nest-url 'wss://nest.example.com/relay'
```

Use the relay URL for the machine's Nest. Share the one-use code privately.

Revoke a ticket after the rollout to close any remaining enrollment slots.
Machines that already enrolled keep their own host credentials.

```powershell
& 'C:\Program Files\BRD Endpoint\App\brd-endpoint.exe' deployment-revoke `
  --state 'C:\ProgramData\BRD Endpoint' --id '<ticket-id>'
```

The local service log is at
`C:\Program Files\BetterRemoteDesktop Service\State\service.log`.
# Fresh installs from a Nest

The Nest's `/deploy/` download includes public routing information for that Nest.
On a new computer, install it normally and accept the Windows administrator prompt.
No separate JSON file is needed. The computer requests enrollment and displays an
approval code; an administrator reviews it in Nest before granting access.
Enable **Allow public installers to request admin approval** in Nest deployment
settings to accept those requests. Downloading the installer grants no access.

An existing host uses the same download to update its binaries while preserving
its Nest, identity, enrollment, Viewer and network settings. Generic developer
installers can still use a private Nest-issued deployment ticket. Private tickets
are never included in the public download.
