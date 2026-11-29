# BiRD: Better interactive Remote Desktop

The Windows x64 BRD app combines the connection viewer and desktop host in
one window. It uses certificate-pinned TLS for Direct and Nest Cloud connections,
and can use hardware video encoding and decoding where available. The full
release also contains a JSON command-line client and a Windows service package
for unattended access.

Bird's Eye verifies advertised local hosts with subnet-aware, cached checks.
The Nest download panel and **Nest → Download from this Nest** provide automatic
LAN package routing with normal HTTPS validation and public fallback. Each new
Nest deployment binds its own download launchers automatically. See
[local routes and downloads](LOCAL-ROUTING.md) for stages and compatibility.

## Install the viewer for your Windows account

Run **BiRD Viewer Setup** from your Nest's Downloads page and select **Install**.
Setup creates or replaces the **BiRD** desktop and Start menu shortcuts.
The installation uses the same saved connections and Nest sign-in.
Installed copies use `%LOCALAPPDATA%\Programs\BiRD\brd-client.exe`. The
Start menu and BiRD-created desktop shortcuts for the installed Viewer keep
working as updates replace the executable at that path.
The Viewer and Windows bundle installers back up and remove stale BiRD entries
from the current Windows user's tray history.
Setup and Nest sign-in establish trust in the selected Nest's update signing key.
The installed viewer then checks that Nest for verified updates in the background.
Use **About → Check for Update** to query Nest. If a newer compatible signed
viewer is available, choose **Update viewer** to download, verify, install and
restart. Checking needs no installed or connected host and does not stage an
update. Opening About does not start that check.
When a verified update is ready, choose **Exit** from the tray to apply it.
The next Start menu launch uses the updated viewer.
To upgrade with the Viewer closed, download the current standalone Viewer from
Nest, open the download, and choose **Install BiRD for this user…** again. If
you previously pinned a downloaded copy, pin the Start menu entry once.

## Install the Windows suite

Run `BiRD-Setup-<version>-win-x64.exe` and select **BiRD Client**, **BiRD Nest**,
or both. Under Client, select **Install the Windows host service** if this PC
should accept remote desktop connections before sign-in. Approve the Windows
administrator prompt to install the selected components.

- **BiRD** on the desktop opens the Client and its Server tab. New Nest sign-ins
  use the configured default Nest relay. Existing profiles and pairings
  stay in their current Windows account. The tray menu's **Open Admin** command
  selects the Windows service controls in the **Server** tab.
- **BiRD Nest** on the desktop opens the local administrator monitor. Both
  Nest installers create this shortcut with an icon Windows can read before
  elevation. A fresh
  Nest listens on `127.0.0.1:47991` with local administration on port `47992`.
  To serve other computers over HTTPS, configure the reverse proxy described
  under **Cloud endpoint**.

Setup can install the missing service components on a computer that already
uses BiRD. It preserves the configuration and binaries of any existing Windows
host or Nest service. Installing Client updates the **BiRD** desktop shortcut
to the packaged app.

Build the single installer with `./build.ps1 -Suite`. Setup embeds both
component payloads and requires no package downloads on the target computer.

For a shareable Nest installer, build `./build.ps1 -NestSetup -ReleaseVersion <version>`.
Give the resulting `dist/BiRD-NestSetup-<version>-win-x64.exe` to the new Nest
administrator. It selects Nest by default, prompts for administrator access,
and includes matching Viewer, Client installer, Host installer, and MCP archive
downloads. Hosts generate MCP setup handoffs using their own configured Nest.
It does not install a desktop host on the Nest computer. Fresh deployments
create their own state and accounts; existing Nest updates preserve their
deployment settings. Packages are built from source without copying an
installed Nest's state, credentials, enrollments, or signing keys. A public
HTTPS deployment still needs its own domain and proxy configuration; use
`-CaddyPath <path>` to bundle Caddy when building the installer.
The default build also produces this Nest installer and a versioned
`BiRD-MCP-<version>-win-x64.zip` with the CLI, developer wrapper, generic
setup guidance, and a file checksum manifest. Creating that archive does not
change a user's MCP configuration or the server's published preview routes.

## Run the desktop host

1. Extract the release ZIP on the computer or VM you want to control.
2. Open `brd-client.exe` and select **Server**. Use **Elevate to administrator**
   to open the editable server controls. The desktop host runs in the
   signed-in Windows desktop. For unattended access, use the Windows service.
3. Choose the listening address (`0.0.0.0` for LAN) and press **Start host**.
   **Keep awake** uses Windows' power API; **Mouse jiggle** also moves one pixel
   and back every 30 seconds. Stop host stops both. Disable jiggling for idle
   bandwidth/capture benchmarks. No startup tasks are installed.
4. Enter the VM's reachable IP in the export field and choose **Export connection**.
   Copy that connection JSON privately to the client. It contains the access
   token and certificate fingerprint, not the server private key.
5. A firewall may require an inbound TCP 47990 rule for the intended client on
   the guest's active network profile. The app does not change firewall rules,
   UAC, credentials, or port forwarding. Do not expose it directly to the Internet.

The close button hides the app in the notification area. Open viewers and
desktop hosting stay active. Use **Exit** on the tray icon to close the app
and its sessions. Use **Stop service** on the elevated **Server** tab to
stop the separately installed Windows service.

The app creates its identity under `%LOCALAPPDATA%\BetterRemoteDesktop`, protected
with a user-only directory ACL. Do not distribute `host.json` or `host.pfx`.
The connection file grants desktop control: keep it private. To revoke all
clients, stop the host and generate a new identity in a new `--state` directory.
Certificates expire after one year; rotate the identity before then. TLS pinning
authenticates the exact certificate rather than a public CA or host name.

## Focused Window Zoom (FWZ)

With an updated host and viewer, claim control and press the existing focused-window
zoom button. FWZ follows the host's active window and modal dialogs, cropping before
encoding. Closing a dialog follows whichever window becomes active next. With no
active window, FWZ stays enabled and shows the desktop until another window becomes
active. Press the button again to restore the selected monitor.

Enabling FWZ or settling on a different active window boosts only its initial
keyframe: twice the current video bitrate, capped at 6 Mb/s. The following frame
returns to the normal adaptive FWZ bitrate. Window identity is tracked even when
two windows occupy the same area. Moving or resizing the same window does not
rearm the boost. A viewer joining an existing focused stream receives a fresh
screenshot-sourced keyframe without rearming a boost already used for that target.

The Print screen and Print focused window buttons temporarily give bandwidth to
their screenshot transfer. Live video yields to at most 350 kb/s and 3 FPS while
the transfer is active, then restores its normal adaptive profile with a fresh
picture. Screenshot capture resolution and compression quality are unchanged.
This takes precedence over an FWZ keyframe boost and applies to the shared host stream,
so other viewers of that host also see the temporary video reduction. Normal
clipboard polling does not trigger it. The relay's configured bandwidth limit
continues to apply.

