# Install the Android client from Nest

On the Nest computer, click **Install Android client…** at the bottom left of
the main Nest window. The test package also includes **Launch-Nest-Installer.cmd**,
which opens the same installation dialog without starting a Nest server or
changing an existing Nest installation.

For USB, connect an Android 10 or later device with a data cable, enable USB
debugging, and accept the debugging prompt. For a network connection, click
**Connect over network…**.

If the TV exposes ADB on the network when **USB debugging** is enabled, enter the
TV’s IP address under **Connection address**, leave **Pairing address** blank,
and click **Connect**. Nest uses port `5555`. If the TV asks you to allow USB
debugging, approve it and retry **Connect** if needed. Use the TV’s network
settings to find its IP address.

For **Wireless debugging**, open **Pair using pairing code** on a new device.
Select the device in Nest's list, enter the six-digit code, and click
**Pair and connect**. If discovery is unavailable, enter the pairing address
from the code dialog and the connection address from the main Wireless
debugging screen before clicking the button. These use different ports.
For a previously paired device, select its connection row or enter its
connection address, then click **Connect**.

The pairing-code workflow requires Android 11 or later on phones and Android
TV 13 or later on TVs. For a vendor-specific network-debugging option that uses
a different port, enter the explicit IP address and port.

Choose the intended device, then click **Install client**. With one device it
is selected automatically; with several, the operator must choose. The list
shows USB/network transport, authorization state, and **Android TV**, **Phone /
tablet**, or **Unidentified Android**. Identification reads Android's advertised
hardware/software features, rather than guessing from the device name. TV features
take precedence over touch support. Unknown devices cannot install. The target's
transport, serial, device type and Android version are checked again immediately
before installation. Discovery and pairing never install automatically.

Nest shows the available **BiRD Watcher** (`com.bird.watcher`) and
**BiRD Watcher TV** (`com.bird.watcher.tv`) versions above the target list.
Both require Android API 29 or later.
The installer never substitutes the phone APK when the TV payload is missing.
Nest verifies the
APK and tools against the packaged manifest, installs with data-preserving
replacement, and checks the installed package/version before reporting success.
It does not uninstall a conflicting app, downgrade a newer build, grant all
permissions, launch the client, copy a Nest login or configure remote control.
Open Watcher on the device and sign in normally after installation. Both clients
protect the saved sign-in with Android Keystore so it survives app restarts;
Nest controls the login's validity.

Cancel stops this installer command. Android may finish an installation already
accepted by its package manager; check the device before retrying. The shared
ADB server is left running. Connected-device discovery happens when the dialog opens or
**Refresh devices** is clicked, rather than through background inventory polling.

## Install on a new TV from the phone

Sign in to Watcher on the phone with a Nest Admin account. Open the Bird Logo
menu and select **Install on Android TV**. Keep the phone and TV on the same
local network. Watcher downloads the TV package from Nest and installs it from
the phone.

- **USB debugging over the network.** Turn on **USB debugging** on the TV. Enter
  its IP address in **TV IP address** and tap **Install using USB debugging**. Watcher
  connects on port `5555` on TVs that expose ADB on the network. Approve the
  **Allow USB debugging?** prompt on the TV if it appears.
- **Wireless debugging.** Select the discovered TV, then open **Pair device with
  pairing code** on that TV. If the TV is missing from the list, enter its IP
  address and tap **Find TV with Wireless debugging**. Enter the six-digit
  pairing code on the phone and tap **Pair and install**. For a previously
  paired TV, tap **Install update**.

After Watcher confirms the installed version, open the app on the TV and sign in.

## Update the APK without rebuilding Nest

In the Android installation dialog, click **Update phone APK…** or **Update TV
APK…** and choose a newer signed APK for that client. Nest reads its actual binary
Android manifest to check the package, version code and minimum Android API,
then publishes its SHA-256 and an immutable copy under the existing Nest state
directory's `AndroidClient/packages` (phone) or `AndroidTvClient/packages` (TV)
folder. Each has its own atomic `current.txt` pointer that
selects the new package. Other apps and non-increasing version codes are refused.
Android enforces the APK's signing compatibility when installing on a device.

The matching device's next installation and update download use the new APK.
Phone and TV publication are independent: neither APK can replace the other
package or alter its selected version. Their bundled defaults remain pinned by
`android/payload.json` and `android/payload-tv.json`. An installation in progress
keeps its original APK. The Nest executable, ADB runtime, server configuration
and active Nest connections are not replaced or restarted. The published APK
selection survives Nest updates. A future Nest installer with a newer bundled
APK supersedes an older selection; APK overrides cannot replace the ADB tools.

Release automation can use the installed executable's equivalent local command,
under the account allowed to administer that Nest:

```powershell
& 'C:\Program Files\BRD Endpoint\App\brd-endpoint.exe' android-client-publish `
    --state 'C:\ProgramData\BRD Endpoint' --apk 'C:\Releases\BiRD-Watcher.apk'

& 'C:\Program Files\BRD Endpoint\App\brd-endpoint.exe' android-tv-client-publish `
    --state 'C:\ProgramData\BRD Endpoint' --apk 'C:\Releases\BiRD-Watcher-TV.apk'
```

