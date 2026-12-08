import AppKit

@MainActor
func renderDemo() throws {
    let width = 1920
    let height = 1080
    let frameRate = 60
    let frameCount = 7 * frameRate
    let canvas = CGRect(x: 0, y: 0, width: width, height: height)
    let window = CGRect(x: 300, y: 207, width: 1320, height: 716)
    let rowBytes = width * 4
    let byteCount = rowBytes * height
    var pixels = Data(repeating: 0, count: byteCount)
    let colorSpace = CGColorSpaceCreateDeviceRGB()
    let bitmapInfo = CGBitmapInfo.byteOrder32Little.rawValue | CGImageAlphaInfo.noneSkipFirst.rawValue
    let ice = NSColor(srgbRed: 0.93, green: 0.95, blue: 1, alpha: 1)
    let muted = NSColor(srgbRed: 0.64, green: 0.70, blue: 0.82, alpha: 1)

    for index in 0..<frameCount {
        let time = Double(index) / Double(frameRate)
        try pixels.withUnsafeMutableBytes { bytes in
            guard let context = CGContext(data: bytes.baseAddress, width: width, height: height,
                                          bitsPerComponent: 8, bytesPerRow: rowBytes,
                                          space: colorSpace, bitmapInfo: bitmapInfo) else {
                throw CocoaError(.fileWriteUnknown)
            }
            drawScene(context, canvas: canvas, window: window, time: time, ice: ice, muted: muted)
        }
        try FileHandle.standardOutput.write(contentsOf: pixels)
    }
}

@MainActor
private func drawScene(_ context: CGContext, canvas: CGRect, window: CGRect, time: Double,
                       ice: NSColor, muted: NSColor) {
    let gradient = CGGradient(
        colorsSpace: CGColorSpaceCreateDeviceRGB(),
        colors: [color(0x1C2146), color(0x0A1021), color(0x090B14)] as CFArray,
        locations: [0, 0.66, 1]
    )!
    context.drawLinearGradient(gradient, start: CGPoint(x: 0, y: canvas.maxY),
                               end: CGPoint(x: canvas.maxX, y: 0), options: [])

    let top = CGPoint(x: canvas.midX, y: 997)
    StartupAnimation.drawText("T3 Code 启动动画", at: top, font: .systemFont(ofSize: 48, weight: .semibold),
                              color: ice, context: context)
    context.setShadow(offset: CGSize(width: 0, height: -12), blur: 44, color: color(0x000000, 0.5))
    rounded(context, rect: window, radius: 19, fill: color(0x141A2A), border: color(0x404B68))
    context.setShadow(offset: .zero, blur: 0)
    context.setFillColor(color(0x31394F))
    context.fill(CGRect(x: window.minX + 1, y: window.maxY - 56, width: window.width - 2, height: 1))
    for (index, tint) in [0xF3737A, 0xE5B963, 0x65C68E].enumerated() {
        context.setFillColor(color(UInt32(tint)))
        context.fillEllipse(in: CGRect(x: window.minX + 21 + CGFloat(index) * 22, y: window.maxY - 34,
                                       width: 12, height: 12))
    }
    StartupAnimation.drawText("演示窗口", at: CGPoint(x: window.midX, y: window.maxY - 28),
                              font: .systemFont(ofSize: 21, weight: .medium), color: muted, context: context)
    StartupAnimation.drawText("窗口已就绪", at: CGPoint(x: window.midX, y: window.midY - 14),
                              font: .systemFont(ofSize: 28, weight: .medium), color: ice, context: context)

    let isSkipExample = time >= 3.67
    let start = isSkipExample ? 4.14 : 0.70
    let skipTime = 5.29
    let elapsed = time - start
    let overlayFrame = window.insetBy(dx: 1, dy: 1)
    let button = StartupAnimation.skipRect(in: overlayFrame)
    if elapsed > 0, elapsed < StartupAnimation.duration, !isSkipExample || time < skipTime {
        StartupAnimation.draw(in: overlayFrame, time: elapsed, context: context)
        context.saveGState()
        context.setAlpha(StartupAnimation.opacity(at: elapsed))
        rounded(context, rect: button, radius: 7, fill: color(0x282D45), border: color(0x515C7C))
        StartupAnimation.drawText("跳过", at: CGPoint(x: button.midX, y: button.midY),
                                  font: .systemFont(ofSize: 16, weight: .medium), color: ice, context: context)
        context.restoreGState()
    }
    if isSkipExample {
        drawPointer(context, time: time, skipTime: skipTime, button: button)
    }

    let caption = isSkipExample ? "点按「跳过」，动画立即收起" : "T3 Code 启动时，动画跟随窗口播放"
    StartupAnimation.drawText(caption, at: CGPoint(x: canvas.midX, y: 136),
                              font: .systemFont(ofSize: 31, weight: .medium), color: ice, context: context)
    StartupAnimation.drawText("macOS 菜单栏应用", at: CGPoint(x: canvas.midX, y: 78),
                              font: .systemFont(ofSize: 22), color: muted, context: context)
}

private func drawPointer(_ context: CGContext, time: Double, skipTime: Double, button: CGRect) {
    guard time >= 4.69, time <= 5.75 else { return }
    let travel = min(1, (time - 4.69) / 0.60)
    let eased = travel * travel * (3 - 2 * travel)
    let tip = CGPoint(x: button.midX - 180 * (1 - eased), y: button.midY - 85 * (1 - eased))
    context.saveGState()
    context.setAlpha(min(1, (5.75 - time) / 0.2))
    if time >= skipTime {
        let progress = min(1, (time - skipTime) / 0.38)
        let radius = 9 + 26 * progress
        context.setStrokeColor(color(0x88CFFE, 1 - progress))
        context.setLineWidth(2.5)
        context.strokeEllipse(in: CGRect(x: tip.x - radius, y: tip.y - radius,
                                         width: radius * 2, height: radius * 2))
    }
    context.translateBy(x: tip.x, y: tip.y)
    context.addLines(between: [
        .zero, CGPoint(x: 0, y: -30), CGPoint(x: 7, y: -23),
        CGPoint(x: 12, y: -34), CGPoint(x: 17, y: -31),
        CGPoint(x: 12, y: -20), CGPoint(x: 22, y: -19)
    ])
    context.closePath()
    context.setFillColor(color(0xFBFCFF))
    context.setStrokeColor(color(0x172033))
    context.setLineWidth(2)
    context.drawPath(using: .fillStroke)
    context.restoreGState()
}

private func color(_ hex: UInt32, _ alpha: CGFloat = 1) -> CGColor {
    CGColor(red: CGFloat((hex >> 16) & 255) / 255, green: CGFloat((hex >> 8) & 255) / 255,
            blue: CGFloat(hex & 255) / 255, alpha: alpha)
}

private func rounded(_ context: CGContext, rect: CGRect, radius: CGFloat, fill: CGColor, border: CGColor) {
    context.addPath(CGPath(roundedRect: rect, cornerWidth: radius, cornerHeight: radius, transform: nil))
    context.setFillColor(fill)
    context.setStrokeColor(border)
    context.setLineWidth(1)
    context.drawPath(using: .fillStroke)
}

try MainActor.assumeIsolated { try renderDemo() }
