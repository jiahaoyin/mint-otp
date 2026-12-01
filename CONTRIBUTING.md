# 开发说明

## 环境

- .NET 8 SDK。根目录 `global.json` 允许使用 8.0.400 或之后的 .NET 8 feature band。
- Windows 原生界面需要 Windows；macOS 界面使用 Avalonia，可在不同桌面系统上编译。
- Node.js 用于检查交叉打包后的 macOS bundle。
- Windows 交叉制作 DMG 时另需 Go 1.24+ 和 `rcodesign`；Mac 本机打包使用系统自带 `codesign`、`hdiutil`。

## 项目结构

| 路径 | 职责 |
| --- | --- |
| `src/MintOtp.Core` | Base32、账号解析、TOTP、随机密码；不访问系统剪贴板或网络 |
| `src/MintOtp` | Windows WPF、原生剪贴板监听、托盘、热键、单实例 |
| `src/MintOtp.Desktop` | Avalonia 跨平台界面与 Apple Silicon 系统适配 |
| `tests/MintOtp.Core.Tests` | 无第三方测试框架的核心回归 |
| `tests/MintOtp.Desktop.Tests` | Windows WPF 窗口和渲染回归 |
| `tests/MintOtp.Clipboard.Tests` | Windows 多进程剪贴板占用和恢复检查 |
| `tests/MintOtp.CrossPlatform.Tests` | Avalonia 无头渲染与交互回归 |
| `packaging/macos` | bundle 元数据、entitlements 和第三方组件说明 |
| `scripts` | Windows / macOS 打包和 bundle 完整性检查 |

Windows 上可打开 `MintOtp.sln`。Mac / Linux 只构建跨平台项目，勿构建包含 WPF 的整个解决方案。

## 验证

```powershell
dotnet run --project tests/MintOtp.Core.Tests -c Release
dotnet build src/MintOtp.Desktop -c Release
dotnet run --project tests/MintOtp.CrossPlatform.Tests -c Release
```

Windows 桌面验证：

```powershell
dotnet build src/MintOtp -c Release
dotnet run --project tests/MintOtp.Desktop.Tests -c Release
```

这些测试项目是可执行程序，使用 `dotnet run`；不是 `dotnet test` 测试程序集。渲染产物写入本地 `artifacts`。

剪贴板压力检查会临时写入测试内容，尽量保存并恢复原有格式；检测到用户复制新内容时不会覆盖。请在不依赖当前剪贴板的情况下手动运行：

```powershell
dotnet run --project tests/MintOtp.Clipboard.Tests -c Release
```

## 改动约定

解析和随机密码规则在 `MintOtp.Core` 中修改，两个界面直接复用。Windows 专属行为放在 WPF 项目的服务层；Mac 专属行为放在 Avalonia 服务层。

任何账号、密码、2FA 密钥、随机密码都不能写入日志、配置或测试快照。测试与截图只用已公开的 RFC 向量和演示账号。

`artifacts/`、`dist/`、`bin/`、`obj/`、本地设置和证书均被忽略，不要强制提交。安装包在本机或 CI 构建；没有执行过的平台检查应当明确说明。

## 打包

Windows：

```powershell
./scripts/package-windows.ps1
```

Apple Silicon Mac：

```bash
bash scripts/package-macos.sh
```

Windows 交叉构建 DMG，先准备工具：

```powershell
Push-Location scripts/dmg-pack
go mod download
go build -o ../../artifacts/build-tools/mint-dmg-pack.exe .
Pop-Location
./scripts/package-macos.ps1 -DmgTool ./artifacts/build-tools/mint-dmg-pack.exe -Rcodesign /absolute/path/to/rcodesign.exe
```

`rcodesign` 可单独安装，不将其可执行文件、签名身份或认证资料加入仓库。Mac 签名边界见 [MACOS.md](MACOS.md)。
