import AppKit

/// 顶部菜单栏与胶囊内共用的「像素风黑曜石薄荷青方团子外星喵 + 天线像素波纹」精灵渲染器
/// 与像素风 AppIcon 保持 100% 一致的 24x20 手工像素矩阵：
/// - 待机态：平切微眯像素眼 + 静默小圆柱天线
/// - 发送态：眼睛睁圆亮薄荷青光 + 像素波纹由内向外扩散
/// - 接收态：眼睛睁圆亮冰青光 + 像素波纹由外向内收束
enum CatSignalState {
    case idle
    case paused
    case needsPairing
    case sending(phase: Int)    // 1...3 向外扩散
    case receiving(phase: Int)  // 1...3 向内收束
}

enum CatStatusIcon {
    static let mintCyan   = NSColor(calibratedRed: 0.29, green: 0.95, blue: 0.77, alpha: 1.0) // #4AF2C5
    static let iceCyan    = NSColor(calibratedRed: 0.22, green: 0.91, blue: 1.00, alpha: 1.0) // #38E8FF
    static let orbBright  = NSColor(calibratedRed: 0.84, green: 1.00, blue: 0.96, alpha: 1.0) // #D6FFF5
    static let catFill    = NSColor(calibratedRed: 0.12, green: 0.145, blue: 0.205, alpha: 1.0) // #1F2534
    static let catShade   = NSColor(calibratedRed: 0.16, green: 0.195, blue: 0.275, alpha: 1.0) // #293246
    static let innerEar   = NSColor(calibratedRed: 0.18, green: 0.43, blue: 0.42, alpha: 1.0)  // #2E6E6B
    static let rodColor   = NSColor(calibratedRed: 0.37, green: 0.43, blue: 0.52, alpha: 1.0)  // #5E6E85

    /// 24x20 像素精灵矩阵（严格对称，中心在列 11..12）
    /// 图例：. 透明 | O 荧光描边 | F 猫身底色 | S 顶缘微亮 | E 内耳 | R 天线杆 | H 圆形光晕 | B 亮芯
    ///       Y 眼睛 | W 睁圆眼上沿 | M 独立小鼻与猫嘴 | 1/2/3 像素信号波纹环
    private static let spriteRows: [String] = [
        "..........HHHH..........", // 0
        "...3..2..HOOOOH..2..3...", // 1
        "..3..2.1.HOBBOH.1.2..3..", // 2
        "..3..2.1.HOBBOH.1.2..3..", // 3
        "...3..2..HOOOOH..2..3...", // 4
        "..........HRRH..........", // 5
        "....OO.....RR.....OO....", // 6
        "...OEEO....RR....OEEO...", // 7
        "...OEEEOOOOOOOOOOEEEO...", // 8
        "...OEEOSSSSSSSSSSOEEO...", // 9
        "...OFFFFFFFFFFFFFFFFO...", // 10
        "...OFFFWWFFFFFFWWFFFO...", // 11 (收发时亮起，使眼睛从微眯瞬间睁圆！)
        "...OFFYYYYFFFFYYYYFFO...", // 12 (宽眼距平切微眯眼上沿 / 圆眼中段)
        "...OFFFYYFFFFFFYYFFFO...", // 13 (眼睛下沿)
        "...OFFFFFFFMMFFFFFFFO...", // 14 (居中 2px 小鼻)
        "...OFFFFFFFFFFFFFFFFO...", // 15 (干净留白)
        "...OFFFFFMFMMFMFFFFFO...", // 16 (经典像素小猫嘴 ω 上沿)
        "...OFFFFFFMFFMFFFFFFO...", // 17 (经典像素小猫嘴 ω 下弧)
        "....OFFFFFFFFFFFFFFO....", // 18
        ".....OOOOOOOOOOOOOO....."  // 19
    ]

    static func render(state: CatSignalState) -> NSImage {
        let size = NSSize(width: 22, height: 18)
        let isTemplate: Bool
        switch state {
        case .idle, .paused, .needsPairing:
            isTemplate = true
        case .sending, .receiving:
            isTemplate = false
        }

        let image = NSImage(size: size, flipped: false) { _ in
            drawPixelCat(in: NSRect(origin: .zero, size: size), state: state, monochromeTemplate: isTemplate)
            return true
        }
        image.isTemplate = isTemplate
        return image
    }

