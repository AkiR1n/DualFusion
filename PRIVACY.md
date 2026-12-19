# Privacy Policy · 隐私政策

**Effective Date / 生效日期**: 2026-12-19  
**Application / 应用名称**: DualFusion  
**Repository / 项目主页**: https://github.com/AkiR1n/DualFusion  
**Contact / 联系方式**: https://github.com/AkiR1n/DualFusion/issues

---

## English

DualFusion is an open-source, fully local Windows desktop utility for Sony DualSense and DualSense Edge controllers. **DualFusion does not collect, store, transmit, sell, or share any personal data.**

### 1. Data Collection & Telemetry
- **Zero telemetry and analytics**: DualFusion does not include analytics SDKs, crash reporters, advertising networks, or tracking identifiers.
- **No account or cloud sync**: All controller profiles, appearance settings, key mappings, and preferences are stored strictly on your local computer under `%LocalAppData%\DualFusion` (or the app's local MSIX container storage).

### 2. Local Hardware, Audio, and Foreground Window Access
To provide its core controller-companion features, DualFusion accesses the following system resources **strictly locally in memory**:
- **HID / Bluetooth / USB Controllers**: Reads controller input reports (buttons, sticks, triggers, touchpad, gyroscope, battery level) and writes haptics/LED/trigger commands solely to your connected controller.
- **Audio & Microphone (WASAPI / Bluetooth Audio)**: Adjusts DualSense 4-channel speaker/headset volume and, when Bluetooth wireless microphone is active, bridges the controller's local audio stream directly to Windows' local audio subsystem. Audio is **never recorded, saved to disk, or transmitted over any network**.
- **Foreground Application Detection**: When "Auto-switch game profiles" is enabled, DualFusion checks the executable path of the active foreground window locally to match user-configured game profiles. This list never leaves your PC.

### 3. Network Access
- **Microsoft Store Edition**: Makes no background network connections. External web pages (such as GitHub documentation or official third-party signed driver download pages) are opened only when you explicitly click a link.
- **GitHub Standalone Edition**: Only contacts GitHub Releases (or a user-selected HTTPS mirror) when checking for or downloading app updates.

### 4. Diagnostic Exports
If you manually choose **Export Debug Bundle** in Settings → Debug, a ZIP archive is saved to the local folder you pick. Common usernames, paths, and device identifiers are redacted by default. Nothing is uploaded automatically.

### 5. Changes to This Policy
Updates to this Privacy Policy will be published in this file on the DualFusion repository.

---

## 中文

DualFusion 是一款开源、完全本地运行的 Windows DualSense / DualSense Edge 手柄助手。**DualFusion 不收集、不上传、不出售也不共享任何个人数据。**

### 1. 数据收集与遥测
- **零遥测、零统计**：应用不包含任何埋点、统计 SDK、崩溃上报或广告追踪代码。
- **无账号、无云端同步**：所有游戏方案、按键映射、外观配置与本地日志均仅保存在您的本机 `%LocalAppData%\DualFusion`（或 MSIX 本地应用容器目录）中。

### 2. 本机硬件、音频与前台窗口读取
为实现手柄核心功能，DualFusion 仅在**本机内存中**访问以下系统资源：
- **HID / 蓝牙 / USB 手柄**：仅用于读取手柄输入（按键、摇杆、扳机、触控板、陀螺仪、电量）并向手柄发送触觉、灯光与扳机反馈。
- **音频与麦克风（WASAPI / 蓝牙音频）**：仅用于调节 DualSense 扬声器 / 3.5mm 耳机音量及本地桥接手柄麦克风到 Windows 音频子系统。**绝不录音、绝不落盘、绝不上传网络**。
- **前台应用识别**：开启「按游戏自动切方案」时，仅在本机比对当前前台窗口的程序路径以匹配您配置的方案，绝不上传。

### 3. 网络访问
- **Microsoft Store 版**：不发起任何后台网络请求；仅在您主动点击外部链接（如项目主页、隐私政策或第三方微软签名驱动官方页面）时由系统浏览器打开。
- **GitHub 独立安装版**：仅在您检查或下载应用更新时访问 GitHub Releases（或您自行配置的 HTTPS 镜像）。

### 4. 调试包导出
仅当您在「设置 → 调试」手动点击导出调试包时，应用才会在您指定的本机目录生成 ZIP 文件，且默认自动脱敏用户名、路径与设备标识，绝不会自动上传。

### 5. 政策更新
本隐私政策如有更新，将直接发布在 DualFusion 仓库的本文件中。
