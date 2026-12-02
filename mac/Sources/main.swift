import AppKit

/// 允许无边框浮窗成为焦点并稳定接收输入法（豆包等）
final class CatchWindow: NSWindow {
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { true }
}

/// 纯展示用对端实时字幕胶囊：永不抢焦点、鼠标穿透，仅在 Mac 作为接收方时浮现
final class MirrorHudPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

final class AppDelegate: NSObject, NSApplicationDelegate, NSTextViewDelegate, NSTextStorageDelegate {
    private var config = WarpConfig.loadOrCreate()
    private var statusItem: NSStatusItem!
    private var statusMenuItem: NSMenuItem!
    private var focusMenuItem: NSMenuItem!
    private var enableMenuItem: NSMenuItem!
    private var modeMacToWinItem: NSMenuItem!
    private var modeWinToMacItem: NSMenuItem!
    private var modeAutoItem: NSMenuItem!
    private var forceWinMenuItem: NSMenuItem!
    private var alwaysShowHudMenuItem: NSMenuItem!
    private var mirrorHudMenuItem: NSMenuItem!
    private var enterMenuItem: NSMenuItem!
    private var allowRemoteEnterMenuItem: NSMenuItem!
    private var launchAtLoginMenuItem: NSMenuItem!
    private var debounceItems: [Int: NSMenuItem] = [:]

    private var catchWindow: CatchWindow!
    private var catchCatAvatar: CatAvatarView!
    private var statusDot: NSView!
    private var titleLabel: NSTextField!
    private var badgeLabel: NSTextField!
    private var placeholderLabel: NSTextField!
    private var textView: NSTextView!

    // Mac 作为接收方时的无焦点右下角实时字幕胶囊
    private var mirrorHudPanel: MirrorHudPanel!
    private var mirrorCatAvatar: CatAvatarView!
    private var mirrorDot: NSView!
    private var mirrorBadge: NSTextField!
    private var mirrorTextLabel: NSTextField!
    private var mirrorHideWorkItem: DispatchWorkItem?
    private var pendingPreviewWorkItem: DispatchWorkItem?
    private var lastPreviewSentAt: Date = .distantPast
    private var lastPreviewPayload: String = ""

    private var networkClient: NetworkClient!
    private var focusMonitor = FocusMonitor()

    private var enabled = true
    private var forceWindowsMode = false
    private var alwaysShowHud = false
    private var focusOnWindows = false
    private var previousMacApp: NSRunningApplication?
    private var debounceWorkItem: DispatchWorkItem?
    private var statusResetWorkItem: DispatchWorkItem?
    private var hideHudWorkItem: DispatchWorkItem?
    private var connectionState: ConnectionState = .searching
    private var isClearingText = false
    private var userDraggedWindow = false
    private var isHudVisuallyShown = false
    private var promptedInvalidCode: String?
    private var isSettingsModalOpen = false

    // 菜单栏小猫天线收发波纹动画
    private var iconAnimTimer: Timer?
    private var iconAnimStopWorkItem: DispatchWorkItem?
    private var iconAnimSending = true
    private var iconAnimPhase = 0

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.setActivationPolicy(.accessory)
        setupMenuBar()
        setupCatchWindow()
        setupMirrorHudPanel()
        setupNetworking()
        setupFocusMonitor()
        setupWakeNotifications()

