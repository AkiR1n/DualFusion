# 更新日志 · Changelog

## 0.2.3

调整开箱默认外观为「跟随系统 + 实底」，首次安装界面更清爽稳重。

### 改动
- **默认明暗模式改为「跟随系统」**：新安装或点击外观页「恢复默认」时自动同步 Windows 系统浅色 / 深色主题。
- **默认窗口材质改为「实底」**：默认使用高对比度的实底表面（仍可在「设置 → 外观 → 玻璃透度」随时切回高透或极透亚克力）。

### English
Default appearance update **DualFusion 0.2.3**:
- **Follow system theme by default**: fresh installs and Appearance Reset now default to `Follow system` (`Appearance.FollowSystem = true`).
- **Solid surface by default**: default `Acrylic level` is now `Solid` (`GlassLevel.Solid`) for crisp readability out of the box, with `High` and `Ultra` acrylic still selectable in `Settings → Appearance`.

## 0.2.2

大幅增强内置自更新与 GitHub 镜像加速体验，并将按键映射、键鼠映射与高级手感统一升级为标准 WinUI 3 Fluent 2 扁平界面。

### 新特性
- **自更新内置 GitHub 镜像加速与自定义源**：
  - 默认启用 **`https://gh-proxy.org/`**（失败自动切换备用镜像 `https://hk.gh-proxy.org/` 并回退 GitHub 官方直连），国内网络下可秒级检查更新并稳定下载安装包。
  - 在「设置 → 关于 → GitHub 镜像」支持切换 `默认镜像 / 直连 GitHub / 自定义`，支持任意 HTTPS 前缀或 `{url}` 模板，全链路强制校验官方 SHA-256 哈希，安全防篡改。
- **自更新全面加固**：移除 15 秒总超时切流，新增实时下载进度显示（MB / 百分比）与「取消」按钮、单块 45 秒断流自动重试、清晰 HTTP / 安装器退出码提示；同步修复 NSIS 安装器对非标准目录误报退出码 80 的问题。
- **全新四扇区快捷轮盘图标**：主界面底栏与「设置 → 通用」的快捷轮盘图标替换为定制 16×16 Fluent 线宽四扇区圆形轮盘矢量图标。

### 界面与交互优化
- **按键映射 & 键鼠映射统一标准 WinUI 3 风格**：
  - 映射层级（普通映射 / 组合层 / 长按）改用原生 `SelectorBar` + 4px 圆角筛选按钮，去掉大胶囊风格；`PS / Guide 键` 与 `触控板按压` 收入单层扁平卡片；DualSense Edge 扩展键去掉厚重 `Expander` 外框，改为扁平可折叠分组。
  - 全局隐去 `iPod` 字样，统一为「转盘滚轮 / Rotary Dial」。
- **高级手感去「框套框」与主界面去重**：
  - 移除高级手感中与主面板重复的震动/音量滑块，全部改为与设置一致的单层扁平卡片并精简文案；修复四个震动/扬声器测试按钮底部文字裁切；主面板「触控板鼠标」由重复跳转按钮改为直接一键开关 `ToggleSwitch`。

### English
Mirror-accelerated auto-updater & unified WinUI 3 Fluent 2 polish **DualFusion 0.2.2**:
- **Built-in GitHub Mirror acceleration & custom mirror support**: defaults to `gh-proxy.org` with automatic failover to `hk.gh-proxy.org` and direct GitHub (`Settings → About → GitHub mirror` supports `Default`, `Direct`, or `Custom` HTTPS prefix / `{url}` template), while strictly verifying official SHA-256 checksums on every download.
- **Hardened auto-updater**: removed the 15s download timeout cap, added live MB/% download progress with a Cancel button, 45s read-stall recovery, clear HTTP & installer exit-code diagnostics, and fixed NSIS exit code 80 when upgrading over non-standard installs.
- **Custom 4-sector Radial Wheel vector icon** in the main flyout footer and `Settings → General`.
- **Unified WinUI 3 Fluent 2 UI across Mapping, Keyboard & Feel**: replaced capsule layer pills with a native `SelectorBar`, flattened DualSense Edge extra keys and Feel sections (zero nested boxes), fixed bottom text clipping on motor/speaker test buttons, replaced the duplicate main-flyout touchpad shortcut with a direct `ToggleSwitch`, and renamed all `iPod` dial labels to `Rotary Dial`.

