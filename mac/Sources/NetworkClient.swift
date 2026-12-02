import Foundation
import Darwin

enum ConnectionState: Equatable {
    case needsPairing
    case authFailed(String)
    case searching
    case connecting(String)
    case connected(String)
    case error(String)

    var description: String {
        switch self {
        case .needsPairing: return "尚未配对（请填入 Windows 托盘显示的配对码）"
        case .authFailed(let msg): return "配对校验失败: \(msg)"
        case .searching: return "正在局域网搜索 Windows 端..."
        case .connecting(let host): return "正在加密握手 \(host)..."
        case .connected(let host): return "已加密连接 Windows (\(host))"
        case .error(let msg): return "连接异常: \(msg)"
        }
    }
}

private struct DiscoveredHost: Equatable {
    let host: String
    let port: UInt16
    let deviceId: String
}

final class NetworkClient {
    private let stateLock = NSLock()
    private var _config: WarpConfig
    private var _sockFd: Int32 = -1
    private var _crypto: WarpCrypto?
    private var _running = false
    private var _discoveredHost: DiscoveredHost?

    private let readQueue = DispatchQueue(label: "com.saywarp.network.read")
    private let sendQueue = DispatchQueue(label: "com.saywarp.network.send")
    private var readBuffer = Data()

    var onStateChanged: ((ConnectionState) -> Void)?
    var onPeerBound: ((String, String, String, UInt16, Data) -> WarpConfig?)?
    var onPeerEndpointUpdated: ((String, String, String, UInt16) -> Void)?
    var onWindowsFocusActive: (() -> Void)?
    var onWindowsInputBlur: (() -> Void)?
    var onPasteResult: ((Bool, String) -> Void)?
    var onRemotePasteRequest: ((String, Bool) -> (Bool, String))?
    var onRemoteModeChanged: ((WarpMode) -> Void)?
    var onRemotePreview: ((String, String) -> Void)?

    init(config: WarpConfig) {
        self._config = config
    }

    private func currentConfig() -> WarpConfig {
        stateLock.lock()
        defer { stateLock.unlock() }
        return _config
    }

