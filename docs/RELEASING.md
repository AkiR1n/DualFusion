# 发布渠道 · Release channels

| Channel | winui/DualFusion.csproj Version | GitHub tag | GitHub Release |
| --- | --- | --- | --- |
| 正式 / Stable | `0.1.0` | `v0.1.0` | Latest, not prerelease |
| 预览 / Preview (example) | `0.1.1-preview.1` | `v0.1.1-preview.1` | Pre-release, not Latest |

1. Change the project Version and update the changelog. Preview numbers are integers from 1 to 65534.
2. Restore locked packages and run `installer/Build.ps1` as described in [the guide](GUIDE.zh-CN.md). Verify in an empty directory using `/S /VERIFY`; run `--test` and `--smoke` on the extracted app. Do not redistribute the test directory.
3. Attach exactly `DualFusion-<Version>-Setup.exe` to the matching GitHub Release. Check GitHub's SHA-256 digest against `Get-FileHash`. Publish only after the upload finishes. Never replace a published binary in place.
4. The default channel reads GitHub's latest stable release. Preview reads up to 100 recent releases and ranks canonical versions numerically. Stable outranks any preview of the same core version. Switching channels never causes an automatic downgrade.

检查与下载共用 3 次请求额度（含跳转），不使用镜像。超时后停止自动请求，可手动重新检查。安装器核对版本，应用在启动安装前核对文件名、大小与 GitHub 返回的 SHA-256。摘要与安装包来自同一平台，不等同于独立代码签名。