        if config.primaryPeer == nil && WarpCrypto.normalizeCode(config.pairingCode).isEmpty {
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.3) { [weak self] in
                self?.promptSettings(isFirstSetup: true)
            }
        }
    }

    func applicationDidBecomeActive(_ notification: Notification) {
        if enabled && config.mode.canMacSend && (focusOnWindows || forceWindowsMode) {
            focusTextInputContext()
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        NSWorkspace.shared.notificationCenter.removeObserver(self)
        iconAnimTimer?.invalidate()
        focusMonitor.stop()
        networkClient.stop()
    }

    private func setupWakeNotifications() {
        let nc = NSWorkspace.shared.notificationCenter
        let events: [NSNotification.Name] = [
            NSWorkspace.didWakeNotification,
            NSWorkspace.screensDidWakeNotification,
            NSWorkspace.sessionDidBecomeActiveNotification
        ]
        for name in events {
            nc.addObserver(self, selector: #selector(handleSystemWakeOrUnlock), name: name, object: nil)
        }
    }

    @objc private func handleSystemWakeOrUnlock() {
        // 休眠/息屏/锁屏唤醒后，清理可能过期的焦点态并短暂等待网卡恢复后强制重连
        if !forceWindowsMode {
            leaveWindowsFocus()
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.6) { [weak self] in
            self?.networkClient.forceReconnect(reason: "唤醒自动重连...")
        }
    }

    // MARK: - 菜单栏 UI 与小猫天线动态波纹

    private func setupMenuBar() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        updateStatusIcon()

        let menu = NSMenu()
        statusMenuItem = NSMenuItem(title: connectionState.description, action: nil, keyEquivalent: "")
        statusMenuItem.isEnabled = false
        menu.addItem(statusMenuItem)

        focusMenuItem = NSMenuItem(title: "当前焦点: Mac（不拦截）", action: nil, keyEquivalent: "")
        focusMenuItem.isEnabled = false
        menu.addItem(focusMenuItem)

        menu.addItem(NSMenuItem.separator())

        let dirHeader = NSMenuItem(title: "本机角色与传送方向（双端自动同步）", action: nil, keyEquivalent: "")
        dirHeader.isEnabled = false
        menu.addItem(dirHeader)

        modeMacToWinItem = NSMenuItem(title: "  Mac 输出 → Windows 接收（推荐）", action: #selector(selectMacToWin), keyEquivalent: "")
        modeMacToWinItem.target = self
        menu.addItem(modeMacToWinItem)

        modeWinToMacItem = NSMenuItem(title: "  Windows 输出 → Mac 接收", action: #selector(selectWinToMac), keyEquivalent: "")
        modeWinToMacItem.target = self
        menu.addItem(modeWinToMacItem)

        modeAutoItem = NSMenuItem(title: "  自动双向（跟随鼠标焦点自动切换）", action: #selector(selectAutoMode), keyEquivalent: "")
        modeAutoItem.target = self
        menu.addItem(modeAutoItem)
        refreshModeMenuState()

        menu.addItem(NSMenuItem.separator())

        enableMenuItem = NSMenuItem(title: "启用自动传送", action: #selector(toggleEnabled), keyEquivalent: "")
        enableMenuItem.target = self
        enableMenuItem.state = .on
        menu.addItem(enableMenuItem)

        forceWinMenuItem = NSMenuItem(title: "强制锁定发往 Windows", action: #selector(toggleForceWindows), keyEquivalent: "")
        forceWinMenuItem.target = self
        forceWinMenuItem.state = .off
        menu.addItem(forceWinMenuItem)

        alwaysShowHudMenuItem = NSMenuItem(title: "始终显示右下角胶囊", action: #selector(toggleAlwaysShowHud), keyEquivalent: "")
        alwaysShowHudMenuItem.target = self
        alwaysShowHudMenuItem.state = .off
        menu.addItem(alwaysShowHudMenuItem)

        mirrorHudMenuItem = NSMenuItem(title: "右下角显示对端实时字幕", action: #selector(toggleMirrorHud), keyEquivalent: "")
        mirrorHudMenuItem.target = self
        mirrorHudMenuItem.state = config.showMirrorHud ? .on : .off
        menu.addItem(mirrorHudMenuItem)

        enterMenuItem = NSMenuItem(title: "粘贴后自动按回车发送", action: #selector(togglePressEnter), keyEquivalent: "")
        enterMenuItem.target = self
        enterMenuItem.state = config.pressEnterAfterPaste ? .on : .off
        menu.addItem(enterMenuItem)

        allowRemoteEnterMenuItem = NSMenuItem(title: "允许对端在粘贴后按回车", action: #selector(toggleAllowRemoteEnter), keyEquivalent: "")
        allowRemoteEnterMenuItem.target = self
        allowRemoteEnterMenuItem.state = config.allowRemoteEnter ? .on : .off
        menu.addItem(allowRemoteEnterMenuItem)

        let debounceRoot = NSMenuItem(title: "发送防抖速度", action: nil, keyEquivalent: "")
        let debounceSub = NSMenu()
        let presets: [(Int, String)] = [
            (200, "极速 (200 ms)"),
            (300, "标准 (300 ms · 推荐)"),
            (600, "长句润色 (600 ms)")
        ]
        for (ms, label) in presets {
            let item = NSMenuItem(title: label, action: #selector(selectDebouncePreset(_:)), keyEquivalent: "")
            item.target = self
            item.tag = ms
            debounceSub.addItem(item)
            debounceItems[ms] = item
        }
        debounceRoot.submenu = debounceSub
        menu.addItem(debounceRoot)
        refreshDebounceMenuState()

        launchAtLoginMenuItem = NSMenuItem(title: "登录时自动启动", action: #selector(toggleLaunchAtLogin), keyEquivalent: "")
        launchAtLoginMenuItem.target = self
        launchAtLoginMenuItem.state = LaunchAtLogin.isEnabled ? .on : .off
        menu.addItem(launchAtLoginMenuItem)

        menu.addItem(NSMenuItem.separator())

        let testItem = NSMenuItem(title: "发送测试文字到 Windows", action: #selector(sendTestText), keyEquivalent: "")
        testItem.target = self
        menu.addItem(testItem)

        let resetPosItem = NSMenuItem(title: "重置浮窗到右下角", action: #selector(resetWindowPosition), keyEquivalent: "")
        resetPosItem.target = self
        menu.addItem(resetPosItem)

        let reconnectItem = NSMenuItem(title: "立即重新连接", action: #selector(manualReconnect), keyEquivalent: "")
        reconnectItem.target = self
        menu.addItem(reconnectItem)

        let ipItem = NSMenuItem(title: "配对码与角色设置...", action: #selector(openSettingsDialog), keyEquivalent: "")
        ipItem.target = self
        menu.addItem(ipItem)

        let unbindItem = NSMenuItem(title: "解除绑定 / 重新配对...", action: #selector(unbindAndRepair), keyEquivalent: "")
        unbindItem.target = self
        menu.addItem(unbindItem)

        let openLogItem = NSMenuItem(title: "打开诊断日志 (SayWarp.log)", action: #selector(openLogFile), keyEquivalent: "")
        openLogItem.target = self
        menu.addItem(openLogItem)

        let openConfigItem = NSMenuItem(title: "打开配置文件 (config.json)", action: #selector(openConfigFile), keyEquivalent: "")
        openConfigItem.target = self
        menu.addItem(openConfigItem)

        menu.addItem(NSMenuItem.separator())

        let quitItem = NSMenuItem(title: "退出 SayWarp", action: #selector(quitApp), keyEquivalent: "q")
        quitItem.target = self
        menu.addItem(quitItem)

        statusItem.menu = menu
    }

    private func refreshModeMenuState() {
        modeMacToWinItem?.state = (config.mode == .macToWin) ? .on : .off
        modeWinToMacItem?.state = (config.mode == .winToMac) ? .on : .off
        modeAutoItem?.state = (config.mode == .auto) ? .on : .off
        forceWinMenuItem?.isEnabled = config.mode.canMacSend

        switch config.mode {
        case .winToMac:
            focusMenuItem?.title = "当前角色: Mac 接收端（等待 Windows 说话）"
        case .auto:
            if focusOnWindows || forceWindowsMode {
                focusMenuItem?.title = "自动双向: 焦点在 Windows（Mac 说话发往 Win）"
            } else {
                focusMenuItem?.title = "自动双向: 焦点在 Mac（Win 说话发往 Mac）"
            }
        case .macToWin:
            if focusOnWindows || forceWindowsMode {
                focusMenuItem?.title = "当前焦点: Windows（语音自动传送）"
            } else {
                focusMenuItem?.title = "当前焦点: Mac（不拦截）"
            }
        }
    }

    private func refreshDebounceMenuState() {
        for (ms, item) in debounceItems {
            item.state = (config.debounceMs == ms) ? .on : .off
        }
    }

    private func startSignalAnimation(sending: Bool, holdSeconds: TimeInterval? = nil) {
        iconAnimStopWorkItem?.cancel()
        iconAnimStopWorkItem = nil
        iconAnimSending = sending

        if iconAnimTimer == nil {
            iconAnimPhase = 1
            renderAnimatedCatIcon()
            iconAnimTimer = Timer.scheduledTimer(withTimeInterval: 0.16, repeats: true) { [weak self] _ in
                guard let self else { return }
                self.iconAnimPhase = (self.iconAnimPhase % 3) + 1
                self.renderAnimatedCatIcon()
            }
        } else {
            renderAnimatedCatIcon()
        }

        if let hold = holdSeconds {
            let work = DispatchWorkItem { [weak self] in
                self?.stopSignalAnimation()
            }
            iconAnimStopWorkItem = work
            DispatchQueue.main.asyncAfter(deadline: .now() + hold, execute: work)
        }
    }

    private func stopSignalAnimation(after delay: TimeInterval = 0) {
        iconAnimStopWorkItem?.cancel()
        iconAnimStopWorkItem = nil

        let finish = { [weak self] in
            guard let self else { return }
            self.iconAnimTimer?.invalidate()
            self.iconAnimTimer = nil
            self.iconAnimPhase = 0
            self.updateStatusIcon()
        }

        if delay <= 0 {
            finish()
        } else {
            let work = DispatchWorkItem(block: finish)
            iconAnimStopWorkItem = work
            DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: work)
        }
    }

    private func renderAnimatedCatIcon() {
        let state: CatSignalState = iconAnimSending ? .sending(phase: max(1, iconAnimPhase)) : .receiving(phase: max(1, iconAnimPhase))
        if let button = statusItem?.button {
            button.image = CatStatusIcon.render(state: state)
            button.title = ""
        }
        catchCatAvatar?.signalState = state
        mirrorCatAvatar?.signalState = state
    }

    private func updateStatusIcon() {
        guard let button = statusItem?.button else { return }
        button.title = ""
        button.toolTip = "SayWarp (\(config.mode.shortLabel)) · \(connectionState.description)"

        if iconAnimTimer != nil {
            renderAnimatedCatIcon()
            return
        }

        let idleState: CatSignalState
        if !enabled {
            idleState = .paused
        } else if case .needsPairing = connectionState {
            idleState = .needsPairing
        } else if case .authFailed = connectionState {
            idleState = .needsPairing
        } else {
            idleState = .idle
        }
        button.image = CatStatusIcon.render(state: idleState)
        catchCatAvatar?.signalState = idleState
        mirrorCatAvatar?.signalState = idleState
    }

    // MARK: - 统一黑曜石薄荷青胶囊浮窗（左侧带灵动外星喵，默认按需显现）

    private func setupCatchWindow() {
        let width: CGFloat = 336
        let height: CGFloat = 70
        let origin = defaultWindowOrigin(width: width, height: height)

        catchWindow = CatchWindow(
            contentRect: NSRect(origin: origin, size: NSSize(width: width, height: height)),
            styleMask: [.borderless],
            backing: .buffered,
            defer: false
        )
        catchWindow.level = .floating
        catchWindow.isOpaque = false
        catchWindow.backgroundColor = .clear
        catchWindow.hasShadow = false
        catchWindow.isMovableByWindowBackground = true
        catchWindow.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]

        let container = NSView(frame: NSRect(x: 0, y: 0, width: width, height: height))
        container.wantsLayer = true
        container.layer?.backgroundColor = NSColor(calibratedRed: 0.08, green: 0.095, blue: 0.135, alpha: 0.95).cgColor
        container.layer?.cornerRadius = 15
        container.layer?.masksToBounds = true
        container.layer?.borderWidth = 1.0
        container.layer?.borderColor = CatStatusIcon.mintCyan.withAlphaComponent(0.58).cgColor

        // 左侧动态小外星喵（发消息时睁圆亮眼并向外扩散波纹）
        catchCatAvatar = CatAvatarView(frame: NSRect(x: 10, y: 15, width: 46, height: 38))
        catchCatAvatar.signalState = .idle

        let leftX: CGFloat = 62

        statusDot = NSView(frame: NSRect(x: leftX, y: height - 21, width: 7, height: 7))
        statusDot.wantsLayer = true
        statusDot.layer?.cornerRadius = 3.5
        statusDot.layer?.backgroundColor = CatStatusIcon.mintCyan.cgColor

        titleLabel = NSTextField(labelWithString: "SayWarp → Windows")
        titleLabel.frame = NSRect(x: leftX + 12, y: height - 25, width: 162, height: 15)
        titleLabel.font = NSFont.systemFont(ofSize: 11.5, weight: .semibold)
        titleLabel.textColor = CatStatusIcon.mintCyan

        badgeLabel = NSTextField(labelWithString: "连接中")
        badgeLabel.frame = NSRect(x: width - 96, y: height - 24.5, width: 82, height: 14)
        badgeLabel.alignment = .right
        badgeLabel.font = NSFont.systemFont(ofSize: 10.5, weight: .medium)
        badgeLabel.textColor = NSColor(white: 0.74, alpha: 1.0)

        let inputBg = NSView(frame: NSRect(x: leftX, y: 10, width: width - leftX - 12, height: 28))
        inputBg.wantsLayer = true
        inputBg.layer?.cornerRadius = 8
        inputBg.layer?.backgroundColor = NSColor(calibratedRed: 0.145, green: 0.175, blue: 0.245, alpha: 0.92).cgColor

        placeholderLabel = NSTextField(labelWithString: "按住遥控器或语音键说话…")
        placeholderLabel.frame = NSRect(x: 9, y: 6, width: inputBg.frame.width - 18, height: 16)
        placeholderLabel.font = NSFont.systemFont(ofSize: 12, weight: .regular)
        placeholderLabel.textColor = NSColor(white: 0.56, alpha: 1.0)

        let scroll = NSScrollView(frame: NSRect(x: 6, y: 3, width: inputBg.frame.width - 12, height: 22))
        scroll.drawsBackground = false
        scroll.hasVerticalScroller = false
        scroll.hasHorizontalScroller = false
        scroll.borderType = .noBorder

        textView = NSTextView(frame: NSRect(x: 0, y: 0, width: inputBg.frame.width - 12, height: 22))
        textView.minSize = NSSize(width: 0, height: 22)
        textView.maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: CGFloat.greatestFiniteMagnitude)
        textView.isVerticallyResizable = true
        textView.isHorizontallyResizable = false
        textView.autoresizingMask = [.width]
        textView.textContainer?.widthTracksTextView = true
        textView.drawsBackground = false
        textView.font = NSFont.systemFont(ofSize: 12.5, weight: .medium)
        textView.textColor = .white
        textView.insertionPointColor = CatStatusIcon.mintCyan
        textView.isEditable = true
        textView.isSelectable = true
        textView.isRichText = false
        textView.textContainerInset = NSSize(width: 2, height: 1)
        textView.isAutomaticQuoteSubstitutionEnabled = false
        textView.isAutomaticDashSubstitutionEnabled = false
        textView.delegate = self
        textView.textStorage?.delegate = self

        scroll.documentView = textView
        inputBg.addSubview(placeholderLabel)
        inputBg.addSubview(scroll)

        container.addSubview(catchCatAvatar)
        container.addSubview(statusDot)
        container.addSubview(titleLabel)
        container.addSubview(badgeLabel)
        container.addSubview(inputBg)

        catchWindow.contentView = container
        catchWindow.alphaValue = 0.01
        catchWindow.orderOut(nil)

        NotificationCenter.default.addObserver(
            self,
            selector: #selector(windowDidMoveNotification),
            name: NSWindow.didMoveNotification,
            object: catchWindow
        )
    }

    private func showHudVisually() {
        hideHudWorkItem?.cancel()
        hideHudWorkItem = nil
        guard !isHudVisuallyShown else { return }
        isHudVisuallyShown = true
        catchWindow.hasShadow = true
        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = 0.14
            catchWindow.animator().alphaValue = 1.0
        }
    }

    private func hideHudVisually(after delay: TimeInterval = 0) {
        hideHudWorkItem?.cancel()
        hideHudWorkItem = nil
        if alwaysShowHud && config.mode.canMacSend { return }

        let performHide = { [weak self] in
            guard let self else { return }
            if self.alwaysShowHud && self.config.mode.canMacSend { return }
            if !self.textView.string.isEmpty || self.textView.hasMarkedText() { return }
            self.isHudVisuallyShown = false
            self.catchWindow.hasShadow = false
            NSAnimationContext.runAnimationGroup { ctx in
                ctx.duration = 0.22
                self.catchWindow.animator().alphaValue = 0.01
            }
        }

        if delay <= 0 {
            performHide()
        } else {
            let work = DispatchWorkItem(block: performHide)
            hideHudWorkItem = work
            DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: work)
        }
    }

    private func defaultWindowOrigin(width: CGFloat, height: CGFloat) -> NSPoint {
        let vf = NSScreen.main?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1440, height: 900)
        return NSPoint(x: vf.maxX - width - 18, y: vf.minY + 18)
    }

    @objc private func windowDidMoveNotification() {
        if isHudVisuallyShown && catchWindow.alphaValue > 0.5 {
            userDraggedWindow = true
        }
    }

    @objc private func resetWindowPosition() {
        userDraggedWindow = false
        let size = catchWindow.frame.size
        catchWindow.setFrameOrigin(defaultWindowOrigin(width: size.width, height: size.height))
    }

    private func updateHud(dotColor: NSColor, title: String, badge: String, autoResetToReady: Bool = false) {
        statusResetWorkItem?.cancel()
        statusResetWorkItem = nil

        statusDot.layer?.backgroundColor = dotColor.cgColor
        titleLabel.stringValue = title
        badgeLabel.stringValue = badge

        if autoResetToReady {
            let work = DispatchWorkItem { [weak self] in
                guard let self else { return }
                self.applyConnectionHud()
            }
            statusResetWorkItem = work
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.6, execute: work)
        }
    }

    private func applyConnectionHud() {
        switch connectionState {
        case .needsPairing:
            updateHud(dotColor: .systemYellow, title: "待配对", badge: "请输配对码")
        case .authFailed:
            updateHud(dotColor: .systemRed, title: "配对码已失效", badge: "请更新")
        case .connected:
            updateHud(dotColor: .systemGreen, title: "SayWarp → Windows", badge: "已加密")
        case .searching:
            updateHud(dotColor: .systemOrange, title: "搜索 Windows", badge: "等待连接")
        case .connecting:
            updateHud(dotColor: .systemOrange, title: "正在握手", badge: "加密中")
        case .error(let msg):
            updateHud(dotColor: .systemRed, title: "连接断开", badge: msg.count > 8 ? "重试中" : msg)
        }
    }

    // MARK: - 网络与三模式焦点协调

    private func setupNetworking() {
        networkClient = NetworkClient(config: config)
        WarpLog.write("SayWarp macOS 已启动 (v0.1.2, mode=\(config.mode.rawValue))")
        networkClient.onStateChanged = { [weak self] state in
            guard let self else { return }
            self.connectionState = state
            self.statusMenuItem.title = state.description
            self.applyConnectionHud()
            self.updateStatusIcon()
            WarpLog.write("连接状态: \(state.description)")

            switch state {
            case .connected:
                self.promptedInvalidCode = nil
            case .authFailed(let msg):
                let retryKey = "\(self.config.primaryPeer?.deviceId ?? "")|\(WarpCrypto.normalizeCode(self.config.pairingCode))|\(msg)"
                if self.promptedInvalidCode != retryKey && !self.isSettingsModalOpen {
                    self.promptedInvalidCode = retryKey
                    DispatchQueue.main.async { [weak self] in
                        self?.promptSettings(isFirstSetup: false, authFailureHint: msg)
                    }
                }
            default:
                break
            }
        }
        networkClient.onPeerBound = { [weak self] deviceId, deviceName, host, port, ltk in
            guard let self else { return nil }
            self.config.bindPrimaryPeer(
                deviceId: deviceId,
                deviceName: deviceName,
                lastHost: host,
                port: port,
                ltk: ltk
            )
            self.updateStatusIcon()
            return self.config
        }
        networkClient.onPeerEndpointUpdated = { [weak self] deviceId, deviceName, host, port in
            guard let self, self.config.primaryPeer?.deviceId == deviceId else { return }
            let before = self.config.primaryPeer
            self.config.updatePrimaryPeerEndpoint(deviceName: deviceName, lastHost: host, port: port)
            if self.config.primaryPeer != before {
                self.networkClient.updateConfig(self.config, reconnect: false)
                self.updateStatusIcon()
            }
        }
        networkClient.onWindowsFocusActive = { [weak self] in
            guard let self else { return }
            if self.config.mode.canMacSend {
                self.enterWindowsFocus()
            }
        }
        networkClient.onWindowsInputBlur = { [weak self] in
            guard let self else { return }
            if self.config.mode.canMacSend && !self.forceWindowsMode {
                self.leaveWindowsFocus()
                self.focusMenuItem?.title = "当前焦点: Windows（未在输入框内）"
            }
        }
        networkClient.onPasteResult = { [weak self] ok, msg in
            guard let self else { return }
            if ok {
                self.updateHud(dotColor: .systemGreen, title: "已上屏到 Windows", badge: "成功", autoResetToReady: true)
                self.hideHudVisually(after: 1.2)
                self.stopSignalAnimation(after: 0.55)
            } else {
                WarpLog.write("[发往 Windows 上屏失败] 原因=\(msg.isEmpty ? "unknown" : msg)")
                self.showHudVisually()
                self.updateHud(dotColor: .systemRed, title: "发送失败", badge: msg.isEmpty ? "请重试" : msg, autoResetToReady: true)
                self.hideHudVisually(after: 2.5)
                self.stopSignalAnimation(after: 0.2)
            }
        }
        networkClient.onRemotePasteRequest = { [weak self] text, enter in
            guard let self, self.enabled else {
                return (false, "Mac 端已暂停")
            }
            self.startSignalAnimation(sending: false, holdSeconds: 1.15)
            let effectiveEnter = enter && self.config.allowRemoteEnter
            let result = MacPasteHelper.pasteText(text, pressEnter: effectiveEnter, restoreClipboard: self.config.restoreClipboard)
            if !result.ok {
                let frontApp = NSWorkspace.shared.frontmostApplication?.localizedName ?? "unknown"
                WarpLog.write("[Mac 上屏失败] 原因=\(result.message) | 前台=\(frontApp) | 字数=\(text.count)")
            }
            if self.config.showMirrorHud {
                self.showMirrorHud(
                    text: text,
                    badge: result.ok ? "已上屏" : "失败",
                    dotColor: result.ok ? NSColor(calibratedRed: 0.29, green: 0.95, blue: 0.77, alpha: 1.0) : .systemRed,
                    hideAfter: result.ok ? 1.3 : 2.5
                )
            }
            return result
        }
        networkClient.onRemoteModeChanged = { [weak self] newMode in
            self?.applyMode(newMode, notifyPeer: false)
        }
        networkClient.onRemotePreview = { [weak self] text, phase in
            guard let self, self.enabled, self.config.showMirrorHud else { return }
            if phase == "clear" || text.isEmpty {
                self.hideMirrorHud(after: 0)
            } else {
                let badge = (phase == "ready") ? "传送中…" : "听写中…"
                self.startSignalAnimation(sending: false, holdSeconds: 1.5)
                self.showMirrorHud(text: text, badge: badge, dotColor: CatStatusIcon.iceCyan, hideAfter: 6.0)
            }
        }
        networkClient.start()
    }

    // MARK: - 无焦点实时字幕映射胶囊（Mac 作为接收方时展示，左侧带接收动效外星喵）

    private func setupMirrorHudPanel() {
        let width: CGFloat = 336
        let height: CGFloat = 70
        let origin = defaultWindowOrigin(width: width, height: height)

        mirrorHudPanel = MirrorHudPanel(
            contentRect: NSRect(origin: origin, size: NSSize(width: width, height: height)),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        mirrorHudPanel.level = .floating
        mirrorHudPanel.isOpaque = false
        mirrorHudPanel.backgroundColor = .clear
        mirrorHudPanel.hasShadow = true
        mirrorHudPanel.ignoresMouseEvents = true
        mirrorHudPanel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]

        let bg = NSView(frame: NSRect(x: 0, y: 0, width: width, height: height))
        bg.wantsLayer = true
        bg.layer?.backgroundColor = NSColor(calibratedRed: 0.08, green: 0.095, blue: 0.135, alpha: 0.95).cgColor
        bg.layer?.cornerRadius = 15
        bg.layer?.borderWidth = 1.0
        bg.layer?.borderColor = CatStatusIcon.mintCyan.withAlphaComponent(0.58).cgColor

        mirrorCatAvatar = CatAvatarView(frame: NSRect(x: 10, y: 15, width: 46, height: 38))
        mirrorCatAvatar.signalState = .idle

        let leftX: CGFloat = 62

        mirrorDot = NSView(frame: NSRect(x: leftX, y: height - 21, width: 7, height: 7))
        mirrorDot.wantsLayer = true
        mirrorDot.layer?.cornerRadius = 3.5
        mirrorDot.layer?.backgroundColor = CatStatusIcon.mintCyan.cgColor

        let header = NSTextField(labelWithString: "SayWarp 实时字幕")
        header.frame = NSRect(x: leftX + 12, y: height - 25, width: 150, height: 15)
        header.font = NSFont.systemFont(ofSize: 11.5, weight: .semibold)
        header.textColor = CatStatusIcon.mintCyan

        mirrorBadge = NSTextField(labelWithString: "听写中…")
        mirrorBadge.frame = NSRect(x: width - 96, y: height - 24.5, width: 82, height: 14)
        mirrorBadge.alignment = .right
        mirrorBadge.font = NSFont.systemFont(ofSize: 10.5, weight: .medium)
        mirrorBadge.textColor = NSColor(white: 0.76, alpha: 1.0)

        mirrorTextLabel = NSTextField(wrappingLabelWithString: "")
        mirrorTextLabel.frame = NSRect(x: leftX, y: 12, width: width - leftX - 14, height: 28)
        mirrorTextLabel.font = NSFont.systemFont(ofSize: 12.5, weight: .medium)
        mirrorTextLabel.textColor = .white
        mirrorTextLabel.lineBreakMode = .byWordWrapping
        mirrorTextLabel.maximumNumberOfLines = 5

        bg.addSubview(mirrorCatAvatar)
        bg.addSubview(mirrorDot)
        bg.addSubview(header)
        bg.addSubview(mirrorBadge)
        bg.addSubview(mirrorTextLabel)

        mirrorHudPanel.contentView = bg
        mirrorHudPanel.alphaValue = 0.0
        mirrorHudPanel.orderOut(nil)
    }

    private func showMirrorHud(text: String, badge: String, dotColor: NSColor, hideAfter: TimeInterval) {
        mirrorHideWorkItem?.cancel()
        mirrorHideWorkItem = nil

        let clean = text.replacingOccurrences(of: "\r", with: " ").replacingOccurrences(of: "\n", with: " ")
        let display = clean.count > 120 ? "…" + String(clean.suffix(120)) : clean

        let width: CGFloat = 336
        let leftX: CGFloat = 62
        let textWidth = width - leftX - 14
        let font = NSFont.systemFont(ofSize: 12.5, weight: .medium)
        let measured = (display as NSString).boundingRect(
            with: NSSize(width: textWidth, height: 105),
            options: [.usesLineFragmentOrigin, .usesFontLeading],
            attributes: [.font: font]
        )
        let textH = min(102, max(24, ceil(measured.height) + 4))
        let panelH = max(70, 42 + textH)

        let origin = defaultWindowOrigin(width: width, height: panelH)
        mirrorHudPanel.setFrame(NSRect(origin: origin, size: NSSize(width: width, height: panelH)), display: false)
        if let bg = mirrorHudPanel.contentView {
            bg.frame = NSRect(x: 0, y: 0, width: width, height: panelH)
            mirrorCatAvatar.frame = NSRect(x: 10, y: (panelH - 38) / 2.0, width: 46, height: 38)
            mirrorDot.frame = NSRect(x: leftX, y: panelH - 21, width: 7, height: 7)
            for sub in bg.subviews {
                if let tf = sub as? NSTextField, tf !== mirrorBadge && tf !== mirrorTextLabel {
                    tf.frame = NSRect(x: leftX + 12, y: panelH - 25, width: 150, height: 15)
                }
            }
            mirrorBadge.frame = NSRect(x: width - 96, y: panelH - 24.5, width: 82, height: 14)
            mirrorTextLabel.frame = NSRect(x: leftX, y: 12, width: textWidth, height: textH)
        }

        mirrorDot.layer?.backgroundColor = dotColor.cgColor
        mirrorBadge.stringValue = badge
        mirrorTextLabel.stringValue = display

        mirrorHudPanel.orderFrontRegardless()
        if mirrorHudPanel.alphaValue < 0.99 {
            NSAnimationContext.runAnimationGroup { ctx in
                ctx.duration = 0.1
                mirrorHudPanel.animator().alphaValue = 1.0
            }
        }
        hideMirrorHud(after: hideAfter)
    }

    private func hideMirrorHud(after delay: TimeInterval) {
        mirrorHideWorkItem?.cancel()
        mirrorHideWorkItem = nil

        let work = DispatchWorkItem { [weak self] in
            guard let self else { return }
            NSAnimationContext.runAnimationGroup({ ctx in
                ctx.duration = 0.2
                self.mirrorHudPanel.animator().alphaValue = 0.0
            }, completionHandler: { [weak self] in
                if let panel = self?.mirrorHudPanel, panel.alphaValue < 0.05 {
                    panel.orderOut(nil)
                }
            })
        }
        mirrorHideWorkItem = work
        if delay <= 0 {
            DispatchQueue.main.async(execute: work)
        } else {
            DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: work)
        }
    }

    /// 极低延迟双端字幕推流（25ms 首尾合并，绝不丢弃最后一字）
    private func sendThrottledPreview(text: String, phase: String, force: Bool = false) {
        let key = "\(phase)|\(text)"
        if !force && key == lastPreviewPayload { return }

        pendingPreviewWorkItem?.cancel()
        pendingPreviewWorkItem = nil

        let now = Date()
        let elapsed = now.timeIntervalSince(lastPreviewSentAt)
        if force || elapsed >= 0.025 {
            lastPreviewPayload = key
            lastPreviewSentAt = now
            networkClient.sendPreview(text: text, phase: phase)
        } else {
            let wait = max(0.005, 0.025 - elapsed)
            let work = DispatchWorkItem { [weak self] in
                guard let self else { return }
                self.pendingPreviewWorkItem = nil
                self.lastPreviewPayload = key
                self.lastPreviewSentAt = Date()
                self.networkClient.sendPreview(text: text, phase: phase)
            }
            pendingPreviewWorkItem = work
            DispatchQueue.main.asyncAfter(deadline: .now() + wait, execute: work)
        }
    }

    private func setupFocusMonitor() {
        focusMonitor.onMacCursorMoved = { [weak self] in
            guard let self else { return }
            if self.config.mode.canMacSend {
                self.leaveWindowsFocus()
            }
        }
        focusMonitor.onMacActivityPulse = { [weak self] in
            guard let self else { return }
            if self.enabled && self.config.mode.canMacReceive && !self.focusOnWindows && !self.forceWindowsMode {
                self.networkClient.sendMacActive()
            }
        }
        focusMonitor.start()
    }

    private func applyMode(_ mode: WarpMode, notifyPeer: Bool) {
        if mode.canMacReceive && !MacPasteHelper.isAccessibilityTrusted(prompt: true) {
            DispatchQueue.main.async {
                NSApp.activate(ignoringOtherApps: true)
                let alert = NSAlert()
                alert.messageText = "需要 Mac「辅助功能」权限"
                alert.informativeText = "在「\(mode.displayName)」模式下，Mac 作为接收方需要辅助功能权限来模拟 Cmd+V 自动上屏。请在 系统设置 → 隐私与安全性 → 辅助功能 中勾选 SayWarp。"
                alert.addButton(withTitle: "知道了")
                alert.runModal()
            }
        }

        config.mode = mode
        config.save()
        networkClient.updateConfig(config, reconnect: false)

        if !mode.canMacSend {
            forceWindowsMode = false
            forceWinMenuItem.state = .off
            leaveWindowsFocus()
            networkClient.sendMacActive()
        } else if mode == .auto && !focusOnWindows {
            networkClient.sendMacActive()
        }

        refreshModeMenuState()
        updateStatusIcon()
        if notifyPeer {
            networkClient.sendMode(mode)
        }
    }

    private func enterWindowsFocus() {
        guard enabled, config.mode.canMacSend, config.autoSwitchFocus || forceWindowsMode else { return }
        if !forceWindowsMode && focusMonitor.movedRecently(within: 0.45) {
            return
        }
        if focusOnWindows {
            if !NSApp.isActive || !catchWindow.isKeyWindow {
                activateCatchWindow()
            }
            return
        }

        if let front = NSWorkspace.shared.frontmostApplication,
           front.processIdentifier != ProcessInfo.processInfo.processIdentifier {
            previousMacApp = front
        }

        focusOnWindows = true
        focusMonitor.suppressBriefly(seconds: 0.25)
        refreshModeMenuState()
        updateStatusIcon()

        activateCatchWindow()
    }

    private func leaveWindowsFocus() {
        if forceWindowsMode && config.mode.canMacSend { return }
        guard focusOnWindows else { return }

        flushPendingTextIfNeeded()
        if textView.string.isEmpty {
            sendThrottledPreview(text: "", phase: "clear", force: true)
        }

        focusOnWindows = false
        refreshModeMenuState()
        updateStatusIcon()

        catchWindow.alphaValue = 0.01
        catchWindow.hasShadow = false
        isHudVisuallyShown = false
        catchWindow.orderOut(nil)
        if let prev = previousMacApp, !prev.isTerminated {
            prev.activate(options: [])
        }
        previousMacApp = nil
    }

    private func activateCatchWindow() {
        if !userDraggedWindow {
            let size = catchWindow.frame.size
            catchWindow.setFrameOrigin(defaultWindowOrigin(width: size.width, height: size.height))
        }
        if alwaysShowHud {
            catchWindow.alphaValue = 1.0
            catchWindow.hasShadow = true
            isHudVisuallyShown = true
        } else if !isHudVisuallyShown {
            catchWindow.alphaValue = 0.01
            catchWindow.hasShadow = false
        }
        NSApp.activate(ignoringOtherApps: true)
        catchWindow.orderFrontRegardless()
        catchWindow.makeKeyAndOrderFront(nil)
        focusTextInputContext()

        for delayMs in [60, 180] {
            DispatchQueue.main.asyncAfter(deadline: .now() + .milliseconds(delayMs)) { [weak self] in
                guard let self, self.config.mode.canMacSend, self.focusOnWindows || self.forceWindowsMode else { return }
                if !NSApp.isActive || !self.catchWindow.isKeyWindow {
                    NSApp.activate(ignoringOtherApps: true)
                }
                self.focusTextInputContext()
            }
        }
    }

    private func focusTextInputContext() {
        catchWindow.makeKeyAndOrderFront(nil)
        catchWindow.makeFirstResponder(textView)
        textView.inputContext?.activate()
        placeholderLabel.isHidden = !textView.string.isEmpty || textView.hasMarkedText()
    }

    // MARK: - 文本捕获与防抖发送

    func textDidChange(_ notification: Notification) {
        handleCapturedTextChanged()
    }

    func textStorage(_ textStorage: NSTextStorage, didProcessEditing editedMask: NSTextStorageEditActions, range editedRange: NSRange, changeInLength delta: Int) {
        guard editedMask.contains(.editedCharacters) else { return }
        DispatchQueue.main.async { [weak self] in
            self?.handleCapturedTextChanged()
        }
    }

    private func handleCapturedTextChanged() {
        placeholderLabel.isHidden = !textView.string.isEmpty || textView.hasMarkedText()

        guard !isClearingText else { return }
        guard enabled && config.mode.canMacSend && (focusOnWindows || forceWindowsMode) else { return }

        if textView.hasMarkedText() {
            showHudVisually()
            startSignalAnimation(sending: true)
            updateHud(dotColor: .systemTeal, title: "正在识别…", badge: "听写中")
            let draft = textView.string
            if !draft.isEmpty {
                sendThrottledPreview(text: draft, phase: "listening")
            }
            return
        }

        let current = textView.string
        guard !current.isEmpty else { return }

        showHudVisually()
        startSignalAnimation(sending: true)
        updateHud(dotColor: .systemBlue, title: "接收中…", badge: "\(current.count) 字")
        sendThrottledPreview(text: current, phase: "ready")

        debounceWorkItem?.cancel()
        let work = DispatchWorkItem { [weak self] in
            self?.flushPendingTextIfNeeded()
        }
        debounceWorkItem = work
        let delay = max(80, config.debounceMs)
        DispatchQueue.main.asyncAfter(deadline: .now() + .milliseconds(delay), execute: work)
    }

    private func flushPendingTextIfNeeded() {
        debounceWorkItem?.cancel()
        debounceWorkItem = nil

        guard !textView.hasMarkedText() else { return }
        let text = textView.string
        guard !text.isEmpty else { return }

        isClearingText = true
        textView.string = ""
        isClearingText = false
        placeholderLabel.isHidden = false

        startSignalAnimation(sending: true, holdSeconds: 2.0)
        pendingPreviewWorkItem?.cancel()
        pendingPreviewWorkItem = nil
        lastPreviewPayload = ""
        updateHud(dotColor: .systemBlue, title: "传送中…", badge: "\(text.count) 字")
        networkClient.sendPaste(text: text, pressEnter: config.pressEnterAfterPaste)
    }

    // MARK: - 菜单操作

    @objc private func selectMacToWin() {
        applyMode(.macToWin, notifyPeer: true)
    }

    @objc private func selectWinToMac() {
        applyMode(.winToMac, notifyPeer: true)
    }

    @objc private func selectAutoMode() {
        applyMode(.auto, notifyPeer: true)
    }

    @objc private func selectDebouncePreset(_ sender: NSMenuItem) {
        config.debounceMs = sender.tag
        config.save()
        refreshDebounceMenuState()
    }

    @objc private func toggleEnabled() {
        enabled.toggle()
        enableMenuItem.state = enabled ? .on : .off
        if !enabled {
            forceWindowsMode = false
            forceWinMenuItem.state = .off
            leaveWindowsFocus()
            stopSignalAnimation()
        }
        updateStatusIcon()
    }

    @objc private func toggleForceWindows() {
        guard config.mode.canMacSend else { return }
        forceWindowsMode.toggle()
        forceWinMenuItem.state = forceWindowsMode ? .on : .off
        if forceWindowsMode {
            enabled = true
            enableMenuItem.state = .on
            enterWindowsFocus()
            activateCatchWindow()
        } else {
            leaveWindowsFocus()
        }
        updateStatusIcon()
    }

    @objc private func toggleAlwaysShowHud() {
        alwaysShowHud.toggle()
        alwaysShowHudMenuItem.state = alwaysShowHud ? .on : .off
        if alwaysShowHud {
            if config.mode.canMacSend && (focusOnWindows || forceWindowsMode) {
                showHudVisually()
            }
        } else {
            hideHudVisually(after: 0)
        }
    }

    @objc private func toggleMirrorHud() {
        config.showMirrorHud.toggle()
        mirrorHudMenuItem.state = config.showMirrorHud ? .on : .off
        config.save()
        if !config.showMirrorHud {
            hideMirrorHud(after: 0)
        }
    }

    @objc private func togglePressEnter() {
        config.pressEnterAfterPaste.toggle()
        enterMenuItem.state = config.pressEnterAfterPaste ? .on : .off
        config.save()
    }

    @objc private func toggleAllowRemoteEnter() {
        config.allowRemoteEnter.toggle()
        allowRemoteEnterMenuItem.state = config.allowRemoteEnter ? .on : .off
        config.save()
        WarpLog.write("允许对端在粘贴后按回车: \(config.allowRemoteEnter ? "开启" : "关闭")")
    }

    @objc private func toggleLaunchAtLogin() {
        let next = !LaunchAtLogin.isEnabled
        if LaunchAtLogin.setEnabled(next) {
            launchAtLoginMenuItem.state = next ? .on : .off
        }
    }

    @objc private func sendTestText() {
        startSignalAnimation(sending: true, holdSeconds: 1.5)
        networkClient.sendPaste(text: "SayWarp 加密传送测试成功", pressEnter: false)
    }

    @objc private func manualReconnect() {
        networkClient.forceReconnect(reason: "手动重连...")
    }

    @objc private func openSettingsDialog() {
        promptSettings(isFirstSetup: false, authFailureHint: nil)
    }

    @objc private func unbindAndRepair() {
        NSApp.activate(ignoringOtherApps: true)
        let confirm = NSAlert()
        confirm.messageText = "解除当前设备绑定并重新配对？"
        confirm.informativeText = "将清除已保存的长期加密密钥；随后需要输入 Windows 端显示的最新 8 位配对码完成一次性配对。"
        confirm.addButton(withTitle: "解除绑定")
        confirm.addButton(withTitle: "取消")
        guard confirm.runModal() == .alertFirstButtonReturn else { return }

        promptedInvalidCode = nil
        config.clearPrimaryPeer()
        config.pairingCode = ""
        config.save()
        networkClient.updateConfig(config, reconnect: true)
        WarpLog.write("已手动解除对端设备绑定，等待重新配对")
        promptSettings(isFirstSetup: false, authFailureHint: nil)
    }

    private func promptSettings(isFirstSetup: Bool, authFailureHint: String? = nil) {
        guard !isSettingsModalOpen else { return }
        isSettingsModalOpen = true
        defer { isSettingsModalOpen = false }

        NSApp.activate(ignoringOtherApps: true)
        let alert = NSAlert()
        let boundPeer = config.primaryPeer
        if let hint = authFailureHint {
            alert.messageText = "配对连接失败，请重新配对"
            alert.informativeText = "与 Windows 端握手被拒绝（\(hint)）。若 Windows 端已点重新配对或重装，请复制 Windows 托盘/卡片中显示的最新 8 位配对码粘贴到下方："
        } else if isFirstSetup {
            alert.messageText = "欢迎使用 SayWarp · 首次配对与角色设置"
            alert.informativeText = "1. 粘贴 Windows 端显示的 8 位随机配对码（仅首次配对使用一次）；\n2. 选择平时哪台电脑负责说话输出（保存后双端自动同步，之后随时可在菜单栏一键切换）。"
        } else if let peer = boundPeer {
            let label = peer.deviceName.isEmpty ? peer.lastHost : "\(peer.deviceName) (\(peer.lastHost))"
            alert.messageText = "SayWarp 配对码与角色设置"
            alert.informativeText = "当前已绑定 Windows: \(label)。如需更换绑定设备或重新配对，请在下方填入新配对码；否则留空即可只更新角色与网络设置。"
        } else {
            alert.messageText = "SayWarp 配对码与角色设置"
            alert.informativeText = "1. 粘贴 Windows 托盘里的 8 位随机配对码；\n2. 选择平时哪台电脑负责说话输出（保存后双端自动同步，之后随时可在菜单栏一键切换）。"
        }
        alert.addButton(withTitle: "保存并连接")
        alert.addButton(withTitle: "取消")

        let container = NSView(frame: NSRect(x: 0, y: 0, width: 340, height: 156))

        func makeLabel(_ text: String, y: CGFloat) -> NSTextField {
            let lbl = NSTextField(labelWithString: text)
            lbl.frame = NSRect(x: 0, y: y, width: 340, height: 15)
            lbl.font = NSFont.systemFont(ofSize: 11.5, weight: .medium)
            lbl.textColor = .secondaryLabelColor
            return lbl
        }

        let codeLabel = makeLabel(
            boundPeer == nil ? "8 位随机配对码（Windows 托盘右键复制）" : "新配对码（已绑定设备，留空则保持当前绑定）",
            y: 140
        )
        let codeField = NSTextField(string: config.pairingCode)
        codeField.frame = NSRect(x: 0, y: 114, width: 340, height: 24)
        codeField.placeholderString = boundPeer == nil ? "例如 K7M9-P4X2" : "留空保持已绑定长期密钥"

        let roleLabel = makeLabel("本机角色 / 传送方向", y: 92)
        let rolePopup = NSPopUpButton(frame: NSRect(x: 0, y: 64, width: 340, height: 26), pullsDown: false)
        let modes: [WarpMode] = [.macToWin, .winToMac, .auto]
        for m in modes {
            rolePopup.addItem(withTitle: m.displayName)
        }
        if let idx = modes.firstIndex(of: config.mode) {
            rolePopup.selectItem(at: idx)
        }

        let netLabel = makeLabel("Windows 局域网 IP（默认 auto 自动发现）与端口", y: 40)
        let hostField = NSTextField(string: config.windowsHost)
        hostField.frame = NSRect(x: 0, y: 12, width: 242, height: 24)
        hostField.placeholderString = "auto 或 192.168.x.x"

        let portField = NSTextField(string: String(config.port))
        portField.frame = NSRect(x: 252, y: 12, width: 88, height: 24)
        portField.placeholderString = "38765"

        container.addSubview(codeLabel)
        container.addSubview(codeField)
        container.addSubview(roleLabel)
        container.addSubview(rolePopup)
        container.addSubview(netLabel)
        container.addSubview(hostField)
        container.addSubview(portField)
        alert.accessoryView = container

        if alert.runModal() == .alertFirstButtonReturn {
            promptedInvalidCode = nil
            let enteredCode = WarpCrypto.normalizeCode(codeField.stringValue)
            if !enteredCode.isEmpty {
                if config.primaryPeer != nil {
                    config.clearPrimaryPeer()
                }
                config.pairingCode = enteredCode
            }
            let newHost = hostField.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
            config.windowsHost = newHost.isEmpty ? "auto" : newHost
            if let p = UInt16(portField.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)), p > 0 {
                config.port = p
            }
            let selectedMode = modes[max(0, min(rolePopup.indexOfSelectedItem, modes.count - 1))]
            let modeChanged = (selectedMode != config.mode)
            config.mode = selectedMode
            config.save()
            networkClient.updateConfig(config, reconnect: true)
            if modeChanged || selectedMode.canMacReceive {
                applyMode(selectedMode, notifyPeer: false)
            } else {
                refreshModeMenuState()
                updateStatusIcon()
            }
        }
    }

    @objc private func openLogFile() {
        WarpLog.ensureExists()
        NSWorkspace.shared.open(WarpLog.logURL)
    }

    @objc private func openConfigFile() {
        config.save()
        NSWorkspace.shared.open(WarpConfig.configURL)
    }

    @objc private func quitApp() {
        NSApp.terminate(nil)
    }
}

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.run()
