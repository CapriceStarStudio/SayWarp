# SayWarp 技术架构与协议规范（ARCHITECTURE）

## 1. 系统整体架构

```mermaid
flowchart LR
    subgraph MAC["macOS 端 (原生 Swift Universal App)"]
        M_IME["任意 Mac 语音输入法\n(豆包 / SayAll / 听写)"]
        M_HUD["CatchWindow\n(按需隐形胶囊 0.01 -> 1.0)"]
        M_FM["FocusMonitor\n(光标 & 前台应用监听)"]
        M_PASTE["MacPasteHelper\n(NSPasteboard + CGEvent Cmd+V)"]
        M_NET["NetworkClient\n(双队列全双工 + UDP 发现)"]
        M_CRYPTO["WarpCrypto v3\n(CommonCrypto / Keychain)"]
    end

    subgraph LAN["局域网 (TCP 38765 / UDP 38766)"]
        ENC["AES-256-CBC + HMAC-SHA256\nEncrypt-then-MAC 加密长连接"]
    end

    subgraph WIN["Windows 端 (C# WinForms 单文件 SayWarp.exe，.NET Framework 4.8)"]
        W_CRYPTO["SayWarpCryptoWin v3\n(.NET Cryptography / DPAPI)"]
        W_SRV["TCP Server & UDP Responder\n(私网 IP 白名单)"]
        W_FM["FocusMonitorLoop\n(GetCursorPos + Foreground)"]
        W_PASTE["STA PasteWorkerLoop\n(Clipboard + SendInput Ctrl+V)"]
        W_HUD["WinCatchForm\n(反向模式隐形发件舱)"]
        W_IME["任意 Windows 语音输入法\n(Win+H / 豆包 / 搜狗)"]
    end

    M_IME --> M_HUD --> M_NET
    M_FM <--> M_NET
    M_NET --> M_PASTE
    M_NET <--> M_CRYPTO <--> ENC <--> W_CRYPTO <--> W_SRV
    W_SRV --> W_PASTE
    W_FM <--> W_SRV
    W_IME --> W_HUD --> W_SRV
```

## 2. 目录与模块映射

```text
SayWarp/
├── assets/
│   └── icon.png                 # 外星喵脑电波天线原始高清图标
├── mac/
│   ├── build.sh                 # Universal (arm64 + x86_64) 编译与 .icns 打包脚本
│   ├── package_dmg.sh           # 打包 .dmg 与便携 .zip
│   ├── install.sh               # 一行命令安装脚本（免 Gatekeeper 弹窗）
│   ├── Resources/
│   │   └── AppIcon.png          # macOS 圆角规范 1024x1024 图标资源
│   └── Sources/
│       ├── Crypto.swift         # v2 加密协议 (PBKDF2 / 双向握手 / AES-CBC / HMAC)
│       ├── Config.swift         # 配置读写 (~/Library/Application Support/SayWarp/config.json, 0600)
│       ├── LaunchAtLogin.swift  # LaunchAgent 登录自启管理
│       ├── FocusMonitor.swift   # Mac 光标移动与前台切换监听
│       ├── PasteHelper.swift    # Win -> Mac / Auto 模式 Cmd+V 自动粘贴与剪贴板恢复
│       ├── CatStatusIcon.swift  # 菜单栏方团子外星喵矢量图标与收发波纹动画
│       ├── NetworkClient.swift  # UDP 局域网发现 + 双队列加密 TCP 客户端
│       └── main.swift           # 菜单栏 UI、双向协调、按需隐形胶囊浮窗、防抖发送
├── win/
│   ├── Program.cs               # 完整 Windows 端 C# 源码（加密引擎 + 像素托盘 + 实时字幕 + 粘贴引擎）
│   ├── app.manifest             # Windows HiDPI (PerMonitorV2) 清晰度清单
│   ├── build.bat                # 调用系统自带 .NET 4.8 csc.exe 一键编译单文件 SayWarp.exe
│   ├── installer.iss            # Inno Setup 6 安装向导脚本（生成 SayWarp-Windows-Setup.exe）
│   ├── config.example.json      # 示例配置模板
│   └── Resources/
│       └── AppIcon.ico          # 7 档分辨率像素星空外星喵图标（自动嵌入 SayWarp.exe）
├── docs/
│   ├── DESIGN.md                # 设计文档与安全威胁模型
│   └── ARCHITECTURE.md          # 本文档
└── .github/workflows/
    └── release.yml              # GitHub Actions 自动打包发布流水线
```

## 3. 局域网自动发现协议（UDP 38766）

