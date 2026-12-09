# Changelog

All notable changes to **SayWarp** will be documented in this file.

## [v0.1.3] - 2026-12-08

安全加固版本：修复「局域网内假冒 Windows 端可离线破解配对码，进而远程向光标处粘贴并回车」的风险。

> ⚠️ **Mac 端与 Windows 端必须同时升级。** v0.1.3 使用加密协议 v3，与 v0.1.2 及更早版本互不兼容；只升级一端时，旧版 Mac 在自动发现模式下会一直显示「正在搜索」。两端都升级后，会用原配对码自动完成一次性配对，无需任何操作。

### Security
- **一次性配对 + 256 位长期密钥（协议 v3）**：配对码只在首次配对时使用（`PBKDF2-HMAC-SHA256` 提高到 200,000 轮）；配对成功后，Windows 在加密通道内下发 256 位随机长期密钥，之后的握手全部使用长期密钥，离线猜配对码不再有意义。
- **绑定对端设备**：双端各自生成随机设备 ID。Mac 已绑定时，只连接设备 ID 匹配的 Windows；握手时对方身份不符就直接断开，不发送任何鉴权证明。
- **密钥安全存储**：Mac 端长期密钥存入系统钥匙串，Windows 端用 DPAPI（当前用户）加密保存；日志不记录长期密钥、配对码和语音原文。
- **配对确认两端同步**：新增 `pair_done` 确认帧，Windows 保存成功后才通知 Mac，Mac 收到确认后才保存绑定，避免两端状态不一致。
- **握手限速**：Windows 端未完成握手的连接最多 4 个、握手阶段 5 秒超时；鉴权连续失败按 1 秒到 30 秒指数退避。

### Added
- 双端菜单新增「允许对端在粘贴后按回车」（接收方本地开关，默认开启）。
- 双端菜单新增「重新配对 / 解除绑定」。
- 协议测试向量 `docs/test-vectors.json` 与双端自检（`bash mac/selftest.sh`、`SayWarp.exe --selftest docs\test-vectors.json`）。

## [v0.1.2] - 2026-11-30

增强微信与 KVM 跨机剪贴板场景下的上屏稳定性，并新增双端隐私安全落盘诊断日志。

### Improved & Added
- **Windows 粘贴链路加固**：剪贴板写入重试从 150ms 放宽至 450ms（10 次 OLE `Clipboard.SetText` + 5 次原生 Win32 `OpenClipboard/SetClipboardData` 强写回退），并将粘贴等待超时放宽至 5 秒，显著降低微信、Oink/Deskflow 共享剪贴板并发锁死时的偶发上屏失败。
- **双端隐私脱敏诊断日志（512 KB 自动轮转）**：
  - Windows 端在 `config.json` 同目录自动记录 `saywarp.log`，托盘菜单新增「打开诊断日志 (saywarp.log)」。发生上屏失败时自动记录失败阶段、Win32 错误码、当前前台窗口进程/类名，以及当前锁住剪贴板的占用进程名（`GetOpenClipboardWindow`）。
  - macOS 端自动记录至 `~/Library/Logs/SayWarp.log`，菜单栏新增「打开诊断日志 (SayWarp.log)」。
  - 落盘日志严格脱敏，绝不将用户语音原文或 8 位配对码写入磁盘。

## [v0.1.1] - 2026-11-29

完善双端安装体验，为 Windows 与 macOS 同时提供「正式安装版 + 绿色便携版」。

