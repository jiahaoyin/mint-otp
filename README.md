# Mint · 验证码助手

Windows / macOS Apple Silicon 剪贴板 2FA 助手。复制密钥，即可查看动态验证码、提取账号字段、生成随机密码。支持窗口置顶和 mini 悬浮模式，所有处理在本机完成，无需账号登录。

Windows 与 macOS Apple 芯片当前版本为 **1.5.0**。设置中的「加密历史」可以保存并搜索完整 2FA 密钥、账号和密码。运行诊断日志跨版本保留。

![Windows 主界面，使用公开演示数据](docs/images/windows-main.png)

## 构建与启动

仓库保存源码、测试、图标和打包脚本；安装包、缓存、测试产物和本地设置不进入 Git 历史。开发需要 .NET 8 SDK。

Windows：

```powershell
dotnet run --project src/MintOtp
```

跨平台桌面入口：

```bash
dotnet run --project src/MintOtp.Desktop
```

Windows 便携版与轻量版：

```powershell
./scripts/package-windows.ps1
```

输出至 `dist/1.5.0/便携版/MintOtp.exe` 和 `dist/1.5.0/轻量版/MintOtp.exe`。便携版自带运行环境，轻量版需要 .NET 8 Desktop Runtime x64。使用 Windows 10/11 x64，升级前先从托盘菜单退出旧版。

Apple Silicon Mac：

```bash
bash scripts/package-macos.sh
```

生成 `dist/macOS/Mint-1.5.0-AppleSilicon.dmg`，打开后把 Mint 拖到 Applications。安装包自带运行环境。Mac 入口与 Windows 共用 `MintOtp.Core`。完整构建方式、签名和实机验证见 [MACOS.md](MACOS.md)。

完整目录、测试和改动约定见 [CONTRIBUTING.md](CONTRIBUTING.md)，版本记录见 [CHANGELOG.md](CHANGELOG.md)。

## 用法

- 复制 Base32 密钥：自动显示动态验证码、下一组验证码和刷新倒计时。
- 复制 `otpauth://totp/...`：自动读取账号、issuer、SHA1 / SHA256 / SHA512、6 / 8 位和 15–120 秒周期。
- 复制 `xxx@xx.com-密码-2FA-其他参数`：单个或多个短横线统一作为分隔符，兼容 Tab、多行批量。有效 2FA 可以位于开头、中间或末尾，不要求第三列。邮箱内部的常见短横线和有效 otpauth 链接内部的短横线会保留。
- 检测到几个字段，就动态生成几行：邮箱、密码、2FA 密钥、其他内容；多个邮箱分别展示。点击相应字段的字符即可复制，悬停显示提示和轻微高亮。密码按常见位置或“密码: / password:”标签识别，无法判断语义的字段按“内容”保留。普通字段中出现短横线时也会拆为单独内容，不再将多段合并成一个密码。
- 普通 6 / 8 位数字、短信“验证码：123456”等文本会被忽略。验证码主卡只展示 Base32 2FA 密钥或 otpauth://totp 链接生成的动态数字；生成结果仍可为 6 / 8 位。
- 输入框可手动粘贴，按 `Ctrl+Enter` 解析；自动监听只接受有效 2FA 或“邮箱 + 密码”资料，其他内容不会覆盖当前会话。批量输入优先展示包含有效 2FA 的账号。
- “账号列表”中切换本次批量输入的账号；新的有效解析会替换当前会话。
- 密码和完整 2FA 密钥直接明文显示，无需点击小眼睛，失焦也不会隐藏。长字段自动换行，不使用省略号；内容较多时可滚动查看。
- 标题栏图钉可置顶，缩小按钮可切换 **304 × 156** 的迷你悬浮窗。顶部显示密钥摘要，中间是验证码和随机密码，底部显示剩余秒数。点击对应字符即可复制。
- 关闭按钮默认收至托盘，再次双击 EXE、托盘图标或使用快捷键可恢复原窗口；托盘菜单或设置页可彻底退出。
- 剪贴板被其他程序短暂占用时，读取与复制会递增延迟重试约 4.7 秒，界面保持响应；自动监听失败后仍会后台恢复。连续复制以最后一次操作为准；期间有新的外部复制时，取消排队旧写入，避免覆盖新内容。复制动态验证码时会在重试中重新生成，避免跨刷新边界后复制旧码。

## 随机密码

每次成功识别 2FA 时自动生成 **9～16 位** 随机密码。单独复制密钥或 `otpauth://totp/` 链接即可触发，账号里的原密码显示在字段列表。随机密码包含数字、大写字母、小写字母和常用英文特殊符号。

字符池排除了 `0/O/o`、`1/I/i/L/l`、`2/Z/z`、`5/S/s`、`8/B`、`6/G`、`9/q/g` 等相似字符。符号使用 `!@#$%&*_-+=?`；不使用空格、引号、反斜线或反引号。使用系统密码学随机数生成器采样。

点击随机密码字符即可复制，右上角刷新图标可换一组；不会自动覆盖原密码。OTP 计时刷新、切换账号和关闭恢复不会重新生成，批量账号分别保留本次生成的密码；新识别、手动换一组会生成新的结果。退出或清空会话后遗忘。验证码数字也直接点击复制，无需额外按钮。

示例（以下全是公开测试数据，请勿当成真实账号使用）：

```text
hello@example.com----Mint-Demo-2026!---JBSWY3DPEHPK3PXP---备用参数
hello@example.com-password-JBSWY3DPEHPK3PXP-other
hello@example.com-Pass!2026--字符A---JBSWY3DPEHPK3PXP----backup@example.com-----字符B
demo2@example.com----another-password---GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ
```