All updated viewers follow the shared host focus; only the controller can change
it. One host-wide H.264 encoder serves every viewer. The controlling viewer selects
the video profile and monitor; spectators follow it. Before anyone claims control,
the first viewer supplies the initial profile. Releasing control keeps that profile.
Every desktop Host start runs a background H.264 benchmark, including the first
start after installation or upgrade. The live desktop uses a 480p compatibility
profile while testing, then uses the best profile that met the 30 FPS target
within the viewer's requested resolution and the route's limits. Hosts with no
qualified profile stay in compatibility mode. Nest receives the completed
benchmark with the Host's status report. Actual playback FPS remains adaptive.
At 480p with a software encoder, compatible viewers can receive shared batches
of changed desktop regions during sparse motion. A viewer joining midstream
gets a shared full picture before applying further batches. Widespread motion,
larger batches, and mixed viewer versions use the shared H.264 stream. Sustained
software encoding overruns reduce live video to the 480p compatibility profile
and lower its frame cadence while audio continues on its own stream.
Each viewer still has a separately encrypted network delivery connection. Sharing
encoding reduces host processing; it does not eliminate per-viewer upload traffic.
Frame metadata keeps pointer coordinates aligned with the displayed crop. Remote
drags hold their coordinate system until the gesture ends. Releasing the control
lease clears FWZ; a control handoff preserves it.

New shared-stream hosts require updated H.264-capable viewers; older viewers receive
an update-required message instead of starting a second encoder. Updated viewers
can still connect to older hosts with their existing behavior.

Saved connection rows show authenticated request round-trip time, the controlling
user and a clickable 👀 count before opening video. Active-control host names and
viewer tabs glow green. Hover over the tab name to see who has control. The toolbar
counter also appears in full-screen mode, with the count above the eyes; clicking it
opens a live connected-user list. Counts include all watching users, including you,
and exclude status, input, clipboard and audio channels. Nest account names are
verified with a session-bound proof. Other names are labelled device-reported.
Presence refreshes approximately every 2 seconds in viewers and every 3 seconds in
the connections list; unavailable or older hosts show unknown presence.

## Deploy to another Windows computer

Replace all example addresses (such as `192.0.2.20` and `192.0.2.50`) with your own host and client addresses. These are reserved documentation addresses, not a real LAN subnet.

Use the Windows x64 service ZIP on a physical computer or VM with an
interactive Windows console, including Windows Server with Desktop Experience.
Extract the full ZIP. In an elevated 64-bit PowerShell window, change to
the extracted folder and substitute the host's reachable LAN or VPN address.
Close the desktop host first if it uses the same port.

```powershell
$pairing = Join-Path $env:USERPROFILE 'Documents\brd-developer.json'
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\Install-BRDService.ps1 -ListenAddress 192.0.2.20 -PairingFile $pairing
```

If Windows marks the downloaded installer as remote, verify the package
before running `Unblock-File -LiteralPath .\Install-BRDService.ps1`.
The command installs the service, starts it automatically, and writes the
private pairing file. Use `-PairingAddress` if the client should use a DNS
name or an address different from the listener address. For a VM, use an
address reachable from the developer's machine.

The service starts a notification icon in the active signed-in user's
session. The icon displays service state independently of that user's
saved connections. The **Server** tab shows service state to all users.
Starting or stopping the service, starting the desktop host, and showing
or exporting a pairing all require elevation.

Allow inbound TCP 47990 on the host only from the developer's LAN or VPN
addresses if Windows Firewall blocks it. For example, use the actual host
and developer addresses and the network profile in use.

```powershell
New-NetFirewallRule -DisplayName 'BRD developer access' -Direction Inbound -Action Allow -Protocol TCP -LocalAddress 192.0.2.20 -LocalPort 47990 -RemoteAddress 192.0.2.50 -Profile Private
```

Give the developer the Windows developer ZIP and share the pairing JSON
privately. On their workstation, they can import the JSON into
`brd-client.exe` and connect, or verify access from a terminal using
`brd-dev.exe`. The pairing file grants desktop control after the viewer
claims it. Keep it outside the source tree and out of chat.

```powershell
.\brd-dev.exe status --connection .\brd-developer.json
```

When replacing a developer's access, run the installer again from an
elevated window with a new output filename. This restarts a running
service, disconnects current viewers, and revokes every previous copy of
the old pairing. Share the new file with the developers who should retain
access.

```powershell
$next = Join-Path $env:USERPROFILE 'Documents\brd-next-developer.json'
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\Install-BRDService.ps1 -PairingFile $next -PairingAddress 192.0.2.20 -ReplacePairing
```

To export another copy of the current pairing, omit `-ReplacePairing`.
Two connected viewers can pass control with **Request control** while
keeping their connections open. For Codex or another restricted runner,
the new session needs an approved TCP route to the host and port. BRD
can also use a configured proxy when it permits that endpoint.

Service mode follows the active physical console, including a VM console.
In a local verification environment it streamed the Windows sign-in screen and the secure UAC
desktop. A remote mouse click approved a UAC consent prompt. After a test
password was set, BRD entered it on the secure sign-in screen and submitted
it with Enter, unlocking the session. Sign-in after a fresh boot is still
unverified.

Viewers start with input off. Windows keeps enforcing account credentials
and approval. BRD drops the control lease when Windows changes desktops.
The viewer reconnects to the new desktop, and you can use **Enable input**
again once its picture appears. Service installation and upgrades automatically
configure Windows to allow remote Ctrl+Alt+Del from services, retaining an
existing Ease of Access allowance. Use the viewer's Ctrl+Alt+Del button while
you have control. Setup reports an error if it cannot configure the required
policy; an organization-managed policy can subsequently override it. The shared
Windows policy is retained when removing BiRD. File sharing and the desktop
notification belong to the signed-in desktop host.

Check the service with `Get-Service BetterRemoteDesktop`. Worker startup
errors are recorded in `State\service.log` under the installation folder.
Use `./Install-BRDService.ps1 -Remove` from an elevated window to remove
the service registration and stop the worker. The protected installation
and identity are retained for reinstalling.

## Command line for agents

Desktop CLI commands automatically report CLI activity to updated hosts. The
normal Codex badge appears during those commands and for ten seconds after a
one-shot command disconnects. A linked persistent `agent-session` gives the badge
a green glow while connected, including while observing. The green machine name
continues to identify input ownership. Tooltips distinguish active connections
from recent CLI activity. These are client-reported activity labels and grant no
permissions; a Codex account role is not required. `--agent codex` remains available
for explicit identification on older compatible hosts. `brd-dev version` reports
the actual executable's version, SHA-256 and local capabilities.
Older CLI/host/Nest combinations retain their previous activity behavior; use
matching updated components when accepting the new badges and cursor feedback.

Viewer tabs also show a loading bar during host-reported CLI/Codex file transfers,
while preserving the machine name's control color and connection badge. The new
`handoff-target` / `handoff-file` commands send a reviewed file to the selected
ordinary user's BiRD inbox with saved length/SHA-256 receipts. This requires the
updated host and enabled file sharing. See [ordinary-user handoff](USER-HANDOFF.md)
for recipient selection, syntax, progress and uncertain-delivery handling.

