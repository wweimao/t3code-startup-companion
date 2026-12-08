import AppKit

@MainActor
enum StartupAnimation {
    static let duration = 2.18
    static let skipSize = CGSize(width: 64, height: 32)

    static func skipRect(in bounds: CGRect) -> CGRect {
        CGRect(x: bounds.maxX - skipSize.width - 16,
               y: bounds.maxY - skipSize.height - 13,
               width: skipSize.width, height: skipSize.height)
    }

    private static let sky = CGColor(red: 0.42, green: 0.82, blue: 1, alpha: 1)
    private static let lilac = CGColor(red: 0.76, green: 0.54, blue: 1, alpha: 1)
    private static let white = CGColor(red: 0.96, green: 0.98, blue: 1, alpha: 1)
    private static let space = CGColorSpaceCreateDeviceRGB()
    private static let blades: [(color: CGColor, mirror: CGFloat, delay: Double)] = [
        (sky, 1, 0.04), (lilac, -1, 0.18)
    ]

    static func opacity(at time: Double) -> CGFloat {
        progress(time, start: 0, duration: 0.16)
            * (1 - progress(time, start: 1.64, duration: 0.54))
    }

    static func draw(in bounds: CGRect, time: Double, context: CGContext) {
        let opacity = opacity(at: time)
        guard opacity > 0, !bounds.isEmpty else { return }

        context.saveGState()
        context.addPath(CGPath(roundedRect: bounds, cornerWidth: 12, cornerHeight: 12, transform: nil))
        context.clip()
        context.setAlpha(opacity)
        context.beginTransparencyLayer(auxiliaryInfo: nil)
        context.setFillColor(CGColor(red: 0.022, green: 0.031, blue: 0.068, alpha: 0.98))
        context.fill(bounds)
        let center = CGPoint(x: bounds.midX, y: bounds.midY + bounds.height * 0.06)
        glow(context, at: center, radius: min(bounds.width, bounds.height) * 0.66,
             color: CGColor(red: 0.25, green: 0.18, blue: 0.58, alpha: 0.52))

        let scale = min(bounds.width / 470, bounds.height / 300, 1.55)
        context.translateBy(x: center.x, y: center.y)
        context.scaleBy(x: scale, y: scale)
        drawOrbit(context)
        for blade in blades {
            let reveal = progress(time, start: blade.delay, duration: 0.53)
            drawBlade(context, color: blade.color, mirror: blade.mirror, reveal: reveal)
        }

        let flash = progress(time, start: 0.59, duration: 0.12)
            * (1 - progress(time, start: 0.73, duration: 0.49))
        if flash > 0 {
            context.saveGState()
            context.setAlpha(flash)
            glow(context, at: .zero, radius: 76, color: lilac.copy(alpha: 0.66)!)
            fill(context, color: white, points: [
                CGPoint(x: 0, y: 37), CGPoint(x: 5, y: 6), CGPoint(x: 36, y: 0),
                CGPoint(x: 5, y: -6), CGPoint(x: 0, y: -37), CGPoint(x: -5, y: -6),
                CGPoint(x: -36, y: 0), CGPoint(x: -5, y: 6)
            ])
            context.restoreGState()
        }

        let title = progress(time, start: 0.85, duration: 0.38)
        drawText("T3 CODE", at: CGPoint(x: 0, y: -115 + 8 * title),
                 font: .systemFont(ofSize: 23, weight: .semibold),
                 color: NSColor(cgColor: white)!.withAlphaComponent(title),
                 tracking: 6, context: context)
        context.endTransparencyLayer()
        context.restoreGState()
    }

    static func drawText(_ text: String, at center: CGPoint, font: NSFont,
                         color: NSColor, tracking: CGFloat = 0, context: CGContext) {
        let label = NSAttributedString(string: text, attributes: [
            .font: font, .foregroundColor: color, .kern: tracking
        ])
        let size = label.size()
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = NSGraphicsContext(cgContext: context, flipped: false)
        label.draw(at: CGPoint(x: center.x - size.width / 2, y: center.y - size.height / 2))
        NSGraphicsContext.restoreGraphicsState()
    }

    private static func progress(_ time: Double, start: Double, duration: Double) -> CGFloat {
        let amount = min(1, max(0, (time - start) / duration))
        return CGFloat(amount * amount * (3 - 2 * amount))
    }

    private static func drawOrbit(_ context: CGContext) {
        context.saveGState()
        context.setLineWidth(0.7)
        context.setStrokeColor(lilac.copy(alpha: 0.32)!)
        context.strokeEllipse(in: CGRect(x: -74, y: -74, width: 148, height: 148))
        context.setLineDash(phase: 0, lengths: [1, 5])
        context.setStrokeColor(sky.copy(alpha: 0.34)!)
        context.strokeEllipse(in: CGRect(x: -89, y: -89, width: 178, height: 178))
        context.restoreGState()
    }

    private static func drawBlade(_ context: CGContext, color: CGColor, mirror: CGFloat,
                                  reveal: CGFloat) {
        guard reveal > 0 else { return }
        context.saveGState()
        context.scaleBy(x: mirror, y: 1)
        context.translateBy(x: -64 * (1 - reveal), y: -32 * (1 - reveal))
        context.setAlpha(reveal)
        let outline = CGMutablePath()
        outline.move(to: CGPoint(x: -161, y: -72))
        outline.addQuadCurve(to: CGPoint(x: -48, y: -26), control: CGPoint(x: -83, y: -44))
        outline.addLine(to: CGPoint(x: 65, y: 58))
        outline.addLine(to: CGPoint(x: 91, y: 66))
        outline.addLine(to: CGPoint(x: 74, y: 40))
        outline.addLine(to: CGPoint(x: -41, y: -40))
        outline.addQuadCurve(to: CGPoint(x: -161, y: -72), control: CGPoint(x: -83, y: -60))
        outline.closeSubpath()
        context.setShadow(offset: .zero, blur: 20, color: color.copy(alpha: 0.8))
        context.setStrokeColor(color)
        context.setLineWidth(1.2)
        context.addPath(outline)
        context.strokePath()
        context.setShadow(offset: .zero, blur: 0)
        context.addPath(outline)
        context.clip()
        if let gradient = CGGradient(colorsSpace: space,
                                     colors: [color.copy(alpha: 0.1)!, color, white] as CFArray,
                                     locations: [0, 0.68, 1]) {
            context.drawLinearGradient(gradient, start: CGPoint(x: -161, y: -72),
                                       end: CGPoint(x: 91, y: 66),
                                       options: [.drawsBeforeStartLocation, .drawsAfterEndLocation])
        }
        context.restoreGState()
    }

    private static func glow(_ context: CGContext, at point: CGPoint, radius: CGFloat, color: CGColor) {
        guard let gradient = CGGradient(colorsSpace: space,
                                        colors: [color, color.copy(alpha: 0)!] as CFArray,
                                        locations: [0, 1]) else { return }
        context.drawRadialGradient(gradient, startCenter: point, startRadius: 0,
                                   endCenter: point, endRadius: radius, options: [])
    }

    private static func fill(_ context: CGContext, color: CGColor, points: [CGPoint]) {
        context.beginPath()
        context.addLines(between: points)
        context.closePath()
        context.setFillColor(color)
        context.fillPath()
    }
}
