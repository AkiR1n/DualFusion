# 双版本开发与发布指南 · Dual-Edition Release Guide

DualFusion 采用 **单代码库、单主干 (`main`)、编译期开关 (`-p:StorePackage=true`)** 维护两个官方分发版本，避免多分支合并冲突。

---

## 一、双版本差异边界（开发守则）

| 能力模块 | GitHub 独立版（`StorePackage=false`，默认） | Microsoft Store 版（`StorePackage=true` / `DUALFUSION_STORE`） | 控制位置 |
| --- | --- | --- | --- |
| **运行态判断** | `StoreEnv.IsStoreBuild == false` | `StoreEnv.IsStoreBuild == true`（编译标记或 MSIX 身份） | [winui/StoreEnv.cs](../winui/StoreEnv.cs) |
| **内核驱动文件** | 打包 `vendor/hidusbf/hidusbf.sys`；安装器内嵌 ViGEmBus + HidHide | **严禁打包任何 `.sys`**（`Build-Msix.ps1` 硬断言拦截） | [winui/DualFusion.csproj](../winui/DualFusion.csproj), [store/Build-Msix.ps1](../store/Build-Msix.ps1) |
| **驱动页行为** | 支持一键部署 1000Hz 与安装 HIDMaestro / USB-IP | 保留全部状态检测；改为引导外部微软签名驱动官方链接（Policy 10.2.4） | [winui/Editor.cs](../winui/Editor.cs), [winui/App.xaml.cs](../winui/App.xaml.cs) |
| **更新机制** | 内置 GitHub 自更新（含默认镜像、自定义镜像、预览通道） | 隐藏外部下载器；交由 Microsoft Store 自动静默更新（Policy 10.2.2） | [winui/Updates.cs](../winui/Updates.cs) |
| **开机自启动** | `HKCU\...\Run` 注册表项 | Windows 11 原生 `<desktop:StartupTask>` | [winui/General.cs](../winui/General.cs), [store/AppxManifest.template.xml](../store/AppxManifest.template.xml) |
| **产物格式** | `DualFusion-<Version>-Setup.exe`（NSIS） | `DualFusion-<Version>.0-x64.msixupload`（MSIX） | [installer/Build.ps1](../installer/Build.ps1), [store/Build-Msix.ps1](../store/Build-Msix.ps1) |

> [!IMPORTANT]
> 凡涉及 **自更新 / 外部下载 / 驱动安装 / 注册表启动项 / 管理员提权** 的新代码，请统一检查 `StoreEnv.IsStoreBuild` 或 `StoreEnv.IsPackaged`，并在提交前确保 GitHub Actions 的 `build-and-test` 与 `verify-store-msix` 双任务全部通过。

---

## 二、日常开发与本地验证

```powershell
# 1. 标准版发布 + 单元测试 + WinUI 冒烟测试（全自包含，默认，--locked-mode）
dotnet restore winui --locked-mode
dotnet publish winui -c Release -o out-std --no-restore
.\out-std\DualFusion.exe --test
.\out-std\DualFusion.exe --smoke

# 2. Store MSIX 打包 + 本地自签名验证（含 0 .sys 硬校验与 resources.pri 校验）
.\store\Build-Msix.ps1 -SkipRestore -SelfSign

# 3. 可选：框架依赖极轻版（~10.8 MB 解压 / ~4.7 MB ZIP，仅依赖系统已安装的 .NET 10 Desktop Runtime 与 Windows App Runtime 1.8）
#    保持 winui/packages.lock.json 零变更；若目标机未安装 Windows App Runtime 1.8，启动 UI 时会弹出中英双语安装引导。
dotnet publish winui -c Release -p:FrameworkDependent=true -o release-slim
.\release-slim\DualFusion.exe --test
.\release-slim\DualFusion.exe --smoke
```

> [!NOTE]
> `-p:FrameworkDependent=true` 仅对非 Store 桌面构建生效，自动禁用 `.NET` 与 `WindowsAppSDK` 自包含并仅对应用本地的 CsWinRT 投影库执行 ILLink 裁剪（业务代码不裁剪）。如需跳过投影裁剪可直接附加 `-p:SlimTrimProjections=false`；默认桌面版与 Store MSIX 版不受任何影响。

---

## 三、双版本一键发版流程

| 渠道 | `winui/DualFusion.csproj` `<Version>` | Git 标签 | 自动产出 |
| --- | --- | --- | --- |
| **正式版 / Stable** | `0.3.2` | `v0.3.2` | GitHub Release (`Setup.exe`) **+** Actions Artifact (`DualFusion-0.3.2.0-x64.msixupload`) |
| **预览版 / Preview** | `0.3.2-preview.1` | `v0.3.2-preview.1` | GitHub Pre-release (`Setup.exe`)（自动跳过 Store 包） |

### 发版步骤

1. 更新 [winui/DualFusion.csproj](../winui/DualFusion.csproj) `<Version>` 与 [CHANGELOG.md](../CHANGELOG.md)（中英双语）。
2. 提交并推送到 `dualfusion`：
   ```bash
   git add winui/DualFusion.csproj CHANGELOG.md
   git commit -m "chore(release): bump version to X.Y.Z"
   git tag -a vX.Y.Z -m "DualFusion X.Y.Z"
   git push dualfusion main main:preview vX.Y.Z
   ```
3. `Build & Release Installer` 工作流会自动并行执行两件事：
   - 构建并自动发布 **`DualFusion-X.Y.Z-Setup.exe`** 到 GitHub Releases（自动提取 `CHANGELOG.md` 对应章节作为 Release Notes）。
   - 构建并上传 **`DualFusion-X.Y.Z.0-x64.msixupload`** 至该次 Action Run 的 `DualFusion-Store-MSIXUpload` Artifact。
4. **同步更新 Microsoft Store**：下载该 Artifact 中的 `.msixupload`，在 Partner Center（Product ID `9N495BC83M6W`）点击「更新」→ 替换程序包、更新中英 `此版本的新增功能` → 点击「提交进行认证」（详见 [MICROSOFT-STORE.md](MICROSOFT-STORE.md)）。