- Mac 端遍历所有活跃且支持广播的 IPv4 网卡广播地址（含 `255.255.255.255`），向 UDP `38766` 发送探测包：`SAYWARP_DISCOVER_V3`。
- Windows 端校验来源为私网/回环 IP 后，回复：`SAYWARP_V3:<tcpPort>:<device_id>`（例如 `SAYWARP_V3:38765:00112233445566778899aabbccddeeff`）。
- Mac 端在 **700ms** 窗口内收集所有合法回复并提取对端 IP、端口与 `device_id`：
  - **已绑定对端时**：只连接 `device_id` 与本地已绑定记录完全匹配的主机；若 700ms 内未收到匹配回复，则回退尝试该对端上次成功连接的 IP。
  - **未绑定（配对模式）时**：优先连接探测回复中的候选主机（或用户手动指定的 IP）。

## 4. v3 端到端加密握手与帧格式（TCP 38765）

所有 TCP 消息均采用 **NDJSON**（每行一条完整 UTF-8 JSON，以 `\n` 结尾）。

### 4.1 设备身份与两种主密钥来源

1. **设备 ID 与名称**：每台设备首次启动生成随机 16 字节 `device_id`（32 位小写十六进制）持久化保存，并在握手/配对消息中附带 `device_name`（本机主机名，供多机演进显示，可为空）。
2. **首次配对主密钥（仅配对一次使用）**：
   - 配对码标准化：`normCode = trim(pairingCode).toUpperCase()`。
   - `masterKey = PBKDF2_HMAC_SHA256(password = UTF8(normCode), salt = UTF8("SayWarp-v3-Pair"), iterations = 200000, dkLen = 32)`。
3. **长期绑定主密钥（日常重连使用）**：
   - 首次配对成功后，Windows 生成 256 位（32 字节）随机长期密钥 `ltk`，通过加密通道下发并完成绑定。
   - 之后所有连接直接使用 `masterKey = ltk`（不再走 PBKDF2），并严格校验对端 `server_id` / `client_id`。
   - **密钥存储**：Mac 端 `ltk` 存入系统钥匙串（`Security` 框架，`kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`；仅钥匙串写入失败时回退至 `0600` 配置文件）；Windows 端使用 `DPAPI`（`ProtectedData.Protect`，`DataProtectionScope.CurrentUser`）加密后存入本地配置。两端的 `peers` 配置均采用列表结构，为后续多机绑定预留结构。

### 4.2 双向挑战-响应与配对绑定握手

1. **Challenge（Server → Client）**：
   - `{"type":"challenge","v":3,"nonce":"<b64 16B>","server_id":"<device_id>","device_name":"<hostname>","pairing":true|false}`
   - 若 Mac 端已绑定对端但 `server_id` 与本地绑定不一致，**直接断开连接，绝不发送 `auth` / `proof`**。
   - 若 `v != 3`，双方拒绝兼容旧版 v2。
2. **会话密钥派生（双方使用 `-v3` 域分离标签）**：
   - `combined = serverNonce || clientNonce`
   - `seed = HMAC_SHA256(masterKey, combined)`
   - `encKey = HMAC_SHA256(seed, "saywarp-enc-v3")`
   - `macKey = HMAC_SHA256(seed, "saywarp-mac-v3")`
   - `clientProof = HMAC_SHA256(macKey, "client-auth-v3" || combined)`
   - `serverProof = HMAC_SHA256(macKey, "server-auth-v3" || combined)`
3. **一次性配对绑定（`mode = "pair"`，仅 Windows 处于配对模式时允许）**：

```mermaid
sequenceDiagram
    participant M as Mac Client
    participant W as Windows Server (Pairing Mode)

    M->>W: TCP Connect (Port 38765)
    W->>M: {"type":"challenge","v":3,"nonce":...,"server_id":...,"device_name":...,"pairing":true}
    Note over M: 使用 PBKDF2-v3(200,000 轮) 派生会话密钥与 clientProof
    M->>W: {"type":"auth","v":3,"mode":"pair","client_id":...,"device_name":...,"client_nonce":...,"proof":...}
    Note over W: 常量时间校验 clientProof；若未处配对模式或校验失败则返回 auth_fail
    W->>M: {"type":"auth_ok","proof":"<b64 serverProof>"}
    Note over M: 常量时间校验 serverProof
    W->>M: [加密帧] {"type":"pair_bind","ltk":"<b64 32B>","server_id":...,"device_name":...}
    Note over M: 校验 server_id，仅在内存中暂存 ltk（暂不写盘、不清空配对码）
    M->>W: [加密帧] {"type":"pair_bind_ack","client_id":...,"device_name":...}
    Note over W: DPAPI 加密保存 ltk 与 client_id（SaveConfig），退出配对模式<br/>（保存前任一步失败则直接断开，不发 pair_done）
    W->>M: [加密帧] {"type":"pair_done","server_id":...}
    Note over W: 关闭当前配对连接
    Note over M: 5 秒内收到合法 pair_done 且 server_id 一致，才写入 Keychain 与 peers[0] 并清空配对码，<br/>随后重连进入 bind 模式；超时/断开/校验失败则丢弃内存 ltk、保留配对码自动重试
```