    static func drawFullColorCat(in rect: NSRect, state: CatSignalState) {
        drawPixelCat(in: rect, state: state, monochromeTemplate: false)
    }

    private static func drawPixelCat(in rect: NSRect, state: CatSignalState, monochromeTemplate: Bool) {
        NSGraphicsContext.saveGraphicsState()
        defer { NSGraphicsContext.restoreGraphicsState() }
        NSGraphicsContext.current?.shouldAntialias = false

        let cols = 24
        let rows = 20
        let cell = min(rect.width / CGFloat(cols), rect.height / CGFloat(rows))
        let totalW = cell * CGFloat(cols)
        let totalH = cell * CGFloat(rows)
        let ox = rect.midX - totalW / 2.0
        let oy = rect.midY - totalH / 2.0

        let accent: NSColor
        let eyesWideOpen: Bool
        var activeRing = 0
        var outward = true
        var isPaused = false
        var showPairDot = false

        switch state {
        case .idle:
            accent = monochromeTemplate ? .black : mintCyan
            eyesWideOpen = false
        case .paused:
            accent = monochromeTemplate ? NSColor.black.withAlphaComponent(0.42) : NSColor(white: 0.55, alpha: 1.0)
            eyesWideOpen = false
            isPaused = true
        case .needsPairing:
            accent = monochromeTemplate ? NSColor.black.withAlphaComponent(0.85) : NSColor(calibratedRed: 0.96, green: 0.70, blue: 0.22, alpha: 1.0)
            eyesWideOpen = false
            showPairDot = true
        case .sending(let phase):
            accent = mintCyan
            eyesWideOpen = true
            activeRing = max(1, min(3, phase))
            outward = true
        case .receiving(let phase):
            accent = iceCyan
            eyesWideOpen = true
            activeRing = 4 - max(1, min(3, phase))
            outward = false
        }

        let haloAlpha: CGFloat = eyesWideOpen ? 0.36 : 0.22

        for r in 0..<rows {
            let line = Array(spriteRows[r])
            let y = oy + CGFloat(rows - 1 - r) * cell
            for c in 0..<cols {
                let ch = line[c]
                if ch == "." { continue }

                let color: NSColor?
                switch ch {
                case "O":
                    color = accent
                case "B":
                    color = monochromeTemplate ? accent : orbBright
                case "H":
                    color = monochromeTemplate ? nil : accent.withAlphaComponent(haloAlpha)
                case "R":
                    color = monochromeTemplate ? accent : (isPaused ? accent : rodColor)
                case "F":
                    color = monochromeTemplate ? nil : catFill
                case "S":
                    color = monochromeTemplate ? nil : catShade
                case "E":
                    color = monochromeTemplate ? nil : (isPaused ? catShade : innerEar)
                case "Y":
                    color = accent
                case "W":
                    if eyesWideOpen {
                        color = accent
                    } else {
                        color = monochromeTemplate ? nil : catFill
                    }
                case "M":
                    color = accent
                case "1", "2", "3":
                    let ring = Int(String(ch)) ?? 0
                    if activeRing == 0 {
                        color = nil
                    } else {
                        let visible = outward ? (ring <= activeRing) : (ring == activeRing || ring == activeRing + 1)
                        if visible {
                            let alpha: CGFloat = (ring == activeRing) ? 1.0 : 0.38
                            color = accent.withAlphaComponent(alpha)
                        } else {
                            color = nil
                        }
                    }
                default:
                    color = nil
                }

                if let fill = color {
                    fill.setFill()
                    // 略微重叠 0.05pt 防止非整数缩放出现细缝
                    NSRect(x: ox + CGFloat(c) * cell, y: y, width: cell + 0.05, height: cell + 0.05).fill()
                }
            }
        }

        if showPairDot {
            accent.setFill()
            NSRect(x: ox + CGFloat(cols - 3) * cell, y: oy, width: cell * 2.6, height: cell * 2.6).fill()
        }
    }
}

/// 可嵌入胶囊浮窗左侧的像素风动态外星喵视图
final class CatAvatarView: NSView {
    var signalState: CatSignalState = .idle {
        didSet { needsDisplay = true }
    }

    override func draw(_ dirtyRect: NSRect) {
        super.draw(dirtyRect)
        CatStatusIcon.drawFullColorCat(in: bounds, state: signalState)
    }
}
