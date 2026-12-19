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
| **Policy 10.2.2（禁止外部自更新）** | `StorePackage=true` 编译定义 `DUALFUSION_STORE`，彻底关闭 GitHub 检查/下载更新，关于页展示「由 Microsoft Store 自动更新」与隐私政策链接。 |
| **Policy 10.2.4（内核驱动与依赖）** | 构建脚本强制校验 MSIX 内 **零 `.sys` 文件**（排除 `hidusbf.sys`），禁用 `--install-sony`（避免写入本机根证书）与 `--install-usbip`；「设置 → 驱动」提供微软签名可选驱动（ViGEmBus / HidHide / USB-IP / HIDUSBF）官方外链引导，并在商店简介开头透明披露。 |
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
  > 专为 Windows 11 打造的 DualSense / DualSense Edge 多协议手柄助手：托盘双球无缝切模式、长按快捷轮盘、摇杆/陀螺仪/键鼠映射、音频管理与专业硬件测试。
- **Description（完整介绍 — 开头含 Policy 10.2.4 透明声明）**：
  > 【可选外部驱动说明】DualFusion 开箱即支持 DualSense / DualSense Edge 原生直连音量与四声道声学触觉管理、手柄键鼠模式、游戏方案自动切换、快捷轮盘与硬件测试。如需启用虚拟 Xbox 360 / DS4 输出、隐藏实体手柄防双输入、蓝牙全功能复合设备或 1000Hz USB 轮询，可在应用内「设置 → 驱动」前往官方页面自愿安装第三方微软签名驱动（ViGEmBus、HidHide、usbip-win2、HIDUSBF）。
  >
  > DualFusion 是一款原生 WinUI 3 / Fluent 2 设计的 Sony DualSense & DualSense Edge 轻量助手，帮你在一个紧凑优雅的托盘面板中搞定 PC 端所有手柄场景：
  >
  > • 双球视觉与秒级协议切换：滚动或点击右侧协议球，在「原生直连 / Xbox 360 / DualShock 4 / 键鼠模式」之间平滑切换，暂停时双球自动分离变色，状态一目了然。
  > • 长按快捷轮盘浮窗：游戏中长按静音键即可呼出居中浮窗，右摇杆切换输出模式、左摇杆调节音量或震动、右侧快速暂停 / 隐藏手柄 / 保存当前游戏方案，并实时显示彩色电池电量。
  > • 原生直连音频与麦克风控制：一键跟随系统音量或独立调节 DualSense 扬声器与 3.5mm 耳机，单击静音键联动控制麦克风与指示灯。
  > • 灵活键鼠与手柄映射：支持单键重映射、组合层、长按、连发（Turbo）、触控板鼠标、左摇杆/触控板转盘滚轮、摇杆内外死区、扳机快速触发（Rapid Trigger）以及自定义按键/触控板激活的陀螺仪体感。
  > • 专业硬件测试面板：实时检测摇杆圆度与死区推荐、256 级扳机线性、实测回报率与抖动、设备自适应按键矩阵、双指触控板轨迹与 6 轴陀螺仪校准；收起后零后台采样开销。
  > • 开源纯净、零遥测：不收集任何用户数据，支持浅色 / 深色跟随系统与实底 / 亚克力外观自定义。
- **What's new in this version**：
  > • 首次登陆 Microsoft Store（基于 DualFusion 0.3.1）
  > • 长按快捷轮盘新增彩色矢量电池图标与百分比显示，并与 R1 改键上下对称居中对齐
  > • 原生接入 Windows 11 StartupTask 开机自启动与 Microsoft Store 自动更新
- **Search terms（最多 7 个）**：
  `DualSense`, `DualSense Edge`, `PS5 手柄`, `手柄映射`, `Xbox 模拟`, `陀螺仪`, `手柄测试`

---

### English `en-US`

- **Product Name**: `DualFusion`
- **Short description**:
  > Native Windows 11 companion for DualSense & DualSense Edge controllers — dual-orb protocol switching, in-game radial menu, gyro & keyboard/mouse mapping, audio control, and hardware diagnostics.
