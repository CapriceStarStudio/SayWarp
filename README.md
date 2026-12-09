<p align="center">
  <img src="assets/icon.png" width="128" height="128" alt="SayWarp Logo" />
</p>

<h1 align="center">SayWarp</h1>

<p align="center">
  <strong>跨电脑语音文字传送门 · 保留你最顺手的语音输入法，把转写文字跨 Mac ↔ Windows 无缝送到光标处</strong>
</p>

<p align="center">
  <strong>简体中文</strong> | <a href="README.en.md">English</a> ·
  <a href="https://github.com/CapriceStarStudio/SayWarp/releases">下载 Releases</a> ·
  <a href="docs/DESIGN.md">设计理念</a> ·
  <a href="docs/ARCHITECTURE.md">架构与加密协议</a>
</p>

---

**SayWarp** 是为 **Mac + Windows 双机键鼠共享工作流**（如 [Oink](https://github.com/oinkvm/oink)、Deskflow、Barrier、Synergy、Logitech Flow）打造的极简语音文字桥接工具。

你的语音输入环境（如小米蓝牙遥控器 + [SayAll](https://github.com/HD838A/remote-mic-app)、豆包语音输入法、Wispr Flow、macOS 听写、Windows `Win+H` 等）只需装在其中一台电脑上——无需虚拟声卡、无需 Docker、无需 Python。当你把鼠标滑到另一台电脑点进输入框开口说话时，SayWarp 会在局域网内端到端加密传送，不仅将实时听写字幕同步映射到你眼前屏幕的右下角胶囊，还会在你说完瞬间把文字无感上屏到光标处并恢复剪贴板。

## 核心亮点

- **零第三方运行时依赖**：macOS 为原生 Swift Universal 通用包（Apple Silicon + Intel）；Windows 为单文件原生 `SayWarp.exe`（仅 ~200 KB，基于系统内置 `.NET Framework 4.8`）。
- **精准输入框感知**：Windows 端默认仅在真正点进可编辑输入框（微信、Chrome/Edge、VS Code、Word、记事本、终端等）时才唤醒待命；点到桌面或只读网页立即解除，绝不误触发。
- **双端实时字幕映射胶囊**：说话时发件端与收件端同步弹出统一黑曜石像素猫胶囊（收件端鼠标穿透、绝不抢焦点），视线无需离开当前屏幕即可确认听写内容。
- **三模式双向协同**：支持 `Mac 输出 → Windows 接收（推荐，Mac 零权限）`、`Windows 输出 → Mac 接收` 与 `自动双向（跟随鼠标焦点）`，首次配对即选，平时双端一键同步切换。
- **端到端加密 v3 + 设备绑定 + 休眠自愈**：8 位配对码只在首次配对时使用一次，之后用 256 位随机长期密钥握手并绑定对端设备（Mac 存钥匙串、Windows 用 DPAPI 加密保存）；`AES-256-CBC` & `HMAC-SHA256` 防重放 + 局域网私网白名单 + 握手限速，息屏/休眠唤醒自动重连。

## 安装与支持系统

前往 [GitHub Releases](https://github.com/CapriceStarStudio/SayWarp/releases) 下载对应平台安装包：

> ⚠️ **从 v0.1.2 及更早版本升级到 v0.1.3：Mac 端和 Windows 端必须同时升级。** v0.1.3 使用新的加密协议 v3，与旧版互不兼容；只升级一端时，旧版 Mac 会一直显示「正在搜索」。两端都升级后会用原配对码自动完成一次性配对，无需任何操作。

- **macOS**（支持 **Apple Silicon `arm64`** 与 **Intel `x86_64`**，要求 **macOS 13.0+**）：
  - **推荐 · 一行命令安装（免苹果未公证弹窗）**：
    ```bash
    curl -fsSL https://raw.githubusercontent.com/CapriceStarStudio/SayWarp/main/mac/install.sh | bash
    ```
  - **正式 DMG 镜像**：下载 `SayWarp-macOS-Universal.dmg`，双击将 `SayWarp.app` 拖入 `Applications`。
  - **绿色便携版**：下载 `SayWarp-macOS-Universal.zip`，解压后直接双击 `SayWarp.app` 即可运行。
  - *注：因开源项目未购买苹果开发者年费公证，通过浏览器下载的 `.dmg` / `.zip` 首次双击若提示拦截，请点 **完成（Done）** → **系统设置 → 隐私与安全性** 滑到底部点 **仍要打开（Open Anyway）**；或在终端执行一次 `xattr -cr /Applications/SayWarp.app`。*
- **Windows**（支持 **Windows 10 / 11 `x64`**，内置 `.NET Framework 4.8` 零额外运行库）：
  - **推荐 · 正式安装版**：下载并运行 **`SayWarp-Windows-Setup.exe`**（标准安装向导，自动创建**桌面快捷方式**、**开始菜单**与标准卸载项，配置自动存于 `%AppData%\SayWarp\`，覆盖升级不丢配对码）。
  - **绿色便携版**：下载 **`SayWarp-Windows-Portable.zip`**，解压后直接双击 `SayWarp.exe` 即可无黑窗运行（配置存于同目录 `config.json`）。
  - *注：开源未签名程序首次运行若弹出 Windows SmartScreen 蓝窗，点「**更多信息 → 仍要运行**」；防火墙提示请允许**专用网络**。*

## 3 步开始使用

1. **启动 Windows 端**：双击 `SayWarp.exe`，首次运行会自动生成 8 位随机配对码并弹出配对卡片，点击「一键复制配对码」。
2. **启动 Mac 端**：打开 `SayWarp.app`，在首次配对窗口粘贴 8 位配对码、选择你平时主要说话的电脑（默认 `Mac 输出 → Windows 接收`），IP 保持 `auto` 自动局域网发现，点「保存并连接」。
3. **跨屏开口即打字**：鼠标滑到目标电脑点进任意输入框，像平时一样触发你的语音输入法说话——像素外星喵眼睛睁圆、天线亮起波纹，实时字幕与最终文字直接跃迁到光标处。

## 常见问题（FAQ）

**为什么首次运行会弹出系统安全提示（macOS Gatekeeper / Windows SmartScreen）？安全吗？**  
这是所有未购买商业代码签名证书（Apple 公证年费 / Windows 代码签名证书）的免费开源软件都会遇到的正常提示，不代表软件存在安全风险：
- **构建完全透明可溯源**：Releases 中所有安装包均由公开的 [GitHub Actions 流水线](.github/workflows/release.yml) 直接从本仓库源码自动编译产出，任何人都可以查看完整构建日志。
- **100% 开源且零第三方依赖**：核心代码体量极小（Windows 端仅 1 个 [`win/Program.cs`](win/Program.cs)，macOS 端仅 8 个原生 Swift 文件），不含任何混淆或外部二进制依赖。
- **欢迎直接审计与本机自编译**：如果你更信任自己编译的结果，可以审查源码后在 10 秒内直接用系统自带编译器自行构建（Windows 无需安装任何开发工具，双击 `win\build.bat` 即可生成）。

**SayWarp 是语音输入法吗？需要折腾虚拟声卡或 Docker 吗？**  
不是。SayWarp 不替代你喜欢的语音输入法，也不碰系统音频路由，它只负责把外部语音输入法转写出来的文字安全传送到另一台电脑的光标处。

**会和 Oink / Deskflow / Barrier 等 KVM 键鼠共享软件冲突吗？**  
完全不冲突，SayWarp 正是为配合这些 KVM 软件而设计的。它在 Windows 端仅追踪真实光标与输入框焦点，避免物理鼠标透传时的误触发闪窗。

**为什么默认模式不需要 Mac「辅助功能」权限，反向模式需要？**  
在 `Mac 输出 → Windows 接收` 模式下，Mac 端只通过自己的前台隐形窗口接收输入法文本，不做全局键盘监听，因此 **0 特殊权限**；仅当你切到 `Windows 输出 → Mac 接收` 或 `自动双向` 时，Mac 端作为接收方才需要辅助功能权限来模拟 `Cmd+V` 上屏。

**同 Wi-Fi 下别人能窃听或往我电脑乱发文字吗？**  
不能。首次配对码仅一次性用于 `PBKDF2-HMAC-SHA256`（200,000 轮）认证；配对成功后立即切换为 256 位随机长期密钥（分别由 macOS 钥匙串和 Windows DPAPI 保护）并严格绑定双方设备 ID——客户端绝不会向未绑定设备发送任何鉴权证明，防止伪造服务端嗅探或离线破解。所有业务帧均采用每会话独立 `AES-256-CBC + HMAC-SHA256` 加密与严格单调序号防重放，仅放行局域网私网 IP，且接收方支持随时关闭「允许对端在粘贴后按回车」。

**支持多台 Mac 或多台 Windows 吗？**  
`v0.1.x` 专注打磨 **1 台 Mac ↔ 1 台 Windows** 的极致稳定性；`Mac ↔ Mac` / `Windows ↔ Windows` 同系统互联与多机自动路由已在路线图中。

## 自行编译

- **macOS**：`cd mac && chmod +x build.sh package_dmg.sh && UNIVERSAL=1 ./build.sh && ./package_dmg.sh`
- **Windows**：双击 `win\build.bat`（自动调用系统自带 `.NET 4.8 csc.exe`，1 秒生成单文件 `SayWarp.exe`；加 `--console` 参数可开启调试控制台）

## 路线图与文档

- **v0.1.x（当前 v0.1.3）**：1 Mac ↔ 1 Windows 三模式双向传送、精准输入框检测、实时字幕映射胶囊、端到端加密 v3（一次性配对 + 长期密钥设备绑定）、像素外星喵动效、Windows 安装版 + 便携版、macOS `.dmg` / `.zip` + 一行安装脚本、隐私脱敏诊断日志
- **v0.2.x（计划）**：`Mac ↔ Mac` 与 `Windows ↔ Windows` 同系统双机互联、全局快捷键翻转/暂停
- **v1.0.0（远景）**：多机矩阵（1 拖 N 跟随焦点自动路由）与手机伴侣端

更多细节请查阅：[设计理念 (DESIGN.md)](docs/DESIGN.md) · [技术架构与协议 (ARCHITECTURE.md)](docs/ARCHITECTURE.md) · [更新日志 (CHANGELOG.md)](CHANGELOG.md) · [参与贡献 (CONTRIBUTING.md)](CONTRIBUTING.md)

## 开源协议

基于 [MIT License](LICENSE) 开源。在真实环境中试用并通过 [Issues](https://github.com/CapriceStarStudio/SayWarp/issues) 反馈体验与建议，就是对本项目最大的支持！