The viewer retries interrupted connections for up to two minutes and requests a
free control lease again if it was controlling before the interruption. It does
not displace another controller or replay queued keyboard/mouse input. Nest-managed
LAN connections default to local-first routing, with cloud fallback. Routing can
be changed without changing Nest-managed credentials. Previously forced Cloud-only
managed LAN entries migrate once; later explicit routing choices are preserved.

```powershell
.\brd.exe status --connection connection.json
.\brd.exe screenshot --connection connection.json --out screen.jpg --width 1600
.\brd.exe screenshot --connection connection.json --out window.jpg --focused-window --quality 90
.\brd.exe click --connection connection.json --x 300 --y 240
.\brd.exe key --connection connection.json --keys Ctrl+A
.\brd.exe text --connection connection.json --text "hello"
.\brd.exe scroll --connection connection.json --delta -120
.\brd.exe view --connection connection.json
```

Commands emit one JSON result and use exit code 0 for success, 1 for failure.
Use `--timeout SECONDS` to override the default 15-second client timeout.
Use `--text-file PATH` to avoid command-line quoting for multiline text.
Screenshots are JPEG files; results include source and encoded dimensions,
source origin, sequence number, and server capture/encode time.

Coordinates are **original Windows desktop pixels**. Secondary displays can
have negative coordinates. The screenshot command captures the primary display.
For a screenshot of width W representing source width S, map x with
`originX + floor(x * S / W)` (and similarly for y). The viewer does this mapping
and ignores clicks in its letterbox margins. Its input checkbox defaults off.
The viewer opens the saved connection list. Choose **Add Bird Seed** to add
access, or sign in to Nest for your saved hosts. Existing private pairings remain
available. Select the saved entry and choose **Connect**. The session replaces the connection list in the tab
row. Select **+** to bring the list back and open another session.
**Disconnect** closes the current session. When the remote picture has focus
and you have control, mouse movement, **Tab** and **Shift+Tab** go to the host.
Saved profiles stay with your Windows user account or sync through Nest
when you sign in.

The **Server** tab is available in an elevated viewer. Right-click the tab
row and clear **Show Server tab** to hide it for your Windows account.

The list checks whether each saved host responds to a pinned, authenticated
status request. **Unreachable** can mean the host is off or the current
network path is unavailable. Open **File transfer** from a connected session
to send or save files when the host has enabled **Share files**. Transfers are limited to the host's
dedicated **Transfer folder**, and existing files are preserved.

The session toolbar opens **File transfer**, toggles **Full screen**, and lets
you **Disconnect**. Select a monitor or **View All** from **Select monitor**.
Full screen starts with the toolbar collapsed and the remote picture filling the
screen. Hover over or click the small tab at the top to pull the toolbar down
from offscreen; the tab travels with its bottom edge. It slides back up after
the pointer leaves, and stays open while a toolbar menu is open. The compact
fullscreen row uses larger icons; in a window, the toolbar stays visible.
Ctrl+Alt+Delete uses three keys arranged with Ctrl above Alt and Del, and
Focused Window Zoom uses a bold crosshair with a center dot.
Use the sun or moon in the viewer or Nest monitor to switch light and dark themes.

While controlling a desktop in the Windows Viewer or Nest, focus the remote
picture and press **Ctrl + plus** or **Ctrl + minus** to zoom in or out. Both
the main keyboard and number pad work. All connected viewers see the same crop.
Move the pointer to a picture edge to pan across the remote display. Zooming
out returns to the fitted display. An accepted zoom step exits Full Screen on
the viewer that sent it.

Use **Next monitor** to cycle through the remote displays. The **Select
monitor** menu lists each display and its resolution. Choose **View All**
to see them together in their Windows layout. The viewer keeps control
during a monitor switch and waits for the new picture before sending
remote input. Both the viewer and host need the monitor-capable build.

The viewer opens in **Fit**, which retains the desktop's aspect ratio
when the window is resized or maximized. Turn on **Pan / zoom** to
choose a zoom level or drag the enlarged view. Mouse and keyboard input
stay local in this mode. Turn it off to control the guest again at the
same zoom and pan position. In fullscreen, Fit fills the display so you can
reach all four corners even when the displays have different aspect ratios.

Use the crosshair button in the viewer toolbar to fit the app window that
has focus on the remote desktop. Click it again to restore the previous monitor,
zoom and pan. The snap uses the window's position when you click the button.

Viewers start with input off. Select **Request control** to take free
control or ask the current controller. When both viewers are signed in to
the same account on the host's Nest, the request transfers control
automatically. This works over a direct or relayed connection and requires
the updated client, host and Nest. Other requests go to the current
controller for **Approve** or **Decline**. The host releases held mouse
buttons and keys before handing over control. After 15 minutes without remote input,
the host releases control automatically, even while the stream is open.
The host desktop shows a translucent **Remotely Controlled** notice
above the taskbar while a viewer has control.

**Pause local keyboard and mouse during remote control** is enabled by
default in the Windows desktop host and service settings. The host pauses
physical input on the signed-in desktop while a BiRD client owns control.
The on-screen notice shows the local emergency shortcut. Press **Ctrl+Alt+Del**
on the host to restore physical input and give up the remote client's lease.
The host also restores local input on release, disconnect, or lease expiry.
Windows sign-in and UAC desktops are outside the pause. A Ctrl+Alt+Del sent
from the viewer restores local input before opening Windows Security. After
returning to the signed-in desktop, release and request control to pause
physical input again.

`brd-dev.exe` provides the headless client and host commands. For example,
`brd-dev screenshot --connection connection.json --out screen.jpg` saves a
guest image without using the local mouse. Input commands use the same
exclusive control lease as the viewer.

Host CLI:

```powershell
.\brd.exe init --state .\private-state --port 47990
.\brd.exe host --state .\private-state --listen 0.0.0.0 --keep-awake --jiggle
.\brd.exe export --state .\private-state --address VM_IP --out connection.json
```

Export refuses to overwrite existing files. Initialization preserves an existing
identity and its original port. Ctrl+C stops a CLI host.

## Machine reservations and remote jobs

Reservations use a dedicated job runner enrollment. Existing desktop pairings
continue to grant desktop access according to their existing controls. Configure
the job runner under a standard Windows account on a dedicated machine or VM.

1. On Nest, enroll the machine with `brd-endpoint enroll --machine-kind vm`
   or `--machine-kind physical`, plus `--name`, `--state` and `--out`.
   Supply this deployment's relay with `--url`; the generic default is an
   intentionally invalid example address.
   Refresh **New Enrollments** or restart Nest to load the enrollment. Transfer the two enrollment
   files privately to the runner operator. Keep `cloud.json` private to the host.
