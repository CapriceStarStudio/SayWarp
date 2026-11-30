import Foundation
import CommonCrypto
import Security

/// SayWarp v2 零三方依赖端到端加密通道：
/// - 密钥派生：PBKDF2-HMAC-SHA256 (10,000 轮) 从随机配对码派生主密钥
/// - 鉴权：双向挑战-响应（配对码永不明文上网）
/// - 传输：每会话独立 AES-256-CBC (PKCS7) + HMAC-SHA256 (Encrypt-then-MAC) + 严格单调序号防重放
enum CryptoError: Error {
    case randomFailed
    case encryptionFailed
    case decryptionFailed
    case invalidFrame
    case replayDetected
    case macMismatch
}

final class WarpCrypto {
    static let dirMacToWin: UInt8 = 0x01
    static let dirWinToMac: UInt8 = 0x02

    private let encKey: Data
    private let macKey: Data
    private var sendSeq: UInt64 = 0
    private var lastRecvSeq: UInt64 = 0
    private let seqLock = NSLock()

    init(encKey: Data, macKey: Data) {
        self.encKey = encKey
        self.macKey = macKey
    }

    static func normalizeCode(_ code: String) -> String {
        code.trimmingCharacters(in: .whitespacesAndNewlines).uppercased()
    }

    static func randomBytes(_ count: Int) throws -> Data {
        var bytes = [UInt8](repeating: 0, count: count)
        let status = SecRandomCopyBytes(kSecRandomDefault, count, &bytes)
        guard status == errSecSuccess else { throw CryptoError.randomFailed }
        return Data(bytes)
    }

    static func hmacSHA256(key: Data, data: Data) -> Data {
        var out = [UInt8](repeating: 0, count: Int(CC_SHA256_DIGEST_LENGTH))
        key.withUnsafeBytes { keyPtr in
            data.withUnsafeBytes { dataPtr in
                CCHmac(
                    CCHmacAlgorithm(kCCHmacAlgSHA256),
                    keyPtr.baseAddress, key.count,
                    dataPtr.baseAddress, data.count,
                    &out
                )
            }
        }
        return Data(out)
    }

    /// 标准 PBKDF2-HMAC-SHA256 单块 32 字节（10,000 轮），与 Windows C# / Python stdlib 逐字节一致
    static func deriveMasterKey(pairingCode: String) -> Data {
        let normalized = normalizeCode(pairingCode)
        let keyData = Data(normalized.utf8)
        var saltBlock = Data("SayWarp-v2-Salt".utf8)
        saltBlock.append(contentsOf: [0x00, 0x00, 0x00, 0x01])

        var u = hmacSHA256(key: keyData, data: saltBlock)
        var result = [UInt8](u)
        for _ in 2...10_000 {
            u = hmacSHA256(key: keyData, data: u)
            u.withUnsafeBytes { ptr in
                let bytes = ptr.bindMemory(to: UInt8.self)
                for i in 0..<result.count {
                    result[i] ^= bytes[i]
                }
            }
        }
        return Data(result)
    }

    struct SessionDerivation {
        let crypto: WarpCrypto
        let sessionSeed: Data
        let encKey: Data
        let macKey: Data
        let clientProof: Data
        let expectedServerProof: Data
    }

    static func deriveSessionDetails(masterKey: Data, serverNonce: Data, clientNonce: Data) -> SessionDerivation {
        var combined = Data()
        combined.append(serverNonce)
        combined.append(clientNonce)

        let sessionSeed = hmacSHA256(key: masterKey, data: combined)
        let encKey = hmacSHA256(key: sessionSeed, data: Data("saywarp-enc-v2".utf8))
        let macKey = hmacSHA256(key: sessionSeed, data: Data("saywarp-mac-v2".utf8))

        var clientAuthInput = Data("client-auth-v2".utf8)
        clientAuthInput.append(combined)
        let clientProof = hmacSHA256(key: macKey, data: clientAuthInput)

        var serverAuthInput = Data("server-auth-v2".utf8)
        serverAuthInput.append(combined)
        let expectedServerProof = hmacSHA256(key: macKey, data: serverAuthInput)

        return SessionDerivation(
            crypto: WarpCrypto(encKey: encKey, macKey: macKey),
            sessionSeed: sessionSeed,
            encKey: encKey,
            macKey: macKey,
            clientProof: clientProof,
            expectedServerProof: expectedServerProof
        )
    }

    static func deriveSession(masterKey: Data, serverNonce: Data, clientNonce: Data) -> (crypto: WarpCrypto, clientProof: Data, expectedServerProof: Data) {
        let d = deriveSessionDetails(masterKey: masterKey, serverNonce: serverNonce, clientNonce: clientNonce)
        return (d.crypto, d.clientProof, d.expectedServerProof)
    }

    static func constantTimeEqual(_ a: Data, _ b: Data) -> Bool {
        guard a.count == b.count else { return false }
        var diff: UInt8 = 0
        for i in 0..<a.count {
            diff |= a[i] ^ b[i]
        }
        return diff == 0
    }

