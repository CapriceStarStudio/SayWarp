<p align="center">
  <img src="assets/icon.png" width="128" height="128" alt="SayWarp Logo" />
</p>

<h1 align="center">SayWarp</h1>

<p align="center">
  <strong>Cross-Computer Voice-Text Portal — Keep your favorite voice IME, warp dictated text straight across Mac ↔ Windows</strong>
</p>

<p align="center">
  <a href="README.md">简体中文</a> | <strong>English</strong> ·
  <a href="https://github.com/CapriceStarStudio/SayWarp/releases">Releases</a> ·
  <a href="docs/DESIGN.md">Design (中文)</a> ·
  <a href="docs/ARCHITECTURE.md">Architecture & Crypto (中文)</a>
</p>

---

**SayWarp** is a featherweight, zero-dependency voice-to-text bridge built for **Mac + Windows multi-computer KVM workflows** (such as [Oink](https://github.com/oinkvm/oink), Deskflow, Barrier, Synergy, and Logitech Flow).

Keep your favorite voice dictation setup (a Bluetooth voice remote + [SayAll](https://github.com/HD838A/remote-mic-app), Doubao IME, Wispr Flow, macOS Dictation, Windows `Win+H`, etc.) on one computer — no virtual audio cables, no Docker, no Python. Move your mouse to the other screen, click any text field, and speak: SayWarp streams live encrypted subtitles to a non-activating corner capsule on the screen you are looking at, pastes the final text straight at your cursor, and restores your original clipboard.

## Highlights

- **Zero External Runtime Dependencies**: Native Swift Universal `.dmg` on macOS (`arm64` + `x86_64`) and a ~200 KB single-file native `SayWarp.exe` on Windows (`.NET Framework 4.8` built into Windows 10/11).
- **Smart Input-Box Detection**: On Windows, SayWarp arms only when you focus an actual editable text field (Chrome/Edge, VS Code, WeChat, Word, Notepad, Terminal, etc.) and disarms the moment you click away.
- **Live Mirrored Subtitle Capsule**: Shows real-time dictation right in the bottom-right corner of the receiving screen (click-through, never steals focus) with a matching pixel-art alien-cat status animation.
- **3-Mode Bidirectional Sync**: Choose `Mac → Win` (recommended, zero macOS permissions), `Win → Mac`, or `Auto Bidirectional` right during pairing, and switch anytime from either machine.
- **End-to-End Encrypted (v3), Device-Bound & Sleep-Resilient**: the 8-char pairing code is used only once for first pairing; afterwards both sides handshake with a random 256-bit long-term key bound to the paired device (stored in the macOS Keychain / Windows DPAPI). Per-session `AES-256-CBC` + `HMAC-SHA256`, monotonic replay protection, private-LAN allowlist, handshake rate limiting, and automatic reconnect after sleep/wake.

## Install

Download installers from [GitHub Releases](https://github.com/CapriceStarStudio/SayWarp/releases):

> ⚠️ **Upgrading from v0.1.2 or earlier to v0.1.3: upgrade the Mac and the Windows app together.** v0.1.3 uses the new v3 protocol and is not compatible with older versions; if only one side is upgraded, an old Mac will stay on "Searching". Once both sides are upgraded they pair automatically using your existing pairing code — no action needed.

- **macOS** (**Apple Silicon `arm64`** & **Intel `x86_64`**, **macOS 13.0+**):
  - **Recommended · One-line install (no Gatekeeper warning)**:
    ```bash
    curl -fsSL https://raw.githubusercontent.com/CapriceStarStudio/SayWarp/main/mac/install.sh | bash
    ```
  - **Standard DMG**: Download `SayWarp-macOS-Universal.dmg` and drag `SayWarp.app` into `Applications`.
  - **Portable ZIP**: Download `SayWarp-macOS-Universal.zip`, extract, and double-click `SayWarp.app` directly.
  - *Note: Because this free open-source build is not Apple-notarized, if macOS shows "Not Opened" for browser-downloaded `.dmg`/`.zip`, click **Done** → open **System Settings → Privacy & Security**, scroll down and click **Open Anyway** (or run `xattr -cr /Applications/SayWarp.app` once).*
- **Windows** (**Windows 10 / 11 `x64`**, zero extra runtimes):
  - **Recommended · Standard Installer**: Download and run **`SayWarp-Windows-Setup.exe`** (modern setup wizard with **Desktop shortcut**, **Start Menu** entry, clean uninstaller, and persistent `%AppData%\SayWarp\config.json` across upgrades).
  - **Portable ZIP**: Download **`SayWarp-Windows-Portable.zip`**, extract, and double-click `SayWarp.exe` directly.
  - *Note: If SmartScreen says "Windows protected your PC", choose **More info → Run anyway**; allow **Private networks** if Windows Firewall prompts.*

## Quick Start

1. **Launch `SayWarp.exe` on Windows**: Copy the auto-generated 8-character pairing code from the pairing card.
2. **Launch `SayWarp.app` on Mac**: Paste the pairing code, pick your primary speaking role (`Mac → Win` by default), keep host as `auto`, and click Save.
3. **Click any input box & speak**: The pixel alien cat wakes up, beams live subtitles to the target screen, and warps your text right into the cursor.

## FAQ

**Why do macOS Gatekeeper / Windows SmartScreen warn on first launch? Is it safe?**  
This is standard for free open-source software that has not purchased commercial code-signing certificates (Apple notarization / Windows EV certificate), and does not indicate malware:
- **Public, reproducible CI builds**: Every release binary is compiled directly from this repository's source code via our public [GitHub Actions workflow](.github/workflows/release.yml) with full build logs visible to anyone.
- **100% open-source, zero third-party dependencies**: The entire codebase is compact and easy to audit — a single [`win/Program.cs`](win/Program.cs) on Windows and 8 native Swift files on macOS.
- **Verify or build it yourself in seconds**: Prefer not to run prebuilt binaries? Inspect the source and build locally with built-in OS compilers (no IDE or external SDK required on Windows — just run `win\build.bat`).

**Is SayWarp a speech recognition engine? Do I need virtual audio drivers or Docker?**  
No. SayWarp bridges the transcribed text from whatever external voice IME you already use, keeping latency tiny and audio untouched.

**Does it conflict with Oink / Deskflow / Barrier?**  
Not at all — it is built specifically to pair with software/hardware KVMs.

**Why does `Mac → Win` need zero macOS permissions while `Win → Mac` asks for Accessibility?**  
In `Mac → Win` mode, Mac only captures text inside its own invisible key window. Only when Mac acts as a receiver (`Win → Mac` or `Auto`) does macOS require Accessibility permission to simulate `Cmd+V`.

**Can someone on the same Wi-Fi eavesdrop or inject text into my computer?**  
No. The 8-character pairing code is used only once during initial pairing (`PBKDF2-HMAC-SHA256`, 200,000 iterations). Once paired, both sides exchange a 256-bit random long-term key (protected by macOS Keychain and Windows DPAPI) and bind strictly to each other's `device_id` — the client disconnects immediately without ever sending an auth proof to an unbound/spoofed host. Every payload frame uses per-session `AES-256-CBC + HMAC-SHA256` (Encrypt-then-MAC) with monotonic anti-replay counters, private-LAN IP allowlisting, and a local receiver toggle for remote Enter-after-paste.

**Does it support Mac ↔ Mac or multiple Windows machines?**  
`v0.1.x` focuses on rock-solid `1 Mac ↔ 1 Windows` relaying. Peer-to-peer `Mac ↔ Mac` / `Win ↔ Win` (`v0.2.x`) and `1-to-N` multi-device focus routing (`v1.0.0`) are on the roadmap.

## Build from Source

- **macOS**: `cd mac && chmod +x build.sh package_dmg.sh && UNIVERSAL=1 ./build.sh && ./package_dmg.sh`
- **Windows**: Run `win\build.bat` (uses system-built-in `.NET 4.8 csc.exe` — zero SDK needed; launch with `SayWarp.exe --console` for debug logs)

## License

Released under the [MIT License](LICENSE). Feedback and bug reports via [Issues](https://github.com/CapriceStarStudio/SayWarp/issues) are always welcome!
