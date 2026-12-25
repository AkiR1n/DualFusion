<div align="center">

<img src="src/controller.png" width="84" alt="DualFusion">

# DualFusion

面向 Windows 10 / 11 的 **DualSense / DualSense Edge** 多协议融合助手  
烤漆陶瓷双圆 · 纯 GPU 光圈虹膜动效 · 精密扇区轮盘 · 蓝牙全功能高清触觉与音频 · 免关内存完整性 USB 1000Hz 超频

<p>
  <a href="https://github.com/AkiR1n/DualFusion/releases/latest"><img src="https://img.shields.io/github/v/release/AkiR1n/DualFusion?style=flat-square&color=5B8DEF&label=Release" alt="Latest Release"></a>
  <a href="https://apps.microsoft.com/detail/9N495BC83M6W"><img src="https://img.shields.io/badge/Microsoft%20Store-MSIX-0078D4?style=flat-square&logo=microsoftstore&logoColor=white" alt="Microsoft Store"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-2EA043?style=flat-square" alt="MIT License"></a>
  <img src="https://img.shields.io/badge/Windows%2010%20%2F%2011-x64-2B2D31?style=flat-square" alt="Windows 10 and 11 x64">
  <img src="https://img.shields.io/badge/WinUI%203-.NET%2010-512BD4?style=flat-square" alt="WinUI 3 & .NET 10">
</p>

**简体中文** · [English](README.en.md) · [更新日志](CHANGELOG.md) · [隐私政策](PRIVACY.md)