## 快捷键与偏好

| 快捷键 | 操作 |
| --- | --- |
| Ctrl + Alt + Space | 显示 / 隐藏窗口 |
| Ctrl + Alt + C | 复制当前账号最新验证码 |
| Ctrl + Enter | 解析输入框 |
| Esc | 返回主页 |

全局热键若被其他应用占用，会在设置页提示，界面按钮照常可用。

设置包括置顶、剪贴板监听、检测后显示窗口、检测后自动复制验证码、关闭收至托盘、复制 30 秒后清理剪贴板。默认不自动复制、不自动清理。清理仅针对本工具写入且之后没有被改动的那次内容。

## 加密历史

打开「设置 → 加密历史」，设置至少 12 个字符的专属密码。启用后，Mint 加密保存新识别的有效 2FA 或邮箱加密码记录。每条记录可按账号、密码、密钥、其他字段或日期查找。选中后可点击任意字段或原始记录复制。

关闭历史窗口、按 Esc 或闲置五分钟会锁定历史。锁定期间仍可保存新记录。点「暂停记录」可停写并保留旧记录。修改密码会保留历史。忘记密码将无法解锁已有数据，启用前的复制数据无法补录。

Windows 数据在 `%LOCALAPPDATA%\MintOtp\Vault`，macOS 数据在 `~/Library/Application Support/MintOtp/Vault`。同一用户覆盖安装时保留历史。完整历史使用本机加密文件存储，普通诊断日志只记录运行事件。

## 诊断日志

日志默认开启，在设置里点“打开日志文件夹”即可用文本编辑器读取。Windows 会将每条记录写入 EXE 同级 `logs/`，同时追加到 `%LOCALAPPDATA%\MintOtp\Logs` 固定存档。应用所在位置不可写时，继续使用固定存档。macOS 使用 `~/Library/Logs/MintOtp`，独立于 `Mint.app`，通过 Finder 替换应用仍可读取旧日志。设置页显示写入状态，悬停可查看固定存档路径。

记录包括本地时间及 UTC 偏移、版本、进程、会话、事件顺序、剪贴板重试、识别数量与字段类型、复制结果、窗口恢复、设置变更和异常类型/调用位置。每个文件按天和会话命名为 `mint-YYYY-MM-DD-进程-会话.log`，每行是一条 UTF-8 JSON。逐条追加并刷盘，程序运行时可读取，不会按版本清空或自动删除历史日志。

完整输入通过 HMAC-SHA256 生成匿名指纹，同一台电脑、同一输入在升级后仍可关联。指纹密钥单独保存在用户应用数据目录的 `log-fingerprint.key`，日志只记录指纹和字段类型/长度。邮箱、原密码、随机密码、验证码和 2FA 密钥均不写入日志，异常消息也不直接落盘。排查问题时可提供对应日期的 `.log` 文件。磁盘空间不足或目录权限异常时，设置页会提示写入状态。

## 数据与兼容性

核心解析和验证码生成完全在本机执行，程序无网络请求。默认仅在当前会话展示账号资料。启用加密历史后，匹配的原始记录与字段仅存入加密文件。偏好不含账号资料。系统的剪贴板历史和同步功能由操作系统管理。

TOTP 依赖系统时间；若网站判定验证码错误，请先检查 Windows 时间。HOTP 计数器模式不支持，遇到时会明确提示；二维码图片识别不在此版本范围，可直接粘贴二维码对应的 otpauth 链接。单次输入上限 128 KiB / 1000 行。

## 开发与验证

```powershell
dotnet build src/MintOtp/MintOtp.csproj -c Release
dotnet run --project tests/MintOtp.Core.Tests/MintOtp.Core.Tests.csproj -c Release
dotnet run --project tests/MintOtp.Desktop.Tests/MintOtp.Desktop.Tests.csproj -c Release
dotnet run --project tests/MintOtp.Clipboard.Tests/MintOtp.Clipboard.Tests.csproj -c Release
dotnet run --project src/MintOtp/MintOtp.csproj -- --demo
```

Windows WPF 与核心项目不依赖第三方 NuGet 包；跨平台界面使用固定版本 Avalonia。`--demo` 仅载入公开演示数据，正常启动不会注入示例资料。测试项目为普通可执行程序，使用 `dotnet run`。

发布示例：

```powershell
./scripts/package-windows.ps1
```

算法验证包含 RFC 6238 附录 B 的 SHA1、SHA256、SHA512 共 18 个标准向量，以及解析、刷新边界、输入格式与非法参数场景。桌面回归使用独立配置和专属进程通信通道，不读取或改写用户剪贴板及偏好；覆盖连续 12 次关闭 / 跨进程唤醒、最小化恢复、启动期间的唤醒、实例锁释放，以及迷你窗口 6 / 8 位数字和清空状态。渲染图片保存在 `artifacts/desktop-qa/`。

剪贴板测试另用子进程实际持锁，验证占用后恢复、旧复制取消、新外部内容保护、跨 OTP 周期刷新、去重、同内容不同复制序号，以及延迟清理保护。测试会临时写入公开测试字符串，尝试保存并恢复原有剪贴板格式；若检测到用户期间复制了新内容，则不回写旧快照。

GitHub Actions 自动检查 Windows、macOS 和 Linux 上的共享核心及跨平台项目构建，并在 Windows 运行 Avalonia 无头界面回归。原生 WPF 窗口测试和系统剪贴板占用检查保留为本机手动执行，避免 CI 改写桌面会话。
