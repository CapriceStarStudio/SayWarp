import AppKit
import ApplicationServices

/// Mac 作为接收方（Windows -> Mac 模式）时，将收到的加密文本写入剪贴板并模拟 Cmd+V 上屏
enum MacPasteHelper {
    static func isAccessibilityTrusted(prompt: Bool = false) -> Bool {
        let key = kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String
        let options = [key: prompt] as CFDictionary
        return AXIsProcessTrustedWithOptions(options)
    }

    static func pasteText(_ text: String, pressEnter: Bool, restoreClipboard: Bool) -> (ok: Bool, message: String) {
        guard isAccessibilityTrusted(prompt: false) else {
            return (false, "请在 Mac 系统设置 → 辅助功能中允许 SayWarp")
        }

        let pb = NSPasteboard.general
        let savedString: String? = restoreClipboard ? pb.string(forType: .string) : nil

        pb.clearContents()
        guard pb.setString(text, forType: .string) else {
            return (false, "写入 Mac 剪贴板失败")
        }

        usleep(25_000)

        guard postCmdV(pressEnter: pressEnter) else {
            return (false, "模拟 Cmd+V 失败")
        }

        if restoreClipboard, let saved = savedString, saved != text {
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.22) {
                if NSPasteboard.general.string(forType: .string) == text {
                    NSPasteboard.general.clearContents()
                    NSPasteboard.general.setString(saved, forType: .string)
                }
            }
        }
        return (true, "ok")
    }

    private static func postCmdV(pressEnter: Bool) -> Bool {
        guard let source = CGEventSource(stateID: .hidSystemState) else { return false }
        let cmdKey: CGKeyCode = 0x37   // Left Command
        let vKey: CGKeyCode = 0x09     // ANSI V
        let returnKey: CGKeyCode = 0x24

        guard let cmdDown = CGEvent(keyboardEventSource: source, virtualKey: cmdKey, keyDown: true),
              let vDown = CGEvent(keyboardEventSource: source, virtualKey: vKey, keyDown: true),
              let vUp = CGEvent(keyboardEventSource: source, virtualKey: vKey, keyDown: false),
              let cmdUp = CGEvent(keyboardEventSource: source, virtualKey: cmdKey, keyDown: false) else {
            return false
        }

        cmdDown.flags = .maskCommand
        vDown.flags = .maskCommand
        vUp.flags = .maskCommand
        cmdUp.flags = []

        cmdDown.post(tap: .cghidEventTap)
        vDown.post(tap: .cghidEventTap)
        vUp.post(tap: .cghidEventTap)
        cmdUp.post(tap: .cghidEventTap)

        if pressEnter,
           let rDown = CGEvent(keyboardEventSource: source, virtualKey: returnKey, keyDown: true),
           let rUp = CGEvent(keyboardEventSource: source, virtualKey: returnKey, keyDown: false) {
            usleep(20_000)
            rDown.post(tap: .cghidEventTap)
            rUp.post(tap: .cghidEventTap)
        }
        return true
    }
}