## 0.2.1

新增全量中英双语界面（即时切换），修复设置页下拉菜单透底透明问题，并大幅提速设置/配置独立面板的首次打开响应。

### 新特性
- **全量中英双语（i18n）与即时切换**：
  - 在「设置 → 通用」新增 **界面语言 / Language**（`跟随系统` / `简体中文` / `English`），覆盖主面板、快捷轮盘、状态 HUD、设置五分页、键位/摇杆/手感/方案弹窗、托盘菜单与核心状态提示。
  - 切换语言无需重启，全窗口与托盘菜单即时刷新，并保持 `profiles.json` 向后兼容及中英文全设置页严格零滚动。

### 修复与优化
- **修复下拉菜单拉开透底透明**：在主题字典覆写 `ComboBox` / `MenuFlyout` / `Flyout` / `ToolTip` 的应用内亚克力弹窗资源为实色 Fluent 2 面板底色，并在 `PageComboBox` 展开时动态同步深浅主题背景与描边，在透明亚克力窗口上清晰不透底。
- **独立面板首次打开提速**：
  - 启动 320ms 后静默屏外预热配套窗口、亚克力合成器与常用控件模板（不激活、不进任务栏），消除首次点击设置/映射的冷启动卡顿。
  - `ShowRoute` 改为在窗口显现前同步构建首屏内容，消除首帧空白闪现。
  - 启动时后台线程预缓存系统字体、驱动/运行库状态快照与已绑定游戏 `.exe` 图标，并将按键映射页 50+ 次 `XamlReader.Load` 替换为直接 `Geometry` 转换。

### English
Bilingual localization & UI responsiveness update **DualFusion 0.2.1**:
- **Full Chinese / English (i18n) with instant live switching**: choose `Follow system`, `简体中文`, or `English` in `Settings → General` to switch the primary flyout, radial overlay, status HUD, all settings tabs, companion editors, tray menu, and engine status labels immediately without restarting, while preserving zero-scroll layouts in both languages.
- **Opaque Fluent 2 dropdown popups**: replaced WinUI 3's in-app acrylic popup backgrounds (`ComboBox`, `MenuFlyout`, `Flyout`, `ToolTip`) with solid Dark/Light Fluent 2 surfaces so dropdowns stay crisp over `DesktopAcrylicController`.
- **Faster first-open for Settings & Companion panels**: silently pre-warms the companion window and templates off-screen 320 ms after startup, pre-builds content before first `Show()`, caches system fonts / driver status / bound game icons off the UI thread, and replaces per-tile `XamlReader.Load` calls with direct `Geometry` conversion.

## 0.2.0

完整「键鼠模式」与 iPod Click Wheel 环绕滚动上线，同时彻底解决 Windows 11 后台 `GameInputSvc` 导致的键盘模式断连超时。

### 新特性
- **键盘模式全面进化为「桌面键鼠闭环」**：
  - **左右摇杆独立映射**：各支持 `关闭 / WASD / 方向键 / 鼠标移动 / 上下滚轮 / iPod 转盘滚轮`，搭配 `20%–250%` 速度滑块与平方精度曲线（微推精准点按钮、推满顺滑跨屏）。
  - **按键可绑鼠标键**：键帽选择器顶部新增 `左键 / 右键 / 中键`，直走批量 `SendInput` 的 `MouseOutput`，与触控板鼠标按位合并且在开轮盘/暂停/切出/断连时可靠松键防粘连。
  - **一键「桌面键鼠预设」**：主界面键盘卡片和「键鼠映射配置」页均支持一键填入（左摇杆 iPod 转盘滚轮 · 右摇杆鼠标 · `×/R2` 左键 · `○/L2` 右键 · `R3` 中键 · `□` 空格 · `△` Esc · `L1` 退格 · `R1` Enter · 十字键方向键 · 触控板鼠标开启）与一键清空。
