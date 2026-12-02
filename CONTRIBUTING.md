# Contributing to SayWarp

感谢关注并参与 **SayWarp** 开源项目！欢迎通过 Issue 反馈问题、提出创意，或直接提交 Pull Request。

## 开发原则

1. **坚持零第三方运行时依赖**：
   - macOS 端仅使用苹果系统内置框架（`AppKit`、`Foundation`、`CommonCrypto`、`Security`、`ApplicationServices`）。
   - Windows 端仅使用 Windows 10/11 原生内置的 `.NET Framework 4.8` 编译器（`csc.exe`）与系统程序集（`System.Windows.Forms`、`System.Drawing`、`System.Security`、`System.Web.Extensions`、`UIAutomationClient`、`UIAutomationTypes`、`WindowsBase`），`win/Program.cs` 请严格保持 **C# 5.0 语法兼容**（避免使用 `$""` 字符串插值、`?.` 空条件运算符等 C# 6+ 语法）。
2. **安全第一**：禁止引入硬编码默认密钥，任何网络消息必须走 v3 加密通道（长期密钥绑定）并校验私网边界。

## 本地构建与调试

### macOS
```bash
cd mac
chmod +x build.sh
UNIVERSAL=1 ./build.sh
open SayWarp.app
```

### Windows
```bat
cd win
build.bat
SayWarp.exe
```
- 如需查看控制台实时日志，可运行 `SayWarp.exe --console`。

> **Windows 源码编码约定**：
> - `win/Program.cs`：请保持 **UTF-8 with BOM + CRLF**。
> - `win/build.bat`：请保持 **UTF-8 without BOM + CRLF** 且保留 `chcp 65001 >nul`。

## 提交 PR 前检查

- [ ] 确认未提交任何个人 `win/config.json` 或随机配对码。
- [ ] `UNIVERSAL=1 ./mac/build.sh` 编译无报错、无警告。
- [ ] 如改动加密或消息协议，两端自检必须全部通过（macOS：`bash mac/selftest.sh`；Windows：`win\SayWarp.exe --selftest docs\test-vectors.json`），并同步更新 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)。