- **Description (includes transparent Policy 10.2.4 disclosure at top)**:
  > [Optional External Drivers Notice] Out of the box, DualFusion works without extra drivers for DualSense / DualSense Edge native direct audio & haptics control, keyboard/mouse emulation, per-game auto-profiles, the in-game radial menu, and the hardware test suite. For optional features—virtual Xbox 360 / DualShock 4 output, HidHide physical-controller cloaking, Bluetooth composite audio/haptics, or 1000Hz USB polling—DualFusion links to official third-party Microsoft-signed drivers (ViGEmBus, HidHide, usbip-win2, HIDUSBF) in Settings → Drivers.
  >
  > Built with WinUI 3 and Fluent 2 for Windows 11, DualFusion puts full control of your Sony DualSense and DualSense Edge into a compact, responsive system-tray companion:
  >
  > • Dual-Orb Protocol Switching: Hover, scroll, or click to switch seamlessly between Native Direct, Xbox 360, DualShock 4, and Keyboard/Mouse modes with tactile visual feedback.
  > • In-Game Radial Overlay: Hold the Mute button in any game to switch modes with the right stick, adjust volume/rumble with the left stick, pause/cloak/save per-game profiles, and check live color-coded battery level.
  > • Native DualSense Audio & Mic Control: Follow system volume or fine-tune controller speaker and 3.5mm headset levels independently, with instant Mute LED sync.
  > • Deep Mapping, Gyro & Keyboard/Mouse: Full button remapping, shift layers, long-press actions, per-key Turbo, touchpad mouse, rotary scroll dial, inner/outer stick deadzones, trigger Rapid Trigger, and customizable gyro activation (any button or touchpad touch zone).
  > • On-Demand Hardware Test: Real-time stick circularity & deadzone recommendation, 256-step trigger linearity, polling rate & jitter diagnostics, device-aware button matrix, dual-finger touchpad visualizer, and 6-axis gyro calibration—with zero background polling overhead when closed.
  > • Open Source & Privacy-First: Zero telemetry, zero cloud sync, and full Light/Dark/Acrylic theming.
- **What's new in this version**:
  > • Initial Microsoft Store release (DualFusion 0.3.1)
  > • Color-coded vector battery indicator on the in-game Radial Overlay with symmetric centerline layout
  > • Native Windows 11 StartupTask login support and Microsoft Store automatic updates
- **Search terms (up to 7)**:
  `DualSense`, `DualSense Edge`, `PS5 Controller`, `Controller Mapper`, `Gamepad`, `Gyro`, `Controller Test`

---

## 五、微软审核备注（Certification Notes — 直接粘贴到 Submission Notes）

```text
Thank you for reviewing DualFusion!

1. Why `runFullTrust` is required:
DualFusion is a Windows 11 desktop companion for Sony DualSense and DualSense Edge game controllers. It uses Win32 HID APIs (HidSharp) for low-latency controller I/O, WASAPI (NAudio) to manage DualSense speaker/headset audio levels, Win32 global hotkeys and foreground window title/path checks for per-game auto-profiles, and a system tray icon with floating overlay windows. It runs at standard user privilege (`asInvoker`) and does not require elevation to launch or operate.

2. Optional third-party driver dependencies (Policy 10.2.4 disclosure):
- No kernel-mode drivers (.sys) or certificate installers are bundled inside this MSIX package.
- Core features (Native Direct audio/haptics control, Keyboard/Mouse mapping, Profiles, Radial Overlay, Appearance, and Hardware Test UI) work completely standalone with no third-party drivers.
- Optional features (virtual Xbox 360 / DS4 controller output via ViGEmBus, physical controller cloaking via HidHide, Bluetooth composite audio/haptics via usbip-win2, and 1000Hz USB polling inspection via HIDUSBF) rely on external, official Microsoft-signed / WHCP-signed drivers that users may optionally download from their official project pages linked in Settings -> Drivers. This is transparently disclosed at the top of both the English and Chinese Store descriptions.

3. How to test without a physical DualSense controller:
- Launch DualFusion from the Start menu; the compact tray flyout opens cleanly in "Waiting for controller" state (no crash, no UAC prompt, no driver prerequisite popup).
- Click the bottom toolbar buttons to open Profiles, Settings (General / Appearance / Drivers / Debug / About), Hardware Test, and the Radial Menu preview.
- All navigation, theming (Light / Dark / Acrylic), language switching (zh-CN / en-US), and StartupTask toggle work without hardware attached.

4. Updates & Privacy:
- All self-update downloaders are disabled in this Store package; updates are managed exclusively by Microsoft Store.
- Privacy Policy: https://github.com/AkiR1n/DualFusion/blob/main/PRIVACY.md (zero telemetry, zero cloud uploads).
```
