# 更新日志 · Changelog

## 0.5.0

围绕 **无线音频/触觉稳定性、有线全功能体验、界面排版统一与底层架构现代化** 的里程碑版本：全面重构蓝牙 3.5mm 耳机音频发包与高清触觉状态机，补齐有线虚拟 DS5 四声道音频桥接与实验性 Xbox One 原生扳机震动（GIP），上线三步式轮盘引导、双键弦按与便携版，并完成 `.NET 10` JSON 源生成迁移与静默托盘无损接管修复。

### 音频、触觉与协议大升级
- **蓝牙 3.5mm 耳机音频与高清声学触觉状态机**：
  - 蓝牙音频载波全面切换至索尼原生 547 字节双帧 `0x39` 包（46.875 包/秒），搭配 4 槽异步 `OVERLAPPED` 写入与 `OPUS_APPLICATION_RESTRICTED_LOWDELAY` 低延迟编码，显著降低蓝牙耳机游戏音频卡顿。
  - 引入高清音圈触觉（`0x11/0x12`）与传统马达震动归属状态机，并在蓝牙全功能模式主界面「音量 ▾」菜单中支持一键切换「扬声器 / 3.5mm 耳机 / 无线麦」，切通道不再丢失高级触觉。
- **有线直连一键四声道配置 & 3.5mm 耳机防炸耳保护**：
  - 有线直连主界面直接提供「一键四声道 / 四声道校准」按钮：桌面版免管理员一键将物理 DualSense USB 声卡设为 48kHz 四声道（Quadraphonic），自动取消静音并将音量设至 80%（若已插 3.5mm 耳机则安全限幅 ≤35%），同时顺手将误切到手柄的 Windows 默认播放设备还原回电脑音箱/耳机。
  - 新增 DualSense 3.5mm 耳机孔实时插拔识别（`0 → 1` 防抖边沿触发）：有线连接时一旦检测到 3.5mm 耳机插入且手柄声卡音量高于 35%，自动一次性限幅至 35% 并弹出提示保护听力（不干涉后续手动调节）。
- **有线虚拟 DS5 四声道音频桥接与声卡防劫持**：
  - 新增 `UsbAudioBridge` 将有线虚拟 DS5 的 4 声道声学触觉实时重采样桥接至物理 DualSense USB 声卡，并完成生命周期竞态加固、短脉冲冲刷与缓冲池复用（#10）。
  - 强化默认播放设备防劫持与立体声/四声道提醒；将中文「音频：…」类状态提示（如未找到 USB 音频设备）统一归入「音频提醒」徽章，支持一键打开 Windows 声音设置与重新检测。
- **实验性 Xbox One 原生扳机震动（GIP）与软件内震动测试**：
  - Xbox 模式支持按方案选配原生 Xbox One GIP 协议，将游戏 `0x09` 脉冲扳机力反馈直接映射至 DualSense 自适应扳机；「高级手感」页内置左右独立「震动测试」，自动校验单手柄 WGI 身份并在未就绪时平滑回退本地预览。
- **协议合规与热插拔加固**：
  - 补齐工厂 IMU 陀螺仪校准（`0x05`）、固件信息透传（`0x20`）、增强模式马达透传（`0x04`）与蓝牙初次连接灯条初始化；修复有线/蓝牙热插拔切换与延迟挂载四声道声卡时的卡死问题。

### 界面体验、引导与操控升级
- **直连快捷操作栏与全局排版统一**：
  - 蓝牙直连保留居中「全功能模式」一键入口，有线直连替换为「一键四声道 / 四声道校准」（「硬件测试」统一收纳至调试窗口）；蓝牙直连状态栏精简为「蓝牙直连」，并通过 3.5 秒传输层断连宽限窗口修复蓝牙直连切全功能时输出圆偶发回跳的问题。
  - 统一全软件设置行 `18px + 10px` 图标文字标尺与中英文字体视觉基线，对齐 DS5 模式下的「触觉」与「音量 ▾」行；精简「高级手感」页并重排调试工具栏为单行「导出调试包 | ▾」+ 三列等宽实时遥测栏。
- **三步式功能体检（OOBE 第 3 步轮盘实操）**：
  - 首次/升级引导升级为 3 步，新增与游戏内轮盘同源的 GPU 五扇区交互体验页，实时可视化并保存默认输出模式（#8, #9）。
- **双键弦按（Chord）、组合快捷键与触控板手感升级**：
  - 新增双键同按触发（Chord）与支持修饰键组合的键盘快捷键录制；四向触控板滑动映射统一收纳至按键映射页，禁止滑动误重复触发。
  - 抑制触控板物理按压时的光标跳动与抬手漂移并将默认惯性调为 0，修复 1000Hz 回报率下的双指点按/双击识别异常，并修复 64 位 Windows `KEYBDINPUT` 结构体偏移导致的 `F12` 等功能键粘连问题。

### 架构性能、稳定性与便携版
- **官方免安装便携版（`Portable.zip`）**：
  - 每次发版同步提供 `DualFusion-<Version>-Portable.zip`，解压即用，配置文件与程序同目录存放。