- **iPod Click Wheel 环绕滚动（摇杆 + 触控板双支持）**：
  - **摇杆 iPod 转盘**：外圈滞回门限（`≥0.48` 进入、`<0.38` 退出，中心零抖动），跨 `±π` 最短弧连续无跳变，顺时针下滚 / 逆时针上滚，带角速度自适应加速。
  - **触控板 iPod 转盘**：支持 `关闭 / 整块触控板 / 左侧区域 / 右侧区域`，按 DualSense `52×23mm` 物理长宽比校准圆形手势 + 落指锁区（选左/右分区时另一侧仍保持完整触控板光标与点击，互不干扰），虚拟手柄与键盘模式均可用。

### 修复
- **修复关闭主界面后键鼠模式 `Operation timed out (450 ms)` 失效**：Windows 11 `GameInputSvc` 在窗口失焦后会暂停后台 `HidStream.Read` 投递；现为 `KeyboardSession` 与未开 HidHide 的虚拟 `Session` 补齐 `HidStream ↔ Raw Input (RIDEV_INPUTSINK)` 双向无缝兜底，关闭主界面全程零超时、零断连。
- **修复静默托盘/开机自启时未立即生效已保存默认方案**：启动流程补齐 `Apply(true)`，后台静默启动后直接应用上次保存的全局方案，无需先切前景窗口。

### English
Desktop Mouse & Keyboard + iPod Click Wheel release **DualFusion 0.2.0**:
- **Complete Keyboard + Mouse mode**: independent Left/Right stick modes (`Off`, `WASD`, `Arrows`, `Mouse Move`, `Mouse Scroll`, `iPod Rotary Dial`), mouse speed slider (`20%–250%`) with quadratic precision curve, `LMB / RMB / MMB` bindings in the key picker, and a **1-click Desktop Mouse & Keyboard preset** on both the main flyout and the mapping editor.
- **iPod Click Wheel rotary scrolling (Stick & Touchpad)**: outer-rim hysteresis + `±π`-safe velocity-adaptive rotary scroll on either thumbstick, plus zone-latched Touchpad iPod Dial (`Off / Full / Left Zone / Right Zone`) calibrated to DualSense's physical `52×23mm` aspect ratio so the opposite side remains a full precision trackpad.
- **Fixed `Operation timed out (450 ms)` when closing the main window**: added seamless bidirectional `HidStream ↔ Raw Input (RIDEV_INPUTSINK)` failover in `KeyboardSession` and uncloaked virtual `Session` to bypass Windows 11 `GameInputSvc` background HID read suspension; also ensured silent `--tray` / login launches immediately apply the saved default profile.

## 0.1.3

调整开箱默认体验与面板动画选项。

### 改动
- **轮盘默认呼出改为「长按静音键」**：新安装默认使用长按 DualSense 静音键呼出快捷轮盘（短按仍为静音切换），并与 PS 键彻底分离。
- **Xbox 模式默认开启 PS 键打开 Game Bar**：新建方案及默认配置的 `PS / Guide 键` 行为调整为「自动打开 Game Bar（`Auto`）」，切换到 Xbox 360 模式开箱即用。
- **面板打开融合动画改为每次打开显示 + 开关控制**：每次展开托盘主面板均播放双环融合开启动画，并在「设置 → 外观」新增「面板打开动画」开关可按需关闭。

