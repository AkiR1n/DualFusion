# 更新日志 · Changelog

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