    func seal(plaintext: Data, direction: UInt8) throws -> [String: Any] {
        let seq: UInt64 = {
            seqLock.lock()
            defer { seqLock.unlock() }
            sendSeq += 1
            return sendSeq
        }()

        let iv = try Self.randomBytes(kCCBlockSizeAES128)
        return try sealWithIV(plaintext: plaintext, direction: direction, seq: seq, iv: iv)
    }

    func sealWithIV(plaintext: Data, direction: UInt8, seq: UInt64, iv: Data) throws -> [String: Any] {
        guard iv.count == kCCBlockSizeAES128 else { throw CryptoError.encryptionFailed }
        let ciphertext = try aes256CBCEncrypt(plaintext: plaintext, iv: iv)
        let mac = computeFrameMAC(direction: direction, seq: seq, iv: iv, ciphertext: ciphertext)

        return [
            "s": seq,
            "iv": iv.base64EncodedString(),
            "ct": ciphertext.base64EncodedString(),
            "mac": mac.base64EncodedString()
        ]
    }

    func open(envelope: [String: Any], expectedDirection: UInt8) throws -> Data {
        guard let seqNum = envelope["s"] as? NSNumber,
              let ivB64 = envelope["iv"] as? String,
              let ctB64 = envelope["ct"] as? String,
              let macB64 = envelope["mac"] as? String,
              let iv = Data(base64Encoded: ivB64),
              let ct = Data(base64Encoded: ctB64),
              let mac = Data(base64Encoded: macB64),
              iv.count == kCCBlockSizeAES128,
              !ct.isEmpty,
              ct.count % kCCBlockSizeAES128 == 0,
              mac.count == Int(CC_SHA256_DIGEST_LENGTH) else {
            throw CryptoError.invalidFrame
        }

        let seq = seqNum.uint64Value
        let isFresh: Bool = {
            seqLock.lock()
            defer { seqLock.unlock() }
            return seq > lastRecvSeq
        }()
        guard isFresh else { throw CryptoError.replayDetected }

        let expectedMac = computeFrameMAC(direction: expectedDirection, seq: seq, iv: iv, ciphertext: ct)
        guard Self.constantTimeEqual(mac, expectedMac) else {
            throw CryptoError.macMismatch
        }

        let plaintext = try aes256CBCDecrypt(ciphertext: ct, iv: iv)

        seqLock.lock()
        if seq > lastRecvSeq {
            lastRecvSeq = seq
        }
        seqLock.unlock()

        return plaintext
    }

    private func computeFrameMAC(direction: UInt8, seq: UInt64, iv: Data, ciphertext: Data) -> Data {
        var macInput = Data(capacity: 1 + 8 + iv.count + ciphertext.count)
        macInput.append(direction)
        var beSeq = seq.bigEndian
        withUnsafeBytes(of: &beSeq) { macInput.append(contentsOf: $0) }
        macInput.append(iv)
        macInput.append(ciphertext)
        return Self.hmacSHA256(key: macKey, data: macInput)
    }

    private func aes256CBCEncrypt(plaintext: Data, iv: Data) throws -> Data {
        let outCapacity = plaintext.count + kCCBlockSizeAES128
        var outBytes = [UInt8](repeating: 0, count: outCapacity)
        var outLength: size_t = 0

        let status = encKey.withUnsafeBytes { keyPtr in
            iv.withUnsafeBytes { ivPtr in
                plaintext.withUnsafeBytes { ptPtr in
                    CCCrypt(
                        CCOperation(kCCEncrypt),
                        CCAlgorithm(kCCAlgorithmAES),
                        CCOptions(kCCOptionPKCS7Padding),
                        keyPtr.baseAddress, encKey.count,
                        ivPtr.baseAddress,
                        ptPtr.baseAddress, plaintext.count,
                        &outBytes, outCapacity,
                        &outLength
                    )
                }
            }
        }
        guard status == kCCSuccess else { throw CryptoError.encryptionFailed }
        return Data(bytes: outBytes, count: outLength)
    }

    private func aes256CBCDecrypt(ciphertext: Data, iv: Data) throws -> Data {
        let outCapacity = ciphertext.count + kCCBlockSizeAES128
        var outBytes = [UInt8](repeating: 0, count: outCapacity)
        var outLength: size_t = 0

        let status = encKey.withUnsafeBytes { keyPtr in
            iv.withUnsafeBytes { ivPtr in
                ciphertext.withUnsafeBytes { ctPtr in
                    CCCrypt(
                        CCOperation(kCCDecrypt),
                        CCAlgorithm(kCCAlgorithmAES),
                        CCOptions(kCCOptionPKCS7Padding),
                        keyPtr.baseAddress, encKey.count,
                        ivPtr.baseAddress,
                        ctPtr.baseAddress, ciphertext.count,
                        &outBytes, outCapacity,
                        &outLength
                    )
                }
            }
        }
        guard status == kCCSuccess else { throw CryptoError.decryptionFailed }
        return Data(bytes: outBytes, count: outLength)
    }
}
