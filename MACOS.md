# Mint for macOS · Apple Silicon

打包输出为 `dist/macOS/Mint-1.5.3-AppleSilicon.dmg`。最低 macOS 11，面向 Apple M 系列芯片。DMG 内含 `Mint.app` 与 `/Applications` 拖放安装链接，自带 .NET 运行环境。

诊断日志保存在 `~/Library/Logs/MintOtp`，写入失败时改用 `~/Library/Application Support/MintOtp/Logs`。启用后的加密历史保存在 `~/Library/Application Support/MintOtp/Vault`。这些位置独立于 `Mint.app`。如果窗口打不开，在 Finder 按 `Command + Shift + G` 输入日志目录，在最新日志中搜索 `app.startup_failed` 或查看最后一条 `app.startup_stage`。

识别有效 2FA 时自动生成 9～16 位随机密码，包含数字、大小写字母和常用英文符号，并剔除相似字符。主面板的刷新图标可以手动换一组。

本次在 Windows 上交叉编译，生成真正的 UDZO/HFS+ 磁盘映像，并为 app 及原生库添加 ad-hoc 签名。没有使用 Apple Developer ID，也未向 Apple 公证。Gatekeeper 可能提示无法验证开发者；这与 App Store / 已公证发行版不同。

## 首次打开

从 GitHub 下载 DMG，核对文件 SHA-256 后挂载，将 Mint 拖入「应用程序」。尝试打开一次。若系统提示无法验证开发者，确认来源和校验值后，前往「系统设置 → 隐私与安全性」，在安全性区域找到 Mint，点击「仍要打开」并完成系统确认。详情参见 [Apple 官方说明](https://support.apple.com/zh-cn/102445)。受组织管理的设备可能限制此操作。

## 同一套源码

Windows 现有 WPF 项目保留在 `src/MintOtp`。新增 `src/MintOtp.Desktop` 使用 Avalonia，能在 Windows 和 macOS 上编译，界面和行为来自同一份跨平台源码。它直接引用现有 `src/MintOtp.Core`，解析器、Base32 和 TOTP 没有复制，也没有另写一套算法。两个桌面入口链接同一份非敏感偏好 DTO 和设置存储代码。

macOS 适配覆盖剪贴板版本检查、全局快捷键、Dock / 菜单栏恢复、窗口置顶和文件路径。主窗口打开后会在后台检查 GitHub 正式版，点击「下载更新」才下载并校验 DMG，确认「安装并重启」后替换应用或上传账号资料。

## 使用

1. 打开 DMG，把 Mint 拖入 Applications。
2. 从应用程序启动 Mint。复制 Base32 密钥、otpauth 链接或横线分隔的账号串。
3. 主面板和 mini 窗口都可以直接点击验证码或随机密码复制。用标题栏按钮切换窗口模式。

全局热键：`Control + Option + Space` 显隐窗口，`Control + Option + C` 复制验证码。`Command + Enter` 解析输入框。热键占用会在设置页提示；菜单栏按钮仍可用。默认关闭后留在菜单栏，点击 Dock 图标可恢复；彻底退出使用 `Command + Q` 或菜单。

## 构建与测试

```powershell
dotnet run --project tests/MintOtp.Core.Tests -c Release
dotnet run --project tests/MintOtp.CrossPlatform.Tests -c Release
dotnet build src/MintOtp.Desktop -c Release
```

Mac 上需要 .NET 8 SDK 来开发；使用已打包的 app 不需要 SDK。原生 Mac 打包：

```bash
bash scripts/package-macos.sh
```

该脚本会使用 Mac 自带 `codesign` 和 `hdiutil`，验证签名和 DMG，并实际运行内置 `--self-test`。默认 ad-hoc 签名；可用 `MINT_SIGNING_IDENTITY` 指定已安装到钥匙串的签名身份。脚本不自动上传公证，不包含证书或密码。

Windows 交叉构建 DMG：

```powershell
dotnet publish src/MintOtp.Desktop -c Release -r osx-arm64 --self-contained true
# 安装 Go 1.24+，在 scripts/dmg-pack 中构建打包工具。
Push-Location scripts/dmg-pack
go build -o ../../artifacts/build-tools/mint-dmg-pack.exe .
Pop-Location
# rcodesign 0.29.0 提供跨平台 ad-hoc 签名。
./scripts/package-macos.ps1 -DmgTool ./artifacts/build-tools/mint-dmg-pack.exe -Rcodesign /absolute/path/to/rcodesign.exe
```

`scripts/dmg-pack/go.mod` 固定打包库版本。打包器明确为 Mach-O 文件写入 0755 权限，在 Windows 上也能保留 Mac 可执行权限；应用图标和 Finder 安装窗口布局包含在 DMG 中。

## 已验证与实机边界

- 与 Windows 共用的解析 / TOTP / 随机密码核心逻辑。
- 跨平台界面的 65 项回归，包括密码居中、点击字符复制、明文、置顶状态、关闭恢复、mini 六位 / 八位、最近账号、首次加密保存、批量切换、日志路径和更新按钮状态。
- Apple ARM64 Mach-O 架构、CodeDirectory 页面哈希、Info.plist / CodeResources / entitlements 槽位摘要，以及签名后 .NET bundle 全部条目的完整性。
- 使用独立归档程序校验 DMG 的 UDIF 块与 CRC、HFS+ 目录、Applications 符号链接和主程序 0755 权限。

渲染图位于 `artifacts/cross-platform-qa/`，来自 Windows 上的跨平台渲染测试，并非 Mac 实机截图。已在 Apple 芯片 Mac 上用独立测试目录验证实际系统剪贴板、账号列表、加密保存与密码重设。本次临时签名通过 codesign 完整性验证，Gatekeeper 仍会拒绝未公证的应用。


## 应用内升级

从 1.5.3 起，升级由两端共用的更新程序监督。Mac 在用户确认时将已签名镜像只读挂载，检查应用签名、标识与版本，在同卷交换新旧应用，并等待新窗口启动确认。目录无写权限、应用名称已更改或直接从 DMG 运行时，请先将 Mint.app 安装在可写的应用程序目录。应用内更新签名与 Apple Developer ID 和公证是两套独立机制。
