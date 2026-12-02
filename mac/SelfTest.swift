import Foundation

@main
enum SayWarpSelfTest {
    private static var totalCount = 0
    private static var passedCount = 0

    static func main() {
        let args = CommandLine.arguments
        guard args.count >= 2 else {
            fputs("Usage: SayWarpSelfTest <path-to-test-vectors.json>\n", stderr)
            exit(1)
        }

        let vectorPath = args[1]
        let fileURL = URL(fileURLWithPath: vectorPath)
        guard let rawData = try? Data(contentsOf: fileURL),
              let root = (try? JSONSerialization.jsonObject(with: rawData, options: [])) as? [String: Any],
              let v2 = root["v2"] as? [String: Any],
              let v3 = root["v3"] as? [String: Any] else {
            fputs("[FAIL] 无法读取或解析测试向量文件 (缺少 v2/v3): \(vectorPath)\n", stderr)
            exit(1)
        }

        runNormalizeCodeTests(v2["normalize_code"] as? [[String: Any]])
        runMasterKeyTests(prefix: "v2/master_key", items: v2["master_key"] as? [[String: Any]], isV3Pair: false)
        runSessionDeriveTests(prefix: "v2/session_derive", items: v2["session_derive"] as? [[String: Any]], isV3: false)
        runFrameTests(prefix: "v2/frames", items: v2["frames"] as? [[String: Any]])
        runFrameRejectTests(prefix: "v2/frame_rejects", items: v2["frame_rejects"] as? [[String: Any]])

        runMasterKeyTests(prefix: "v3/pair_master_key", items: v3["pair_master_key"] as? [[String: Any]], isV3Pair: true)
        runSessionDeriveTests(prefix: "v3/session_derive", items: v3["session_derive"] as? [[String: Any]], isV3: true)
        runFrameTests(prefix: "v3/frames", items: v3["frames"] as? [[String: Any]])
        runFrameRejectTests(prefix: "v3/frame_rejects", items: v3["frame_rejects"] as? [[String: Any]])

        print("Summary: \(passedCount)/\(totalCount) passed")
        if totalCount == 0 || passedCount != totalCount {
            exit(1)
        }
        exit(0)
    }

    private static func record(_ label: String, passed: Bool, detail: String? = nil) {
        totalCount += 1
        if passed {
            passedCount += 1
            print("[PASS] \(label)")
        } else {
            let suffix = detail.map { " — \($0)" } ?? ""
            print("[FAIL] \(label)\(suffix)")
        }
    }

    private static func runNormalizeCodeTests(_ items: [[String: Any]]?) {
        guard let items = items, !items.isEmpty else {
            record("v2/normalize_code", passed: false, detail: "missing or empty section")
            return
        }
        for item in items {
            let name = (item["name"] as? String) ?? "(unnamed)"
            let label = "v2/normalize_code/\(name)"
            guard let input = item["input"] as? String,
                  let expected = item["expected"] as? String else {
                record(label, passed: false, detail: "missing fields")
                continue
            }
            let actual = WarpCrypto.normalizeCode(input)
            if actual == expected {
                record(label, passed: true)
            } else {
                record(label, passed: false, detail: "expected '\(expected)', got '\(actual)'")
            }
        }
    }

    private static func runMasterKeyTests(prefix: String, items: [[String: Any]]?, isV3Pair: Bool) {
        guard let items = items, !items.isEmpty else {
            record(prefix, passed: false, detail: "missing or empty section")
            return
        }
        for item in items {
            let name = (item["name"] as? String) ?? "(unnamed)"
            let label = "\(prefix)/\(name)"
            guard let code = item["pairing_code"] as? String,
                  let expectedB64 = item["expected_master_key_b64"] as? String else {
                record(label, passed: false, detail: "missing fields")
                continue
            }
            let actual = isV3Pair
                ? WarpCrypto.deriveMasterKeyV3Pair(pairingCode: code)
                : WarpCrypto.deriveMasterKey(pairingCode: code)
            let actualB64 = actual.base64EncodedString()
            if actualB64 == expectedB64 {
                record(label, passed: true)
            } else {
                record(label, passed: false, detail: "expected \(expectedB64), got \(actualB64)")
            }
        }
    }

    private static func runSessionDeriveTests(prefix: String, items: [[String: Any]]?, isV3: Bool) {
        guard let items = items, !items.isEmpty else {
            record(prefix, passed: false, detail: "missing or empty section")
            return
        }
        for item in items {
            let name = (item["name"] as? String) ?? "(unnamed)"
            let label = "\(prefix)/\(name)"
            guard let mkB64 = item["master_key_b64"] as? String,
                  let snB64 = item["server_nonce_b64"] as? String,
                  let cnB64 = item["client_nonce_b64"] as? String,
                  let expSeed = item["expected_seed_b64"] as? String,
                  let expEnc = item["expected_enc_key_b64"] as? String,
                  let expMac = item["expected_mac_key_b64"] as? String,
                  let expClientProof = item["expected_client_proof_b64"] as? String,
                  let expServerProof = item["expected_server_proof_b64"] as? String,
                  let mk = Data(base64Encoded: mkB64),
                  let sn = Data(base64Encoded: snB64),
                  let cn = Data(base64Encoded: cnB64) else {
                record(label, passed: false, detail: "missing or invalid base64 fields")
                continue
            }

            let d = isV3
                ? WarpCrypto.deriveSessionDetailsV3(masterKey: mk, serverNonce: sn, clientNonce: cn)
                : WarpCrypto.deriveSessionDetails(masterKey: mk, serverNonce: sn, clientNonce: cn)
            var mismatches: [String] = []
            if d.sessionSeed.base64EncodedString() != expSeed {
                mismatches.append("seed")
            }
            if d.encKey.base64EncodedString() != expEnc {
                mismatches.append("encKey")
            }
            if d.macKey.base64EncodedString() != expMac {
                mismatches.append("macKey")
            }
            if d.clientProof.base64EncodedString() != expClientProof {
                mismatches.append("clientProof")
            }
            if d.expectedServerProof.base64EncodedString() != expServerProof {
                mismatches.append("serverProof")
            }

            if mismatches.isEmpty {
                record(label, passed: true)
            } else {
                record(label, passed: false, detail: "mismatch: \(mismatches.joined(separator: ", "))")
            }
        }
    }

