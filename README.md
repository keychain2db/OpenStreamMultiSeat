<div align="center">

<img width="1100" alt="OpenStreamMS" src="https://github.com/user-attachments/assets/41a93d90-00d3-4eb4-ba67-767be534ae00" />

### One Windows PC. Many players. Each with their own desktop.

<sub><b>OpenStreamMS</b> = OpenStream <b>M</b>ulti-<b>S</b>eat</sub>

Isolated streaming sessions for **Moonlight** and **Artemis**, and **local seats** that turn one PC into several —
managed from a web dashboard, a tray icon or a REST API.

[![Latest release](https://img.shields.io/github/v/release/OpenstreamCo/OpenStreamMultiSeat?style=flat-square&color=7c5cff)](https://github.com/OpenstreamCo/OpenStreamMultiSeat/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/OpenstreamCo/OpenStreamMultiSeat/total?style=flat-square&color=2dd4bf)](https://github.com/OpenstreamCo/OpenStreamMultiSeat/releases)
[![Windows 10/11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078d4?style=flat-square&logo=windows)](#installation)
[![.NET 10](https://img.shields.io/badge/.NET-10-512bd4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/download)
[![License: MIT](https://img.shields.io/badge/license-MIT-green?style=flat-square)](LICENSE)

**[Upstream releases (not this qualification branch)](https://github.com/OpenstreamCo/OpenStreamMultiSeat/releases/latest)** ·
[Quick start](#-quick-start) ·
[Features](#-features) ·
[Local seats](#local-seats) ·
[Docs](#-documentation)

</div>

---

## ✨ Why OpenStreamMS

<table>
<tr>
<td width="33%" valign="top">

### 🎮 Streaming sessions
Each isolated session has its own Windows desktop (RDP) and Apollo instance. Concurrent operation depends on Windows session support and qualification.

</td>
<td width="33%" valign="top">

### 🖥️ Local seats
Plug in another monitor, keyboard, mouse, gamepad and headphones: a session shows up right there, as if it were a second computer.

</td>
<td width="33%" valign="top">

### 📺 Moonlight + Artemis
Apollo is the sole streaming backend. Client interoperability and performance are pending qualification. Product-owned firewall rules require explicit host and client addresses.

</td>
</tr>
</table>

<table>
<tr>
<td><img alt="Sessions" src="https://github.com/user-attachments/assets/6c246ab5-262f-4558-8bd4-87cfb124b335" /></td>
<td><img alt="Local seats" src="https://github.com/user-attachments/assets/054e9138-a14f-4003-b719-3bd862ebf6fa" /></td>
<td><img alt="Seat editor" src="https://github.com/user-attachments/assets/c2000a0b-fc0c-442a-8b14-c922313270d4" /></td>
</tr>
<tr align="center">
<td><sub>Sessions</sub></td>
<td><sub>Local seats</sub></td>
<td><sub>Seat editor</sub></td>
</tr>
</table>

---

## 🚀 Quick start

> [!WARNING]
> This Apollo integration is a review-only development branch. No qualified Windows installer
> or runtime artifact has been produced. Upstream releases refer to the historical backend,
> not this branch. Ordinary RemoteIdd and composite startup remain blocked; do not weaken
> Windows security controls to bypass the gate.

After a reviewed ordinary installer is available, install as Administrator, open the dashboard,
and read `setup-code.txt` in the installation directory using an elevated terminal or editor.
The one-time setup code is regenerated on service restart until setup succeeds. Create the
administrator account and configure the intended streaming addresses before connecting clients.
Controller drivers are not installed automatically.

> [!IMPORTANT]
> **Several sessions at once.** Officially, several Windows sessions at the same time are only supported on **Windows Server with the Remote Desktop Session Host role and RDS user CALs**.
> OpenStreamMS does **not** install or configure anything to allow several sessions on Windows Home or Pro (it used to install TermWrap; it no longer does). If you use a third-party tool for that, it is **your decision and your responsibility**: it may not be permitted by the Windows license terms.
> OpenStreamMS only checks whether the PC allows it: the **Multi-RDP** indicator turns green when it does.

---

## 🧩 Features

**Sessions**
- 🔒 **Isolated RDP sessions** — each one under its own Windows account and Apollo instance, separate from your desktop
- 👤 **Isolated users** — auto-managed `osms-…` users, optionally ephemeral (wiped on stop); kept users preserve Steam logins, saves and settings
- 🖥️ **Local desktop session** — stream the PC's own desktop too (no RDP); stopping it never signs anyone out
- 🧪 **Independent stream profile** — per-session `USERPROFILE`/`APPDATA`/temp sandbox so local and stream apps don't share lock files
- ♨️ **Steam next to your own** — Steam on the console and in a session at the same time, even with the same Windows user

**Streaming**
- 📺 **Moonlight / Artemis** protocol through Apollo, with automatic port allocation and collision checks; interoperability not yet qualified
- ⚡ **GPU-resident capture** — hardware encoding and latency still require Windows measurement
- 🧬 **RemoteIdd display** *(qualification only)* — authenticated primary GPU capture and native extended displays
- 🧩 **Composite sessions** *(experimental)* — two to four sessions in one stream of their own (side by side, stacked, 2×2 or one large and two small), set up on a visual grid; controller N goes to slot N ([details](docs/sesiones-compuestas.md))

**Local seats**
- 🖱️ Monitor, keyboard, mouse, gamepads, audio and microphone per seat — drag and drop in the dashboard
- ➗ **Split screen** — up to four seats on one monitor (halves or quarters)
- 🛡️ Safe by default: lock screen for regular accounts, only the console can shut down the PC

**Management**
- 🌐 **Web dashboard** (any browser, phones included) + **REST API** with OpenAPI docs at `/scalar/v1`
- 🔔 **Tray icon** with per-session controls and manual pairing for Apollo clients
- ♻️ **Auto-start and self-healing** — sessions come back after a restart; Apollo is relaunched within the configured recovery policy if it crashes
- 🎨 Themes (Dark, Light, Synthwave, Retro, Matrix…) and **22 languages**
- 🧹 **Clean shutdown** — seats sign out with a real logoff, so Windows always shuts down

---

## 📊 How it compares

<img width="1600" alt="OpenStreamMS comparison" src="https://github.com/user-attachments/assets/6bec8234-b742-4b35-b4a9-1769a642041d" />

---

## 📚 Documentation

<details id="installation">
<summary><b>Installation</b> — installer, uninstall, build from source</summary>

### Option A — Reviewed ordinary installer (not yet available)

A future reviewed installer registers the Windows service, adds the tray icon to Windows startup,
and optionally starts the service. It does not bundle experimental drivers. Existing RemoteIdd
installations require [reviewed legacy removal](Native/RemoteIdd/LEGACY-REMOVAL.md) first.

To uninstall, use **Apps & Features** → *OpenStreamMS* → Uninstall. It asks two questions:

- **Delete all data?** Yes removes sessions, seats and settings, the isolated `osms-…` users with their profiles (including games and settings stored in them), stream profiles, `%ProgramData%\OpenStreamMS` and temporary files. No keeps sessions and settings for a reinstall.
- **Also uninstall ViGEmBus and HidHide?** Answer No if other applications use them. Whatever allows several sessions on the PC is not touched: OpenStreamMS did not install it.

Silent uninstall: `unins000.exe /VERYSILENT [/PURGEDATA] [/REMOVEDEPS]`.

### Option B — Manual (from source)

**Requirements**

- Windows 10/11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Remote Desktop enabled (*System Properties → Remote → Allow remote connections*)
- A separately built and reviewed Apollo runtime artifact; the checkout has no streaming executable
- Optional qualification components are built separately; do not install experimental drivers on an ordinary host

**Source build (after staging the reviewed Apollo artifact)**

Use `Core/Installer/Stage-Apollo.ps1` with the separately reviewed payload directory, manifest,
and independently established SHA-256 of the manifest. The expected source commit and companion
integration contract are checked by the script. Keep matching corresponding source and license
notices. Staging is not binary attestation. Then build without installing:

```bat
dotnet publish -c Release -r win-x64 --self-contained -o publish\
```

Do not install the result before Windows qualification.

**Uninstall**

```bat
OpenStreamMS.exe --uninstall
```

### Building the installer

Requires [Inno Setup 6](https://jrsoftware.org/isinfo.php) and the reviewed Apollo payload already staged. The ordinary build does not build or sign experimental drivers.

```bat
cd Core\Installer
build-installer.bat
```

The resulting `OpenStreamMS-Setup-x.x.x.exe` is placed in `Core\dist\`.

</details>

<details>
<summary><b>Configuration</b> — <code>service.config.json</code></summary>

Edit `service.config.json` in the install directory (created automatically on first run):

```json
{
  "StreamUser": {
    "Username": "streamuser",
    "Domain":   ".",
    "Password": ""
  },
  "RdpBackground":   true,
  "StreamingLocalAddresses": [],
  "StreamingRemoteAddresses": [],
  "VddEnabled":      false,
  "ApiPort":         5000,
  "LogLevel":        "Error",
  "AdminUsername":   "",
  "AdminPasswordHash": "",
  "AuthSecret":      ""
}
```

| Field | Default | Description |
|-------|---------|-------------|
| `StreamUser.Username` | `streamuser` | Local Windows account for the streaming session |
| `StreamUser.Domain` | `.` | Domain (`.` = local machine) |
| `StreamUser.Password` | — | Password for the stream user |
| `SunshineExePath` | fixed `Apollo\sunshine.exe` | Retained legacy field name; alternate paths are not honored |
| `RdpBackground` | `true` | Hide the FreeRDP window (set `false` for debugging) |
| `VddEnabled` | `false` | Legacy field; not a RemoteIdd display authorization |
| `StreamingLocalAddresses`, `StreamingRemoteAddresses` | `[]` | Explicit canonical individual host/client IPs; empty lists create no remote allow rules |
| `ApiPort` | `5000` | Port for the web dashboard and REST API |
| `AdminUsername` | — | Web UI admin username (configured on first run) |
| `LogLevel` | `Error` | Minimum log level for the service, tray icon, seats and Apollo: `Info`, `Warning`, `Error` or `Off`. Also in the dashboard under **More → Settings** |

</details>

<details>
<summary><b>Web dashboard</b> — what you can do from it</summary>

Open **OpenStreamMS** from the Start menu or the desktop: the dashboard opens in its own window
(WebView2; without it, in the default browser). It is also at `http://localhost:5000` in a local browser.
The management listener is loopback-only; remote management requires a separately configured
authenticated HTTPS reverse proxy. Streaming firewall rules are independent of this listener.

On first access you will be prompted for the protected one-time setup code and admin credentials, and a getting-started guide
shows what is missing (components, first session, how to connect). The setup code is read from the installation directory by a Windows administrator and deleted after successful setup.

The service protects persisted Windows/Apollo passwords and its authentication secret with Windows DPAPI under the service account. Existing nonempty plaintext fields are migrated on load; no new plaintext recovery copy is made. Back up the original configuration securely before upgrading and retain the service identity and DPAPI keys. The encrypted files are not a portable backup for another machine or account, and older builds cannot read the protected JSON format. If a secret cannot be recovered, stop and restore a trusted compatible backup or re-enter credentials through an administrator-controlled recovery procedure. Do not delete the original file to make startup succeed. Previously exposed credentials and old plaintext backups require separate review and rotation.

After setup, the dashboard lets you:

- Create, edit, start, stop, and delete streaming sessions from one window (rarely used options under *Advanced*)
- Follow each session's start step by step; errors come with **View log** and **Retry**
- **Connect** shows the PC's name, LAN addresses and ports to add it in a compatible client
- Submit the pairing PIN through the administrator-managed Apollo API
- Enable auto-start and the **independent stream profile** per session
- View real-time per-session logs and set the global log level in **Settings**
- Pick a theme (System, Dark, Light, Synthwave, Retro, Matrix) and the visual effects: *Automatic* reduces them while someone is streaming or a seat is on, so the GPU stays with the encoder
- Create **local seats** in the *Seats* tab, test their monitor, audio output and microphone, and see which session each seat uses
- Access the interactive API docs at `/scalar/v1`

</details>

<details>
<summary><b>Streaming protocols and ports</b> — Apollo, Moonlight, Artemis, firewall</summary>

Sessions use only the reviewed Apollo payload in `Apollo\`. Its inherited executable and
configuration filenames (`sunshine.exe`, `sunshine.conf`, `sunshine_state.json`) are not a
separate backend. The original WebRTC browser/TV transport remains a required capability,
but its server must be ported from the original fork into Apollo; it is not operational
in this payload. Saved WebRTC/Both selections and port reservations are preserved and
cannot start until the transport is implemented and qualified. Explicitly selecting
Moonlight permits native streaming without silently rewriting the saved selection.
Old pairing data is not imported automatically; pair clients again using Apollo's PIN flow.
See [alternative streaming qualification](docs/alternative-streaming-qualification.md).

The product-owned firewall uses the selected base port `p`:

| Protocol | Inbound ports |
|---|---|
| TCP | `p-5`, `p`, `p+21` |
| UDP | `p+9` through `p+13`, `p+21` |

Configure both `StreamingLocalAddresses` and `StreamingRemoteAddresses` with explicit,
canonical individual IP addresses, or leave both empty. Empty lists create no product-owned
remote allow rules. Windows Firewall must remain enabled with default inbound blocking;
other rules and Tailscale authorization still require independent review. The dashboard and
Apollo management endpoints are not exposed by these streaming rules. Client compatibility,
port behavior and end-to-end latency remain pending Windows qualification.

**RemoteIdd display (experimental).** A separate qualification-only IddCx driver
for isolated RDP desktops. The Apollo integration uses authenticated named GPU
textures for streaming the primary display. The second virtual monitor is intended
for ordinary Windows applications and native display capture. Ordinary
startup remains gated and no test-signed driver package is included in the
normal installer. Windows compilation and end-to-end qualification are still
required. See [Native/RemoteIdd](Native/RemoteIdd/README.md) and
[legacy removal](Native/RemoteIdd/LEGACY-REMOVAL.md) before upgrading or removing
an earlier experimental installation.

</details>

<details id="local-seats">
<summary><b>Local seats</b> — devices, split screen, safety rules, limits</summary>

A **seat** is a set of physical devices — a monitor, an audio output, and USB keyboards, mice and
gamepads — linked to a session. While the seat is on, the session is shown on that monitor and
controlled only by those devices, as if it were a separate computer. Seats are managed from the
**Seats** tab of the dashboard, which draws every monitor with its seats and lets you assign keyboards, mice,
gamepads and audio outputs by dragging them onto a seat.

| | What happens |
|---|---|
| **Monitor** | Added to the desktop only while the seat is on (and placed so the console mouse can't wander into it). The session is captured inside its own RDP session and presented full-screen in ~2 ms, uncompressed, up to 125 Hz. The session is reconnected at the seat's resolution and refresh rate (fixed per seat or taken from the monitor) and restored when the seat turns off. If the monitor changes mode or size, the seat is readjusted to it. |
| **Keyboard & mouse** | Switched to Microsoft's inbox **WinUSB** driver while the seat is on and read directly, so the console never sees them and every mouse moves independently. No third-party drivers. They return to their normal driver when the seat turns off, and on the next service start if it crashed. |
| **Gamepads** | Assigned by USB port and hidden from every other session with HidHide while the seat is on. |
| **Audio** | The session's audio plays on the seat's output with ~70 ms of latency and a jitter buffer. |
| **Microphone** | Optional. The session reconnects with RDP microphone redirection to that device, which shows up inside the session as *Remote Audio*. A microphone belongs to one seat only. The bundled FreeRDP carries a patch so each seat opens its own microphone (`FreeRDP/patches`). |
| **Identify** | In the seat editor, **Test** shows the OpenStreamMS logo on a monitor (turning it on for a few seconds if needed), plays a chime on an audio output or shows a microphone's level, and the keyboard, mouse or gamepad you press lights up in the device list. |

**Exclusive and shared seats.** An *exclusive* seat pauses streaming for its session while it
is on. A *shared* seat keeps streaming, so the same desktop can be used at the desk and on a TV.

**Split screen.** Up to four seats can share one monitor, which works as a 2×2 grid: each seat takes the whole screen, a half (vertical: left/right; horizontal: top/bottom) or a quarter, as long as their parts don't overlap. The session is set to the size of its part (e.g. 960×1080 for a vertical half of a 1920×1080 monitor, 960×540 for a quarter), and the monitor stays on the desktop while any part is in use. Each half has its own keyboard, mouse, gamepads and audio output, like any seat. Two windows share the monitor, so Windows composes them instead of flipping each one directly: expect about one extra frame of latency compared with a full-screen seat. The **main monitor** can be split too: a seat takes one half and the console keeps the other with a real desktop of that size (taskbar, Start and notifications included). With [SudoVDA](https://github.com/SudoMaker/SudoVDA) installed, the console moves to a virtual display of that half that is shown on the monitor like a seat; without it, only maximized windows respect the half. The console takes the largest free part; if what's left is L-shaped, the rest is blacked out. When seats fill the whole monitor, the console stays behind as host only. A seat can never take the whole main monitor.

**Rules that keep a shared PC safe:**

- An exclusive seat whose session uses a regular Windows account starts on the **lock screen**, so
  the person at the seat must enter that account's password. Isolated/ephemeral users, shared seats
  and the console's own account start unlocked.
- A seat using the **console's own account** never auto-starts at boot; it only turns on when started
  from the dashboard.
- **Only the console can shut down or restart the PC.** Users of exclusive seats lose the shutdown
  right and the power options; remote sessions and shared seats keep them.
- The console remains lockable (<kbd>Win</kbd>+<kbd>L</kbd>) even with seats active. Windows may hide
  their presentation windows while the console is locked; the product does not disable workstation locking.
- **Disconnect** inside a seat turns the seat off until it is started again from OpenStreamMS, and the
  session goes straight back to Moonlight.

**Requirements and limits.** Each seat monitor must be on the same GPU as the sessions. On Windows
Pro the monitor is added to and removed from the desktop by OpenStreamMS, so it shows the console's
desktop when no seat uses it. A seat's keyboard and mouse don't work on the console while the seat is
on, and keyboard LEDs (Caps Lock…) stay off. Input is injected, so some anti-cheat systems may reject
it. DRM-protected video is black, as in the inherited capture architecture. A host-only console (a technical user with
autologon) is recommended.

Design notes and measurements (Spanish): [docs/puestos-locales.md](docs/puestos-locales.md).

</details>

<details>
<summary><b>Isolated users and Steam</b></summary>

- A session can run under its own auto-managed local user (`osms-…`, shown on the session card), optionally ephemeral (wiped on stop). Isolated sessions get a *Steam (isolated)* shortcut and handle `steam://` links, so each one can sign in to its own Steam account.
- Deleting an isolated session asks whether to keep its Windows user, which holds Steam's saved login, saves and game settings; a new session can reuse a kept user. Cards warn when Steam has no saved login, and **System → Dedicated users without a session** lists kept users and leftover `osms-*` profiles with their size, to delete them one by one.
- Steam can run on the console and in a stream session or seat at the same time, even with the same Windows user (per-session hook and browser cache).

</details>

<details>
<summary><b>Independent stream profile</b></summary>

When **independent stream profile** is enabled for a session, OpenStreamMS launches Explorer, Apollo, and Apollo apps with a separate profile root:

```
C:\Users\<user>                    ← your normal local profile
C:\Users\<user>\_OpenStreamMS_Stream ← stream session profile sandbox
```

The sandbox sets `USERPROFILE`, `HOME`, `APPDATA`, `LOCALAPPDATA`, `LOCALAPPDATALOW`, `TEMP`, `TMP`, and XDG paths for the stream process tree. Apollo also receives the same values in `apps.json`, so commands launched from Moonlight inherit the isolated profile even after Apollo restarts.

This is native Windows process/profile isolation, not Windows Sandbox. Windows Sandbox is a separate VM and cannot be attached transparently to the existing RDP/Apollo session without a different streaming architecture.

Applications that use machine-global mutexes, HKCU registry keys, or their own installation directory for locks may still require a separate Windows user or a separate app installation.

</details>

<details>
<summary><b>System tray</b></summary>

The tray icon (`OpenStreamMS.exe --tray`) runs in the user's desktop session and provides quick access without opening a browser:

- **Double-click** → opens the dashboard
- **Right-click** → open the management panel or exit. Session management and pairing require authentication in the panel.

The menu follows the Windows language (all 22 supported languages: English, Spanish, French, Portuguese, German, Russian, Ukrainian, Bulgarian, Czech, Hungarian, Italian, Japanese, Korean, Polish, Swedish, Turkish, Vietnamese, Chinese Simplified, Chinese Traditional, plus regional variants). The tray icon is registered at Windows startup automatically during installation.

</details>

<details>
<summary><b>CLI reference</b></summary>

```
OpenStreamMS.exe --run               Run the service (called by Windows SCM)
OpenStreamMS.exe --install           Install and register the Windows service
OpenStreamMS.exe --install --silent  Install without prompts (used by installer)
OpenStreamMS.exe --uninstall         Stop and remove the Windows service
OpenStreamMS.exe --tray              Show system tray icon
OpenStreamMS.exe --open              Open the dashboard in its own window (Start menu shortcut)

Internal (launched by the service in the right Windows session):
OpenStreamMS.exe --seat-agent <pipe> Seat capture/input agent inside the seat's session
OpenStreamMS.exe --seat-host <pipe>  Seat presenter on the console
OpenStreamMS.exe --display <cmd>     Monitor topology changes on the console
OpenStreamMS.exe --identify <cmd>    Test a monitor, an audio output or input devices
OpenStreamMS.exe --help              Show help
```

</details>

<details>
<summary><b>Architecture</b></summary>

```
OpenStreamMS.exe  (Windows Service, SYSTEM)
├── Program.cs              — CLI entry point (--run / --install / --uninstall / --tray)
├── OpenstreamService.cs    — BackgroundService; owns the 5-second monitoring loop
├── ServiceConfig.cs        — Loads/saves service.config.json
├── RdpSessionCreator.cs    — Creates the loopback RDP session via WTS API + FreeRDP
├── SunshineManager.cs      — Launches and monitors the owned Apollo process inside the RDP session
├── SunshineConfigurator.cs — Writes each instance's sunshine.conf and apps.json
├── ProcessInSession.cs     — CreateProcessAsUser wrapper; supports custom env overrides
├── StreamProfileSetup.cs   — Builds the stream profile sandbox; restarts Explorer with new env
├── TrayApp.cs              — WinForms ApplicationContext for the system tray icon
├── WTSSessionManager.cs    — WTS session enumeration helper
├── Logger.cs               — Per-session timestamped logger
├── Seats/
│   ├── SeatManager.cs       — Seats: inventory, validation, start/stop orchestration
│   ├── SeatAgent.cs         — In-session capture (DDA), audio loopback and input injection
│   ├── SeatHost.cs          — Console-side presenter, audio output and input routing
│   ├── SeatUsbCapture.cs    — Switches seat keyboards/mice to WinUSB and reads them
│   ├── SeatHid.cs           — HID report descriptor parser → mouse events and scancodes
│   ├── SeatIdentify.cs      — Monitor logo, audio chime and pressed-device highlight
│   ├── DisplayTopology.cs   — Turns seat monitors on/off (CCD)
│   └── ConsoleLockGuard.cs  — Reports evidence of legacy console lock policy changes
└── Api/
    ├── SeatEndpoints.cs         — REST endpoints (/api/seats/*)
    ├── SessionEndpoints.cs      — REST endpoints (/api/sessions/*)
    ├── StreamSessionService.cs  — Session CRUD + lifecycle (start/stop/monitor)
    ├── StreamSession.cs         — Session data model + state machine
    ├── AuthService.cs           — Cookie + HTTP Basic Auth
    └── CredentialTester.cs      — Windows credential validation (LogonUser)
```

</details>

---

## 📄 License

OpenStreamMS is released under the [MIT License](LICENSE).
Apollo (GPL-3.0, separately staged build) and FreeRDP (Apache-2.0) keep their own licenses — see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

"MS" stands for *Multi-Seat*. OpenStreamMS is an independent project, not affiliated with or endorsed by Microsoft. Windows is a trademark of Microsoft Corporation.

> [!IMPORTANT]
> The official way to run several Windows sessions at once is Windows Server with the Remote Desktop Session Host role and RDS user CALs. OpenStreamMS does not install, bundle or configure any tool that patches `termsrv` or otherwise enables concurrent sessions on Windows client editions (Home/Pro). Using such a tool is each user's decision and responsibility, and it may not be permitted by the Windows license terms.
