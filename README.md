<p align="center">
  <img src="assets/icon/mooncam-256.png" width="120" alt="MoonCam">
</p>

<h1 align="center">MoonCam</h1>

<p align="center"><b>Your Android phone as a webcam and noise-cancelled microphone, for Windows and Linux.</b><br>
Over USB or Wi-Fi. Local only: no cloud, no account, no telemetry.</p>

<p align="center">
  <a href="https://jdswe.github.io/MoonCam/"><b>Website</b></a> ·
  <a href="https://github.com/jdswe/MoonCam/releases/latest"><b>Download</b></a> ·
  <a href="docs/roadmap.md">Roadmap</a> ·
  <a href="PRIVACY.md">Privacy</a>
</p>

<p align="center">
  <a href="https://github.com/jdswe/MoonCam/actions/workflows/ci.yml"><img src="https://github.com/jdswe/MoonCam/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://github.com/jdswe/MoonCam/releases/latest"><img src="https://img.shields.io/github/v/release/jdswe/MoonCam" alt="Latest release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-Apache--2.0-blue" alt="Apache-2.0"></a>
</p>

<p align="center">
  <img src="docs/screenshots/mooncam-live.png" width="760" alt="The MoonCam window showing the phone's camera">
</p>

MoonCam turns an Android phone into a **real webcam and microphone** for your computer. The picture appears as a
camera called **"MoonCam"** and the sound as **"MoonCam Microphone"** in OBS Studio, Discord, Zoom, Google Meet,
Teams and your browser. (On Windows, MoonCam offers the camera; the phone's microphone is Linux only for now.)

## Install

You need both parts. Windows 10/11 (64-bit) or Ubuntu 26.04 on the computer, Android 10 or newer on the phone.

**Computer with Windows** — download [`mooncam-windows-x64.zip`](https://github.com/jdswe/MoonCam/releases/latest/download/mooncam-windows-x64.zip),
unzip it and open `mooncam.exe`. If FFmpeg or adb is missing, press the setup button in MoonCam and it installs them.
MoonCam is not signed yet, so Windows may show a SmartScreen warning; if the firewall asks, allow private networks
to use Wi-Fi.

**Computer with Ubuntu** — one command downloads the latest release and installs everything MoonCam needs (the .NET runtime,
FFmpeg, adb and the Canonical-signed virtual camera driver):

```bash
curl -fLO https://github.com/jdswe/MoonCam/releases/latest/download/mooncam-linux-amd64.deb && sudo apt install ./mooncam-linux-amd64.deb
```

**Phone** — scan the QR code on the [website](https://jdswe.github.io/MoonCam/#download), or download
[`mooncam-android.apk`](https://github.com/jdswe/MoonCam/releases/latest/download/mooncam-android.apk) on the phone
and open it. The app is not in Google Play yet, so Android asks you to allow installing it.

**Connect** — for USB, turn on *USB debugging* in the phone's developer options, plug in the cable and press
**Connect via USB**. For Wi-Fi, press **Pair** on the computer and confirm the six-digit code on the phone.

**OBS Studio** — open MoonCam, then in OBS add a source: *Video Capture Device* and choose **MoonCam**. If OBS was
already open when you started MoonCam for the first time, restart OBS.

## What works today (v0.7)

| Feature | Status |
|---|---|
| USB connection (adb, one-time token, consent prompt on the phone) | ✅ |
| Wi-Fi connection: pair once with a six-digit code, TLS 1.3, auto-connect on trusted networks | ✅ |
| Virtual camera "MoonCam" on Linux (v4l2loopback, works with Secure Boot, no reboot) | ✅ |
| Virtual camera "MoonCam" on Windows (DirectShow, no administrator rights) | ✅ new in 0.7 |
| The phone protects itself from heat: it lowers speed and quality in steps and rests before it freezes | ✅ new in 0.7 |
| Phone microphone as "MoonCam Microphone", with a **Noise cancellation** switch on the computer (Linux) | ✅ |
| Front, back, ultra-wide and telephoto lenses; 480p–1080p, 30/60 fps, quality presets | ✅ |
| Phone flashlight, brightness and autofocus or manual focus, from the computer | ✅ new in 0.5 |
| Picture shapes: 16:9, 4:3, square, circle, vertical 9:16, cinema 21:9, rounded corners | ✅ new in 0.5 |
| Soft or strong background blur, 13 built-in backgrounds (white wall, studio, rooms out of focus…) and your own pictures (MediaPipe on the phone) | ✅ better in 0.7 |
| Zoom up to 4×, framing with the mouse, and mirror | ✅ new in 0.7 |
| Camera mode: photos (JPEG) and videos with sound (MP4) in Pictures/MoonCam and Videos/MoonCam | ✅ new in 0.6 |
| Colour filters (vivid, warm, cool, black and white, noir, sepia, fade) and a framing grid | ✅ new in 0.6 |
| The computer's own camera, also while a phone is connected | ✅ better in 0.7 |
| Hand gestures (for example, a photo when you show your palm) | 🚧 next |
| Camera rests while nobody watches and wakes in about a second | ✅ |
| Automatic reconnection, late frames dropped instead of growing delay | ✅ |
| PC microphones and the virtual camera detected without restarting | ✅ |
| RNNoise noise suppression and measured lip sync | 🚧 next |
| Hardware video decoding (VA-API) | 🚧 next |
| Phone mirroring, macOS, and the phone's microphone on Windows | Planned — see the [roadmap](docs/roadmap.md) |

## How it works

```mermaid
flowchart LR
  P["Android phone<br/>Camera2 → H.264 · microphone → PCM"] -- "MoonLink over USB (adb reverse) or Wi-Fi (TLS 1.3)" --> D["MoonCam desktop"]
  D -- "FFmpeg decode" --> V["Virtual camera<br/>v4l2loopback · DirectShow"]
  D -- "FFmpeg denoise → PipeWire" --> M["MoonCam Microphone (Linux)"]
  V --> A["OBS · Discord · Zoom · Meet"]
  M --> A
```

| Read | What it covers |
|---|---|
| [Architecture](docs/architecture.md) | Components, data flow, latency budget, sync, reconnection |
| [Decisions](docs/decisions.md) | Every technology choice, with alternatives and trade-offs |
| [Protocol](docs/protocol.md) | MoonLink v1, the wire format between phone and computer |
| [Security](docs/security.md) | Threat model, pairing, consent, least privilege |
| [Research](docs/research.md) | Cameras, dual microphones, noise suppression, gestures, mirroring |
| [Engineering](docs/engineering.md) | Code standards, testing, security practices |
| [Roadmap](docs/roadmap.md) | Stages and what is next |

## Repository

```
android/      Kotlin: protocol (pure JVM) + app (Camera2, MediaCodec, AudioRecord, Compose)
desktop/      C# / .NET 10: Core, Infrastructure, Platform.Linux, Platform.Windows, App (Avalonia 12), FakePhone tool, tests
              native/windows-camera: the DirectShow camera (C++)
protocol/     Shared MoonLink test vectors used by both test suites
packaging/    Debian package with its privileged setup helper, and the Windows zip
docs/         The website (index.html) and the design documents
```

## Build and test

```bash
# Desktop (needs the .NET 10 SDK, FFmpeg and PipeWire)
cd desktop && dotnet test MoonCam.slnx

# Android protocol and app (needs JDK 21 and the Android SDK)
cd android && ./gradlew :protocol:test :app:testDebugUnitTest :app:assembleRelease

# Debian package
packaging/linux/build-deb.sh 0.7.0
```

```powershell
# Windows camera (Visual Studio's C++ tools, or -Zig <zig.exe>) and package
desktop/native/windows-camera/build.ps1
packaging/windows/build-zip.ps1 0.7.0
```

No phone at hand? `FakePhone` streams a test pattern exactly like the app does:

```bash
dotnet run --project desktop/src/MoonCam.App -- --dev-token dev-demo-token-for-testing-only-0001   # Debug builds only
dotnet run --project desktop/src/MoonCam.Tools.FakePhone -- --token dev-demo-token-for-testing-only-0001
```

Releases are cut from `main` with a `vX.Y.Z` tag, which CI builds and publishes; each one carries
`mooncam-windows-x64.zip`, `mooncam-linux-amd64.deb` and `mooncam-android.apk` under fixed names, so the download links above always point to the latest version.

## License

Code: [Apache-2.0](LICENSE). The MoonCam name and icon are not covered by the license (see [NOTICE](NOTICE)).
Fonts: SIL OFL 1.1.

---

## Español

**MoonCam** convierte tu teléfono Android en la **cámara web y el micrófono** de tu computador con Windows o Linux, por cable
USB o por Wi-Fi. La imagen aparece como la cámara **"MoonCam"** y el sonido como **"MoonCam Microphone"** (con
cancelación de ruido) en OBS, Discord, Zoom, Meet y el navegador. Todo es local: sin nube, sin cuenta, sin telemetría.
En Windows, por ahora, solo la cámara: el micrófono del teléfono funciona en Linux.

También puedes acercar la imagen (zoom), verla en espejo, desenfocar el fondo o cambiarlo por una pared blanca, un estudio
o una foto tuya, y usar la cámara del propio computador.

**Instalar en Windows 10/11:** descarga [`mooncam-windows-x64.zip`](https://github.com/jdswe/MoonCam/releases/latest/download/mooncam-windows-x64.zip),
descomprímelo y abre `mooncam.exe`. Si falta FFmpeg o adb, MoonCam los instala con un botón.

**Usarlo en OBS:** abre MoonCam, y en OBS añade una fuente *Dispositivo de captura de vídeo* y elige **MoonCam**.

**Instalar en Ubuntu 26.04:**

```bash
curl -fLO https://github.com/jdswe/MoonCam/releases/latest/download/mooncam-linux-amd64.deb && sudo apt install ./mooncam-linux-amd64.deb
```

**Instalar en el teléfono:** escanea el código QR de la [página web](https://jdswe.github.io/MoonCam/#download) o
descarga [`mooncam-android.apk`](https://github.com/jdswe/MoonCam/releases/latest/download/mooncam-android.apk).

**Si vienes de la 0.6.1 o anterior en Android:** desinstala MoonCam del teléfono una vez, instala la nueva y vuelve a
emparejar. La firma de la app cambió y Android no la reemplaza por sí solo; las siguientes se actualizan normalmente.

**Conectar:** por USB, activa la *depuración USB*, conecta el cable y pulsa **Connect via USB**. Por Wi-Fi, pulsa
**Pair** en el computador y confirma el código de seis dígitos en el teléfono.

Hecho en Colombia por [Jose Carranza](https://github.com/jdswe).
