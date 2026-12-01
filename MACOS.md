# Mint for macOS · Apple Silicon

打包输出：`dist/macOS/Mint-1.4.2-AppleSilicon.dmg`。最低 macOS 11，面向 Apple M 系列芯片。DMG 内含 `Mint.app` 与 `/Applications` 拖放安装链接，自带 .NET 运行环境。安装包不提交到源码仓库，使用下方脚本生成。

1.4.2 同步精简界面，随机密码居中展示。验证码、随机密码、邮箱、原密码和密钥都直接点击字符复制，移除额外复制按钮。只把有效 2FA 密钥生成的动态数字作为验证码，普通六位 / 八位数字不触发识别。

默认识别到邮箱和密码时生成 9～16 位随机密码，每条包含数字、大小写字母及常用英文符号，剔除相似字符。原密码保留；右侧刷新图标可换一组。设置中可开启每次识别 2FA 都生成密码。

本次在 Windows 上交叉编译，生成真正的 UDZO/HFS+ 磁盘映像，并为 app 及原生库添加 ad-hoc 签名。没有使用 Apple Developer ID，也未向 Apple 公证。Gatekeeper 可能提示无法验证开发者；这与 App Store / 已公证发行版不同。

## 同一套源码

Windows 现有 WPF 项目保留在 `src/MintOtp`。新增 `src/MintOtp.Desktop` 使用 Avalonia，能在 Windows 和 macOS 上编译，界面和行为来自同一份跨平台源码。它直接引用现有 `src/MintOtp.Core`，解析器、Base32 和 TOTP 没有复制，也没有另写一套算法。两个桌面入口链接同一份非敏感偏好 DTO 和设置存储代码。

macOS 适配点只有剪贴板版本检查、全局快捷键、Dock / 菜单栏恢复、窗口置顶和文件路径。所有账号内容仍只放在内存里。

## 使用

1. 打开 DMG，把 Mint 拖入 Applications。
2. 从应用程序启动 Mint。复制 Base32 密钥、otpauth 链接或横线分隔的账号串。
3. 主面板显示验证码、居中的随机密码和全部明文字段；直接点击对应字符即可复制。标题栏切换 mini，mini 点击数字复制。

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
- 当前跨平台界面的 38 项回归，包括密码居中、点击字符复制、明文、置顶状态、关闭恢复、mini 六位 / 八位、批量切换和清空。
- Apple ARM64 Mach-O 架构、CodeDirectory 页面哈希、Info.plist / CodeResources / entitlements 槽位摘要，以及签名后 .NET bundle 全部条目的完整性。
- 使用独立归档程序校验 DMG 的 UDIF 块与 CRC、HFS+ 目录、Applications 符号链接和主程序 0755 权限。

渲染图位于 `artifacts/cross-platform-qa/`，来自 Windows 上的跨平台渲染测试，并非 Mac 实机截图。现有 Mac 远程连接不可达，尚未做 Finder 挂载、菜单栏、原生全局热键和系统剪贴板的 macOS 实机验收。代码结构、签名和磁盘映像校验不能替代这些检查。
