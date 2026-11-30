import Foundation

enum WarpMode: String, Codable {
    case macToWin = "mac_to_win"
    case winToMac = "win_to_mac"
    case auto = "auto"

    var canMacSend: Bool {
        self == .macToWin || self == .auto
    }

    var canMacReceive: Bool {
        self == .winToMac || self == .auto
    }

    var displayName: String {
        switch self {
        case .macToWin: return "Mac 输出 → Windows 接收（推荐）"
        case .winToMac: return "Windows 输出 → Mac 接收"
        case .auto: return "自动双向（跟随鼠标焦点）"
        }
    }

    var shortLabel: String {
        switch self {
        case .macToWin: return "Mac → Win"
        case .winToMac: return "Win → Mac"
        case .auto: return "Mac ↔ Win 自动"
        }
    }
}

struct WarpConfig: Codable {
    /// Windows 端局域网 IP；填 "auto" 表示局域网自动发现
    var windowsHost: String = "auto"
    /// TCP 通信端口（需与 Windows 端一致）
    var port: UInt16 = 38765
    /// 局域网自动发现 UDP 端口
    var discoveryPort: UInt16 = 38766
    /// 双方 8 位随机配对码
    var pairingCode: String = ""
    /// 角色与传送方向：mac_to_win / win_to_mac / auto
    var mode: WarpMode = .macToWin
    /// 语音文字停止变化后等待多久发送（毫秒）
    var debounceMs: Int = 300
    /// 是否自动跟随鼠标焦点切换接管接收框
    var autoSwitchFocus: Bool = true
    /// 发送文字到对端后是否顺带按回车
    var pressEnterAfterPaste: Bool = false
    /// Mac 作为接收方时，粘贴后是否恢复原剪贴板
    var restoreClipboard: Bool = true
    /// 作为接收方时，是否在屏幕右下角同步显示实时语音字幕胶囊（绝不抢焦点）
    var showMirrorHud: Bool = true

    init() {}

    /// 向前兼容解码：老版本 config.json 缺少新字段时自动使用默认值，绝不丢失已保存配对码
    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        windowsHost = try c.decodeIfPresent(String.self, forKey: .windowsHost) ?? "auto"
        port = try c.decodeIfPresent(UInt16.self, forKey: .port) ?? 38765
        discoveryPort = try c.decodeIfPresent(UInt16.self, forKey: .discoveryPort) ?? 38766
        pairingCode = try c.decodeIfPresent(String.self, forKey: .pairingCode) ?? ""
        mode = try c.decodeIfPresent(WarpMode.self, forKey: .mode) ?? .macToWin
        debounceMs = try c.decodeIfPresent(Int.self, forKey: .debounceMs) ?? 300
        autoSwitchFocus = try c.decodeIfPresent(Bool.self, forKey: .autoSwitchFocus) ?? true
        pressEnterAfterPaste = try c.decodeIfPresent(Bool.self, forKey: .pressEnterAfterPaste) ?? false
        restoreClipboard = try c.decodeIfPresent(Bool.self, forKey: .restoreClipboard) ?? true
        showMirrorHud = try c.decodeIfPresent(Bool.self, forKey: .showMirrorHud) ?? true
    }

    static var configURL: URL {
        let home = FileManager.default.homeDirectoryForCurrentUser
        return home
            .appendingPathComponent("Library/Application Support/SayWarp", isDirectory: true)
            .appendingPathComponent("config.json")
    }

    static func loadOrCreate() -> WarpConfig {
        let url = configURL
        if let data = try? Data(contentsOf: url),
           let decoded = try? JSONDecoder().decode(WarpConfig.self, from: data) {
            return decoded
        }
        let defaults = WarpConfig()
        defaults.save()
        return defaults
    }

    func save() {
        let url = Self.configURL
        let fm = FileManager.default
        try? fm.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        if let data = try? encoder.encode(self) {
            try? data.write(to: url, options: .atomic)
            try? fm.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
        }
    }
}

/// 轻量落盘诊断日志（~/Library/Logs/SayWarp.log，超过 512KB 自动轮转，不记录语音正文或配对码）
enum WarpLog {
    private static let queue = DispatchQueue(label: "com.saywarp.mac.log")
    private static let maxBytes: UInt64 = 512 * 1024
    private static let formatter: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "yyyy-MM-dd HH:mm:ss.SSS"
        return f
    }()

    static var logURL: URL {
        let home = FileManager.default.homeDirectoryForCurrentUser
        return home
            .appendingPathComponent("Library/Logs", isDirectory: true)
            .appendingPathComponent("SayWarp.log")
    }

    static func write(_ message: String) {
        let ts = formatter.string(from: Date())
        let line = "[\(ts)] \(message)\n"
        queue.async {
            let fm = FileManager.default
            let url = logURL
            let dir = url.deletingLastPathComponent()
            try? fm.createDirectory(at: dir, withIntermediateDirectories: true)
            if let attrs = try? fm.attributesOfItem(atPath: url.path),
               let size = attrs[.size] as? UInt64,
               size > maxBytes {
                let backup = url.appendingPathExtension("old")
                try? fm.removeItem(at: backup)
                try? fm.moveItem(at: url, to: backup)
            }
            if !fm.fileExists(atPath: url.path) {
                fm.createFile(atPath: url.path, contents: nil, attributes: [.posixPermissions: 0o600])
            }
            if let data = line.data(using: .utf8),
               let fh = try? FileHandle(forWritingTo: url) {
                defer { try? fh.close() }
                _ = try? fh.seekToEnd()
                try? fh.write(contentsOf: data)
            }
        }
    }

    static func ensureExists() {
        let fm = FileManager.default
        let url = logURL
        try? fm.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        if !fm.fileExists(atPath: url.path) {
            fm.createFile(atPath: url.path, contents: nil, attributes: [.posixPermissions: 0o600])
        }
    }
}
