<div align="center">

<img src="src/controller.png" width="84" alt="DualFusion">

# DualFusion

A modern Windows 11 companion for **DualSense & DualSense Edge** controllers  
High-transparency acrylic tray flyout · Flat MD3E dual-orb motion · Non-activating in-game radial wheel · HVCI-safe USB 1000Hz overclock · Quadraphonic haptics guard

<p>
  <a href="https://github.com/AkiR1n/DualFusion/releases/latest"><img src="https://img.shields.io/github/v/release/AkiR1n/DualFusion?style=flat-square&color=5B8DEF&label=Release" alt="Latest Release"></a>
  <a href="https://apps.microsoft.com/detail/9N495BC83M6W"><img src="https://img.shields.io/badge/Microsoft%20Store-MSIX-0078D4?style=flat-square&logo=microsoftstore&logoColor=white" alt="Microsoft Store"></a>
  <img src="https://img.shields.io/badge/Windows%2011-x64-2B2D31?style=flat-square" alt="Windows 11 x64">
  <img src="https://img.shields.io/badge/WinUI%203-.NET%2010-512BD4?style=flat-square" alt="WinUI 3 & .NET 10">
  <img src="https://img.shields.io/badge/Connection-USB%20%2F%20Bluetooth-2EA043?style=flat-square" alt="USB and Bluetooth">
</p>

[简体中文](README.md) · **English** · [Changelog](CHANGELOG.md) · [Privacy Policy](PRIVACY.md)