It reports only package/version/checksum metadata and does not restart Nest.

The TV preview 0.1.0 has no in-app updater. Install 0.1.1 or later once through
the Nest Android installer; subsequent TV updates can start from **About**.

## In-app update download contract

When this Nest's downloads are published, Android can request
`GET /download/android/manifest.json` on the same HTTPS origin as its Nest.
TV clients use the separate `GET /download/android-tv/manifest.json` route.
Both return format 1 with their own package, version, size and SHA-256.
The TV package is `com.bird.watcher.tv`; its immutable APK URL is
`/download/android-tv/<UPPERCASE_SHA256>/BiRD-Watcher-TV.apk`. A TV request never
falls back to the phone package. The initial TV feed requires a Nest release
that includes this contract; later TV APK publications need no Nest rebuild.
This public binary metadata needs no Nest login and contains no account data:

```json
{
  "format": 1,
  "package": "com.bird.watcher",
  "version": "0.1.10",
  "versionCode": 11,
  "minSdk": 29,
  "length": 173056,
  "sha256": "DC672115333B953F14AE45FB540B142CBC72F2B0119EBF0A2CAA07C58DF1388F",
  "apkUrl": "/download/android/DC672115333B953F14AE45FB540B142CBC72F2B0119EBF0A2CAA07C58DF1388F/BiRD-Watcher.apk",
  "preview": true
}
```

The APK path is relative to that same origin and identifies immutable bytes.
GET/HEAD, byte ranges and strong checksum ETags are supported. Metadata uses
`Cache-Control: no-cache` and conditional ETags; APKs use immutable caching.
Prior advertised APKs remain available after an APK or Nest update. Unpublishing
Nest downloads withdraws both Android routes. They are excluded from the
administration listener, and there is no directory browsing or arbitrary file
download. Publishing an APK changes the live metadata without restarting Nest.

Android clients must enforce HTTPS and the same origin without redirects,
check the full byte length and SHA-256 before accepting an APK, verify its actual
package/version and compatibility with the installed signing certificate, then
use Android's user-confirmed installation flow. Saving a login across an app
update is handled separately by the Android client's Keystore-backed storage.

## Packaging future deployments

`build.ps1 -Endpoint`, `-NestSetup`, and the full suite include the same Android
payload in `Nest/App/Android`. Android Studio is not required on the Nest PC.
The build automatically downloads the exact checksum-pinned Google Platform
Tools 37.0.2 archive into the ignored `.tools/android` cache when necessary.
For offline builds, use `-AndroidToolsPath <platform-tools directory>` or seed
that cache. Only ADB, its three Windows DLLs, source properties and the original
license notices are included; no SDK signing keys, adb identity keys or test
provisioning files are packaged.

The TV preview is retained in `android/BiRD-Watcher-TV.apk`. `Copy-BRDAndroidTvPayload.ps1`
copies it and `manifest-tv.json` after verifying its checksum and the shared ADB
runtime. The existing packaging flow includes it automatically.

The signed phone preview APK is retained in `android/BiRD-Watcher.apk`. Its version,
minimum API and SHA-256 are recorded in `android/payload.json`; the imported
0.1.10 APK has SHA-256
`DC672115333B953F14AE45FB540B142CBC72F2B0119EBF0A2CAA07C58DF1388F`.
When promoting a new Android client, verify the signed APK's package, version
and signature continuity, replace this generic APK and update its manifest
pins together. Keep the signing key outside the source and installer. Existing
devices retain their app data only when the app's signing identity is compatible.

Nest's **Downloads** tab lists setup pages for Watcher (`/download/android`)
and Perch (`/download/android-tv`). Download and install the signed APK, then
return to the page and choose **Open Watcher** or **Open Perch** from a browser
that supports Android intent links. The app displays the public relay configured
in Nest's download settings for confirmation and prefills the editable sign-in
field. A saved sign-in or previously used relay takes precedence. If a TV has no
compatible browser, enter the relay displayed on the setup page on the TV.
Opening a sideloaded APK directly from Android's launcher does not tell the app
where the file came from. Nest serves the same signed APK bytes and checksum on
every deployment. Changing the download relay updates the setup links.

The matching phone 0.1.10 source is retained in `android/phone-client`.
`SOURCE-PROVENANCE.json` records the reviewed 47-file public archive, APK and
signer pins, every imported file hash, and the separately retained public
bootstrap/ignore files. Local Git attributes preserve the archive's original
bytes and line endings. Signing keys, SDKs, private captures and operational
device helpers are excluded. Building requires an explicitly selected signing
key; only a compatible key can replace an existing installation.

Phone 0.1.10 adds the manual text preview for hosts advertising
`typingManualPreview:1` (Host 1.0.27). A desktop click anchors its left edge.
The joystick selects a new region on release; +/− changes local magnification
and saves it per connection. It receives native PNG frames without automatic
caret tracking. See the phone source's `DEVELOPMENT.txt` for build and test details.

ADB's original notices are shipped as `Android/NOTICE.txt`. Its source and
protocol are documented by the [Android Open Source Project](https://android.googlesource.com/platform/packages/modules/adb/).
The APK is a preview build, independent of the Windows/Nest version number.