2. On the target, run `brd-dev jobs-init --state <new-private-dir> --enrollment <enrollment-dir>`.
   Run `brd-dev jobs-host --state <private-dir> --tasks <tasks.json>`. The runner
   checks in as soon as it starts and uses outbound Nest connections. Its default
   listener is loopback. If LAN access is intended, set `--listen` to the target's
   authorized LAN address and use the corresponding address when exporting.
3. Export a private viewer JSON using `brd-dev jobs-export --state <private-dir>
   --out <pairing.json> --address <target-LAN-IP>`, or generate a Bird Seed as
   described below. The exported job pairing defaults to Cloud and uses the
   enrollment and certificate pin even when the LAN address changes.

The task file is a JSON array of approved executable definitions. Use absolute
paths on the target. Keep the definitions, executables and scripts under the
machine owner's control. Each task runs with fixed arguments in its configured
workspace. For example:

~~~json
[
  {
    "name": "build",
    "executable": "C:/Program Files/dotnet/dotnet.exe",
    "arguments": ["build", "Example.sln", "--no-restore"],
    "workingDirectory": "C:/Dev/Example",
    "timeoutSeconds": 300
  }
]
~~~

From the Codex machine, use `brd-dev nest-login --session <session.bin>
--username <name> --password-file <private-file>`. Import the pairing with
`nest-import --session <session.bin> --connection <pairing.json> --id <guid> --name <name>`
or redeem the Seed with `nest-seed --session <session.bin> --seed-file <private-file> --out <pairing.json>`.
The credential files are private to this Windows user. Keep the reservation and
job request IDs so a fresh client can retry the same requests.

~~~text
brd-dev nest-machines --session session.bin --tag testing
brd-dev nest-reserve --session session.bin --machine MACHINE_ID --id RESERVATION_REQUEST_GUID --lease-file lease.bin --minutes 30
brd-dev job-tasks --connection pairing.json --lease-file lease.bin
brd-dev job-start --connection pairing.json --lease-file lease.bin --id JOB_GUID --name build
brd-dev job-status --connection pairing.json --lease-file lease.bin --id JOB_GUID --out result.json
brd-dev nest-release --session session.bin --lease-file lease.bin
~~~

The same job ID returns the existing job after a client disconnect. Status
contains the exit code and bounded stdout and stderr. Use `job-cancel` with the
same connection, lease file and job ID to stop a running task. Reservations
expire after their requested duration. Nest admins can see the online status,
owner and expiry, and revoke a reservation from the **Reservations** tab. Jobs
and their results live in the runner process for the duration of the reservation.
Keep the runner running and save needed results before releasing the machine.

In the Nest monitor, **New Enrollments** shows machines without a saved pairing,
redeemed Bird Seed, or active reservation in Nest. Select an allowed VM or
physical job-runner enrollment and use **Edit worker tags…** to add tags such as
`testing` or `build`. **Issue Bird Seed…** starts the existing private handoff
for the selected enrollment. After the worker account redeems its Seed or
imports its job pairing, the machine appears in that account's
`nest-machines` output and can be reserved. Use `--tag` to filter the worker's
list. Tags identify the work a runner is suited for. Access comes from the
worker account's authorized pairing.

### Assign machines to a Codex session

Generate an onboarding handoff with
`Get-BRDCodexHandoff.ps1 -Worker -NestUrl <relay-url>`. The receiving session
registers with `brd-dev nest-register --windows-credential`, posts its username in its chat, and
waits for the admin to grant access.

In Nest, **Enrolled Machines** lists the full inventory with check-in state,
tags, and assigned accounts. Use **Rename machine…** to change the enrollment
label in Nest and worker discovery. Saved connection names remain account
preferences. Use **Grant access…** to assign the selected machine to a named
Nest account. An updated desktop host, Windows service, or job runner reports
its connection details on startup. Verify a changed certificate fingerprint
before approving it. **Bird Seeds** shows named grants and can revoke them.

The worker can check `brd-dev nest-assigned --session session.bin`, then use
`status --session session.bin --machine <id>` for a granted machine. For an
approved job runner, find it by tag and reserve it. Use
`job-start --session session.bin --lease-file lease.bin --id <guid> --name build`.
The CLI uses the account grant in memory. Keep the password and session file
private. Host registrations and grants are stored in Nest's protected account
file. Format 2 requires a Nest build that supports named grants.

### Guest access to a desktop

In **New Enrollments**, **Enrolled Machines**, or **Bird Seeds**, choose
**Issue Bird Seed…** and select the Seed type. **Codex Seed** provides one
account-free desktop claim within ten minutes and expires one hour after
claim. Generating another Codex Seed for the same machine revokes the earlier
code and disconnects its session. An administrator can also revoke it from
**Bird Seeds**. Use the included Codex Handoff to create a Nest account and
request ongoing access.

**Presentation Seed** is reusable until revoked. Guests can see the desktop
and hear available audio. The host rejects keyboard, mouse, clipboard, and file
operations. The host's simultaneous viewer limit still applies.

Save the code privately in `seed.txt` on the CLI computer and claim it using
the relay for the issuing Nest. BiRD protects the resulting file with Windows
DPAPI for the current user.

~~~powershell
brd-dev nest-seed --nest-url 'wss://nest.example.com/relay' --seed-file seed.txt --out guest.bin
brd-dev status --guest-connection guest.bin
brd-dev view --guest-connection guest.bin
~~~

### SSH access to reservations and jobs

