import AppKit

/// 监听 Mac 本机鼠标真实移动与前台应用切换：
/// - Mac -> Win 模式：用于判断焦点是否回到了 Mac，彻底杜绝闪动
/// - Win -> Mac 模式：用于通知 Windows 端此刻焦点在 Mac，触发 Windows 隐形接管舱
final class FocusMonitor {
    private var timer: Timer?
    private var lastLocation: NSPoint = NSEvent.mouseLocation
    private var lastFrontPid: pid_t = NSWorkspace.shared.frontmostApplication?.processIdentifier ?? 0
    private var ignoreUntil: Date = .distantPast
    private var lastNotifyDate: Date = .distantPast
    private(set) var lastMacMoveDate: Date = .distantPast

    var onMacCursorMoved: (() -> Void)?
    var onMacActivityPulse: (() -> Void)?

    func start() {
        lastLocation = NSEvent.mouseLocation
        lastFrontPid = NSWorkspace.shared.frontmostApplication?.processIdentifier ?? 0
        timer?.invalidate()
        timer = Timer.scheduledTimer(withTimeInterval: 0.06, repeats: true) { [weak self] _ in
            self?.tick()
        }
    }

    func stop() {
        timer?.invalidate()
        timer = nil
    }

    func suppressBriefly(seconds: TimeInterval = 0.25) {
        lastLocation = NSEvent.mouseLocation
        ignoreUntil = Date().addingTimeInterval(seconds)
    }

    func movedRecently(within seconds: TimeInterval = 0.45) -> Bool {
        Date().timeIntervalSince(lastMacMoveDate) < seconds
    }

    private func tick() {
        let now = Date()
        let curLoc = NSEvent.mouseLocation
        let curPid = NSWorkspace.shared.frontmostApplication?.processIdentifier ?? 0
        let dx = abs(curLoc.x - lastLocation.x)
        let dy = abs(curLoc.y - lastLocation.y)
        let appChanged = (curPid != 0 && curPid != lastFrontPid && curPid != ProcessInfo.processInfo.processIdentifier)

        if now < ignoreUntil {
            lastLocation = curLoc
            lastFrontPid = curPid
            return
        }

        let moved = (dx >= 4.0 || dy >= 4.0)
        if moved {
            lastLocation = curLoc
            lastMacMoveDate = now
            onMacCursorMoved?()
        }
        if appChanged {
            lastFrontPid = curPid
        }

        if (moved || appChanged), now.timeIntervalSince(lastNotifyDate) >= 0.22 {
            lastNotifyDate = now
            onMacActivityPulse?()
        }
    }
}