4. **日常绑定重连（`mode = "bind"`）**：

```mermaid
sequenceDiagram
    participant M as Mac Client
    participant W as Windows Server (Bound)

    M->>W: TCP Connect (Port 38765)
    W->>M: {"type":"challenge","v":3,"nonce":...,"server_id":...,"device_name":...,"pairing":false}
    Note over M: 校验 server_id == 已绑定 peer.deviceId（不匹配直接断开不发 proof）<br/>masterKey = Keychain LTK (256-bit)
    M->>W: {"type":"auth","v":3,"mode":"bind","client_id":...,"device_name":...,"client_nonce":...,"proof":...}
    Note over W: 按 client_id 查找 DPAPI 加密保存的 LTK 并常量时间校验 clientProof
    W->>M: {"type":"auth_ok","proof":"<b64 serverProof>"}
    Note over M: 常量时间校验 serverProof，双方进入全双工加密帧状态
```

### 4.3 加密数据帧结构

握手完成后，所有业务 JSON 必须封装在如下信封中传输：

```json
{
  "s": 1,
  "iv": "<Base64 16-byte random IV>",
  "ct": "<Base64 AES-256-CBC(PKCS7) ciphertext>",
  "mac": "<Base64 HMAC-SHA256>"
}
```

- **方向字节（防跨方向反射）**：
  - Mac → Windows：`dir = 0x01`
  - Windows → Mac：`dir = 0x02`
- **MAC 计算（Encrypt-then-MAC）**：
  - `mac = HMAC_SHA256(macKey, [dir] || uint64_big_endian(s) || iv || ct)`
- **防重放校验**：
  - 接收方维护严格单调递增的 `lastRecvSeq`；收到帧必须满足 `s > lastRecvSeq` 且 `mac` 常量时间校验通过，才执行 AES 解密并推进 `lastRecvSeq`。

## 5. 加密载荷消息定义

| `type` | 方向 | 字段 | 用途 |
| --- | --- | --- | --- |
| `hello` | Mac → Win | `client`, `mode` | 建连后同步客户端身份与当前方向模式 |
| `hello_ack` | Win → Mac | `ok` | 确认建连就绪 |
| `set_mode` | 双向 | `mode` (`mac_to_win` / `win_to_mac` / `auto`) | 实时同步本机角色与传送方向切换 |
| `win_active` | Win → Mac | — | 通知 Mac 焦点已进入 Windows 输入框（激活 Mac 隐形舱） |
| `win_blur` | Win → Mac | — | 通知 Mac 焦点已离开 Windows 输入框（立即解除 Mac 隐形舱待命） |
| `mac_active` | Mac → Win | — | 通知 Windows 焦点在 Mac（激活 Win 隐形舱） |
| `preview` | 双向 | `text`, `phase` (`listening` / `ready` / `clear`) | 实时将正在听写的草稿文字加密映射至接收端右下角无焦点字幕胶囊 |
| `paste` | 双向 | `text`, `enter` | 请求对端将文本安全粘贴至当前光标处 |
| `paste_ack` | 双向 | `ok`, `message` | 反馈粘贴执行结果，驱动发件舱状态提示 |
| `ping` / `pong` | 双向 | — | 10 秒空闲保活心跳，异常断线 1 秒内重连 |

## 6. 并发与线程模型要点

- **Mac 端双队列解耦**：`NetworkClient` 将阻塞式 `recv()` 置于 `readQueue`，所有加密发送（`paste`、`mac_active`、`set_mode`、`ping`）置于独立 `sendQueue`，彻底避免读阻塞导致发包死锁。
- **Windows 端线程隔离**：
  - 主 UI 线程（STA）：托管托盘 `NotifyIcon`、日志窗口、以及 `WinCatchForm` 隐形发件舱。
  - `PasteWorkerLoop`（独立 STA 线程）：通过 `BlockingCollection` 串行执行剪贴板读写与 `SendInput(Ctrl+V)`，避免多线程竞争系统剪贴板。
  - `HandleClient` 退出清理采用 `object.ReferenceEquals(_activeSession, mySession)` 保护，防止旧连接断开时误清空新连接会话。
  - 连接与鉴权防护：未完成握手的并发连接上限为 4 个（超限直接关闭，不创建线程）；握手阶段读写超时 5 秒（鉴权通过后切为 25 秒读 / 3 秒写）；鉴权失败采用全局指数退避（1s → 2s → 4s → 8s → 16s → 30s 上限），退避期间拒绝新连接，任一次鉴权成功或用户手动重新配对后清零。
