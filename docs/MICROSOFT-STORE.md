# Microsoft Store 上架完整指南 · DualFusion

本文件包含 `DualFusion` 以 **MSIX（免费个人开发者 + 微软官方自动重签）** 方式上架 Microsoft Store 所需的全部操作步骤、审核合规说明、中英双语商店详情页文案与英文审核备注（Certification Notes）。

---

## 一、上架前准备与 0 成本注册流程

1. **免费注册个人开发者账号（$0）**
   - 打开 `https://storedeveloper.microsoft.com` → 点击 **Get started for free** → 选择 **Individual developer (free)**。
   - 登录个人 Microsoft 账号（MSA），按提示用手机完成政府身份证件 + 自拍核验（无需信用卡，无 $19 注册费）。
2. **创建应用并预留名称**
   - 进入 [Microsoft Partner Center](https://partner.microsoft.com/dashboard) → **Apps and games** → **New product** → **MSIX or PWA app**。
   - 预留应用名称：`DualFusion`。
3. **获取应用标识（Product Identity）**
   - 在左侧菜单进入 **Product management → Product Identity**，复制三项值：
     - `Package/Identity/Name`（例如 `12345AkiR1n.DualFusion`）
     - `Package/Identity/Publisher`（例如 `CN=XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX`）
     - `Package/Properties/PublisherDisplayName`（例如 `AkiR1n`）
4. **一键构建 `.msixupload` 上传包**
   - **方式 A（本机 Windows 构建）**：把上面三项填入 [store/StoreIdentity.json](../store/StoreIdentity.json)，然后执行：
     ```powershell
     .\store\Build-Msix.ps1
     ```
     产物输出至 `dist\store\DualFusion-<version>-x64.msixupload`（直接拖进 Partner Center 的 Packages 页面上传，**无需自己购买任何签名证书**，过审后由微软官方免费重签）。
   - **方式 B（GitHub Actions 云端构建）**：在仓库 Secrets 配置 `STORE_PACKAGE_NAME`、`STORE_PUBLISHER`、`STORE_PUBLISHER_DISPLAY_NAME`，手动运行工作流 **Build Microsoft Store MSIX**，下载 Artifact 中的 `.msixupload` 即可。

---

## 二、Store 版合规设计一览（已内置于代码）

| Microsoft Store 政策项 | DualFusion Store MSIX 处理方式 |
|---|---|
| **Policy 10.2.2（更新与外部代码合规）** | `StorePackage=true` 编译定义 `DUALFUSION_STORE`，彻底关闭应用内检查/下载/执行外部更新，由 Microsoft Store 统一分发更新；关于页展示「由 Microsoft Store 自动更新」、隐私政策与开源项目页外链。 |
| **Policy 10.2.4（内核驱动与依赖）** | 构建脚本强制校验 MSIX 内 **零 `.sys` 文件**（排除 `hidusbf.sys`），禁用 `--install-sony`（避免写入本机根证书）与 `--install-usbip`；「设置 → 驱动」提供外部可选驱动（ViGEmBus / HidHide / usbip-win2 / HIDUSBF）官方项目页外链引导，并在商店简介与审核备注中逐项透明披露。 |
| **开机自启动规范** | 使用标准 `<desktop:StartupTask TaskId="DualFusionStartup" Enabled="false" />` 与 `StartupTask.RequestEnableAsync()`，默认关闭，用户主动开启后原生接入 Windows 11「设置 → 应用 → 启动」。 |
| **默认标准权限运行** | `app.manifest` 为 `asInvoker`，无需 UAC 即可直接启动使用全部原生直连、键鼠映射、硬件测试与外观功能。 |
| **隐私政策链接** | `https://github.com/AkiR1n/DualFusion/blob/main/PRIVACY.md`（零遥测、零上传）。 |

---

## 三、Partner Center 表单填写速查

- **Pricing & availability**：Free（免费）；Markets 选 All markets（或按需勾选）；Discoverability 选 Make available in Microsoft Store。
- **Properties → Category**：`Utilities & tools`（实用工具）。
- **Properties → System requirements**：
  - OS: Windows 10 version 19041.0 or higher / Windows 11 (x64)
  - Optional Hardware: Sony DualSense or DualSense Edge wireless controller (USB or Bluetooth)
- **Age ratings (IARC)**：工具类无暴力/赌博/社交/内购 → 填完问卷自动获得 **Everyone / 3+**。
- **Privacy policy URL**：`https://github.com/AkiR1n/DualFusion/blob/main/PRIVACY.md`
- **Website / Support URL**：`https://github.com/AkiR1n/DualFusion` / `https://github.com/AkiR1n/DualFusion/issues`
- **Store Listing Artwork（已生成在 `store/listing/artwork/`）**：
  - App icon (`300 × 300`): `store/listing/artwork/StoreIcon-300x300.png`
  - Box Art (`1080 × 1080`): `store/listing/artwork/BoxArt-1080x1080.png`
  - Poster Art (`720 × 1080`): `store/listing/artwork/PosterArt-720x1080.png`
  - Hero Art (`1920 × 1080`): `store/listing/artwork/HeroArt-1920x1080.png`
- **Screenshots（PC Desktop，建议 5–6 张 `1920×1080` PNG）**：
  1. 主面板双球协议切换（Direct / Xbox / DS4 / 键鼠）
  2. 长按静音键呼出快捷轮盘（含电量显示与快速动作）
  3. 硬件测试面板（摇杆圆度、回报率与双指触控板）
  4. 按键映射与陀螺仪设置页
  5. 蓝牙全功能 / 音频与驱动状态页

---

## 四、商店详情页文案（可直接复制粘贴）

### 中文（简体）`zh-CN`

- **Product Name**：`DualFusion`
- **Short description（简述）**：
  > 专为 Windows 10/11 打造的 DualSense / DualSense Edge 多协议手柄助手：烤漆双圆与弧形轨道切模式、蓝牙全功能、五扇区轮盘、硬件测试与 14MB 零 WinUI 静默托盘。
- **Description（完整介绍 — 开头含 Policy 10.2.4 透明声明）**：
  > 【可选外部驱动说明】DualFusion 开箱即支持 DualSense / DualSense Edge 原生直连音量与四声道声学触觉管理、手柄键鼠模式、游戏方案自动切换、快捷轮盘与硬件测试。如需启用虚拟 Xbox 360 / DS4 输出、隐藏实体手柄防双输入、虚拟 DS5 / 蓝牙全功能复合设备或 1000Hz USB 轮询，可在应用内「设置 → 驱动」前往官方页面自愿安装第三方微软签名驱动（ViGEmBus、HidHide、usbip-win2、HIDUSBF）。
  >
  > DualFusion 是一款原生 WinUI 3 / Fluent 2 设计的 Sony DualSense & DualSense Edge 轻量助手，兼容 Windows 10 / 11，帮你在一个精致紧凑的托盘面板中搞定 PC 端所有手柄场景：
  >
  > • 全新 Tactile Jewel 双圆与 5 档秒切：滚轮或悬停弧形轨道，在「Xbox 360 / 原生直连 / 虚拟 DS5 / 键鼠 / DualShock 4」五档间以纯 GPU 动效丝滑切换；支持有线与蓝牙分别独立记忆输出模式，插线自动切回有线方案、拔线恢复蓝牙方案。
  > • 蓝牙无线全功能（需可选驱动）：蓝牙下支持复合虚拟 DS5，无线畅享四声道声学触觉、游戏原生自适应扳机阻力、手柄扬声器 / 3.5mm 耳机与全双工无线麦克风，内置蓝牙调试与自检面板。
  > • 五扇区游戏内快捷轮盘：游戏中长按静音键呼出，右摇杆推选切模式、左摇杆调震动/音量、右侧暂停 / 隐藏手柄 / 一键保存当前游戏方案，并实时显示彩色矢量电池电量。
  > • 零 WinUI 静默托盘与极致轻量：托盘静默运行仅占约 14 MB 内存，不加载 WinUI 与显卡渲染库；首次点击托盘或呼出轮盘原地无缝接管不断连，事件驱动引擎大幅降低后台待机 CPU 占用。
  > • 深度映射与专业硬件测试：支持普通 / 组合 / 长按三层改键、混合键鼠、逐键连发（Turbo）、触控板鼠标与转盘滚轮、摇杆内外死区、扳机快速触发（Rapid Trigger）、自定义触发键陀螺仪、虚拟 DS4 双指触控板与六轴体感；点主界面左球即可测摇杆圆度、256 级扳机线性、回报率与触控板轨迹，关掉即停零后台开销。
  > • 开源纯净、零遥测：不收集任何用户数据，支持浅色 / 深色跟随系统与实底 / 亚克力外观自定义。
- **What's new in this version**：
  > • 蓝牙音频与高清触觉重构：切换索尼原生双帧 `0x39` 蓝牙音频与 4 槽异步写入，大幅改善手柄 3.5mm 耳机播放流畅度，支持主界面「音量 ▾」一键切换扬声器 / 3.5mm 耳机 / 无线麦
  > • 有线直连与 3.5mm 听力保护：有线直连新增四声道校准与触觉测试入口；实时识别手柄 3.5mm 耳机插入，支持在直连声音菜单按需开启 35% 自动限幅保护（默认提示不擅自改动系统音量）；新增有线虚拟 DS5 四声道音频桥接
  > • 引导、操控与界面升级：新增三步式轮盘实操引导（OOBE）、双键弦按（Chord）、组合快捷键与四向触控板轻扫，优化触控板防漂移与全局排版对齐、单行调试工具栏
  > • 实验性功能与底层稳定性：支持可选 Xbox One GIP 扳机震动与震动测试；全面迁移 `.NET 10` JSON 源生成，修复静默托盘接管、COM 资源释放与 64 位快捷键粘连问题
- **Search terms（最多 7 个）**：
  `DualSense`, `DualSense Edge`, `PS5 手柄`, `手柄映射`, `Xbox 模拟`, `陀螺仪`, `手柄测试`

---

### English `en-US`

- **Product Name**: `DualFusion`
- **Short description**:
  > Lightweight Windows 10/11 companion for DualSense & DualSense Edge — ceramic dual-orb 5-mode switching, 5-sector radial wheel, Bluetooth full features, hardware diagnostics, and 14 MB silent tray.
- **Description (includes transparent Policy 10.2.4 disclosure at top)**:
  > [Optional External Drivers Notice] Out of the box, DualFusion works without extra drivers for DualSense / DualSense Edge native direct audio & haptics control, keyboard/mouse emulation, per-game auto-profiles, the in-game radial menu, and the hardware test suite. For optional features—virtual Xbox 360 / DualShock 4 output, HidHide physical-controller cloaking, virtual DS5 / Bluetooth composite audio & haptics, or 1000Hz USB polling—DualFusion links to official third-party Microsoft-signed drivers (ViGEmBus, HidHide, usbip-win2, HIDUSBF) in Settings → Drivers.
  >
  > Built with WinUI 3 and Fluent 2 for Windows 10 & 11, DualFusion puts full control of your Sony DualSense and DualSense Edge into an ultra-lightweight system-tray companion:
  >
  > • Tactile Jewel Dual-Orb & 5-Mode Switching: Scroll or use the curved arc rail to switch smoothly with pure-GPU transitions across Xbox 360, Native Direct, Virtual DS5, Keyboard/Mouse, and DualShock 4. Remembers wired USB and Bluetooth modes independently with instant USB preemption.
  > • Wireless Full Features over Bluetooth (optional driver): Unlock composite virtual DS5 over Bluetooth for 4-channel acoustic haptics, native game adaptive triggers, controller speaker / 3.5mm headset audio, and full-duplex wireless microphone, complete with a built-in Bluetooth Debug panel.
  > • 5-Sector In-Game Radial Wheel: Hold the Mute button in any game to switch modes with the right stick, adjust volume/rumble with the left stick, pause/cloak/save per-game profiles, and check live color-coded battery level.
  > • Ultra-Light 14 MB Zero-WinUI Silent Tray: Starts silently in ~14 MB RAM without loading WinUI or GPU DLLs, hands off seamlessly on first click or radial summon with zero controller disconnect, and uses an event-driven core for 5×–11× lower idle CPU.
  > • Deep Mapping & On-Demand Hardware Test: 3-layer button remapping, hybrid key/mouse, per-key Turbo, touchpad mouse & rotary dial scroll, inner/outer stick deadzones, Rapid Trigger, customizable gyro activation, and virtual DS4 2-finger touchpad + 6-axis IMU. Click the left orb for stick circularity, 256-step trigger linearity, polling rate, and touchpad diagnostics with zero background overhead when closed.
  > • Open Source & Privacy-First: Zero telemetry, zero cloud sync, and full Light/Dark/Acrylic theming.
- **What's new in this version**:
  > • Rebuilt Bluetooth 3.5mm headset audio & HD haptics on Sony's 2-frame `0x39` carrier with 4-slot async writes and quick Speaker / 3.5mm Headset / Wireless Mic switching
  > • Wired Direct 4ch calibration & real-time 3.5mm headset insertion detection with opt-in 35% auto volume safety cap (in Direct audio options), plus wired Virtual DS5 4ch audio bridging
  > • Added 3-step onboarding with interactive mode wheel, 2-button chords, combo shortcuts, 4-way touchpad swipes, drift-free touchpad feel, unified UI typography alignment, and compact diagnostics
  > • Added experimental Xbox One GIP impulse triggers with in-app test, migrated JSON serialization to `.NET 10` source generation, and hardened silent-tray handoff, COM/HID lifetimes, and 64-bit shortcut release
- **Search terms (up to 7)**:
  `DualSense`, `DualSense Edge`, `PS5 Controller`, `Controller Mapper`, `Gamepad`, `Gyro`, `Controller Test`

---

## 五、微软审核备注（Certification Notes — 直接粘贴到 Submission Notes）

```text
Thank you for reviewing DualFusion!

1. Why `runFullTrust` is required:
DualFusion is a Windows 10/11 desktop companion for Sony DualSense and DualSense Edge game controllers. It uses Win32 HID APIs (HidSharp) for low-latency controller I/O, documented WASAPI (`IAudioEndpointVolume`) to manage DualSense speaker/headset audio levels and 3.5mm headset volume safety, Win32 global hotkeys and foreground window path checks for per-game auto-profiles, and a system tray icon with floating overlay windows. It launches and runs at standard user privilege (`asInvoker`) for all core features (Native Direct, Keyboard/Mouse mapping, Profiles, Radial Wheel, Hardware Test, and Xbox 360 / DS4 emulation when ViGEmBus is installed).

2. Optional third-party driver dependencies & elevation disclosure (Policy 10.2.4):
- No kernel-mode drivers (.sys) or certificate installers are bundled inside this MSIX package.
- Core features (Native Direct audio/haptics control & opt-in 3.5mm headset volume safety cap defaulting OFF until enabled in Direct audio options, Keyboard/Mouse mapping, Profiles, Radial Overlay, Appearance, and Hardware Test UI) work completely standalone at standard privilege with no third-party drivers.
- Optional external drivers (linked via external browser URLs in Settings -> Drivers and transparently disclosed at the top of both English and Chinese Store descriptions):
  * ViGEmBus (optional, standard privilege): virtual Xbox 360 & DualShock 4 emulation.
  * HidHide (optional, standard privilege): hides physical controller in virtual modes to prevent double input.
  * usbip-win2 (optional, requires user to manually launch DualFusion as Administrator): powers Wired Virtual DS5, Bluetooth Composite DS5 (wireless audio/haptics/triggers), and Experimental Xbox One GIP impulse triggers.
  * HIDUSBF (optional, read-only status inspection in Store build; uses Microsoft attestation signing per upstream notice): 1000Hz USB polling on standard DualSense.

3. How to test without a physical DualSense controller:
- Launch DualFusion from the Start menu; the compact tray flyout opens cleanly in "Waiting for controller" state (no crash, no UAC prompt, no driver prerequisite popup).
- Click the bottom toolbar buttons to open Profiles, Settings (General / Appearance / Drivers / Debug / About), Hardware Test, and the Radial Menu preview.
- All navigation, theming (Light / Dark / Acrylic), language switching (zh-CN / en-US), and StartupTask toggle work without hardware attached.

4. Updates & Privacy:
- All self-update downloaders are disabled in this Store package; updates are managed exclusively by Microsoft Store.
- Privacy Policy: https://github.com/AkiR1n/DualFusion/blob/main/PRIVACY.md (zero telemetry, zero cloud uploads).
```