[**Download GitHub Installer**](https://github.com/AkiR1n/DualFusion/releases/latest)　·　[**Microsoft Store**](https://apps.microsoft.com/detail/9N495BC83M6W)　·　[Report an Issue](https://github.com/AkiR1n/DualFusion/issues/new)

<br>

<table>
<tr>
<td align="center" width="50%"><img src="docs/images/dualfusion-primary.png" alt="DualFusion Virtual Output Flyout"><br><sub><b>Dual-Orb Flyout · Xbox 360 & HidHide Cloaking</b></sub></td>
<td align="center" width="50%"><img src="docs/images/dualfusion-direct.png" alt="DualFusion Direct Mode & 1000Hz"><br><sub><b>Native Direct Mode · Quad Haptics & 1000Hz Overclock</b></sub></td>
</tr>
<tr>
<td align="center" width="50%"><img src="docs/images/dualfusion-radial.png" alt="DualFusion In-Game Radial Overlay"><br><sub><b>Non-Activating Radial Wheel (7 Screen Anchors)</b></sub></td>
<td align="center" width="50%"><img src="docs/images/dualfusion-settings.png" alt="DualFusion Zero-Scroll Win11 Settings"><br><sub><b>Zero-Scroll Win11 Settings · Theme, Anchors & Motion</b></sub></td>
</tr>
</table>

</div>

---

## Why DualFusion?

> Honestly, it started because **I wanted to relentlessly roast my friend's project [ControllerHelper](https://github.com/ExusiaiSkraCovenant/ControllerHelper)**.  
> What began as "just giving UI feedback and sketching a dual-circle icon" spiraled into redesigning the entire tray flyout, radial overlay, motion language, HVCI-safe 1000Hz overclock, touchpad mouse gestures, 4ms hardware mic-mute sync, and HidHide handle management — until it became its own standalone project ✌️  
> Go check out my friend's original repo too: [ExusiaiSkraCovenant/ControllerHelper](https://github.com/ExusiaiSkraCovenant/ControllerHelper)

---

## Quick Controls

| Action | Default Behavior |
| --- | --- |
| **Hold Controller Mute Button** | Opens the **non-activating Radial Overlay** over games (configurable to `PS + Options`, etc.) |
| **Tap Controller Mute Button** | **~4ms mic mute toggle** with instant DualSense orange LED sync |
| **Scroll Output Orb / Tray Icon** | Snappy 170ms Win11 Fluent directional sweep to preview & switch output modes |
| **Press PS in Xbox 360 Mode** | Opens **Xbox Game Bar** automatically (`GuideMethod.Auto`) without dropping the virtual controller |
| **Touchpad & Stick Mouse** | 1-finger cursor (20%–250% sens + inertia) · tap/press L/R click · 2-finger scroll · **Rotary Dial scroll** (stick & touchpad) · 1-click Desktop preset |

---

## Output Modes

| Mode | Best For | Highlights | Drivers |
| --- | --- | --- | --- |
| **Direct (Default)** | Games with native DualSense support | Zero-latency HID passthrough (adaptive triggers + acoustic haptics), 4ch readiness check, haptic test pulse | None |
| **Xbox 360** | XInput-only PC games | Virtual Xbox 360 pad, PS → Game Bar out of the box, remapping, layers, deadzones, curves, gyro, touchpad mouse | ViGEmBus + HidHide |
| **DualShock 4** | Legacy PlayStation-prompt PC games | Virtual DS4 pad with touchpad & gyro support | ViGEmBus + HidHide |
| **Keyboard & Mouse** | Non-controller games & couch desktop control | 1-click Desktop preset: Left stick rotary dial scroll, Right stick cursor, LMB/RMB/MMB + keyboard keys, touchpad gestures | None |
| **Virtual DS5 / BT Full** | Wireless HD haptics, triggers, audio & mic / Edge compat | Bluetooth 4ch acoustic haptics (`0x32`), native `libopus` speaker/headset (`0x36`), wireless mic (`0xD4`), PS5-grade adaptive trigger passthrough | USB/IP + Admin |

---

## Highlights

- **Tray-First Acrylic Dual-Orb Flyout**: Neutral Windows 11 acrylic harmonized with your system accent and light/dark theme, non-blocking zero-hang window dragging with live companion follow, outer battery arc readout, toggleable Dual-Ring Fusion intro on open, and diagonal pause separation.
- **Non-Activating Overlays with 7 Screen Anchors**: Independently place both the Status HUD and the In-Game Radial Wheel at any screen edge/corner or center in `Settings → Appearance`. Cold-start uses WinUI 3 `AppWindow.Show(false)` plus an automatic read-only shared HID fallback (`PassiveHidReader`) if Windows UIPI blocks `WM_INPUT` under standard user privileges.
- **Native Direct Guard, 4ms Mic Mute & HVCI-Safe 1000Hz**: Instant 4-channel haptics check & pulse test, ~4ms hardware mic mute + orange LED sync via cached registry endpoint lookup & zero-enumeration HID writes, and one-click Microsoft-signed HIDUSBF NoPatch 1000Hz USB overclocking without disabling Memory Integrity.
- **Reliable HidHide Cloaking, Trackpad-Grade Mouse, Rotary Dial Scroll & Bluetooth Hardening**: Cycles the HID devnode on cloak/uncloak to sever pre-existing handles (e.g., Steam); full touchpad & stick mouse with sensitivity, click-drag stabilization, tap-to-click, 2-finger scroll, and **Rotary Dial circular scrolling** (on either stick or Full/Left/Right touchpad zones); bidirectional `HidStream ↔ Raw Input` failover prevents Windows 11 `GameInputSvc` background timeouts when the main window hides; hardened Bluetooth `0x01`/`0x31` parsing and radio-jitter immunity.

---

## Installation & Editions

DualFusion ships two official editions built from the exact same codebase:

| Aspect | **GitHub Standalone (`Setup.exe`)** | **Microsoft Store (`MSIX`)** |
| --- | --- | --- |
| **Download** | [GitHub Releases](https://github.com/AkiR1n/DualFusion/releases/latest) | [Microsoft Store](https://apps.microsoft.com/detail/9N495BC83M6W) |
| **Signing & Updates** | Built-in self-updater (with mirror acceleration & preview channel) | **Microsoft-signed** · automatic silent Store updates · zero SmartScreen prompts |
| **Optional Drivers** | Installer auto-installs ViGEmBus / HidHide; built-in 1-click 1000Hz & USB/IP setup | Policy 10.2.4 compliant (zero bundled `.sys`); links to official Microsoft-signed drivers in `Settings → Drivers` and auto-detects once installed |
| **Run at Login** | Per-user Registry `Run` entry | Native Windows 11 `StartupTask` (`Settings → Apps → Startup`) |
| **Core Features** | Full feature parity | Full feature parity |

---

## Build from Source (Single Codebase, Dual Editions)

Requires Windows 11 x64 and the .NET 10 SDK:

```powershell
# 1. Restore locked NuGet packages
dotnet restore winui --locked-mode

# 2. Build GitHub Standalone Edition
dotnet publish winui -c Release -o release --no-restore
.\release\DualFusion.exe

# 3. Build Microsoft Store Edition (MSIX + .msixupload, zero .sys guard)
.\store\Build-Msix.ps1 -SkipRestore -SelfSign
```

Run automated tests (342 unit checks + 85 WinUI smoke & zero-scroll checks):

```powershell
.\release\DualFusion.exe --test
.\release\DualFusion.exe --smoke
```

---

## Related Projects & Friend Links

| Project | Description |
| --- | --- |
| [**ControllerHelper**](https://github.com/ExusiaiSkraCovenant/ControllerHelper) | My friend's original project that sparked DualFusion (roasted with love — go give it a star too!) |
| [**ViGEmBus**](https://github.com/nefarius/ViGEmBus) | Virtual Xbox 360 / DualShock 4 kernel bus driver for Windows |
| [**HidHide**](https://github.com/nefarius/HidHide) | System-wide HID cloaking driver to prevent double input in games |
| [**HIDMaestro**](https://github.com/hifihedgehog/HIDMaestro) | Virtual DualSense / DualSense Edge kernel driver |
| [**hidusbf**](https://github.com/LordOfMice/hidusbf) | USB 1000Hz polling-rate filter driver (Microsoft-signed NoPatch, HVCI-safe) |
| [**DS4Windows**](https://github.com/Ryochan7/DS4Windows) | Classic PlayStation controller mapper for Windows |

See [THIRD-PARTY.txt](THIRD-PARTY.txt) for bundled driver and library licenses.