- **.NET 10 JSON 源生成全面迁移（#13）**：
  - 将配置文件、方案、音频诊断、自动更新与调试报告全面迁移至编译期 `JsonSerializerContext` 源生成，消除反射序列化开销与裁剪/AOT 警告，保持既有 JSON 格式 100% 向前兼容。
- **静默托盘接管、底层健壮性与驱动优化**：
  - 根除静默托盘点击切入 WinUI 时 `PostQuitMessage` 残留 `QS_QUIT` 导致进程立即退出的问题（改用 `WM_NULL` 唤醒与 `EndMenu`，#14），将管理员接管决策与退出流程严格封送至 STA 线程（#11），并跨接管无缝传递蓝牙断连宽限期。
  - 修复 `CompositionScopedBatch` COM 泄漏、计划任务禁用状态误判、卸载器空目录清理以及 `InputStream` 并发读/释放竞态（#12）；USB 1000Hz 切换改用 `DICS_PROPCHANGE` 局部重建设备栈，并将 Xbox Game Bar 组件激活彻底隔离出启动与 HID 线程。

### English
Major milestone release **DualFusion 0.5.0** focused on wireless audio/haptics stability, wired Virtual DS5 polish, unified UI typography & diagnostics, and `.NET 10` modernization:
- **Audio, Haptics & Protocol Upgrades**:
  - **Bluetooth 3.5mm Headset `0x39` Audio & HD Haptics State Machine**: Switched Bluetooth audio transport to Sony's native 547-byte 2-frame `0x39` packets (46.875 pkt/s) with 4-slot async `OVERLAPPED` writes and `OPUS_APPLICATION_RESTRICTED_LOWDELAY`, paired with an HD voice-coil (`0x11/0x12`) vs. classic rumble ownership state machine and a quick volume-menu switcher (`Speaker / 3.5mm Headset / Wireless Mic`).
  - **Wired Direct 1-Click 4ch Setup & 3.5mm Hearing Safety Cap**: Replaced the Wired Direct secondary button with 1-click **Auto 4ch / Calibrate 4ch** (sets physical USB DualSense to 48kHz 4ch Quadraphonic without admin on Desktop, applies optimal 80% speaker / ≤35% headset volume, and restores hijacked default PC speakers); added real-time USB 3.5mm headset plug-in detection that automatically caps volume >35% down to 35% once on insertion to prevent ear blasts.
  - **Wired Virtual DS5 4ch Audio Bridge & Anti-Hijack**: Added `UsbAudioBridge` to resample and bridge 4-channel virtual DS5 haptics to the physical USB DualSense audio endpoint with lifecycle hardening, short-pulse flushing, and buffer pooling (#10), plus improved default-playback anti-hijack protection and unified 1-click Sound Settings footer notices for audio warnings.
  - **Experimental Xbox One GIP Impulse Triggers & In-App Test**: Optional native Xbox One GIP protocol maps game `0x09` impulse triggers to DualSense adaptive triggers, with independent Left/Right in-app rumble tests (strict single-pad WGI identity check with safe local fallback).
  - **Protocol Compliance & Hot-Swap Hardening**: Added factory IMU calibration (`0x05`), firmware info passthrough (`0x20`), enhanced rumble passthrough (`0x04`), initial BT lightbar setup, and wired/Bluetooth hot-swap deadlock fixes.
- **UI, Onboarding & Input Upgrades**:
  - **Direct Action Bar & Unified Layout**: Kept 1-click **Full Mode** on Bluetooth Direct and dedicated Wired Direct to **Auto 4ch / Calibrate 4ch** (moving Hardware Test to Debug), preserved a 3.5s Bluetooth disconnect grace window across UI & headless handoff to prevent orb snap-back, unified `18px + 10px` row rulers and optical CJK/Latin baseline alignment across all pages, streamlined Feel settings, and redesigned Debug into a single-row toolbar (`Export Debug Bundle | ▾`) plus a 3-column tabular monospace status bar.
  - **3-Step Onboarding (OOBE Wheel)**: Upgraded onboarding to 3 steps with an interactive GPU 5-sector mode wheel shared with `RadialOverlay` (#8, #9).
  - **Chords, Combo Shortcuts & Touchpad Feel**: Added 2-button chords, modifier-combo keyboard recording, 4-way touchpad swipes consolidated in Mapping, physical touchpad click/lift-off drift suppression (default inertia `0`), 1000Hz multi-finger/double-tap tracking fixes, and a 64-bit Windows `KEYBDINPUT` layout fix preventing stuck `F12`/shortcut keys.
- **Performance, Stability & Portable Edition**:
  - **Portable ZIP Edition**: Every release now ships `DualFusion-<Version>-Portable.zip` alongside `Setup.exe`.
  - **.NET 10 JSON Source Generation (#13)**: Migrated all `System.Text.Json` usage to compile-time `JsonSerializerContext` with full backward compatibility and zero reflection/trim warnings.
  - **Headless Handoff, COM/HID & Driver Hardening**: Eliminated silent-tray to WinUI `PostQuitMessage`/`QS_QUIT` exits via `WM_NULL` wake + `EndMenu` (#14), marshaled elevated takeover decisions onto the STA thread (#11), fixed `CompositionScopedBatch` COM leaks, disabled Task Scheduler detection, and `InputStream` concurrent `Read`/`Dispose` races (#12), switched USB 1000Hz to `DICS_PROPCHANGE`, and isolated Xbox Game Bar activation off startup & HID threads.

## 0.4.2

面向新手上手体验与真实用户反馈的 **体验优化与稳定性修复版本**：新增 **两步式首次/升级功能体检（OOBE）**、**虚拟模式默认开启 HidHide 防双输入**、**蓝牙全功能一键隐式配置** 与 **GitHub 版免 UAC 管理员开机启动**，并集中修复蓝牙音频/触觉、1000Hz 驱动提示及多项稳定性问题。

### 上手体验与核心改进
- **两步式功能体检（OOBE）与三层兜底**：
  - 全新居中横版 2 步引导卡片（原生 WinUI `PipsPager` + GPU 双圆融合动效），首步实时检测 USB / 蓝牙配对与连接状态，次步集中配置 HidHide、蓝牙全功能、ViGEmBus 与可选 USB 1000Hz；升级用户亦会触发一次确认，之后可随时从「设置 → 通用 / 驱动」重新打开。
  - **虚拟模式默认开启 HidHide 防双输入**：安装 HidHide 后默认启用并在虚拟模式自动隐藏实体手柄（需要关闭可于引导页或「设置 → 驱动」切换），减少老游戏双输入/键位错乱。
  - **蓝牙全功能一键配置**：GitHub 独立版在任意蓝牙 DS5 入口点击后单次 UAC 自动安装 USB/IP 并启用蓝牙 DS5；Microsoft Store 版弹出实时双步清单（带一键退出以便以管理员重开）。
  - **GitHub 独立版免 UAC 管理员开机启动**：开启「开机启动 + 总是以管理员运行」后自动通过 Windows 任务计划程序 COM 接口注册当前用户 SID 隔离的高权限登录任务，开机零 UAC 弹窗；卸载器同步安全清理。
  - **模式白话提示与静默徽章**：悬停右侧协议球按当前有线/蓝牙链路显示直观用途说明；主面板左下角常驻不撑高窗口的状态徽章，点开可一键直达功能体检或 Windows 声音设置。

### 真实反馈与稳定性修复
- **蓝牙直连 & 复合 DS5 全面加固**：
  - 修复有线直连 + 蓝牙 DS5 分离配置时硬件测试震动不触发的问题；蓝牙直连空闲时不再误开 `PassiveHidReader` 抢占原生游戏。
  - 在 HidHide 接管与构造 `InputStream` 前完成 DS5/DSE 驱动与回退可行性校验，避免驱动缺失时误发蓝牙 `0x05` 切增强报告；等待前置就绪时支持 USB 热插拔即时抢占与定时重检驱动。
  - 蓝牙复合声卡挂载改为严格虚拟作用域隔离（绝不误调物理 USB 手柄音量）与延迟阶梯重试；挂载后自动检测 **Windows 默认播放设备被切到虚拟手柄**（如《死亡搁浅 2》声音异常/回声）或 **仍处于双声道**（如《原神》无触觉），并通过状态徽章提供一键「打开声音设置」。
- **驱动页、安装器与隐私修复**：
  - 将 `HIDUSBF (1000Hz)` 归类为可选组件不再标红警告，1000Hz 按钮始终可点击并实时检测 USB 标准版 DualSense 给出明确提示；Microsoft Store 版驱动名称统一为 `USB/IP`。
  - 修复 WinUI `OpacityTransition` 崩溃、NSIS 升级文件重命名竞态并进一步精简发布包冗余文件（#3）；修复自动更新在引导页打开时可能触发重启、提权保存草稿异常丢失、以及 UAC 弹窗父窗口归属问题。
  - 诊断包 `devices.json` 严格以 `Guid.TryParse` 校验容器 ID，改用单次导出临时别名并默认脱敏自定义音频设备名。

### English
Stability, onboarding & real-user feedback fix release **DualFusion 0.4.2**:
- **2-Step Onboarding (OOBE), Default-On HidHide & 1-Click Wireless Full Mode**:
  - Added a centered landscape 2-step OOBE card (native WinUI `PipsPager` + GPU Dual-Orb animations) checking USB/Bluetooth pairing on Step 1 and consolidating HidHide, Wireless Full (DS5), ViGEmBus, and optional USB 1000Hz on Step 2 (re-openable anytime from Settings).
  - HidHide cloaking now defaults ON in virtual modes when installed (opt-out available in OOBE or Settings → Drivers) to prevent double-input issues out of the box.
  - Clicking Wireless Full Mode now runs an implicit single-UAC setup plan on the GitHub desktop edition, or shows a live 2-step checklist (with an Exit button for clean admin relaunch) on the Microsoft Store edition.
  - Added UAC-free elevated logon autostart for the GitHub desktop edition via structured Windows Task Scheduler COM (`Schedule.Service`) with SID-scoped task cleanup in the uninstaller.
  - Added transport-aware plain-language mode tooltips on the protocol rail and a zero-layout-shift footer notice badge with 1-click actions.
- **Bluetooth, Audio, Driver & Stability Fixes**:
  - Fixed Bluetooth rumble tests under split USB-Direct / BT-DS5 profiles, prevented background `PassiveHidReader` from hijacking native Bluetooth games, and gated DS5/DSE prerequisites & fallback viability before HidHide / enhanced `InputStream` creation (with instant USB preemption and periodic prerequisite re-checks).
  - Enforced strict virtual-endpoint scoping on Bluetooth composite audio initialization and speaker chimes (never touching physical USB DualSense volume), added lifetime-safe async retries, and surfaced live warnings + 1-click Sound Control Panel shortcut when Windows switches default playback to the virtual pad or leaves it in Stereo (2ch).
  - Marked optional `HIDUSBF` neutrally, kept the 1000Hz button always clickable with fresh live inspection, unified Store driver naming to `USB/IP`, fixed WinUI `OpacityTransition` crash and NSIS upgrade rename race (#3), prevented auto-updates from restarting while OOBE is open, fixed UAC parent HWND & draft-save failure handling, and hardened diagnostic export container GUID validation & name redaction.

## 0.4.1

全面性能与内存架构升级，推出 **零 WinUI 静默托盘启动**、**事件驱动引擎底座** 与 **全链路零分配热路径**，并优化 5 档输出顺序与鼠标呼出轮盘的悬停体验。

### 性能与架构升级
- **零 WinUI 静默托盘与按需无缝接管**：
  - 开机自启或 `--tray` 静默模式运行于纯 Win32 宿主（`HeadlessHost`），**不加载 WinUI / D3D11 / DXGI 及显卡驱动 DLL**，托盘常驻内存降至 **~14 MB**（私有提交降 **88%**、线程数 `88 → 14`、句柄降 **73%**、冷启仅 `~0.34s`）。
  - 托盘右键暂停/退出、游戏自动切方案与静音键开关麦全程零 UI 驻留；首次左键托盘、呼出轮盘、触发热键或二次启动时原地无缝接管至 WinUI（`~0.66s`），同进程无断连、HidHide 不抖动。
- **事件驱动引擎与直连/蓝牙 CPU 降载（待机降 5–11 倍）**：
  - 直连监听升级为 `GetRawInputBuffer` 批处理排空，只读共享 HID 兜底改用零分配 Win32 Overlapped `ReadFile`；直连与蓝牙空载巡检改为 `10s` 保底 + `WM_DEVICECHANGE` 秒级热插拔唤醒。
  - 前台游戏检测切换为 `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)` 与缓存进程句柄，彻底移除定时轮询与全系统进程枚举。
  - 蓝牙发包器改用 `CreateWaitableTimerExW(HIGH_RESOLUTION)` 高精度定时器替代 `SpinWait` 忙等，并在无触觉/音频输出时自动进入零 CPU 空闲休眠。
- **副窗口懒加载与热路径零分配**：
  - 设置 / 映射 / 硬件测试 / 蓝牙调试侧栏延后到首次打开时按需实例化，关闭即卸载重型视图树；全部窗口隐藏后切为低频心跳并配合 3 分钟闲置非阻塞 GC。
  - 重写 `Reports.WriteTo` / `WriteUsbState02` / `WriteBtState31`、虚拟输出 `0x02` `ReadOnlySpan<byte>` 回调与硬件测试画刷复用，大幅消除高频帧下的 GC 压力。

### 交互优化与修复
- **按使用频率重排 5 档模式顺序**：输出球右侧列表、滚轮切换、托盘滚轮与五扇区轮盘统一调整为 **`Xbox → 直连 → DS5 → 键盘 → DS4`**，三大常用手柄模式紧邻互切更顺手。
- **修复鼠标呼出轮盘悬停闪烁**：鼠标悬停或滚轮/方向键预览模式时同步写回 `RadialReducer`（同时同步滑块强度），消除 16ms 状态回拉导致的悬停闪烁；鼠标模式下圆心副文案精准提示「点击确认切换」。

### English
Major performance & memory architecture release **DualFusion 0.4.1**:
- **Zero-WinUI Silent Tray & Seamless On-Demand Handoff**:
  - Login/tray startup now runs on a pure Win32 `HeadlessHost` without loading WinUI, D3D11, DXGI, or GPU driver DLLs — cutting idle tray Private Working Set to **~14 MB** (**-88%** private commit, **88 → 14** threads, **-73%** handles, **~0.34s** cold boot).
  - Profile auto-switching, mute-tap mic control, and tray pause/exit stay completely headless; the first UI interaction (tray click, radial menu, hotkey, or second launch) seamlessly hands off the live `Engine`, `Shell`, and `ForegroundMonitor` into WinUI (`~0.66s`, zero disconnect).
- **Event-Driven Core & 5×–11× Lower Idle CPU**:
  - Upgraded Direct-mode listening to batched `GetRawInputBuffer` and zero-alloc overlapped Win32 `ReadFile`, replaced periodic foreground/process polling with `SetWinEventHook` + cached PID handles + `WM_DEVICECHANGE` hotplug wake, and moved `BluetoothPacer` onto `CREATE_WAITABLE_TIMER_HIGH_RESOLUTION` with zero-CPU idle sleep.
- **Lazy Companion & Zero-Alloc Hot Paths**:
  - Deferred `Dashboard` creation until first open with view-tree teardown on close, adaptive UI timer cadence (`40ms` active / `250ms` hidden), dirty-gated tray tooltips, gentle idle GC, and `Span`-based report writers / `0x02` callbacks.
- **Interaction Polish & Bug Fixes**:
  - Reordered the unified 5-mode rail, scroll cycle, and radial wheel by usage frequency to **`Xbox → Direct → DS5 → Keyboard → DS4`**.
  - Fixed 60Hz hover flicker when opening the radial wheel with the mouse by syncing UI preview/intensity changes back to `RadialReducer` (`SyncPreview`), and updated the mouse-mode center prompt to *"Click to switch"*.

## 0.4.0

里程碑级视觉、动效与协议大升级：推出 **全新 Tactile Jewel 烤漆双圆与纯 GPU 光圈虹膜动效**、**精密五扇区游戏内轮盘**、**有线全协议 5 模式虚拟 DS5（含游戏 `0x02` 反馈/自适应扳机透传）**，并补齐 **虚拟 DS4 完整双指触控板与六轴陀螺仪透传**。

### 新特性与重构
- **全新 Tactile Jewel 鲜活烤漆配色与陶瓷双圆主控**：
  - 全局升级为鲜活烤漆 2 段垂直陶瓷色阶 + 纯净浅白符号；**原生直连**独立为极光青银（外环 + 居中实心圆点），彻底与虚拟 DS5 钴蓝区分；暂停时两球平滑分离并保持各模式形态一致（直连保持灰色空心圆环 + 圆点）。
  - **纯 GPU `Microsoft.UI.Composition` 动效引擎**：将模式切换（**光圈虹膜扩散** / 实心↔直连**相机光圈透明开合** / **双符号同步上下滚动**）、暂停平滑分离补圆、震动波纹扩散与启动双环融合动画全部移至 DWM GPU 合成线程，零 UI 线程掉帧。
  - **弧形协议轨道托盘 & 顶栏像素对齐**：悬停右球浮出的 5 档模式胶囊按圆弧曲线等宽排布并平滑滑入；校准左上角「全局默认」按钮与下方控件严格左缘齐平、垂直居中。
- **全新长按快捷轮盘主圆（精密扇区切片轮盘）**：
  - 用数学等宽平行缝隙的 5 块圆弧扇片替代旧版多层套圆与粗条连线；右摇杆推向或鼠标悬停任意扇片时，扇片沿径向弹出并染上烤漆陶瓷色，中心圆盘配紧贴内沿的方向短色弧与清晰模式/游戏名，支持极坐标精准点选与滚轮切档。
- **有线标准版 DualSense 全协议 5 模式 & USB `0x02` 完整透传**：
  - 统一有线 DualSense、蓝牙 DualSense 与 DualSense Edge 为完整 5 模式（`Xbox / 直连 / 键盘 / DS4 / DS5`）。
  - 有线虚拟 DS5 模式下在享受完整按键/摇杆/曲线/连发/Rapid Trigger 映射的同时，无损合并透传游戏的 USB `0x02` 震动、自适应扳机、RGB 灯条与玩家指示灯（保留用户手动覆盖与静音灯状态）。
- **虚拟 DS4 完整双指触控板与六轴陀螺仪（`DS4_REPORT_EX`）**：
  - 虚拟 DS4 输出升级为 63 字节 ViGEm `DS4_REPORT_EX` 扩展报告，完整转发六轴陀螺仪/加速度计、5.33µs 传感器时间戳（精确转换 DualSense 3 MHz 时钟）与双指触控板坐标（`1920×1080` 等比无损缩放至 DS4 `1920×943`）；开启触控板鼠标时自动屏蔽原生触点防双输入，旧版 ViGEmBus (<1.17) 自动无感回退基础模式。

### English
Major visual, motion, and protocol milestone **DualFusion 0.4.0**:
- **Vivid Tactile Jewel Palette & Pure-GPU Ceramic Dual-Orb**:
  - Upgraded the entire palette to vivid 2-stop vertical ceramic tones with crisp light-white glyph ink and a dedicated luminous cyan-teal ring + center dot for Native Direct (eliminating the DS5 vs Direct blue clash); pausing preserves the hollow Direct ring silhouette consistently across modes.
  - Rewrote mode-switch (**Iris Bloom**, Acrylic-transparent **Camera Aperture** for Solid↔Direct, and synchronous **Dual-Glyph Vertical Roll**), pause separation, revived **Rumble Ripple**, and launch fusion intro onto pure GPU `Microsoft.UI.Composition` animations for silky native refresh-rate motion with zero UI-thread stutter.
  - Upgraded the hover protocol rail to a uniform-width **Curved Arc Dock** hugging the output orb and aligned the top-left profile button flush with body controls.
- **Segmented Donut Sector Radial Wheel (Scheme A)**:
  - Replaced the legacy nested rings and thick connector bar with 5 rounded annular sectors featuring exact uniform parallel gaps, radial pop-out on preview, ceramic fills, an inner-hub directional arc, and polar pointer/scroll hit-testing.
- **Wired 5-Mode Virtual DS5 & Lossless USB `0x02` Passthrough**:
  - Unified wired DualSense, Bluetooth DualSense, and DualSense Edge on the full 5-mode rail (`Xbox / Direct / Keyboard / DS4 / DS5`); wired Virtual DS5 now losslessly coalesces and forwards game USB `0x02` rumble, adaptive triggers, RGB lightbar, and player LEDs while honoring user remapping and overrides.
- **Virtual DS4 Full 2-Finger Touchpad & 6-Axis IMU (`DS4_REPORT_EX`)**:
  - Upgraded `DualShock` output to 63-byte ViGEm `DS4_REPORT_EX` raw reports with full 6-axis Gyro/Accel, exact 5.33µs timestamp conversion (`ds5Ts >> 4`), and 2-finger Touchpad passthrough scaled cleanly to DS4 `1920×943` (with automatic suppression when Touchpad Mouse is active and safe fallback on legacy ViGEmBus <1.17).

## 0.3.2

全面修复启动卡顿与直连扬声器识别稳定性，新增 **有线 / 蓝牙独立输出模式保存与有线抢占**、**Windows 10 轻量兼容层**，并统一主面板各模式布局与视觉对齐。

### 重点修复与新特性
- **启动防卡顿 & 单实例即时唤醒**：
  - 将 UAC 提权重启（`RequestAdminAsync`）与微软商店 `StartupTask` 全部异步化移出 UI 线程，彻底消除启动 10 秒卡顿与托盘无响应。
  - 新增跨权限单实例唤醒：程序已在托盘静默运行或以管理员权限运行时，再次点击桌面/开始菜单图标直接唤出主面板，不再弹重复实例提示。
  - `OverlayHud` 与 `RadialOverlay` 改为按需懒加载、默认实底模式不创建 `DesktopAcrylicController`、移除离屏副窗预热、`TaskbarCreated` 跨 UIPI 放行、启动阶段 HidHide 异常恢复非致命化，冷启动降至 1 秒内。
- **有线 / 蓝牙独立保存输出模式 & 有线自动抢占**：
  - 每个方案均支持分别记住有线模式（`Mode`）与蓝牙模式（`BluetoothMode`，例如蓝牙用全功能 DS5、插上有线自动切回原生直连）；插上有线立即抢占蓝牙切回有线模式，拔线无缝切回蓝牙模式；同时消除切回直连时 5.4 秒的 Windows PnP 热重载卡顿。
  - 方案列表中当有线与蓝牙模式不同时自动展示双模式标签（如 `USB 直连 · 蓝牙 DS5`）。
- **直连扬声器识别全面加固（`AudioGuard`）**：
  - 优先按 Sony 硬件 VID/PID（`VID_054C&PID_0CE6/0DF2`）定位并严格隔离实体 USB 与虚拟 USB/IP 声卡端点，消除空字符串缓存污染。
  - 新增「系统已禁用（`Disabled`）」端点识别与一键跳转 `mmsys.cpl`；修复设备插拔时的 6 秒刷新丢失竞态，改为退避快检（400→800→1500→3000→6000ms）并在插线前 2 秒静默等待 Windows 挂载音频端点，杜绝误闪警告。
- **Windows 10（19041–19045）轻量兼容层**：
  - 按系统构建号跳过 Win11 专属 DWM 圆角/边框属性与 `Segoe UI Variable`；Win10 下自动补 1px 细边窗框、支持四边任务栏锚定、替换 `U+E2B1` 为通用 `U+E790` 并统一 `FontIcon` 字体回退。
- **主面板统一视觉打磨**：
  - 虚拟 / 直连 / 键盘模式下方统一 4 行节奏与底栏锚定，消除滚动切换时的垂直跳动；蓝牙直连采用居中紧凑双行排布与右侧 `[🔵 全功能模式]` 按钮；键盘模式改用「键鼠状态 + 桌面预设」与「`灵敏度` 滑条 + 重置 100%」；修复滑条行右侧图标偏上的基线偏移。
- **核心引擎与更新器加固**：读写超时 CTS 拆分、虚拟声卡 100% 音量持久生效、`libopus` 线程安全释放、超频过滤虚拟设备与多设备失败回滚、自更新网络瞬断自动恢复定时重试。

### English
Stability, dual-transport, and compatibility release **DualFusion 0.3.2**:
- **Zero-Freeze Startup & Cross-UIPI Single-Instance Wake-Up**: moved UAC elevation (`RequestAdminAsync`) and MSIX `StartupTask` fully off the UI thread; launching DualFusion while already running in tray (including elevated) now immediately raises the existing flyout; lazy-created `OverlayHud` / `RadialOverlay`, skipped `DesktopAcrylicController` on default `Solid` mode, removed off-screen companion warmup, allowed `TaskbarCreated` across UIPI, and made startup HidHide recovery non-fatal.
- **Per-Transport USB vs Bluetooth Modes & USB Preemption**: profiles remember USB (`Mode`) and Bluetooth (`BluetoothMode`) independently (e.g. Bluetooth Composite DS5 + Wired Direct); plugging in USB preempts Bluetooth immediately and unplugging restores BT mode seamlessly; eliminated the 5.4s PnP `CR_REMOVE_VETOED` stall when releasing HidHide back to Direct mode.
- **Hardened `AudioGuard` Speaker Discovery**: matches Sony hardware VID/PID (`VID_054C&PID_0CE6/0DF2`) first with strict physical vs virtual USB/IP endpoint isolation, prevents empty-metadata cache poisoning, detects `Disabled` Windows audio endpoints with quick `mmsys.cpl` launch, fixes the 6s QuickFlyout refresh-drop race with fast backoff, and suppresses transient USB-mount false warnings.
- **Windows 10 (19041–19045) Compatibility**: gates Win11-only DWM attributes and `Segoe UI Variable` on build ≥ 22000, adds crisp 1px window framing on Win10, supports all 4 taskbar edges, swaps `U+E2B1` to `U+E790`, and standardizes `FontIcon` fallbacks.
- **Unified Main Flyout Layout**: anchored 32px dual action bar across all modes (no vertical jump when scrolling), compact centered Bluetooth Direct layout with right-aligned blue-dot `Full Mode` button, cleaner Keyboard mode (`Sensitivity` slider + 100% reset + binding status), and pixel-aligned slider row icons.
- **Core Engine & Updater Fixes**: split `InputStream` read/write CTS, persistent virtual 4ch 100% audio volume, serialized native `libopus` teardown, virtual-device exclusion & rollback in `Overclock`, and transient-error retry recovery in `Updates`.

## 0.3.1

为长按快捷轮盘新增彩色电量显示，并校准右侧键区与主轮盘的几何对齐。

### 改动
- **快捷轮盘彩色电量显示**：在长按快捷轮盘右侧下方新增带正极凸起与按电量比例填充的矢量彩色电池图标 + 百分比（`> 50%` 绿色、`21%–50%` 琥珀黄、`≤ 20%` 珊瑚红、充电中青绿色带闪电图标），原生直连模式下呼出轮盘也能实时读取电量。
- **右侧键区与主轮盘水平中轴对齐**：将右侧区域改为 `R1 改键 (36)` — `菱形键区 (128)` — `电量槽位 (36)` 严格上下对称三段布局，使 `□ / ○` 中轴与主轮盘中心、左侧滑条中心处于同一水平线上。

### English
Small polish release **DualFusion 0.3.1**:
- **Colored battery indicator on the Radial Overlay**: added a custom vector battery icon (proportional fill + charging bolt, color-coded green / amber / coral-red / teal) + percentage tucked neatly below the PlayStation face-button diamond, with live Direct-mode battery reads while the radial menu is open.
- **Exact centerline symmetry**: mirrored the `36 DIP` bottom battery slot with the `36 DIP` `R1` remap slot above the diamond so the face-button diamond aligns on the exact horizontal centerline of the main wheel and left volume/rumble slider.

## 0.3.0

重磅推出 **蓝牙全功能（无线高清触觉、自适应扳机、扬声器 / 3.5mm 耳机与无线麦克风）**、**硬件测试面板** 与 **全面升级的键位 / 陀螺仪 / 扳机映射系统**。

### 新特性
- **蓝牙全功能模式（复合虚拟 DS5）**：
  - 蓝牙连接 DualSense / DualSense Edge 时，可在主面板一键切换至 **DS5 复合模式**（需在「设置 → 驱动 → 蓝牙全功能…」安装微软签名 USB/IP 驱动），让游戏直接识别为有线 DualSense 复合设备。
  - **无线高清声学触觉（`0x32`）**：10.667 ms 精确起搏 + 二阶巴特沃斯低通滤波与 16:1 抽样，蓝牙下畅享原生四声道声学触觉。
  - **无线手柄扬声器 & 3.5mm 耳机（`0x36`）**：内置原生 `libopus 1.6.1`（BSD-3-Clause）48 kHz 160 kbps CBR 实时编码，主面板「音量 ▾」支持切换手柄扬声器 / 3.5mm 耳机，拉至 `0%` 自动回退省带宽纯触觉模式；「跟随」状态同步 Windows 系统音量条且不削弱触觉。
  - **全双工无线麦克风（`0xD4`）**：有应用录音时按需唤醒 `0xD4` Opus 上行流并实时解码为 48 kHz 双声道虚拟麦克风，支持 Windows 声音设置实时调节输入增益与静音。
  - **PS5 原生级自适应扳机透传**：无损合并游戏高速 `0x02` 指令并以 `0x90 0x3F` 内联复用进 `0x33`/`0x36` 单帧下发，统一蓝牙序列号并锁定 100% 扳机功率。
  - **蓝牙调试面板**：在「设置 → 调试 → 蓝牙调试」实时查看链路状态、虚拟 4ch 声卡、三通道电平与 6 项物理硬件直发自检（触觉 / 扬声器 / 强阻尼扳机 / 传统震动 / 重发音圈 / 声卡 100%）。
- **硬件测试面板**：
  - 点击主界面左侧输入球或「设置 → 调试 → 硬件测试」进入，覆盖 **摇杆圆度与死区推荐 / 256 级扳机线性**、**实测回报率 / 抖动 σ / 3 MHz 链路丢包**、**设备自适应按键矩阵 / 融合按压与左右区的双指触控板 / 6 轴陀螺仪底噪与校准**，底部收纳左右马达震动、扬声器试听与带载扳机测试。
  - 严格按需采样：硬件测试仅在打开时运行，主界面回报率（Hz）仅在主面板可见时统计，收起至托盘后零后台采样开销。
- **按键映射、陀螺仪与扳机全面升级**：
  - **直连模式直接配置映射**：直连状态下可直接打开映射页提前编辑保存，顶部提供一键切换提示条。
  - **混合键鼠 & 连发（Turbo）**：虚拟手柄模式下单键支持独立绑定键盘/鼠标快捷键，并支持逐键开启连发（4–25 Hz）。
  - **外死区 & 扳机快速触发（Rapid Trigger）**：摇杆与曲线页新增左右摇杆外满偏调节与扳机 Rapid Trigger。
  - **陀螺仪自定义激活键与模式**：支持 `按住开启 / 按住暂停 / 点按切换 / 始终开启` 四种模式，触发键覆盖全部 25 个实体按键（含触控板按下/左按/右按）与 **触控板触摸（整块 / 左半 / 右半）**。
  - **模式化自适应扳机**：DS5 / DSE 默认 100% 透传游戏原生扳机（提供可选「手动覆盖」开关）；Xbox / DS4 保留完整自定义阻尼与脉冲。

### 界面与交互打磨
- **双球微下压反馈 & 右侧协议列表顺畅点击**：输入球与输出球均新增悬浮/按压微缩放动效；鼠标从输出球移向右侧协议列表不再中途消失，点击任意协议项立即生效。
- **高级手感精简 & 侧栏返回栈修复**：将震动/试听测试从高级手感移至硬件测试页；从「设置 → 调试」进入硬件测试或蓝牙调试后，点返回会回到调试页而非直接关闭侧栏。
- **蓝牙稳定性加固**：严格过滤虚拟 USB/IP 总线与非手柄 `0x31` 子帧，彻底消除蓝牙连接时的触摸板误触与自环回。

### English
Major release **DualFusion 0.3.0** — Wireless Full Features (Bluetooth Composite DualSense), Hardware Test Diagnostics, and Next-Gen Mapping & Gyro Controls:
- **Wireless Full Features over Bluetooth (Composite DS5)**:
  - One-click switch from Bluetooth Direct to Composite DS5 (using Microsoft-signed USB/IP driver in `Settings → Drivers → BT Full…`) with **HD Voice-Coil Haptics (`0x32`)**, **Native `libopus 1.6.1` Speaker & 3.5mm Headset Audio (`0x36`, 0% auto-downgrades to haptics-only)**, **On-Demand Full-Duplex Wireless Microphone (`0xD4` Opus decode)**, **Windows UAC speaker & mic volume sync**, and **PS5-style `0x90` inline adaptive trigger multiplexing** with lossless `0x02` coalescing and 100% trigger power.
  - Added a Fluent 2 **Bluetooth Debug** panel (`Settings → Debug → BT Debug`) with live link/audio KPIs, 3-channel level meters, and 6 direct hardware self-tests.
- **Hardware Test Panel**:
  - Zero-GC 3-tab diagnostics (`Sticks & Triggers` circularity + deadzone apply, `Polling & Link` Hz/jitter/3 MHz loss, `Buttons & Touch` device-aware button matrix, merged click/L/R touchpad canvas, 6-axis gyro noise & calibration, plus compact `Rumble ▾` / speaker / trigger-load tests).
  - Strictly on-demand sampling: both Hardware Test and primary flyout Hz metering pause immediately when hidden to tray.
- **Mapping, Gyro & Trigger Upgrades**:
  - Direct-mode mapping access with one-click switch banner, per-key **Hybrid Keyboard/Mouse** bindings, per-key **Turbo (4–25 Hz)**, **Stick Outer Deadzones**, **Trigger Rapid Trigger**, **Custom Gyro Activation Keys (all 25 buttons + touchpad touch Any/Left/Right) & Modes (`Hold / Suppress / Toggle / Always`)**, and **Mode-Aware Adaptive Triggers** (native game passthrough by default on DS5/DSE with optional manual override).
- **Interaction Polish**: tactile hover/press scale micro-animation on both orbs, seamless hover bridge & instant click-to-switch on the right protocol rail, relocated motor/speaker tests out of Feel into Hardware Test, and proper companion back-stack navigation from `Settings → Debug`.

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
