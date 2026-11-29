# Audio/Video Codecs & Patent Disclosure

This document summarizes the audio and video codecs used by BetterRemoteDesktop (BiRD) across Windows and Android targets so commercial and enterprise deployers can evaluate intellectual property and patent licensing obligations accurately.

---

## 1. Video Codecs: H.264 (AVC) and H.265 (HEVC)

- **BiRD does not bundle** software H.264/HEVC codec libraries (such as x264, x265, OpenH264, or FFmpeg).
- **Windows Host & Viewer (`brd.exe`, `brd-client.exe`):** Uses the host operating system's **Microsoft Windows Media Foundation** hardware/system encoders and decoders (`H.264`, `H.265/HEVC`).
- **Android Phone & Perch TV (`BiRD-Watcher.apk`, `BiRD-Watcher-TV.apk`):** Uses Android's platform **`android.media.MediaCodec`** (`video/avc`).

### Commercial Patent Consideration
Even when relying on OS-provided Media Foundation or Android `MediaCodec` implementations rather than distributing third-party encoder binaries, commercial redistribution or enterprise productization involving H.264/AVC and H.265/HEVC video streams may implicate patent pools administered by **Via LA / MPEG LA** (AVC/H.264, HEVC, and Access Advance) depending on distribution volume, product bundling, and deployment model. Organizations shipping commercial appliances or paid software offerings incorporating BiRD should review Via LA / Access Advance licensing terms with legal counsel.

---

## 2. Audio Codecs: Opus and AAC-LC

### Opus (RFC 6716)
- **Implementation:** Pure managed C# via `Concentus` (`2.2.2`, BSD-3-Clause).
- **Patent Posture:** Royalty-free, standardized open codec (IETF RFC 6716) with irrevocable royalty-free patent grants from contributors.

### AAC-LC
- **Implementation:** OS-provided **Windows Media Foundation AAC Encoder/Decoder** on Windows and **`android.media.MediaCodec`** (`audio/mp4a-latm`) on Android. Zero third-party AAC libraries (e.g., FAAC/FDK-AAC) are bundled in BiRD.
- **Commercial Patent Consideration:** While no end-user royalties apply under Via LA's AAC patent program for general non-commercial distribution of software using OS codecs, commercial product vendors shipping encoded/decoded AAC products should verify whether Via LA AAC patent pool obligations apply to their distribution channel (or restrict audio transport to **Opus** where AAC licensing is undesired).