[**GitHub 独立版下载**](https://github.com/AkiR1n/DualFusion/releases/latest)　·　[**Microsoft Store 版**](https://apps.microsoft.com/detail/9N495BC83M6W)　·　[使用指南](docs/GUIDE.zh-CN.md)　·　[反馈问题](https://github.com/AkiR1n/DualFusion/issues/new)

<br>

<table>
<tr>
<td align="center" width="50%"><img src="docs/images/dualfusion-primary.png" alt="DualFusion 虚拟输出主控"><br><sub><b>双圆主控 · Xbox 360 虚拟输出与 HidHide 防双输入</b></sub></td>
<td align="center" width="50%"><img src="docs/images/dualfusion-direct.png" alt="DualFusion 原生直连与 1000Hz"><br><sub><b>原生直连 · 四声道触觉检测与 1000Hz 一键超频</b></sub></td>
</tr>
<tr>
<td align="center" width="50%"><img src="docs/images/dualfusion-radial.png" alt="DualFusion 游戏内无焦点快捷轮盘"><br><sub><b>无焦点游戏内快捷轮盘（支持 7 方位自定义）</b></sub></td>
<td align="center" width="50%"><img src="docs/images/dualfusion-settings.png" alt="DualFusion Win11 扁平无滚动设置"><br><sub><b>Win11 扁平 5 页零滚动设置 · 主题、浮窗与融合动效</b></sub></td>
</tr>
</table>

</div>

---

## 为什么会有 DualFusion？

> 起因其实很简单：**因为想狠狠吐槽朋友写的 [D2X](https://github.com/ExusiaiSkraCovenant/D2X)**。  
> 本来只是提提交互建议、顺手画了套双圆图标，结果越吐槽越上头，干脆撸起袖子把托盘主控、快捷轮盘、动效语言、免关内存完整性 1000Hz 超频、触控板鼠标手势、4ms 硬件静音同步和 HidHide 句柄管理全部重做了一遍，最后直接单开了这个独立项目 ✌️  
> 也欢迎顺路去围观朋友的原版项目：[ExusiaiSkraCovenant/D2X](https://github.com/ExusiaiSkraCovenant/D2X)

---

## 上手速查

| 操作 | 默认行为 |
| --- | --- |
| **长按手柄静音键** | 在游戏上层呼出**无焦点快捷轮盘**（可在设置改为 `PS + 选项` 等组合） |
| **短按手柄静音键** | **4ms 极速静音/取消静音**手柄麦克风，并同步手柄橙色指示灯 |
| **滚轮滚动输出圆 / 托盘图标** | 纯 GPU **光圈虹膜扩散 + 双符号滚动** 丝滑切模式，悬停展开弧形 5 档轨道直点秒切 |
| **Xbox 360 模式按 PS 键** | 默认自动打开 **Xbox Game Bar**（支持 Game Bar 期间保持虚拟手柄不断连） |
| **触控板与摇杆键鼠** | 单指光标（20%–250% 灵敏度+惯性）· 单/双指轻触与按压左右键 · 双指滚轮 · **摇杆/触控板转盘滚轮** · 一键桌面键鼠预设 |

---

## 五种输出模式

| 模式 | 适用场景 | 核心特点 | 所需驱动 |
| --- | --- | --- | --- |
| **原生直连（默认）** | 原生支持 DualSense 的 PC 游戏 | 完全释放 HID 零延迟，保留自适应扳机与声学触觉；提供四声道检测、振动测试与音量同步 | 无需额外驱动 |
| **Xbox 360** | 仅支持 XInput 的绝大多数 PC 游戏 | 虚拟 Xbox 360 手柄，默认开启 PS 键呼出 Game Bar，内置摇杆死区/曲线/陀螺仪/组合键映射 | ViGEmBus + HidHide |
| **DualShock 4** | 需要 PlayStation 键位提示的老游戏 | 虚拟 DS4 手柄，基于 `DS4_REPORT_EX` 完整透传**双指触控板与六轴陀螺仪** | ViGEmBus + HidHide |
| **键盘（键鼠）** | 不支持手柄的老游戏 / 客厅躺平控桌面 | 一键桌面键鼠预设：左摇杆转盘滚轮、右摇杆鼠标、按键绑鼠标左/右/中键与键盘、触控板手势 | 无需额外驱动 |
| **虚拟 DS5 / 蓝牙全功能** | 有线改键+原生扳机 / 蓝牙无线高清触觉与音频 | **有线**支持完整改键+游戏 `0x02` 自适应扳机/灯条透传；**蓝牙**完整支持四声道触觉（`0x32`）、`libopus` 扬声器/耳机（`0x36`）与全双工无线麦（`0xD4`） | HIDMaestro / USB/IP + 管理员 |

---

## 核心特性

### 1. 烤漆陶瓷双圆主控 & 纯 GPU 融合动效
- **无边框托盘即用（Win10 / Win11 兼容）**：冷启动 < 1 秒，单实例跨权限即时唤醒；默认跟随系统明暗主题与清爽实底（支持高透/极透亚克力），非阻塞拖拽零卡死，配套侧窗平滑跟随。
- **Tactile Jewel 陶瓷双圆 & 弧形协议轨**：左侧输入圆外环显示电量弧与百分比，点击直达**硬件测试面板**；右侧输出圆以烤漆色阶与纯白符号区分协议（原生直连为独立极光青银圆环 + 圆点），悬停浮出弧形 5 档协议轨道。
- **全链路纯 GPU 合成动效**：模式切换采用 `Microsoft.UI.Composition` 硬件加速的**光圈虹膜扩散 / 直连相机光圈开合 / 双符号上下滚动**，搭配震动脉冲波纹、双环启动融合动画与暂停对角线平滑分离。
- **有线 / 蓝牙独立记模式 & 双浮窗 7 方位定位**：每个方案分别记忆有线与蓝牙输出模式（例如蓝牙全功能 DS5 + 插线自动抢占切回原生直连）；状态浮窗与快捷轮盘均支持屏幕 7 方位独立定位。

### 2. 游戏内无焦点精密扇区轮盘
- **左摇杆**：原生 WinUI 垂直滑块实时调节震动强度 / 直连扬声器音量。
- **右摇杆**：**五扇区精密圆环切片**选模式（Xbox `A` / 直连 `◎` / DS5 `△` / 键盘 `K` / DS4 `○`），选中扇片径向弹出并配内环方向短色弧，余光盲操极清晰，松手确认。
- **右侧键簇 & 电量**：`R1` 快捷改键 · `△` 暂停/恢复 · `□` HidHide 隐藏实体手柄 · `×` 为当前前台游戏一键保存方案 · `○` 退出，底部对称展示彩色电量图标与百分比。
- **标准权限 / UIPI 兜底**：直连模式下若标准用户权限被管理员前台窗口拦截 `WM_INPUT`，自动启用只读共享 HID 兜底监听（零独占、零特征写入，不干扰原生游戏）。

### 3. 原生直连护航、4ms 硬件静音 & USB 1000Hz 超频
- **四声道声学触觉护航**：自动检测 DualSense 4 声道配置状态，一键发送 3/4 声道声学振动脉冲测试，支持音量跟随系统或按方案接管。
- **极速硬件静音联动**：直读 Windows 音频注册表端点缓存 + 零枚举 USB HID 写灯，实体静音键与面板开关端到端延迟 **4–11ms**。
- **免关内存完整性 USB 1000Hz 超频**：封装微软签名 HIDUSBF NoPatch，主界面点击 `USB · 250 Hz ⚡` 即可一键开启/恢复标准 DualSense 的 1000Hz 回报率，无需关闭 Windows 核心隔离（HVCI）。

### 4. HidHide 防双输入、触控板鼠标 & 蓝牙优化
- **智能 HidHide 句柄重置**：进入虚拟输出隐藏实体手柄时，自动热重载对应 HID 节点切断 Steam 等已有占用句柄；切回直连时自动恢复并提示 Steam 白名单冲突。
- **类笔记本触控板鼠标 + 转盘滚轮**：支持灵敏度（`20%–250%`）、惯性滑行、按压 45ms 微抖动防偏针、左/中拖拽与右侧/双指右键、单/双指轻触点击、双指滚轮，以及 **环绕转盘滚轮**（支持摇杆外圈与触控板整块/左区/右区落指锁区，顺时针下滚、逆时针上滚）；虚拟手柄与键盘模式均可用。
- **一键桌面键鼠 & Windows 11 后台防超时**：键盘模式支持左右摇杆独立选 `WASD / 方向键 / 鼠标 / 滚轮 / 转盘滚轮`、按键绑定鼠标左/右/中键与一键桌面预设；内置 `HidStream ↔ Raw Input` 双向兜底，关闭主界面后不受 Windows 11 `GameInputSvc` 后台限流断连。
- **蓝牙 DualSense 专项加固**：修复蓝牙简化报告滚动计数器误触静音键问题，无线微抖动不误松键，自动跳过蓝牙无意义的 USB 音频告警与轮询。
- **按游戏自动切换**：绑定 `.exe` 即可在前台或运行期间自动切换专属方案（按键映射、组合层/长按层、摇杆曲线、体感、自适应扳机）。

---

## 安装与双版本区别

DualFusion 同一套代码同时提供两个官方分发版本，按需任选其一即可：

| 对比项 | **GitHub 独立版（`Setup.exe`）** | **Microsoft Store 版（`MSIX`）** |
| --- | --- | --- |
| **获取方式** | [GitHub Releases](https://github.com/AkiR1n/DualFusion/releases/latest) | [Microsoft Store](https://apps.microsoft.com/detail/9N495BC83M6W) |
| **数字签名与更新** | 内置自更新（支持国内镜像加速与预览通道） | **微软官方免费签名** · 商店静默差分更新 · 零 SmartScreen 警告 |
| **驱动安装体验** | 安装器自动补装 ViGEmBus / HidHide，内置一键 1000Hz 与蓝牙全功能驱动安装 | 为符合商店 Policy 10.2.4，不内嵌 `.sys` 驱动；在「设置 → 驱动」提供官方微软签名驱动直达链接，用户自愿安装后自动识别 |
| **开机自启动** | 当前用户注册表 `Run` 启动项 | Windows 11 原生 `StartupTask`（接入「设置 → 应用 → 启动」） |
| **核心功能** | 全部功能一致（双球主控、快捷轮盘、硬件测试、蓝牙全功能、映射、陀螺仪、音频控制） | 全部功能一致 |

> [!TIP]
> 追求**一键装齐驱动 + 1000Hz 一键超频**选 **GitHub 独立版**；追求**微软商店一键安装/卸载 + 自动静默更新**选 **Microsoft Store 版**。请遵守各游戏的外设与第三方工具规范。

---

## 从源码构建（单代码库双版本）

需要 Windows 11 x64 与 .NET 10 SDK：

```powershell
# 1. 还原依赖（锁定模式）
dotnet restore winui --locked-mode

# 2. 构建 GitHub 独立版（全自包含，完整含内置驱动）
dotnet publish winui -c Release -o release --no-restore
.\release\DualFusion.exe

# 3. 可选：构建框架依赖极轻版（~10.8 MB，需系统已装 .NET 10 Desktop Runtime + Windows App Runtime 1.8）
dotnet publish winui -c Release -p:FrameworkDependent=true -o release-slim

# 4. 构建 Microsoft Store 版（MSIX + .msixupload，零 .sys 断言校验）
.\store\Build-Msix.ps1 -SkipRestore -SelfSign
```

详见 [发布与双版本维护指南](docs/RELEASING.md) 与 [Microsoft Store 上架文档](docs/MICROSOFT-STORE.md)。

运行自动化验证（核心单测 + 118 项 WinUI 冒烟与零滚动检验）：

```powershell
.\release\DualFusion.exe --test
.\release\DualFusion.exe --smoke
```

---

## 友链与致谢

| 项目 | 说明 |
| --- | --- |
| [**D2X**](https://github.com/ExusiaiSkraCovenant/D2X) | 朋友的原作 & 本项目起源（狠狠吐槽完直接魔改单开，依然欢迎去点 Star） |
| [**ViGEmBus**](https://github.com/nefarius/ViGEmBus) | Windows 虚拟 Xbox 360 / DualShock 4 总线驱动 |
| [**HidHide**](https://github.com/nefarius/HidHide) | 系统级 HID 设备隐藏驱动，避免虚拟输出时游戏收到双输入 |
| [**HIDMaestro**](https://github.com/hifihedgehog/HIDMaestro) | 虚拟 DualSense / DualSense Edge 驱动 |
| [**hidusbf**](https://github.com/LordOfMice/hidusbf) | USB 1000Hz 回报率超频滤镜驱动（微软签名 NoPatch，免关内存完整性） |
| [**DS4Windows**](https://github.com/Ryochan7/DS4Windows) | 同生态经典 PlayStation PC 手柄映射工具 |

本项目基于 [**MIT License**](LICENSE) 开源；第三方组件与驱动许可请见 [THIRD-PARTY.txt](THIRD-PARTY.txt)。

<div align="center">
<sub><a href="docs/GUIDE.zh-CN.md">使用指南</a> · <a href="CHANGELOG.md">更新日志</a> · <a href="docs/RELEASING.md">发布约定</a> · <a href="LICENSE">MIT 许可</a> · <a href="THIRD-PARTY.txt">第三方声明</a></sub>
</div>