    private static func runFrameTests(prefix: String, items: [[String: Any]]?) {
        guard let items = items, !items.isEmpty else {
            record(prefix, passed: false, detail: "missing or empty section")
            return
        }
        for item in items {
            let name = (item["name"] as? String) ?? "(unnamed)"
            let label = "\(prefix)/\(name)"
            guard let encB64 = item["enc_key_b64"] as? String,
                  let macB64 = item["mac_key_b64"] as? String,
                  let dirNum = item["direction"] as? NSNumber,
                  let seqNum = item["seq"] as? NSNumber,
                  let ivB64 = item["iv_b64"] as? String,
                  let plaintextUtf8 = item["plaintext_utf8"] as? String,
                  let expCtB64 = item["expected_ct_b64"] as? String,
                  let expMacB64 = item["expected_mac_b64"] as? String,
                  let encKey = Data(base64Encoded: encB64),
                  let macKey = Data(base64Encoded: macB64),
                  let iv = Data(base64Encoded: ivB64) else {
                record(label, passed: false, detail: "missing or invalid fields")
                continue
            }

            let dir = dirNum.uint8Value
            let seq = seqNum.uint64Value
            let sender = WarpCrypto(encKey: encKey, macKey: macKey)
            let receiver = WarpCrypto(encKey: encKey, macKey: macKey)

            do {
                let sealed = try sender.sealWithIV(
                    plaintext: Data(plaintextUtf8.utf8),
                    direction: dir,
                    seq: seq,
                    iv: iv
                )
                let actualCt = (sealed["ct"] as? String) ?? ""
                let actualMac = (sealed["mac"] as? String) ?? ""

                var mismatches: [String] = []
                if actualCt != expCtB64 {
                    mismatches.append("ct")
                }
                if actualMac != expMacB64 {
                    mismatches.append("mac")
                }

                let envelope: [String: Any] = [
                    "s": seq,
                    "iv": ivB64,
                    "ct": expCtB64,
                    "mac": expMacB64
                ]
                let decrypted = try receiver.open(envelope: envelope, expectedDirection: dir)
                let decryptedStr = String(data: decrypted, encoding: .utf8)
                if decryptedStr != plaintextUtf8 {
                    mismatches.append("decrypted_plaintext")
                }

                if mismatches.isEmpty {
                    record(label, passed: true)
                } else {
                    record(label, passed: false, detail: "mismatch: \(mismatches.joined(separator: ", "))")
                }
            } catch {
                record(label, passed: false, detail: "unexpected error: \(error)")
            }
        }
    }

    private static func runFrameRejectTests(prefix: String, items: [[String: Any]]?) {
        guard let items = items, !items.isEmpty else {
            record(prefix, passed: false, detail: "missing or empty section")
            return
        }
        for item in items {
            let name = (item["name"] as? String) ?? "(unnamed)"
            let label = "\(prefix)/\(name)"
            guard let encB64 = item["enc_key_b64"] as? String,
                  let macB64 = item["mac_key_b64"] as? String,
                  let dirNum = item["direction"] as? NSNumber,
                  let frame = item["frame"] as? [String: Any],
                  let expectedErr = item["expected_error"] as? String,
                  let encKey = Data(base64Encoded: encB64),
                  let macKey = Data(base64Encoded: macB64) else {
                record(label, passed: false, detail: "missing or invalid fields")
                continue
            }

            let dir = dirNum.uint8Value
            let setupFrames = (item["setup_valid_frames"] as? [[String: Any]]) ?? []
            let receiver = WarpCrypto(encKey: encKey, macKey: macKey)

            var setupFailed = false
            for (idx, sf) in setupFrames.enumerated() {
                do {
                    _ = try receiver.open(envelope: sf, expectedDirection: dir)
                } catch {
                    record(label, passed: false, detail: "setup frame #\(idx) failed: \(error)")
                    setupFailed = true
                    break
                }
            }
            if setupFailed { continue }

            do {
                _ = try receiver.open(envelope: frame, expectedDirection: dir)
                record(label, passed: false, detail: "expected error '\(expectedErr)', but open succeeded")
            } catch let cryptoErr as CryptoError {
                let actualErr: String
                switch cryptoErr {
                case .macMismatch: actualErr = "mac_mismatch"
                case .replayDetected: actualErr = "replay_detected"
                case .invalidFrame: actualErr = "invalid_frame"
                case .decryptionFailed: actualErr = "decryption_failed"
                case .encryptionFailed: actualErr = "encryption_failed"
                case .randomFailed: actualErr = "random_failed"
                }
                if actualErr == expectedErr {
                    record(label, passed: true)
                } else {
                    record(label, passed: false, detail: "expected '\(expectedErr)', got '\(actualErr)'")
                }
            } catch {
                record(label, passed: false, detail: "expected '\(expectedErr)', got unexpected error: \(error)")
            }
        }
    }
}
