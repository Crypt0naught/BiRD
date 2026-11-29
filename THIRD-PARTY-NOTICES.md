# Third-Party Notices

BetterRemoteDesktop (BiRD) incorporates or packages the third-party software components listed below. Unless otherwise noted, BiRD first-party source code is licensed under the MIT License in [LICENSE](LICENSE).

---

## 1. Windows Host, Viewer, and CLI Dependencies

### Concentus (2.2.2)
- **Usage:** Pure managed Opus audio encoder and decoder referenced via NuGet in `BetterRemoteDesktop.csproj`.
- **License:** BSD-3-Clause
- **Notice file:** [src/BetterRemoteDesktop/Assets/Concentus.LICENSE.txt](src/BetterRemoteDesktop/Assets/Concentus.LICENSE.txt) (copied to `Notices/Concentus.LICENSE.txt` in build/publish outputs).

### AsyncSSH (2.24.1)
- **Usage:** Packaged Python SSH/SFTP library wheel (`tools/EmbeddedSshWorker/asyncssh-2.24.1-py3-none-any.whl`) used by the isolated embedded SSH gateway worker.
- **License:** Dual-licensed under **EPL-2.0 OR GPL-2.0-or-later**. BiRD elects distribution under the **Eclipse Public License v2.0 (EPL-2.0)**.
- **Source Availability (EPL-2.0 §3.2):** Unmodified upstream source code is available at https://github.com/ronf/asyncssh (tag `v2.24.1`).
- **License text:** [src/BetterRemoteDesktop/Assets/AsyncSsh.LICENSE.txt](src/BetterRemoteDesktop/Assets/AsyncSsh.LICENSE.txt) (copied to `Notices/AsyncSsh.LICENSE.txt` in build/publish outputs).

### Optional Embedded Python Runtime (`EmbeddedSshPython`)
When packaged with `-EmbeddedSshPythonPath`, builds may bundle CPython 3.13 and supporting pure-Python/CFFI wheels alongside the SSH worker:
- **CPython 3.13:** PSF License Agreement v2 (`PSF-2.0`)
- **cryptography (50.0.2):** `Apache-2.0 OR BSD-3-Clause`
- **cffi (2.1.1):** `MIT-0`
- **pycparser (3.12):** `BSD-3-Clause`
- **typing_extensions (4.16.0):** `PSF-2.0`

### WireGuardNT (`wireguard.dll`)
- **Usage:** Optional signed official prebuilt WireGuardNT kernel-driver userspace DLL packaged via `-WireGuardDllPath` and dynamically loaded at runtime via `LoadLibrary` (`WinVerifyTrust`-verified before load; never statically linked).
- **License:** GPL-2.0 (`https://git.zx2c4.com/wireguard-nt`)
- **Copyright:** Copyright (C) 2018-2021 Jason A. Donenfeld <Jason@zx2c4.com>. All Rights Reserved.

### Caddy (`caddy.exe`)
- **Usage:** Optional standalone HTTPS reverse proxy packaged for Nest deployments via `-CaddyPath`. Adjacent `LICENSE` and `NOTICE` files from the Caddy release directory are copied alongside `caddy.exe`.
- **License:** Apache License 2.0 (`https://github.com/caddyserver/caddy`)

### Android SDK Platform Tools (`adb.exe`, `AdbWinApi.dll`, `AdbWinUsbApi.dll`, `libwinpthread-1.dll`)
- **Usage:** Optional USB sideloading runtime staged by `Copy-BRDAndroidPayload.ps1` / `Copy-BRDAndroidTvPayload.ps1` for Nest USB Android deployment, accompanied by upstream `NOTICE.txt`.
- **Licenses:** Apache License 2.0 (Android SDK Platform Tools); MIT / BSD (`libwinpthread-1.dll`, MinGW-w64 winpthreads).

---

## 2. Android Phone (`BiRD-Watcher.apk`) & Shared UI Dependencies

*(Note: `spake2-android` (LGPL-3.0) has been removed and replaced by BiRD's clean-room MIT-licensed Java `spake25519` implementation under `android/phone-client/src/io/github/muntashirakon/crypto/spake2/`.)*

### LibADB Android (3.1.1)
- **Copyright:** Copyright 2021 Muntashir Al-Islam and contributors.
- **License:** Apache-2.0, with BSD-3-Clause and MIT portions (`android/phone-client/assets/ADB-LibADB-*.txt`).
- **Source:** https://github.com/MuntashirAkon/libadb-android/tree/3.1.1

### Conscrypt Android (2.5.3)
- **Copyright:** The Conscrypt Authors.
- **License:** Apache License 2.0 (`android/phone-client/assets/ADB-Conscrypt-LICENSE.txt`).
- **Source:** https://github.com/google/conscrypt/tree/2.5.3

### Bouncy Castle Java (1.81 — `bcprov`, `bcpkix`, `bcutil`)
- **Copyright:** The Legion of the Bouncy Castle Inc.
- **License:** MIT License (`android/phone-client/assets/ADB-BouncyCastle-LICENSE.html`).
- **Source:** https://github.com/bcgit/bc-java/tree/r1rv81

### Lucide Icons & Feather Icons
- **Usage:** Vector SVG icon paths in `android/phone-client/assets/icons.js`.
- **License:** ISC (Lucide) and MIT (Feather Icons) (`android/phone-client/assets/lucide-LICENSE.txt`).

### Android Robot Artwork Overlay
- **License:** CC-BY-3.0 (`src/BetterRemoteDesktop/Assets/AndroidBadge.NOTICE.txt`, `android/phone-client/assets/AndroidBadge.NOTICE.txt`, `android/tv-client/assets/AndroidBadge.NOTICE.txt`).