### English
Default experience & animation toggle update **DualFusion 0.1.3**:
- **Default Radial Overlay trigger**: changed default from `PS + Options` to **Hold Mute button (`MuteHold`)** so PS stays clean.
- **Xbox mode PS → Game Bar on by default**: `Profile.Guide` now defaults to `GuideMethod.Auto` for Xbox 360 profiles.
- **Panel Fusion Intro every open + toggle**: plays the Dual-Ring Fusion intro whenever the primary tray flyout opens, controlled by a new toggle in `Settings → Appearance`.

## 0.1.2

修复主界面拖动卡死/假死问题，新增双浮窗位置设置，并全面升级触控板鼠标交互体验。

### 新特性与修复
- **修复主界面拖动卡死 / 假死**：彻底移除在 WinUI 3 `PointerPressed` 事件内同步调用 `SendMessage(WM_NCLBUTTONDOWN, HTCAPTION)` 引发的嵌套模态消息循环重入死锁，改用纯非阻塞 `CapturePointer` + 物理屏幕坐标差值 `AppWindow.Move` 拖拽，拖拽过程中配套窗口平滑跟随、无跨屏 DPI 漂移且不会误触发自动收起。
- **新增浮窗位置设置（状态浮窗 & 快捷轮盘）**：在「设置 → 外观」新增「浮窗位置」配置项，支持 7 个锚点（屏幕中央 / 左上 / 顶部居中 / 右上 / 左下 / 底部居中 / 右下），独立配置**状态切换提示浮窗**与**快捷轮盘**位置，修改即刻生效并触发实时位置预览；全部 5 个设置页继续保持严格零滚动。
- **完善触控板鼠标操作逻辑**：
  - **指针灵敏度与亚像素平滑**：新增 `20%–250%` 灵敏度调节与亚像素累积，适配 1080p–4K 显示器；物理按压瞬间自动过滤 45ms 微小电容抖动防偏针。
  - **物理按压左/右键拖拽**：按压触控板左侧/中部锁存鼠标左键支持跨板拖拽与框选；按压右侧区域或双指按压为鼠标右键，并自动拦截默认 Xbox `Back` / 触板按键防双触发。
  - **轻触点击与双指滚轮**：支持单指轻触左键、双指轻触右键，以及双指垂直/水平平滑滚轮（不移动光标、带主轴防偏）；新增 `MouseOutput` 批量 `SendInput` 发送器，确保打开轮盘/暂停/断连时可靠释放鼠标按键不粘连。
  - **支持键盘模式**：触控板鼠标现同时在虚拟手柄模式（Xbox/DS4/DS5）与键盘模式下生效。

### English
UX & stability release **DualFusion 0.1.2**:
- **Fixed main flyout drag freeze / hang**: eliminated the WinUI 3 XAML re-entrancy deadlock caused by synchronous `SendMessage(WM_NCLBUTTONDOWN, HTCAPTION)` inside `PointerPressed`, replacing it with a non-blocking pointer-capture + physical screen-coordinate `AppWindow.Move` loop with live companion follow and zero multi-DPI drift.
- **Added Overlay Position Settings**: independently configure screen anchors (`Center`, `TopLeft`, `TopCenter`, `TopRight`, `BottomLeft`, `BottomCenter`, `BottomRight`) for both the Status HUD and the Radial Overlay in `Settings → Appearance` with instant live preview while keeping all 5 settings tabs zero-scroll.
- **Upgraded DualSense Touchpad Mouse**: added sensitivity scaling (`20%–250%`) with sub-pixel accumulation, 45ms press micro-jitter stabilization, physical left/center click-and-drag and right-zone / two-finger right-click (suppressing accidental gamepad Back leaks), optional 1-finger/2-finger tap-to-click, smooth two-finger vertical/horizontal scrolling, stuck-button-safe batched `SendInput` (`MouseOutput`), and full Keyboard-mode support.

## 0.1.1

重点修复全新机器/标准权限首次冷启动叠加层呼出失效、蓝牙直连与无线抖动问题，以及手柄麦克风开关延迟。