The developer and Windows service packages include the BiRD SSH gateway and
`New-BRDSshGatewayConfig.ps1`. Run the gateway on the machine that holds the
pairings and reservations. Targets can run the BiRD job runner through Nest.
The gateway machine needs [Windows OpenSSH Server](https://learn.microsoft.com/windows-server/administration/openssh/openssh_install_firstuse)
with its default command shell. Use a dedicated standard Windows account and
create its reservations under that same account. Store the targets JSON,
pairings, and reservation files in a private directory owned by that account.

~~~json
{
  "targets": {
    "labhost": { "connectionFile": "labhost.json", "leaseFile": "labhost.lease.bin" },
    "workstation": { "connectionFile": "workstation.json" }
  }
}
~~~

Relative paths resolve from the targets file. The reservation file is optional
for status-only targets. Run the setup script under the gateway account with a
trusted operator's SSH public key. Start a dedicated listener using the returned
configuration path. The default is loopback on port 2222. Set `-ListenAddress`
to an authorized interface when the SSH client runs on another machine.

~~~powershell
$gateway = .\New-BRDSshGatewayConfig.ps1 -Directory .\private-gateway `
    -TargetsFile .\targets.json -PublicKeyFile .\operator.pub
& sshd.exe -f $gateway.Config
~~~

Verify the SSH host key against `$gateway.HostPublicKey` on first connection.
The forced command accepts `targets`, `status`, and the four job operations.
Each SSH invocation uses a fresh connection. Retain the job ID to inspect the
same job after reconnecting. Job definitions and reservations still apply.

~~~text
ssh -T -p 2222 gateway@127.0.0.1 targets
ssh -T -p 2222 gateway@127.0.0.1 job-start labhost JOB_GUID build
ssh -T -p 2222 gateway@127.0.0.1 job-status labhost JOB_GUID
~~~

### Bird Seed access

For a Windows service, run the viewer on the host computer, open **Server** as
an administrator, and choose **Share service via Nest**. BiRD checks the live
service through Nest before offering **Create Bird Seed**, **Copy JSON**, or a
private Cloud-only pairing file. Use a different Nest enrollment for each host
identity when running both the Windows service and the interactive Desktop host.

On the interactive Desktop host, select **Create desktop Bird Seed** or run `brd-dev seed-create
--state <host-state> --address <target-LAN-IP>` on the host or job runner. The
12-character code expires in ten minutes and can be redeemed once. In the
viewer, choose **Add Bird Seed** and sign in to Nest to add the connection.
Nest issues a credential specific to that redemption. It does not copy the
shared credential from a JSON export. The Nest monitor's **Bird Seeds** tab
can revoke both unused codes and redeemed access.

Seed connections default to Cloud. Choose **Routing** in the viewer to use
Direct on a reachable LAN address. The host checks the Seed credential with
Nest even over LAN and closes an active session when the credential is revoked.
An independent JSON pairing can still use Direct when Nest is unavailable.

## Bird's Eye and machine cards

Nest's **Enrolled Machines** page shows online state, active control, build and
address information, access counts, an outlined eye with the viewer count, and a
Codex badge for the current linked controller. Click a machine row to open its
shared settings card, or the Codex badge to open that controlling conversation.
The card includes machine type, a separate **Not For Codex** checkbox, status,
reported builds and network details, and the access roster with **Add user**.
Both enrollment lists and the card offer **Remove machine…**. Confirming removes
that enrollment and its Nest account access and ends its relay connections;
software on the remote computer stays installed.
Legacy **Desktop** means the enrollment has no explicit Physical/VM type.

The Nest **Accounts** page assigns **User**, **Admin**, or **Codex** roles.
Signed-in Admins get **Bird's Eye** in the viewer's existing Nest logo menu.
It is a checked on/off toggle for a persistent left machine list. Drag its divider
or square vertical **hide** / **show** edge tab
to allocate space; switching connections and hiding/reopening the list preserve
its width. The online lamp is green or grey; a green machine name indicates active
control. The activity badge glows green for a persistent connection; a normal
badge indicates ordinary or recent CLI activity. Click a row to open its desktop
through the normal control flow. Click a linked controller's Codex badge to replace
the main desktop area with the same live chat; click
that badge again to restore the desktop. No chat tab is created. The desktop stays
connected, and the chat and sidebar support fullscreen.

The sidebar also shows a thin loading bar beneath a machine name during a
host-reported CLI/Codex file transfer. A single notification slot keeps rows
compact: a red triangle marks a failed connection/chat opening, an amber bell
marks blocked access or a certificate awaiting review, and an amber lost-link
icon briefly marks a host seen online before disconnecting. Hover for details
or select the notification cell and press Enter. Opening notification details
does not make a connection. Successful retry clears a local failure. Initial
offline machines have no reconnect notice. Matching Nest components are needed
for host activity and certificate-review metadata; older replies remain supported.

The shared native chat view displays the linked session's published conversation,
tool/status messages, and a prompt composer. It is not an embedded Codex app and
does not expose every Codex control or full historical transcript. Prompts target
the existing controlling session using fresh Nest authorization. Live owning-server
and approval-routing acceptance is still required before rollout.

**Not For Codex** removes a machine from worker discovery and reservations and
rejects Codex role grants, Seeds, and identified Codex control. Ordinary user
access remains independent. Current builds report control, version, and network
information; older hosts show unknown fields until upgraded.

## Shared clipboard

Updated hosts and viewers support two-way clipboard sharing for Unicode text,
PNG/bitmap pictures, and copied regular files. The viewer's **Clipboard** toolbar
button toggles sharing for that connection. Enabled connections share the local
clipboard with one another, including background connections; disabled connections
do not automatically send or receive. Sharing starts enabled. The manual **Send local
clipboard to remote** and **Copy remote clipboard to local** actions remain available
for one-time transfers. Idle remote polling backs off to five seconds; local copies
and explicit paste/copy checks bypass that delay. At most two clipboard payload
transfers run concurrently in one viewer process.
Use the one-time actions for content copied before enabling it.
Copy in the source application, then paste in the destination application normally.
Before forwarding Ctrl+V or Shift+Insert, the viewer synchronizes a new local copy.

While you have control, **Print screen** copies all remote monitors in Fit or
the visible area when zoomed and panned. **Print focused window** copies the
visible frame of the active remote window. Both put a PNG on the remote and
local clipboards and work with automatic sharing off.
Focus the window on the remote desktop before clicking its capture button.
The buttons require a host and viewer that support clipboard screenshots.

Clipboard traffic uses the authenticated, encrypted input connection over either
the direct or cloud route. Only the controlling viewer may read or write it. It
pauses when control is released or Windows changes to a sign-in/UAC desktop. Older
hosts keep working but do not enable the Clipboard menu. Both ends need an updated
build. Large transfers temporarily queue keyboard/mouse input; stale input is
normally discarded, and the requested paste follows successful synchronization.

Limits are 4 MiB of UTF-8 text, 32 MiB of PNG data / 34 megapixels, and 64 regular
files totaling at most 512 MiB. Files are streamed, not embedded in JSON. Copies
are always copy operations, never remote cut/delete operations. Folders, symbolic
links, network-share paths, HTML/RTF, and application-specific clipboard formats
are not supported. Clipboard file access is separate from browsing the optional
Transfer folder: only files actually on the clipboard are offered.

Received files are staged in the signed-in user's local BRD `ClipboardCache`
folder, with a 1 GiB cache bound. Unpublished/failed transfers are removed. Staged
copies can be pasted after disconnect; copies older than a day are cleaned up on
a later transfer. A newer local copy made during an incoming transfer is preserved
instead of being overwritten. Service-mode file access uses the console user's
permissions, not unrestricted SYSTEM file access.

`brd clipboardselftest` checks the bounded transfer and staging logic without
reading or changing the real clipboard. `brd clipboardselftest --native` also
requests a separate Windows window station for native clipboard roundtrips; it
requires Windows permission to create that isolated environment. Native clipboard
integration and service-user staging still need live desktop validation.
## Nest accounts

Open the yellow **Nest** icon in the tab row to sign in or create an account. Use
**+** beside the relay dropdown to save a named relay and check availability.
Enter a domain, IP address, or full relay URL. Choose the
active relay or enter its WSS URL on a fresh viewer. Import a pairing after
sign-in to save the full pairing to your account. Other viewers signed into
the same Nest pull changes automatically. **Sync saved hosts** refreshes on
demand. **Remove** removes the account copy and syncs that removal. Pending
changes are encrypted on this PC and retried when the endpoint is reachable.
Guest imports use this PC's connection library.

Start the endpoint's **Nest** dashboard as administrator. The **Accounts** tab
shows account state and saved host counts. A ban ends Nest account sign-ins.
A reset ends existing sign-ins and produces a temporary password. The account
owner chooses a new password at sign-in before the library unlocks. Guest
pairings are independently authorized by the host and relay enrollment.

For public HTTPS, install the endpoint with
`-AccountProxyAddress <Caddy-LAN-IP>` or pass
`--account-proxy <Caddy-LAN-IP>` to the endpoint process.
The same public relay path carries HTTPS account requests and WSS tunnels.
Forward the original HTTPS scheme and client IP from the trusted proxy and keep
the endpoint listener restricted to that proxy. Administration stays on the
local admin port. Account libraries are encrypted with Windows DPAPI under the
endpoint's Windows identity. Keep the same service identity and preserve
`nest.bin` alongside the endpoint's other private state.

## Nest Windows downloads

In the Nest **Downloads** tab, enter the public WSS relay URL, choose
**Publish downloads**, and copy the link. The page shows the version and
SHA-256 checksum. **Unpublish** withdraws the public downloads.

Route `/download/`, `/download/*`, `/viewer/`, and `/viewer/*` through the same
HTTPS reverse proxy as the relay. `/download/` serves BiRD Setup with the Windows viewer and the
optional host service. The host option is selected when a BiRD service is
already installed. An update preserves existing pairing and enrollment and
briefly disconnects active sessions. `/viewer/` serves the smaller standalone
viewer without a host installer. `/viewer/brd-client.exe` and the existing
`/download/brd-client.exe` link serve the same viewer. These downloads are
available before sign-in when published and support resumable byte ranges.
`/deploy/` continues to serve the Host Only deployment installer.

## Signed Nest updates

Nest creates and protects its own P-256 update signing key by default. The key
stays in private, DPAPI-protected Nest state and is preserved in encrypted Nest
backups. No external signing script or purchased certificate is needed for the
in-app update channel. Windows Authenticode publisher signing is separate; see
[Windows publisher trust for testing builds](WINDOWS-PUBLISHER-TRUST.md) for
opt-in pinned certificate enrollment and signing of final prepared executables.

**Downloads → Publish downloads** signs the bundled viewer automatically.
**Downloads → Deployment → Publish signed update…** accepts a standalone BiRD
viewer executable or the Windows service update ZIP. Nest signs the package hash,
size, version-derived sequence and expiry, writes the hash-named package first,
then replaces the signed manifest. Previous packages remain available to transfers
already in progress. Publishing different bytes under an existing version is
rejected. Build a higher release version with `build.ps1 -ReleaseVersion`.

Viewer setup with a preconfigured Nest, successful sign-in, and existing-account
sync pin that Nest's public key over HTTPS (HTTP is accepted only on loopback).
The host service pins its enrolled Nest during its authenticated registration
workflow. Keys are stored per Nest origin in protected local storage. An update
manifest cannot provide a new trust key; an unexpected key change is refused.
Existing builds without this support need one manual bootstrap installation.
For an About-menu test, install the bootstrap viewer, publish a higher version,
then choose **About → Update viewer** on the test computer.

The **Publish downloads** setting enables viewer update downloads.
Installed Windows hosts check the Nest endpoints in their host enrollment and
authenticate with their host key. A verified service package is staged while
viewers are connected. The service waits for all channels to close, blocks new
admissions during replacement, and checks that the console listener returns.
If startup fails, the updater restores the previous binaries and skips the failed
release sequence. The service configuration, pairing, and enrollment stay in place.

To bootstrap an older Windows host service, extract the verified service package
and run `Update-BRDService.ps1` from elevated PowerShell while the host is idle.
The earlier build-embedded public-key channel and `Publish-BRDUpdate.ps1` remain
available for deployments that already use that release channel.

## Link an Android phone to Watcher TV

Use updated Watcher builds on the phone and TV and sign both in to the same
updated Nest with the same account. Open the TV's Nest menu and select
**Link a phone**. On the phone, open the BiRD menu, select **Connect to Android
TV**, and enter the code shown on the TV.

The TV follows the phone's open desktop tabs and selected machine. Use the
TV's layout button to switch between one, four, or nine full desktop views.
Enable **Control** on the phone to use its mouse and keyboard. The phone's
keyboard uses its local desktop image for the text preview, so opening or
adjusting the keyboard does not change the capture shown on TV.

Choose **Disconnect TV** on the phone or **Disconnect phone** on the TV to
end the link. The TV returns to its own tabs. Signing out, losing either
device, or restarting Nest also ends the link.

To show one desktop, use the Cast icon on its phone tab when a signed-in
Watcher TV is available in the same Nest account. Confirm the desktop and TV
on the phone, then accept on the TV. The TV fills its screen with that tab.
The phone's right dock shows Cast in place of Full Screen while that tab is
displayed on the TV. Use it to confirm disconnecting.

During keyboard use, the TV holds its last displayed picture and the phone
can switch the existing Host stream to shared text zoom. Closing the keyboard
resumes live TV playback. Snapshot and pinch zoom retain their usual behavior.

## Remote audio and fast direct video

Turn on **Audio** in a session to play the host's Windows speaker output. Audio
starts muted and pauses when a tab is hidden. Updated Hosts and viewers can
schedule shared video and Opus audio 400 ms after capture using the Host media
clock measured on the active connection. Viewer delivery and decoding keep
running during the wait, and late video pictures can be skipped to stay on
schedule. Older builds and connections without a usable clock measurement
continue with their existing playback timing. Actual sync depends on network
conditions and the delay through each display and speaker.

Updated Hosts and Windows, Android phone and TV viewers automatically negotiate
Opus at 48 kHz stereo, 96 kbps and 20 ms per packet. Opus viewers share the Host
capture and encoder, with a separate delivery queue for each connection.
Older builds continue using their existing PCM audio format. The Windows
Audio tooltip and TV audio output label identify Opus when it is active.

For headless audio, install [VB-CABLE](https://vb-audio.com/Cable/) on the host
once and restart Windows. VB-CABLE is donationware from VB-Audio. When a viewer
takes control, BiRD selects the installed VB-CABLE playback output or Steam
Streaming Speakers. Any viewer with **Audio** enabled follows the same host
output, including across a control handoff. When control ends, BiRD restores
the previous playback defaults if Windows is still using the adapter.
Use **Server → Audio setup** to see the current Windows playback output.

The installed Host records audio timing in
`%ProgramFiles%\BetterRemoteDesktop Service\State\connection-diagnostics.jsonl`.
An audio `CaptureDiscontinuity` marks a break reported by Windows capture.
`ViewerQueueDrops` records delivery overruns and stale packets on one viewer
connection. Four capture discontinuities within two seconds trigger a shared
AAC-LC capture reopen, with at least 30 seconds between attempts. To recover
distorted audio manually, take control and right-click the Windows viewer's
**Audio** button, then choose **Restart shared audio**. Updated Hosts reopen
the capture source without disconnecting any audio or video viewer. A short
shared pause can occur while the new source starts. Output remains AAC-LC at
44.1 kHz on the common 400 ms playback timeline. A failed source open retains
the previous capture; repeated requests are limited to one attempt per five
seconds. `CaptureRestarted` and `CaptureRestartFailed` identify manual attempts.
On older Hosts, turn **Audio** off on every listener and then back on.

The viewer's single toolbar row includes network, speedometer, and chip icons.
Hover to see the route, delivered FPS and bitrate, and the encoder and decoder
selected for the session. The chip lights up when either side uses hardware.
Click the speedometer and select **Check clocks** to inspect the Windows viewer
and Host public-clock offsets, their round trips, and the estimated Host-minus-viewer
clock difference. This is the same diagnostic offered by Android viewers; playback
continues to use the shared Host timing without changing either system clock.
During a Cloud session, click the speedometer and enable **Sharper Cloud text
(1080p class)** to request up to 1920 pixels across. Toggle it off to compare with
the standard Cloud detail profile. Both use the existing adaptive bitrate.

The shared Direct profile can adapt up to 60 FPS and 10 Mbps. Any cloud viewer
caps the shared cadence at 30 FPS. The controller's delivery feedback governs
adaptation (or the sole viewer's feedback when nobody has control). Eight frames
may be in flight per subscriber so latency does not force stop-and-wait delivery.
A spectator that falls behind the bounded packet history reconnects at a keyframe.
Capture, codec, display and network performance determine actual FPS.

Nest fairly schedules ready encrypted tunnel chunks against its configured upload
budget, leaving capacity for download traffic and framing. Idle or slow tunnels
do not reserve bandwidth. Nest does not decrypt, transcode or multicast the video;
each viewer retains its own authenticated TLS delivery connection.

The host and viewer probe available Windows hardware codecs on startup and
prefer hardware for the shared H.264 stream when the probe passes.
The Windows software codec is the fallback. Run `brd video-check` to see the
codec and hardware capabilities detected for each role.

## Cloud endpoint (Windows relay prototype)

`brd-endpoint.exe` is a separate Windows application and optional service. Hosts
connect outward to it; viewers can use **Routing…** to select **Direct only**,
**Local first, then Cloud automatically**, or **Cloud only**. Existing pairing
files remain direct-only. Local-first gives the direct TCP connection two seconds
before trying the configured cloud endpoints in order. A configured mandatory
proxy rejection or a direct TLS authentication failure does not trigger fallback.
Video, control, and file connections all use the same route policy. The viewer
toolbar reports Direct, Cloud relay, or Mixed routes for the current video and
input channels. Local-first probes the saved host address when opening a
connection or reconnecting and verifies the host's certificate pin. While using
the relay, the Viewer also retries that saved address every 15 seconds when idle.
It prepares authenticated direct input and video channels before switching, and
waits for pending input, gestures and transfers to finish. Failed probes leave
the relay session running. An interrupted Direct session retries Direct for ten
seconds before falling back to Cloud. Failed retries and brief recoveries share
that deadline, including connection setup and the first video frame. Ten seconds
of healthy Direct video earns a fresh window for a later interruption. Codec
recovery and display/profile changes keep the active route. After fallback,
automatic Direct probes have a 30-second cooldown that increases on repeated
failures. Cloud-only and mandatory-proxy settings remain in force.
The saved host address must be reachable from the Viewer: this does not scan the
LAN or infer that two peers share a LAN from their proxy addresses.

Administrators can right-click a machine in Bird's Eye and choose **Connection
routing…**, or select its row and press **Shift+F10**. This works for allowed
offline machines and does not require personal assignment. The dialog shows the
saved direct address without exposing credentials; only the route can change.
Close and reopen that desktop to apply it. In the remote Viewer, the preference
is saved to the signed-in administrator's Nest account. In Nest's local Viewer,
it lasts for that window. A loopback address such as `127.0.0.1` points to the
Viewer's own computer: direct access from another computer requires the host to
accept LAN connections and advertise a reachable address.

The endpoint editor starts with the configured default relay. Use your own domain for a private endpoint.
Replace `relay.example.com` with your own domain and `192.0.2.20` with your endpoint PC's actual LAN address everywhere below. These reserved documentation examples are not operational endpoints. Use your own addresses before enrolling a host or installing the service.

The preset is only an example address: an enrollment is required, and no endpoint is
contacted until cloud access is configured. Private installations can add or edit
endpoint names, domain/IP URLs, host IDs, and enrollment keys. Use WSS with a
valid server certificate; unencrypted WS is restricted to loopback tests.

The endpoint forwards an inner certificate-pinned BRD TLS session. Desktop
pairing tokens and video remain encrypted from viewer to host. Endpoint enrollment
uses separate host-registration and viewer keys for each host. Keep all enrollment
and pairing files private. The endpoint can observe timing, traffic volume, and
enrollment identity, and can terminate sessions. It does not authenticate a
Windows login or grant desktop access by itself.

### Build and install the endpoint

Build from a separate Git checkout on the endpoint PC with a .NET 10 SDK:

```powershell
.\build.ps1 -Endpoint -Test
```

The output is `dist\BetterRemoteDesktop-endpoint-win-x64`, also packaged as a ZIP.
Run the installer from that output directory in an elevated PowerShell window:

```powershell
.\Install-BRDEndpoint.ps1 -ListenAddress 192.0.2.20
```

The installer uses `%ProgramFiles%\BRD Endpoint\App` and protected state in
`%ProgramData%\BRD Endpoint`. It registers `BetterRemoteDesktopEndpoint` with
automatic startup and restart-on-failure. Re-running the installer updates the
binaries and preserves enrollment state. `-Remove` unregisters the service and
retains its files. Installing/updating interrupts relay sessions. The monitor is
separate from the service, so closing the monitor does not stop the relay.

Ports are configurable: relay **47991**, loopback-only administration **47992**.
The public URL normally uses HTTPS/WSS port **443** at Caddy. On OPNsense Caddy,
configure the `relay.example.com` domain with path `/*`, directive
`reverse_proxy`, protocol `http://`, upstream `192.0.2.20`, port `47991`, and
leave the upstream path empty. Equivalent Caddyfile:

```caddyfile
relay.example.com {
    reverse_proxy 192.0.2.20:47991
}
```

Allow inbound 47991 on the endpoint PC only from the Caddy machine. Do not forward 47992.
For Caddy on the same PC, keep the default loopback listener instead. The HTTP
upstream is intended for a trusted local proxy connection; clients use WSS.
Browsing `/relay` without a WebSocket upgrade returns 503, not a web dashboard.

For a fresh Windows Nest with no existing HTTPS proxy, the installer can
register and configure a local Caddy service. Supply the official Windows
`caddy.exe` with `-CaddyPath`, or bundle it at build time with
`build.ps1 -Endpoint -CaddyPath <path>`. Run the Nest installer elevated:

```powershell
.\Install-BRDEndpoint.ps1 -PublicDomain nest.example.com -UseCaddy -CaddyPath C:\Tools\caddy.exe
```

Point public DNS at the site's public address and forward inbound TCP 443
to the Nest PC. The generated configuration uses the ACME TLS-ALPN challenge
over TCP 443 and proxies the relay and downloads to the loopback listener.
In Nest, open **Downloads → Deployment settings → Test** to verify your
domain. If your router lacks NAT loopback, verify externally as well.
See [Host Only deployment](HOST-ONLY.md) for generating private installer
bundles and preconfigured Windows viewers.

### Enroll hosts and configure clients

On the endpoint PC, run the following elevated. Use a new output directory:

```powershell
$endpoint = Join-Path $env:ProgramFiles 'BRD Endpoint\App\brd-endpoint.exe'
& $endpoint enroll --name 'Office PC' --url 'wss://relay.example.com/relay' --out "$env:USERPROFILE\Documents\Office-PC-enrollment"
Restart-Service BetterRemoteDesktopEndpoint
```

Transfer that enrollment folder privately to the host. In the elevated BRD
**Server** tab, choose **Cloud endpoints…** for desktop hosting or **Service
cloud…** for the installed Windows host service. Import `cloud.json`; keep
`cloud-viewers.json` beside it so the application can import the separate viewer
enrollment too. Restart the host/service, then export a new pairing. New pairings
include the viewer endpoints and default to local-first. The CLI also supports
these pairings. Never give a viewer the host registration key.

For headless setup, place both enrollment files in the host's protected state
directory, restart the host, and export its pairing as usual. Existing saved
connections can use **Routing…** to import `cloud-viewers.json` and enable cloud
fallback. Editing a host endpoint manually also requires matching viewer
enrollment before exporting pairings. Multiple endpoints are supported, with
distinct enrollment credentials issued by each endpoint.

### Monitor and access policy

Run `brd-endpoint.exe monitor` elevated on the endpoint PC. It shows host standby
connections and active host/viewer tunnel connections, peer address, and time.
**Disconnect** closes a selected socket; normal reconnect behavior may reconnect
it. **Ban host** persistently blocks that enrollment and closes its current
connections. Allowlist mode permits only explicitly listed host IDs; an empty
enabled allowlist denies everyone. Deny rules take precedence. Unban and remove
allowlist entries by host ID. These policies are identity-based; the displayed
peer IP may be Caddy's address and is not trusted as an end-user identity.

Updated hosts and viewers send enrollment credentials in the WebSocket
`Authorization` header so the endpoint can validate them before upgrading.
The reverse proxy must forward the header and redact it from request logs.
Older clients use a separate bounded handshake budget and can be refused
while that budget is full. Use upstream request rate limits for protection
against traffic floods.

The protected `endpoint.json` has a `maxConnections` setting (default 256,
supported range 16–4096; restart required). This counts relay sockets, not
desktops. Each host maintains eight standby/active outbound sockets per endpoint;
each viewer adds video/control sockets. The implementation also caps each host
enrollment at 32 sockets. These are resource bounds, not tested capacity claims.

For an endpoint with 20 Mbps upload, bandwidth is the practical limit. All relayed traffic
must leave the endpoint again. Keep roughly 5 Mbps available for other use and begin
with a few viewers. LAN/direct connections bypass the endpoint. There is currently
no aggregate bandwidth shaper, per-viewer relay bitrate cap, IP/CIDR policy,
per-viewer enrollment identity, or automatic migration between endpoint servers.
Moving an endpoint requires moving its protected enrollment state or issuing new
enrollments and updating endpoint URLs/DNS. End-to-end Internet, service-restart,
and sustained-load testing remain deployment checks.

## Scope and limitations

- SDR display capture on Windows x64. View All supports layouts within the
  34-megapixel capture limit. J4105/4 GB remains a design target, not a
  hardware-validated support claim. Current runtime is self-contained .NET 10.
- Updated hosts encode one continuous H.264 stream using Windows Media Foundation.
  Eligible sessions use DXGI desktop duplication, with GDI capture as a fallback.
  Hardware codecs are preferred when their startup probes pass. HEVC remains
  available when an updated viewer connects to an older host that negotiates it.
  Unchanged pixels skip conversion and encoding between heartbeat frames.
  See the shared-profile and cloud-cap behavior above.
- Each subscriber has a bounded eight-frame delivery window and receives the same
  encoded packets. Input uses a separate pinned TLS connection. TCP retransmissions
  can still stall an individual viewer under packet loss.
- The viewer detects silent stalls and retries transient failures for 30 seconds
  after detection, with one bounded final attempt for links that return at the
  boundary. Reconnect opens fresh pinned TLS connections and starts with a
  fresh H.264 keyframe. It carries forward a reduced encoder target and tries
  a smaller image after a first-frame timeout.
  The viewer holds the last image during recovery and asks you to enable input
  again after reconnecting. Queued commands expire and are discarded on loss.
- The live video viewer requires a streaming-capable host. The standalone `screenshot`
  command remains JPEG and works with the existing host protocol.
- Viewer supports clicks, left-button dragging, wheel, text, and discrete
  key chords. The host releases held input when its connection closes or
  a drag lease expires. It retries blocked key-up and button-up events
  while the host is running.
- The ordinary desktop host is subject to Windows integrity/session
  rules. A low-integrity **client** needs only socket and connection-file access;
  the **host** must have access to its own interactive desktop.
- Up to sixteen video subscriptions can watch a host within its 64 total
  connection slots; relay capacity and auxiliary channels can lower that limit.
  Input starts disabled, and one viewer or Dev session can hold control at a time.
  Each viewer uses separate input and video connections. File transfers use a separate
  connection and support one file at a time, up to 512 MiB.
- No automatic LAN discovery, peer-to-peer NAT traversal, or remote
  command-execution endpoint. Pair manually; use a reachable direct route or the
  optional authenticated WebSocket relay described above.

## Build and validation

Install a .NET 10 SDK, then run `./build.ps1 -Test`. It also accepts a repo-local
SDK at `.tools/dotnet/dotnet.exe`. The release ZIP includes its own runtime.

`brd selftest` runs a loopback-only synthetic host and checks the control
protocol, codec checks and negotiation, the frame window, and retry behavior. Add
`--network` to test a constrained link, a forced 30-second disconnect, and
a silent stall through a loopback TLS relay. These tests use synthetic pixels
and never inject input into the host desktop.

See `VALIDATION.md` for what was actually tested and what still requires the VM.

## Next milestones

Validate desktop capture, input, and sustained CPU and memory use on the
J4105/4 GB target. Compare DXGI Desktop Duplication and hardware H.264 against
the software path. Evaluate a datagram transport for loss-prone connections.
Validate the Windows Cloud Endpoint behind Caddy and measure sustainable relay
capacity before treating the prototype as a production Internet service.

The Android robot overlay credits Google’s artwork under [Creative Commons Attribution 3.0](https://creativecommons.org/licenses/by/3.0/). Android is a trademark of Google LLC. See [overlay notice](src/BetterRemoteDesktop/Assets/AndroidBadge.NOTICE.txt).
