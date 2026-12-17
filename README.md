<div align="center">

<img src="src/controller.png" width="84" alt="DualFusion">

# DualFusion

面向 Windows 11 的 DualSense / DualSense Edge 多协议融合助手：高透亚克力托盘主控、双圆动效与快捷轮盘、免关内存完整性 USB 1000Hz 超频、四声道声学触觉护航与按游戏自动切换。

Windows 11 x64　·　USB / 蓝牙　·　WinUI 3

**简体中文** · [English](README.en.md) · [更新日志](CHANGELOG.md)

[**下载最新正式版**](https://github.com/AkiR1n/DualFusion/releases/latest)　·　[所有版本](https://github.com/AkiR1n/DualFusion/releases)　·　[使用指南](docs/GUIDE.zh-CN.md)　·　[反馈问题](https://github.com/AkiR1n/DualFusion/issues/new)

<br>

<table>
<tr>
<td align="center" width="33%"><img src="docs/images/dualfusion-primary.png" alt="DualFusion 虚拟输出主控"><br><sub><b>双圆主控 · 虚拟输出</b></sub></td>
<td align="center" width="33%"><img src="docs/images/dualfusion-direct.png" alt="DualFusion 原生直连与 1000Hz"><br><sub><b>原生直连 · 四声道与 1000Hz</b></sub></td>
<td align="center" width="34%"><img src="docs/images/dualfusion-radial.png" alt="DualFusion 游戏内快捷轮盘"><br><sub><b>无焦点游戏内快捷轮盘</b></sub></td>
</tr>
</table>

</div>

---

## 为什么会有 DualFusion？

> 起因其实很简单：**因为想狠狠吐槽朋友写的 [ControllerHelper](https://github.com/ExusiaiSkraCovenant/ControllerHelper)**，本来只是提提交互建议顺手画了套双圆图标，结果越吐槽越上头、干脆撸起袖子一路重做交互、轮盘、动效、1000Hz 超频与句柄管理，最后直接单开了这个独立项目 ✌️  
> 欢迎顺路去围观朋友的原版项目：[ExusiaiSkraCovenant/ControllerHelper](https://github.com/ExusiaiSkraCovenant/ControllerHelper)

---

## 核心特性

### 双圆主控与极速切模式
- **无边框高透亚克力托盘主控**：点击系统托盘图标即用，中性玻璃与系统主题色自动联动。
- **MD3E 扁平双圆状态语言**：输入圆（左侧，附带外环电量弧与数值）+ 输出圆（右侧）直观呈现连接状态与输出协议；滚轮滚动输出圆即可通过 170ms Win11 Fluent 扫色与轻回弹动效极速预选模式（Xbox 360 / 原生直连 / 键盘 / DS4 / Edge 专属虚拟 DS5），暂停时双球自动变灰并沿对角线拉开。
- **托盘图标滚轮切换**：鼠标悬停系统托盘图标滚轮即可盲切模式（可在设置中关闭），底部 Win11 风格轻量 HUD 胶囊即时提示。

### 游戏内快捷轮盘（不抢焦点）
- 手柄组合键（默认 `PS + 选项`）直接在游戏上层呼出无焦点轮盘浮窗：
  - **左摇杆**：原生 WinUI 垂直滑块实时调节震动强度 / 直连扬声器音量
  - **右摇杆**：MD3E 纯图标融合圆盘选择输出协议，松手确认
  - **右侧键簇**：`△` 暂停/恢复 · `□` HidHide 隐藏实体手柄 · `×` 为当前游戏保存方案 · `R1` 快捷改键 · `○` 退出

### 原生直连护航 & USB 1000Hz 超频
- **原生直连（默认模式）**：完全释放实体手柄 HID 接口，零转换延迟，保留游戏原生自适应扳机、光条与声学触觉；内置四声道状态检测、一键声学振动测试、音量跟随系统与硬件静音键灯联动。
- **USB 1000Hz 超频（免关内存完整性）**：封装微软签名 HIDUSBF NoPatch，主界面点击 `USB · 250 Hz ⚡` 即可一键开启/恢复标准 DualSense 的 1000Hz 回报率，无需关闭 Windows 核心隔离 / HVCI。

### HidHide 防双输入 & 游戏自动方案
- **智能 HidHide 句柄重置**：开启虚拟输出隐藏实体手柄时自动重置 HID 节点切断 Steam 等已占用的旧句柄，切回直连时自动释放恢复，避免双输入串键。
- **按游戏自动切换**：绑定 `.exe` 即可在前台/运行期间自动切换对应方案（按键映射、长按/组合键、摇杆死区与曲线、触控板鼠标、陀螺仪、自适应扳机）。

---

## 安装与驱动

下载最新的 **`DualFusion-<Version>-Setup.exe`** 运行即可（已包含运行时与全部依赖）：

> [!IMPORTANT]
> 安装器会自动检查并补装缺失的 **ViGEmBus**（用于模拟 Xbox 360 / DS4）与 **HidHide**（用于隐藏实体手柄防双输入），过程中 Windows 可能会请求管理员确认。仅 DualSense Edge 虚拟为标准 DS5 时需要额外在「软件设置 → 驱动」安装 HIDMaestro 驱动。请遵守各类游戏的外设与第三方软件使用规范。

---

## 从源码构建

需要 Windows 11 x64 与 .NET 10 SDK，在 PowerShell 中执行：

```powershell
dotnet restore winui --locked-mode
dotnet publish winui -c Release -o release --no-restore
.\release\DualFusion.exe
```

运行核心单元测试与 WinUI 冒烟测试：

```powershell
.\release\DualFusion.exe --test
.\release\DualFusion.exe --smoke
```

---

## 友链与相关项目

| 项目 | 说明 |
| --- | --- |
| [**ControllerHelper**](https://github.com/ExusiaiSkraCovenant/ControllerHelper) | 朋友的原作 & 本项目起源（狠狠吐槽完直接魔改单开，依然欢迎去点 Star） |
| [**ViGEmBus**](https://github.com/nefarius/ViGEmBus) | Windows 虚拟 Xbox 360 / DualShock 4 总线驱动 |
| [**HidHide**](https://github.com/nefarius/HidHide) | 系统级 HID 设备隐藏驱动，避免虚拟输出时游戏收到双输入 |
| [**HIDMaestro**](https://github.com/hifihedgehog/HIDMaestro) | 虚拟 DualSense / DualSense Edge 驱动 |
| [**hidusbf**](https://github.com/LordOfMice/hidusbf) | USB 1000Hz 回报率超频滤镜驱动（微软签名 NoPatch，免关内存完整性） |
| [**DS4Windows**](https://github.com/Ryochan7/DS4Windows) | 同生态经典 PlayStation PC 手柄映射工具 |

第三方组件与驱动许可请见 [THIRD-PARTY.txt](THIRD-PARTY.txt)。

[使用指南](docs/GUIDE.zh-CN.md) · [发布渠道约定](docs/RELEASING.md) · [第三方声明](THIRD-PARTY.txt)
