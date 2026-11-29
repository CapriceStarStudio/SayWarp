import Foundation

/// 通过 macOS 原生 LaunchAgent 实现零依赖「登录时自动启动」
enum LaunchAtLogin {
    private static let label = "com.saywarp.mac"

    private static var plistURL: URL {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/LaunchAgents", isDirectory: true)
            .appendingPathComponent("\(label).plist")
    }

    static var isEnabled: Bool {
        FileManager.default.fileExists(atPath: plistURL.path)
    }

    @discardableResult
    static func setEnabled(_ enable: Bool) -> Bool {
        let fm = FileManager.default
        let url = plistURL
        if !enable {
            try? fm.removeItem(at: url)
            return true
        }
        guard let execPath = Bundle.main.executablePath else { return false }
        let dir = url.deletingLastPathComponent()
        try? fm.createDirectory(at: dir, withIntermediateDirectories: true)

        let plist: [String: Any] = [
            "Label": label,
            "ProgramArguments": [execPath],
            "RunAtLoad": true,
            "KeepAlive": false
        ]
        guard let data = try? PropertyListSerialization.data(fromPropertyList: plist, format: .xml, options: 0) else {
            return false
        }
        do {
            try data.write(to: url, options: .atomic)
            return true
        } catch {
            return false
        }
    }
}
