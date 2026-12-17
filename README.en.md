<div align="center">

<img src="src/controller.png" width="84" alt="DualFusion">

# DualFusion

A modern Windows 11 companion for DualSense and DualSense Edge controllers — featuring a frameless high-transparency acrylic tray flyout, expressive dual-orb motion, non-activating in-game radial wheel, HVCI-safe USB 1000Hz overclocking, quadraphonic haptics guard, and per-game auto profiles.

Windows 11 x64　·　USB / Bluetooth　·　WinUI 3

[简体中文](README.md) · **English** · [Changelog](CHANGELOG.md)

[**Download Latest Release**](https://github.com/AkiR1n/DualFusion/releases/latest)　·　[All Releases](https://github.com/AkiR1n/DualFusion/releases)　·　[Report an Issue](https://github.com/AkiR1n/DualFusion/issues/new)

<br>

<table>
<tr>
<td align="center" width="33%"><img src="docs/images/dualfusion-primary.png" alt="DualFusion Tray Flyout"><br><sub><b>Dual-Orb Tray Flyout</b></sub></td>
<td align="center" width="33%"><img src="docs/images/dualfusion-direct.png" alt="DualFusion Direct Mode & 1000Hz"><br><sub><b>Direct Mode & 1000Hz Overclock</b></sub></td>
<td align="center" width="34%"><img src="docs/images/dualfusion-radial.png" alt="DualFusion In-Game Radial Wheel"><br><sub><b>Non-Activating Radial Wheel</b></sub></td>
</tr>
</table>

</div>

---

## Why DualFusion?

> Honestly, it started because **I wanted to relentlessly roast my friend's project [ControllerHelper](https://github.com/ExusiaiSkraCovenant/ControllerHelper)**. What began as "just giving UI feedback and drawing a quick icon" spiraled into redesigning the entire tray flyout, radial overlay, motion language, HVCI-safe 1000Hz overclock, and HidHide handle management — until it grew into its own standalone project ✌️  
> Go check out my friend's original repo too: [ExusiaiSkraCovenant/ControllerHelper](https://github.com/ExusiaiSkraCovenant/ControllerHelper)

---

## Highlights

- **Tray-First Acrylic Dual-Orb Flyout**: Neutral Windows 11 acrylic harmonized with your system accent color, paired with flat MD3E tonal orbs, outer battery arc readout, launch fusion intro, pause separation motion, and snappy 170ms Fluent directional mode switching (`Xbox 360`, `Direct`, `Keyboard`, `DS4`, and `DS5` for DualSense Edge).
- **Non-Activating In-Game Radial Overlay**: Invoke over borderless/windowed games with a controller chord (default `PS + Options`) without stealing focus — vertical WinUI Slider on the left stick, icon-only MD3E mode wheel on the right stick, and PlayStation diamond actions (`△ Pause`, `□ HidHide`, `× Save Game Profile`, `R1 Remap`, `○ Close`).
- **Native Direct Mode & Quadraphonic Audio Guard**: Releases HID completely for zero-latency native PlayStation PC support (adaptive triggers, lightbar, acoustic haptics) with 4-channel readiness checks, haptic test pulse, speaker volume sync, and physical mic-mute LED feedback.
- **HVCI-Safe USB 1000Hz Overclocking**: Bundles Microsoft-signed HIDUSBF NoPatch so standard DualSense controllers can toggle 1000Hz USB polling directly from the main flyout without disabling Windows Memory Integrity.
- **Reliable HidHide Cloaking & Game Bar Stability**: Automatically cycles the HID devnode on cloak/uncloak to sever pre-existing handles (e.g., Steam) and keeps virtual Xbox 360 alive seamlessly when opening Xbox Game Bar.

## Build from Source

Requires Windows 11 x64 and the .NET 10 SDK:

```powershell
dotnet restore winui --locked-mode
dotnet publish winui -c Release -o release --no-restore
.\release\DualFusion.exe
```

Run tests:

```powershell
.\release\DualFusion.exe --test
.\release\DualFusion.exe --smoke
```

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