    private func isRunning() -> Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        return _running
    }

    private func currentSession() -> (fd: Int32, crypto: WarpCrypto?) {
        stateLock.lock()
        defer { stateLock.unlock() }
        return (_sockFd, _crypto)
    }

    func forceReconnect(reason: String = "重新连接中") {
        stateLock.lock()
        _discoveredHost = nil
        _crypto = nil
        let fdToClose = _sockFd
        _sockFd = -1
        stateLock.unlock()
        emitState(.connecting(reason))
        if fdToClose >= 0 {
            shutdown(fdToClose, SHUT_RDWR)
            close(fdToClose)
        }
    }

    func updateConfig(_ newConfig: WarpConfig, reconnect: Bool = true) {
        stateLock.lock()
        _config = newConfig
        var fdToClose: Int32 = -1
        if reconnect {
            _discoveredHost = nil
            _crypto = nil
            fdToClose = _sockFd
            _sockFd = -1
        }
        stateLock.unlock()
        if fdToClose >= 0 {
            shutdown(fdToClose, SHUT_RDWR)
            close(fdToClose)
        }
    }

    func start() {
        stateLock.lock()
        if _running {
            stateLock.unlock()
            return
        }
        _running = true
        stateLock.unlock()

        readQueue.async { [weak self] in
            self?.runLoop()
        }
    }

    func stop() {
        stateLock.lock()
        _running = false
        _crypto = nil
        let fd = _sockFd
        _sockFd = -1
        stateLock.unlock()
        if fd >= 0 {
            shutdown(fd, SHUT_RDWR)
            close(fd)
        }
    }

    func sendPaste(text: String, pressEnter: Bool) {
        sendQueue.async { [weak self] in
            guard let self else { return }
            let ok = self.sendEncryptedJSON([
                "type": "paste",
                "text": text,
                "enter": pressEnter
            ])
            if !ok {
                DispatchQueue.main.async {
                    self.onPasteResult?(false, "未建立加密连接")
                }
            }
        }
    }

    func sendMacActive() {
        sendQueue.async { [weak self] in
            _ = self?.sendEncryptedJSON(["type": "mac_active"])
        }
    }

    func sendMode(_ mode: WarpMode) {
        sendQueue.async { [weak self] in
            _ = self?.sendEncryptedJSON([
                "type": "set_mode",
                "mode": mode.rawValue
            ])
        }
    }

    func sendPreview(text: String, phase: String) {
        sendQueue.async { [weak self] in
            _ = self?.sendEncryptedJSON([
                "type": "preview",
                "text": text,
                "phase": phase
            ])
        }
    }

    private func emitState(_ state: ConnectionState) {
        DispatchQueue.main.async { [weak self] in
            self?.onStateChanged?(state)
        }
    }

    private func runLoop() {
        while isRunning() {
            let cfg = currentConfig()
            let boundPeer = cfg.primaryPeer
            let code = WarpCrypto.normalizeCode(cfg.pairingCode)
            if boundPeer == nil && code.isEmpty {
                emitState(.needsPairing)
                Thread.sleep(forTimeInterval: 0.8)
                continue
            }

            let trimmedHost = cfg.windowsHost.trimmingCharacters(in: .whitespacesAndNewlines)
            let isAutoHost = trimmedHost.lowercased() == "auto" || trimmedHost.isEmpty
            let targetHost: String
            let targetPort: UInt16

            if !isAutoHost {
                targetHost = trimmedHost
                targetPort = cfg.port
            } else {
                stateLock.lock()
                let cached = _discoveredHost
                stateLock.unlock()

                if let cached, boundPeer == nil || cached.deviceId == boundPeer?.deviceId {
                    targetHost = cached.host
                    targetPort = cached.port
                } else {
                    emitState(.searching)
                    let replies = discoverWindowsHosts(port: cfg.discoveryPort)
                    if let peer = boundPeer {
                        if let matched = replies.first(where: { $0.deviceId == peer.deviceId }) {
                            stateLock.lock()
                            _discoveredHost = matched
                            stateLock.unlock()
                            targetHost = matched.host
                            targetPort = matched.port
                        } else if !peer.lastHost.isEmpty {
                            targetHost = peer.lastHost
                            targetPort = peer.port > 0 ? peer.port : cfg.port
                        } else {
                            Thread.sleep(forTimeInterval: 0.7)
                            continue
                        }
                    } else {
                        if let first = replies.first {
                            stateLock.lock()
                            _discoveredHost = first
                            stateLock.unlock()
                            targetHost = first.host
                            targetPort = first.port
                        } else {
                            Thread.sleep(forTimeInterval: 0.7)
                            continue
                        }
                    }
                }
            }

            emitState(.connecting(targetHost))
            if let fd = connectTCP(host: targetHost, port: targetPort) {
                readBuffer.removeAll(keepingCapacity: true)

                switch performHandshake(fd: fd, cfg: cfg, targetHost: targetHost, targetPort: targetPort) {
                case .success(let crypto):
                    stateLock.lock()
                    _sockFd = fd
                    _crypto = crypto
                    stateLock.unlock()

                    emitState(.connected(targetHost))
                    let modeRaw = currentConfig().mode.rawValue
                    sendQueue.async { [weak self] in
                        _ = self?.sendEncryptedJSON([
                            "type": "hello",
                            "client": "mac",
                            "mode": modeRaw
                        ])
                    }

                    readLoop(fd: fd, crypto: crypto)
                    closeSocket(matching: fd)

                case .pairedNeedsReconnect:
                    shutdown(fd, SHUT_RDWR)
                    close(fd)
                    continue

                case .authFailure(let message):
                    shutdown(fd, SHUT_RDWR)
                    close(fd)
                    emitState(.authFailed(message))
                    if isAutoHost {
                        stateLock.lock()
                        _discoveredHost = nil
                        stateLock.unlock()
                    }
                    // 鉴权失败时放缓重试频率（10 秒），避免高频打扰，用户更新配对码或解绑会立即唤醒重连
                    let startPeerId = boundPeer?.deviceId
                    var slept = 0
                    while isRunning() && slept < 20 {
                        let latest = currentConfig()
                        if WarpCrypto.normalizeCode(latest.pairingCode) != code || latest.primaryPeer?.deviceId != startPeerId {
                            break
                        }
                        Thread.sleep(forTimeInterval: 0.5)
                        slept += 1
                    }
                    continue

                case .failure(let message):
                    shutdown(fd, SHUT_RDWR)
                    close(fd)
                    emitState(.error(message))
                }

                if isAutoHost {
                    stateLock.lock()
                    _discoveredHost = nil
                    stateLock.unlock()
                }
            } else {
                if isAutoHost {
                    stateLock.lock()
                    _discoveredHost = nil
                    stateLock.unlock()
                }
                emitState(.error("无法连接 \(targetHost):\(targetPort)"))
            }

            if isRunning() {
                Thread.sleep(forTimeInterval: 1.0)
            }
        }
    }

    private enum HandshakeResult {
        case success(WarpCrypto)
        case pairedNeedsReconnect
        case authFailure(String)
        case failure(String)
    }

    private func performHandshake(fd: Int32, cfg: WarpConfig, targetHost: String, targetPort: UInt16) -> HandshakeResult {
        guard let challengeLine = readSingleLine(fd: fd),
              let challengeObj = try? JSONSerialization.jsonObject(with: challengeLine) as? [String: Any],
              (challengeObj["type"] as? String) == "challenge" else {
            return .failure("握手失败（协议不匹配）")
        }

        let protoVer = (challengeObj["v"] as? NSNumber)?.intValue ?? 0
        guard protoVer == 3 else {
            return .failure("Windows 端协议版本过旧 (v\(protoVer))，请升级到 v0.1.3")
        }

        guard let nonceB64 = challengeObj["nonce"] as? String,
              let serverNonce = Data(base64Encoded: nonceB64),
              serverNonce.count == 16,
              let serverId = challengeObj["server_id"] as? String,
              !serverId.isEmpty else {
            return .failure("握手参数无效")
        }

        let serverName = (challengeObj["device_name"] as? String) ?? ""
        let serverPairing = (challengeObj["pairing"] as? Bool) ?? false

        if let boundPeer = cfg.primaryPeer {
            // 已绑定对端时，server_id 不匹配直接断开，绝不发 proof
            if serverId != boundPeer.deviceId {
                WarpLog.write("安全拦截: 发现未绑定设备 (server_id 不匹配)，已直接断开并不发送鉴权证明")
                return .failure("检测到未绑定设备，已拒绝连接")
            }

            guard let ltk = cfg.loadPrimaryPeerLtk(), ltk.count == 32 else {
                return .authFailure("本地长期密钥缺失，请重新配对")
            }

            guard let clientNonce = try? WarpCrypto.randomBytes(16) else {
                return .failure("随机数生成失败")
            }

            let (crypto, clientProof, expectedServerProof) = WarpCrypto.deriveSessionV3(
                masterKey: ltk,
                serverNonce: serverNonce,
                clientNonce: clientNonce
            )

            let authPayload: [String: Any] = [
                "type": "auth",
                "v": 3,
                "mode": "bind",
                "client_id": cfg.deviceId,
                "device_name": WarpConfig.localDeviceName(),
                "client_nonce": clientNonce.base64EncodedString(),
                "proof": clientProof.base64EncodedString()
            ]
            guard writeRawJSON(fd: fd, dict: authPayload) else {
                return .failure("发送鉴权失败")
            }

            guard let replyLine = readSingleLine(fd: fd),
                  let replyObj = try? JSONSerialization.jsonObject(with: replyLine) as? [String: Any],
                  let replyType = replyObj["type"] as? String else {
                return .failure("鉴权无响应")
            }

            if replyType == "auth_fail" {
                let msg = (replyObj["message"] as? String) ?? "设备绑定已失效"
                return .authFailure(msg)
            }

            guard replyType == "auth_ok",
                  let serverProofB64 = replyObj["proof"] as? String,
                  let serverProof = Data(base64Encoded: serverProofB64),
                  WarpCrypto.constantTimeEqual(serverProof, expectedServerProof) else {
                return .failure("服务端身份校验失败")
            }

            let needsEndpointUpdate = (!serverName.isEmpty && boundPeer.deviceName != serverName)
                || boundPeer.lastHost != targetHost
                || boundPeer.port != targetPort
            if needsEndpointUpdate {
                DispatchQueue.main.async { [weak self] in
                    self?.onPeerEndpointUpdated?(serverId, serverName, targetHost, targetPort)
                }
            }
            return .success(crypto)
        }

        // 配对模式（首次绑定或重新配对）
        guard serverPairing else {
            return .authFailure("Windows 已绑定其他设备，请在 Windows 托盘点重新配对")
        }

        let code = WarpCrypto.normalizeCode(cfg.pairingCode)
        guard !code.isEmpty else {
            return .authFailure("请填写 8 位配对码")
        }

        guard let clientNonce = try? WarpCrypto.randomBytes(16) else {
            return .failure("随机数生成失败")
        }

        let masterKey = WarpCrypto.deriveMasterKeyV3Pair(pairingCode: code)
        let (crypto, clientProof, expectedServerProof) = WarpCrypto.deriveSessionV3(
            masterKey: masterKey,
            serverNonce: serverNonce,
            clientNonce: clientNonce
        )

        let authPayload: [String: Any] = [
            "type": "auth",
            "v": 3,
            "mode": "pair",
            "client_id": cfg.deviceId,
            "device_name": WarpConfig.localDeviceName(),
            "client_nonce": clientNonce.base64EncodedString(),
            "proof": clientProof.base64EncodedString()
        ]
        guard writeRawJSON(fd: fd, dict: authPayload) else {
            return .failure("发送配对鉴权失败")
        }

        guard let replyLine = readSingleLine(fd: fd),
              let replyObj = try? JSONSerialization.jsonObject(with: replyLine) as? [String: Any],
              let replyType = replyObj["type"] as? String else {
            return .failure("配对鉴权无响应")
        }

        if replyType == "auth_fail" {
            let msg = (replyObj["message"] as? String) ?? "配对码不正确"
            return .authFailure(msg)
        }

        guard replyType == "auth_ok",
              let serverProofB64 = replyObj["proof"] as? String,
              let serverProof = Data(base64Encoded: serverProofB64),
              WarpCrypto.constantTimeEqual(serverProof, expectedServerProof) else {
            return .failure("服务端身份校验失败")
        }

        // 在加密通道中接收 pair_bind（256 位随机长期密钥）
        guard let bindLine = readSingleLine(fd: fd),
              let bindEnv = try? JSONSerialization.jsonObject(with: bindLine) as? [String: Any],
              let bindPlain = try? crypto.open(envelope: bindEnv, expectedDirection: WarpCrypto.dirWinToMac),
              let bindObj = try? JSONSerialization.jsonObject(with: bindPlain) as? [String: Any],
              (bindObj["type"] as? String) == "pair_bind",
              let bindServerId = bindObj["server_id"] as? String,
              bindServerId == serverId,
              let ltkB64 = bindObj["ltk"] as? String,
              let ltk = Data(base64Encoded: ltkB64),
              ltk.count == 32 else {
            return .failure("接收设备绑定密钥失败")
        }

        let bindServerName = (bindObj["device_name"] as? String) ?? serverName

        let ackDict: [String: Any] = [
            "type": "pair_bind_ack",
            "client_id": cfg.deviceId,
            "device_name": WarpConfig.localDeviceName()
        ]
        guard let ackPlain = try? JSONSerialization.data(withJSONObject: ackDict),
              let ackEnv = try? crypto.seal(plaintext: ackPlain, direction: WarpCrypto.dirMacToWin),
              writeRawJSON(fd: fd, dict: ackEnv) else {
            return .failure("发送配对绑定确认失败")
        }

        // 等待 Windows 端持久化保存成功并返回 pair_done 后，再保存钥匙串并清空配对码（读超时 5 秒）
        guard let doneLine = readSingleLine(fd: fd, timeoutSeconds: 5.0),
              let doneEnv = try? JSONSerialization.jsonObject(with: doneLine) as? [String: Any],
              let donePlain = try? crypto.open(envelope: doneEnv, expectedDirection: WarpCrypto.dirWinToMac),
              let doneObj = try? JSONSerialization.jsonObject(with: donePlain) as? [String: Any],
              (doneObj["type"] as? String) == "pair_done",
              let doneServerId = doneObj["server_id"] as? String,
              doneServerId == serverId else {
            WarpLog.write("等待 Windows 配对完成确认 (pair_done) 失败或超时，保留配对码以便重试")
            return .failure("等待 Windows 配对确认超时，请重试")
        }

        let boundConfig: WarpConfig? = DispatchQueue.main.sync { [weak self] in
            self?.onPeerBound?(serverId, bindServerName, targetHost, targetPort, ltk)
        }
        guard let boundConfig else {
            return .failure("保存设备绑定配置失败")
        }

        stateLock.lock()
        _config = boundConfig
        _discoveredHost = DiscoveredHost(host: targetHost, port: targetPort, deviceId: serverId)
        stateLock.unlock()

        WarpLog.write("已完成与 Windows (\(targetHost)) 的长期密钥绑定，正在切换至绑定连接")
        return .pairedNeedsReconnect
    }

    private func readSingleLine(fd: Int32, timeoutSeconds: TimeInterval? = nil) -> Data? {
        let newline = UInt8(ascii: "\n")
        var chunk = [UInt8](repeating: 0, count: 2048)
        let deadline = timeoutSeconds.map { Date().addingTimeInterval($0) }
        while isRunning() {
            if let idx = readBuffer.firstIndex(of: newline) {
                let line = readBuffer.subdata(in: 0..<idx)
                readBuffer.removeSubrange(0...idx)
                if !line.isEmpty { return line }
            }
            if let deadline {
                let remaining = deadline.timeIntervalSinceNow
                if remaining <= 0 { return nil }
                let remainUs = max(10_000, Int(remaining * 1_000_000))
                var tv = timeval(tv_sec: remainUs / 1_000_000, tv_usec: __darwin_suseconds_t(remainUs % 1_000_000))
                setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
            }
            let n = recv(fd, &chunk, chunk.count, 0)
            if n > 0 {
                readBuffer.append(chunk, count: n)
                if readBuffer.count > 65_536 { return nil }
            } else if n < 0 && errno == EINTR {
                continue
            } else {
                return nil
            }
        }
        return nil
    }

    private func broadcastAddresses() -> [in_addr] {
        var result: [in_addr] = [in_addr(s_addr: INADDR_BROADCAST.bigEndian)]
        var seen: Set<UInt32> = [INADDR_BROADCAST.bigEndian]

        var ifaddr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddr) == 0, let first = ifaddr else { return result }
        defer { freeifaddrs(ifaddr) }

        var ptr: UnsafeMutablePointer<ifaddrs>? = first
        while let current = ptr {
            let flags = Int32(current.pointee.ifa_flags)
            let isUp = (flags & IFF_UP) != 0
            let hasBroadcast = (flags & IFF_BROADCAST) != 0
            let isLoopback = (flags & IFF_LOOPBACK) != 0
            if isUp && hasBroadcast && !isLoopback,
               let dst = current.pointee.ifa_dstaddr,
               dst.pointee.sa_family == sa_family_t(AF_INET) {
                let sin = dst.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee }
                if !seen.contains(sin.sin_addr.s_addr) {
                    seen.insert(sin.sin_addr.s_addr)
                    result.append(sin.sin_addr)
                }
            }
            ptr = current.pointee.ifa_next
        }
        return result
    }

    private func discoverWindowsHosts(port: UInt16) -> [DiscoveredHost] {
        let fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard fd >= 0 else { return [] }
        defer { close(fd) }

        var broadcast: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &broadcast, socklen_t(MemoryLayout<Int32>.size))

        let probeBytes = Array("SAYWARP_DISCOVER_V3".utf8)
        for targetAddr in broadcastAddresses() {
            var addr = sockaddr_in()
            addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
            addr.sin_family = sa_family_t(AF_INET)
            addr.sin_port = port.bigEndian
            addr.sin_addr = targetAddr

            _ = withUnsafePointer(to: &addr) { ptr in
                ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                    sendto(fd, probeBytes, probeBytes.count, 0, sa, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
        }

        var results: [DiscoveredHost] = []
        var seen: Set<String> = []
        let deadline = Date().addingTimeInterval(0.7)

        while isRunning() {
            let remaining = deadline.timeIntervalSinceNow
            if remaining <= 0 { break }

            let remainUs = max(10_000, Int(remaining * 1_000_000))
            var tv = timeval(tv_sec: remainUs / 1_000_000, tv_usec: __darwin_suseconds_t(remainUs % 1_000_000))
            setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

            var buffer = [UInt8](repeating: 0, count: 512)
            var sender = sockaddr_in()
            var senderLen = socklen_t(MemoryLayout<sockaddr_in>.size)

            let n = withUnsafeMutablePointer(to: &sender) { ptr in
                ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                    recvfrom(fd, &buffer, buffer.count, 0, sa, &senderLen)
                }
            }
            if n <= 0 {
                if errno == EINTR { continue }
                break
            }

            let reply = String(decoding: buffer[0..<n], as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
            let parts = reply.split(separator: ":", maxSplits: 2, omittingEmptySubsequences: false)
            guard parts.count == 3,
                  parts[0] == "SAYWARP_V3",
                  let tcpPort = UInt16(parts[1]),
                  tcpPort > 0 else {
                continue
            }
            let deviceId = String(parts[2]).trimmingCharacters(in: .whitespacesAndNewlines)
            guard !deviceId.isEmpty else { continue }

            var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            var sinAddr = sender.sin_addr
            guard inet_ntop(AF_INET, &sinAddr, &ipBuf, socklen_t(INET_ADDRSTRLEN)) != nil else {
                continue
            }
            let ip = String(cString: ipBuf)
            let dedupKey = "\(ip):\(tcpPort):\(deviceId)"
            if !seen.contains(dedupKey) {
                seen.insert(dedupKey)
                results.append(DiscoveredHost(host: ip, port: tcpPort, deviceId: deviceId))
            }
        }
        return results
    }

    private func connectTCP(host: String, port: UInt16) -> Int32? {
        var hints = addrinfo()
        hints.ai_family = AF_INET
        hints.ai_socktype = SOCK_STREAM

        var res: UnsafeMutablePointer<addrinfo>?
        let status = getaddrinfo(host, String(port), &hints, &res)
        guard status == 0, let first = res else { return nil }
        defer { freeaddrinfo(res) }

        let fd = socket(first.pointee.ai_family, first.pointee.ai_socktype, first.pointee.ai_protocol)
        guard fd >= 0 else { return nil }

        var noSigPipe: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))

        var noDelay: Int32 = 1
        setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &noDelay, socklen_t(MemoryLayout<Int32>.size))

        var keepAlive: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_KEEPALIVE, &keepAlive, socklen_t(MemoryLayout<Int32>.size))

        var stv = timeval(tv_sec: 3, tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &stv, socklen_t(MemoryLayout<timeval>.size))

        let rc = connect(fd, first.pointee.ai_addr, first.pointee.ai_addrlen)
        guard rc == 0 else {
            close(fd)
            return nil
        }

        var rtv = timeval(tv_sec: 4, tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &rtv, socklen_t(MemoryLayout<timeval>.size))
        return fd
    }

    private func readLoop(fd: Int32, crypto: WarpCrypto) {
        var chunk = [UInt8](repeating: 0, count: 4096)
        var lastRecvDate = Date()
        var lastPingDate = Date()
        if !processBufferedEncryptedLines(crypto: crypto, onValidFrame: { lastRecvDate = Date() }) { return }

        while isRunning() && currentSession().fd == fd {
            let n = recv(fd, &chunk, chunk.count, 0)
            if n > 0 {
                readBuffer.append(chunk, count: n)
                if !processBufferedEncryptedLines(crypto: crypto, onValidFrame: { lastRecvDate = Date() }) {
                    break
                }
            } else if n == 0 {
                break
            } else {
                let err = errno
                if err == EAGAIN || err == EWOULDBLOCK || err == EINTR {
                    let now = Date()
                    let silence = now.timeIntervalSince(lastRecvDate)
                    // 超过 16 秒未收到任何有效回包（含 pong），判定为休眠/息屏导致的半开僵尸连接，立即强制断开重连
                    if silence >= 16.0 {
                        emitState(.error("连接无响应，正在重连..."))
                        break
                    }
                    if silence >= 6.0 && now.timeIntervalSince(lastPingDate) >= 4.0 {
                        lastPingDate = now
                        sendQueue.async { [weak self] in
                            guard let self else { return }
                            if !self.sendEncryptedJSON(["type": "ping"]) {
                                self.closeSocket(matching: fd)
                            }
                        }
                    }
                    continue
                }
                break
            }
        }
    }

    private func processBufferedEncryptedLines(crypto: WarpCrypto, onValidFrame: () -> Void) -> Bool {
        let newline = UInt8(ascii: "\n")
        while let idx = readBuffer.firstIndex(of: newline) {
            let lineData = readBuffer.subdata(in: 0..<idx)
            readBuffer.removeSubrange(0...idx)
            guard !lineData.isEmpty else { continue }
            guard let env = try? JSONSerialization.jsonObject(with: lineData) as? [String: Any],
                  let plaintext = try? crypto.open(envelope: env, expectedDirection: WarpCrypto.dirWinToMac) else {
                emitState(.error("数据包校验失败，已断开重连"))
                return false
            }
            onValidFrame()
            handleDecryptedMessage(plaintext)
        }
        return true
    }

    private func handleDecryptedMessage(_ data: Data) {
        guard let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let type = obj["type"] as? String else {
            return
        }
        switch type {
        case "win_active":
            DispatchQueue.main.async { [weak self] in
                self?.onWindowsFocusActive?()
            }
        case "win_blur":
            DispatchQueue.main.async { [weak self] in
                self?.onWindowsInputBlur?()
            }
        case "paste_ack":
            let ok = (obj["ok"] as? Bool) ?? false
            let msg = (obj["message"] as? String) ?? ""
            DispatchQueue.main.async { [weak self] in
                self?.onPasteResult?(ok, msg)
            }
        case "paste":
            let text = (obj["text"] as? String) ?? ""
            let enter = (obj["enter"] as? Bool) ?? false
            DispatchQueue.main.async { [weak self] in
                guard let self else { return }
                let (ok, msg) = self.onRemotePasteRequest?(text, enter) ?? (false, "Mac 接收未就绪")
                self.sendQueue.async {
                    _ = self.sendEncryptedJSON([
                        "type": "paste_ack",
                        "ok": ok,
                        "message": msg
                    ])
                }
            }
        case "set_mode":
            if let modeStr = obj["mode"] as? String, let mode = WarpMode(rawValue: modeStr) {
                DispatchQueue.main.async { [weak self] in
                    self?.onRemoteModeChanged?(mode)
                }
            }
        case "preview":
            let text = (obj["text"] as? String) ?? ""
            let phase = (obj["phase"] as? String) ?? "listening"
            DispatchQueue.main.async { [weak self] in
                self?.onRemotePreview?(text, phase)
            }
        default:
            break
        }
    }

    @discardableResult
    private func sendEncryptedJSON(_ dict: [String: Any]) -> Bool {
        let session = currentSession()
        guard session.fd >= 0,
              let crypto = session.crypto,
              let plain = try? JSONSerialization.data(withJSONObject: dict),
              let sealed = try? crypto.seal(plaintext: plain, direction: WarpCrypto.dirMacToWin) else {
            return false
        }
        return writeRawJSON(fd: session.fd, dict: sealed)
    }

    @discardableResult
    private func writeRawJSON(fd: Int32, dict: [String: Any]) -> Bool {
        guard var data = try? JSONSerialization.data(withJSONObject: dict) else {
            return false
        }
        data.append(UInt8(ascii: "\n"))
        return data.withUnsafeBytes { rawBuf in
            guard let base = rawBuf.baseAddress else { return false }
            var total = 0
            while total < data.count {
                let written = send(fd, base.advanced(by: total), data.count - total, 0)
                if written <= 0 {
                    return false
                }
                total += written
            }
            return true
        }
    }

    private func closeSocket(matching expectedFd: Int32) {
        stateLock.lock()
        var fdToClose: Int32 = -1
        if _sockFd == expectedFd {
            fdToClose = _sockFd
            _sockFd = -1
            _crypto = nil
        }
        stateLock.unlock()
        if fdToClose >= 0 {
            shutdown(fdToClose, SHUT_RDWR)
            close(fdToClose)
        }
    }
}
