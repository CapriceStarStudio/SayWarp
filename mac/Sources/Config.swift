import Foundation
import Security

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

/// 已绑定对端设备信息（按数组语义保存，v0.1.3 使用第 1 项，为 v0.2 多机演进预留结构）
struct PeerBinding: Codable, Equatable {
    var deviceId: String
    var deviceName: String
    var lastHost: String
    var port: UInt16
    /// 仅当系统钥匙串写入失败时作为 0600 文件回退；正常情况下为 nil
    var ltkFallbackB64: String?
}

/// 系统钥匙串长期密钥（LTK）存储，绝不把 LTK 写进日志
enum KeychainStore {
    private static let service = "com.saywarp.mac.ltk"

    static func saveLtk(_ data: Data, for deviceId: String) -> Bool {
        guard !deviceId.isEmpty else { return false }
        let deleteQuery: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: deviceId
        ]
        SecItemDelete(deleteQuery as CFDictionary)

        let addQuery: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: deviceId,
            kSecValueData as String: data,
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        ]
        let status = SecItemAdd(addQuery as CFDictionary, nil)
        if status != errSecSuccess {
            WarpLog.write("钥匙串保存长期密钥失败 (status=\(status))，将回退到 0600 配置文件")
            return false
        }
        return true
    }

    static func loadLtk(for deviceId: String) -> Data? {
        guard !deviceId.isEmpty else { return nil }
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: deviceId,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne
        ]
        var result: AnyObject?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        guard status == errSecSuccess, let data = result as? Data, data.count == 32 else {
            return nil
        }
        return data
    }

    static func deleteLtk(for deviceId: String) {
        guard !deviceId.isEmpty else { return }
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: deviceId
        ]
        SecItemDelete(query as CFDictionary)
    }
}

struct WarpConfig: Codable {
    /// 本机唯一随机设备 ID（16 字节十六进制）
    var deviceId: String = ""
    /// Windows 端局域网 IP；填 "auto" 表示局域网自动发现
    var windowsHost: String = "auto"
    /// TCP 通信端口（需与 Windows 端一致）
    var port: UInt16 = 38765
    /// 局域网自动发现 UDP 端口
    var discoveryPort: UInt16 = 38766
    /// 首次配对用 8 位随机配对码（绑定完成后自动清空）
    var pairingCode: String = ""
    /// 已绑定对端设备列表（v0.1.3 仅使用第 1 项，为 v0.2 多机预留）
    var peers: [PeerBinding] = []
    /// 角色与传送方向：mac_to_win / win_to_mac / auto
    var mode: WarpMode = .macToWin
    /// 语音文字停止变化后等待多久发送（毫秒）
    var debounceMs: Int = 300
    /// 是否自动跟随鼠标焦点切换接管接收框
    var autoSwitchFocus: Bool = true
    /// 发送文字到对端后是否顺带按回车
    var pressEnterAfterPaste: Bool = false
    /// 作为接收方时，是否允许对端在粘贴后按回车（默认开）
    var allowRemoteEnter: Bool = true
    /// Mac 作为接收方时，粘贴后是否恢复原剪贴板
    var restoreClipboard: Bool = true
    /// 作为接收方时，是否在屏幕右下角同步显示实时语音字幕胶囊（绝不抢焦点）
    var showMirrorHud: Bool = true

    init() {}

    /// 向前兼容解码：老版本 config.json 缺少新字段时自动使用默认值，绝不丢失已保存配对码
    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        deviceId = try c.decodeIfPresent(String.self, forKey: .deviceId) ?? ""
        windowsHost = try c.decodeIfPresent(String.self, forKey: .windowsHost) ?? "auto"
        port = try c.decodeIfPresent(UInt16.self, forKey: .port) ?? 38765
        discoveryPort = try c.decodeIfPresent(UInt16.self, forKey: .discoveryPort) ?? 38766
        pairingCode = try c.decodeIfPresent(String.self, forKey: .pairingCode) ?? ""
        peers = try c.decodeIfPresent([PeerBinding].self, forKey: .peers) ?? []
        mode = try c.decodeIfPresent(WarpMode.self, forKey: .mode) ?? .macToWin
        debounceMs = try c.decodeIfPresent(Int.self, forKey: .debounceMs) ?? 300
        autoSwitchFocus = try c.decodeIfPresent(Bool.self, forKey: .autoSwitchFocus) ?? true
        pressEnterAfterPaste = try c.decodeIfPresent(Bool.self, forKey: .pressEnterAfterPaste) ?? false
        allowRemoteEnter = try c.decodeIfPresent(Bool.self, forKey: .allowRemoteEnter) ?? true
        restoreClipboard = try c.decodeIfPresent(Bool.self, forKey: .restoreClipboard) ?? true
        showMirrorHud = try c.decodeIfPresent(Bool.self, forKey: .showMirrorHud) ?? true
    }

    var primaryPeer: PeerBinding? {
        peers.first
    }

    static func localDeviceName() -> String {
        if let localized = Host.current().localizedName?.trimmingCharacters(in: .whitespacesAndNewlines),
           !localized.isEmpty {
            return localized
        }
        let hostName = ProcessInfo.processInfo.hostName.trimmingCharacters(in: .whitespacesAndNewlines)
        return hostName.isEmpty ? "Mac" : hostName
    }

    func loadPrimaryPeerLtk() -> Data? {
        guard let peer = primaryPeer else { return nil }
        if let kc = KeychainStore.loadLtk(for: peer.deviceId) {
            return kc
        }
        if let fallback = peer.ltkFallbackB64,
           let data = Data(base64Encoded: fallback),
           data.count == 32 {
            return data
        }
        return nil
    }

    mutating func bindPrimaryPeer(deviceId: String, deviceName: String, lastHost: String, port: UInt16, ltk: Data) {
        let savedInKeychain = KeychainStore.saveLtk(ltk, for: deviceId)
        let binding = PeerBinding(
            deviceId: deviceId,
            deviceName: deviceName,
            lastHost: lastHost,
            port: port,
            ltkFallbackB64: savedInKeychain ? nil : ltk.base64EncodedString()
        )
        peers = [binding]
        pairingCode = ""
        save()
    }

    mutating func updatePrimaryPeerEndpoint(deviceName: String? = nil, lastHost: String? = nil, port: UInt16? = nil) {
        guard !peers.isEmpty else { return }
        var changed = false
        if let deviceName, !deviceName.isEmpty, peers[0].deviceName != deviceName {
            peers[0].deviceName = deviceName
            changed = true
        }
        if let lastHost, !lastHost.isEmpty, peers[0].lastHost != lastHost {
            peers[0].lastHost = lastHost
            changed = true
        }
        if let port, port > 0, peers[0].port != port {
            peers[0].port = port
            changed = true
        }
        if changed {
            save()
        }
    }

    mutating func clearPrimaryPeer() {
        for peer in peers {
            KeychainStore.deleteLtk(for: peer.deviceId)
        }
        peers = []
        save()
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
           var decoded = try? JSONDecoder().decode(WarpConfig.self, from: data) {
            if decoded.deviceId.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                decoded.deviceId = WarpCrypto.generateDeviceId()
                decoded.save()
            }
            return decoded
        }
        var defaults = WarpConfig()
        defaults.deviceId = WarpCrypto.generateDeviceId()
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