### 修复与优化
- **修复全新安装 / 冷启动首次用手柄呼出轮盘与底部提示胶囊失效**：将 `RadialOverlay`（手柄模式）与 `OverlayHud` 从原生 `ShowWindow` 改为 WinUI 3 原生无焦点 `AppWindow.Show(false)` + 顶层无激活置顶，确保未曾点开托盘菜单时首次冷启动即刻挂载 XAML 与亚克力材质，同时不抢游戏焦点。
- **直连模式标准权限 / UIPI 只读共享兜底**：新增 `PassiveHidReader`（纯 `GENERIC_READ` + `FILE_SHARE_READ|WRITE`，不发特征报告、不干扰原生游戏），当全新安装默认标准权限运行且 `WM_INPUT` 被管理员前台窗口（UIPI）拦截静默时自动接管监听组合键与状态；同时补齐 `Raw Input` 设备过滤诊断日志。
- **手柄麦克风开关与指示灯提速 180×～1500×**：
  - 绕过 NAudio `MMDevice.FriendlyName` 每次枚举全量 COM 属性存储的高耗时（多虚拟声卡环境下单次达 6 秒以上），改为直读 `HKLM\MMDevices` 属性键并按端点 ID 缓存，`AudioGuard.Inspect()` 从 ~6.7s 降至 **~37ms**。
  - 新增单跳 `AudioGuard.ToggleMicMuteFast()` 与零枚举直写 `Reports.TryWriteMicLed()`，实体静音键与 UI 开关端到端延迟降至 **4–11ms**（指示灯同步 ~1ms）。
- **蓝牙 DualSense 全链路完善**：
  - 修复蓝牙简化报告 `0x01` 下 `Frame.Parse` 将 6-bit 滚动计数器误读为静音键与 Edge 背键（250Hz 乱触发）的 Bug。
  - 蓝牙模式下自动跳过 USB 音频/麦克风检测与无意义报错，抑制无线微抖动导致的 Xbox 模式误松键，限制蓝牙反馈发送节奏至 60Hz，延长 HidHide 节点重载后的蓝牙重连等待窗口，并修正直连日志/报告中的 USB/蓝牙连接方式显示。
- **界面提示收敛**：主界面中间提示条收敛至底栏左侧小徽章 + 点击浮层（零窗口高度抖动），去除双圆悬浮提示气泡并精简按钮提示文案；优化 HidHide 接管句柄释放时序，避免重置 HID 节点时出现瞬时拒绝访问。

### English
Bug-fix and responsiveness release **DualFusion 0.1.1**:
- **Fixed cold-start Radial Overlay & HUD rendering**: switched gamepad-invoked `RadialOverlay` and `OverlayHud` from raw Win32 `ShowWindow` to WinUI 3's non-activating `AppWindow.Show(false)`, ensuring the XAML Island & acrylic backdrop initialize immediately on fresh installs before ever clicking the tray button.
- **Direct-mode UIPI / standard-user fallback**: added a passive read-only `PassiveHidReader` (`GENERIC_READ`, `FILE_SHARE_READ|WRITE`, zero feature writes) that automatically engages when `WM_INPUT` goes silent (e.g., standard-user DualFusion behind an elevated game/app under Windows UIPI), plus rate-limited Raw Input rejection diagnostics.
- **180×–1500× faster DualSense mic mute & orange LED**: bypassed NAudio's slow COM `IPropertyStore` `FriendlyName` reads via cached `HKLM\MMDevices` lookup (`Inspect` 6.7s → ~37ms), added single-hop `ToggleMicMuteFast()` and zero-enumeration USB HID LED writes (4–11ms end-to-end).
- **Bluetooth DualSense hardening**: fixed BT simple `0x01` 6-bit rolling counter leaking into Mute/Edge bits, suppressed false USB audio warnings/polling on BT, prevented wireless micro-jitter from zeroing held Xbox buttons, paced BT feedback to 60Hz, extended BT HidHide cycle re-acquire window, and fixed Direct-mode link reporting.
- **Quieter flyout & HidHide polish**: moved inline notices into a zero-shift footer badge + flyout, removed dual-orb hover tooltips, and released the HidHide control handle before HID devnode cycling.

