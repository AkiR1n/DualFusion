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

## Acknowledgements

Originally evolved independently from [ControllerHelper](https://github.com/ExusiaiSkraCovenant/ControllerHelper). See [THIRD-PARTY.txt](THIRD-PARTY.txt) for bundled drivers and library licenses.
