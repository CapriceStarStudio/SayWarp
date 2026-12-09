# SayWarp（跨电脑语音文字传送门）

Mac ↔ Windows 双机共用一套键鼠时，把一台电脑上语音输入法转写出的文字，经局域网端到端加密送到另一台电脑的光标处。本身不做语音识别。开源（MIT），给使用 KVM 键鼠共享软件的双机用户用。
本仓库在 CapriceStarStudio 工作区里时，总规则见 `CapriceStarStudio/CLAUDE.md`，大类规则见上一级 `Software/CLAUDE.md`。

管理会话：未启用

## 当前状态

- 2026-11-29 发布 v0.1.0 开源首版和 v0.1.1（双端安装版 + 便携版）；2026-11-30 发布 v0.1.2（Windows 粘贴加固、脱敏诊断日志）
- 2026-11-30 补齐工作室项目规范文件；完成架构审查。下一步：v0.1.3 安全加固（A1 → A2 → A3，Gemini 做、Claude 复审），任务卡见 `Studio/Review_2026-11-30_架构审查.md`
- 2026-12-08 v0.1.3 安全加固完成（协议 v3：一次性配对 + 256 位长期密钥设备绑定、`pair_done` 两端同步确认、握手限速），A1–A3 均由 Claude 复审通过。下一步：发布 v0.1.3，然后讨论 v0.2（多机路由见 `Studio/Decisions.md` D-10，复审遗留 R5、R6）

## 先读哪些文档

不要每次全读，按任务挑：

| 什么时候 | 读什么 |
|---|---|
| 每次开始 | `Studio/Milestones.md`（当前在做哪一项；只在工作室本地） |
| 派活、选模型 | `Studio/岗位分配.md` |
| 需求和范围 | `Studio/Requirements.md` |
| 已定和待定的决定 | `Studio/Decisions.md` |
| 做 v0.1.3 任务、复审 | `Studio/Review_2026-11-30_架构审查.md` |
| 改加密、握手、消息格式 | `docs/ARCHITECTURE.md`（协议正本） |
| 改交互、焦点判断、安全边界 | `docs/DESIGN.md` |

## 目录

```
SayWarp/
  CLAUDE.md            本文件：项目规则（正本，公开）
  AGENTS.md            给 Codex 等读，由 StudioTools/sync-agents.sh 生成，不手改；含工作室内部规则，不进 Git
  README.md / README.en.md   对外说明（中英文保持一致）
  CHANGELOG.md         版本记录
  CONTRIBUTING.md      贡献约定（零依赖、C# 5.0 语法、文件编码）
  docs/                对外文档：DESIGN.md（设计与威胁模型）、ARCHITECTURE.md（架构与协议）
  mac/                 macOS 端：Sources/ 8 个 Swift 文件，build.sh、package_dmg.sh、install.sh
  win/                 Windows 端：Program.cs 单文件，build.bat、installer.iss、app.manifest
  assets/              图标原图
  .github/workflows/release.yml   打 v* 标签后自动构建并发布 Releases
  Studio/              工作室内部资料，不进 Git（见「规矩」）
    Milestones.md、Decisions.md、Requirements.md、岗位分配.md、Claude项目指令.md
    Discussions/       本项目的讨论纪要（按 StudioManager 的存档规则）
    _Archive/          不再使用的资料
  _to_delete/          准备删除的东西，Jack 确认后再删（不进 Git）
```

## 常用命令

```bash
# macOS 端（在 Mac 上）
cd mac && UNIVERSAL=1 ./build.sh && open SayWarp.app
./package_dmg.sh                 # 打包 .dmg

# Windows 端（在 Windows 上）
win\build.bat                    # 生成 win\SayWarp.exe；SayWarp.exe --console 看实时日志

# 发布：改好版本号、CHANGELOG 后
git tag v0.1.3 && git push origin main --tags && git push github main --tags
```

## 规矩

- **这是公开仓库**：`github` 远端推送后全世界可见。工作室内部资料（里程碑、决策、岗位分配、讨论纪要、`AGENTS.md`）放 `Studio/` 或本地，已在 `.gitignore` 里；不要把它们加进 Git，也不要在公开文件里写内网地址、账号、配对码
- **远端**：`origin` 是工作室 Gitea（正本），`github` 是公开仓库（目前手动推送两边）
- **对外文档用小写 `docs/`**，工作室规范里的 `Docs/` 在本项目改名为 `Studio/`：macOS 文件系统不区分大小写，两个会撞成同一个文件夹
- **零第三方运行时依赖**：Mac 只用系统框架；Windows 只用系统自带 .NET Framework 4.8 的 `csc.exe`，`Program.cs` 保持 C# 5.0 语法（详见 `CONTRIBUTING.md`）
- **协议两端必须同步改**：加密、握手、消息类型、端口任何一处改动，`mac/Sources/` 和 `win/Program.cs` 一起改，并更新 `docs/ARCHITECTURE.md`
- **日志不落敏感内容**：日志里绝不写语音原文和配对码
- **改版本号要改齐**（共 9 处）：`win/Program.cs`（AssemblyVersion、AssemblyFileVersion、启动日志）、`win/app.manifest`、`win/installer.iss`、`mac/build.sh`（CFBundleShortVersionString，以及构建号 CFBundleVersion 每版加 1）、`mac/Sources/main.swift`（启动日志）、`.github/workflows/release.yml`（`$ver` 默认值）、`CHANGELOG.md`、README 路线图。改完用 `grep -rn "旧版本号" win mac/Sources mac/*.sh .github README*.md` 确认没有漏的
- 中英文 README 保持一致，改一边同步另一边

## 给 Codex 的补充

> 没有就保留这一句。

## 已知的坑

- `win/Program.cs` 要保持 UTF-8 with BOM + CRLF，`win/build.bat` 要保持 UTF-8 无 BOM + CRLF，否则中文乱码或编译失败
- Windows 端判断"焦点在哪台电脑"不能用 `GetLastInputInfo()`：KVM 透传键鼠时它会一直刷新，导致误判闪窗（见 `docs/DESIGN.md` 3.3）