### Added
- **Windows 正式安装向导（`SayWarp-Windows-Setup.exe`）**：基于 Inno Setup 6 构建，默认免管理员权限安装到用户目录，内置勾选创建**桌面快捷方式**、**开始菜单**、可选开机自启与标准系统卸载程序；安装版自动将 `config.json` 持久保存至 `%AppData%\SayWarp\`，后续覆盖升级不丢配对码。
- **Windows 绿色便携版（`SayWarp-Windows-Portable.zip`）**：保留单文件免安装版本，解压双击 `SayWarp.exe` 即可运行，配置保存在同目录。
- **macOS 绿色便携包（`SayWarp-macOS-Universal.zip`）与一键安装脚本（`mac/install.sh`）**：除 `.dmg` 外同步发布 `.zip` 便携直开包，以及免 Gatekeeper 弹窗的终端一行安装脚本。

## [v0.1.0] - 2026-11-29

首个公开开源版本，聚焦 **1 台 Mac ↔ 1 台 Windows** 零依赖、端到端加密的跨电脑语音文字传送。

### Added
- **Mac ↔ Windows 三模式角色协同**：支持 `Mac 输出 → Windows 接收（推荐）`、`Windows 输出 → Mac 接收` 以及 `自动双向（跟随鼠标焦点）`，首次配对弹窗即可选择角色，平时双端菜单一键切换并实时同步。
- **零第三方运行时依赖**：
  - macOS 端为原生 Swift Universal 通用包（原生支持 Apple Silicon `arm64` 与 Intel `x86_64`），默认 `Mac → Win` 模式无需任何辅助功能权限。
  - Windows 端为单文件原生 GUI 可执行程序 `SayWarp.exe`（仅 ~200 KB，内嵌像素外星喵多分辨率 `.ico` 与 HiDPI 清单，基于 Windows 自带 `.NET Framework 4.8` 编译，支持 `--console` 调试参数与一键开机自启）。
- **端到端加密协议 v2**：
  - 首次运行自动生成 8 位随机配对码（无硬编码默认密钥）；
  - `PBKDF2-HMAC-SHA256`（10,000 轮）主密钥派生 + 16 字节随机 Nonce 双向挑战-响应鉴权；
  - 每会话独立 `AES-256-CBC` + `HMAC-SHA256`（Encrypt-then-MAC）+ 严格单调序号防重放 + 局域网私网 IP 白名单 + 鉴权失败限速。
- **按需隐形胶囊与无感剪贴板保护**：待命时 `0.01` 透明度不遮挡屏幕，说话时平滑浮现确认状态、上屏后自动淡出，并自动备份恢复原剪贴板内容；内置 `200ms / 300ms / 600ms` 防抖档位与粘贴后自动回车开关。
- **黑曜石荧光方团子外星喵视觉体系**：
  - 原创 `AppIcon.icns` 桌面图标与双端矢量托盘/菜单栏图标；
  - 平时待机为平切微眯眼，说话发射/接收上屏瞬间睁圆亮荧光眼并伴随天线收发波纹动画。
- **休眠/息屏唤醒自愈重连**：Mac 端与 Windows 端均监听系统休眠唤醒与锁屏解锁事件，并配备双向心跳看门狗（Mac 16 秒无有效回包强制断开重连 + Windows 25 秒读超时与 TCP/UDP 监听自愈），彻底杜绝息屏唤醒后的半开僵尸连接。
- **精准 Windows 输入框焦点检测（Win32 Caret + UI Automation）**：默认开启「仅在聚焦输入框时唤醒语音」，仅当 Windows 真正点进可编辑输入框（微信、Chrome/Edge、VS Code、Word、记事本、终端等）时才激活 Mac 隐形发件舱；离开输入框时立刻下发 `win_blur` 解除待命，防止在桌面或浏览网页时误按语音键触发识别。
- **对端屏幕实时字幕映射胶囊（双向支持）**：在 Mac 上说话时，正在听写与传送的文字会通过加密通道实时映射到 Windows 屏幕右下角的黑曜石无焦点穿透字幕胶囊中（`WS_EX_NOACTIVATE | WS_EX_TRANSPARENT`，绝不抢占微信/IDE 输入光标，上屏后自动淡出）；反向 `Win → Mac` 模式同样支持在 Mac 右下角无焦点展示，双端均可一键开关。
- **首次与失效配对码自动引导**：Windows 端重装/首次生成新配对码或检测到 Mac 持旧配对码握手失败时，自动弹出黑曜石配对卡片（支持一键复制、配对成功自动关闭）；Mac 端检测到旧配对码失效时自动弹出更新引导窗口，不再静默失败。
- **完整文档与 CI 自动发布**：提供中英双语 README、设计文档、架构协议文档与 GitHub Actions Tag 自动打包流水线。