## 0.1.0

**DualFusion** 独立首个正式版本发布。

### 新特性与界面重构
- **全新品牌与无箭头双圆 Logo**：启用独立品牌名称 **DualFusion**，同步更新无箭头双圆 Logo 与 14 枚 MD3E 扁平托盘图标。
- **高透亚克力托盘主控**：取消厚重完整工作台，以托盘弹出窗口为主控；去除强制偏蓝底色，全面联动 Windows 主题色与系统明暗模式。
- **MD3E 扁平双圆与全新动效**：
  - 替换为无高光的 MD3E 扁平低饱和色板，滚轮切模式升级为 **170ms Win11 Fluent 快速扫色 + 轻回弹微缩放**，消除末帧闪烁。
  - 新增**初次/手动启动融合动画**（双环汇聚重合变蓝再展开）与**暂停拉开动画**（暂停时双球变灰并沿对角线拉开）。
  - 输入圆外侧集成弧形电量条与百分比，USB 频率栏直接融合标准 DualSense 的 **1000Hz 一键超频**（免关内存完整性，HIDUSBF NoPatch）。
- **快捷轮盘重构**：左侧采用原生 WinUI 垂直滑块（左摇杆调节），中央采用无文字 MD3E 融合圆盘（右摇杆选模式，直连以 `◎` 区分 DS4 `○`），右侧为顶部 `R1 改键` + 大号矢量 PlayStation 菱形键簇（`△ 暂停 / □ 隐藏 / ○ 退出 / × 存方案`）。
- **Win11 扁平 5 页无滚动设置**：重组为 **通用 / 外观 / 驱动 / 调试 / 关于** 5 页，去除嵌套框与折叠面板，全部页面严格零滚动；操作日志收敛至「调试」页。

### 底层修复与性能优化
- **修复模拟模式下 Steam 仍收到原始 DualSense 信号**：启用 HidHide 隐藏后自动重置对应 HID 设备节点切断已存在的旧句柄，切回直连时自动释放恢复，并检测提示 Steam 白名单冲突。
- **修复 Xbox 360 模式按 PS 键呼出 Game Bar 断连**：Game Bar 接管输入期间不再误判 HID 读取超时为拔出，保持虚拟手柄与状态稳定。
- **消除高频界面卡顿**：将 `GameBar.IsInputRedirected` WinRT RPC、前台进程扫描与 `Process.GetProcessesByName` 移至后台非阻塞线程，主界面刷新增加脏值门控与画刷复用。

### English
Initial standalone public release of **DualFusion 0.1.0**:
- Rebranded to **DualFusion** with a clean arrow-less logo and 14 flat MD3E tray icons.
- Frameless Win11 acrylic tray-first flyout harmonized with Windows system accent colors (no forced blue wash).
- Flat MD3E orb palette, crisp 170ms Win11 Fluent directional sweep + tactile micro-spring mode switching (zero flash), launch fusion intro, and pause separation motion.
- Redesigned non-activating Radial Overlay with native WinUI vertical Slider, icon-only MD3E mode wheel, and large PlayStation diamond action cluster.
- 5 zero-scroll, flat Win11 Settings tabs (`General`, `Appearance`, `Drivers`, `Debug` with embedded operation log, `About`).
- Integrated HVCI-safe USB 1000Hz overclocking (Microsoft-signed HIDUSBF NoPatch) directly in the USB rate telemetry strip.
- Fixed Steam receiving raw DualSense input under emulation via targeted HID devnode cycling on HidHide cloak/uncloak, fixed Xbox 360 disconnects when opening Game Bar, and eliminated UI-thread hangs.
