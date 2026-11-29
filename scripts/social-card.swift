// Vexel's link card (1280x640): what GitHub, the website and chat apps show when a link to Vexel is shared.
// Logo, name and pitch on the left; a Home screenshot as a Mac window on the right, running off the edge.
//
//   swift scripts/social-card.swift <icon.png> <home-window.png> <out.png>
//
// <home-window.png> is a window shot as XSTREAM_DEMO_SHOT saves it (1440x900 at 2x), drawn whole, at its own shape.
import AppKit

let args = CommandLine.arguments
guard args.count >= 4, let icon = NSImage(contentsOfFile: args[1]), let shot = NSImage(contentsOfFile: args[2]) else {
    print("usage: swift scripts/social-card.swift <icon.png> <home-window.png> <out.png>"); exit(1)
}
let W = 1280, H = 640, k = 2                     // drawn at 2x, saved at 1x for a crisp result
let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: W * k, pixelsHigh: H * k, bitsPerSample: 8, samplesPerPixel: 4,
                           hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
NSGraphicsContext.saveGraphicsState()
let ctx = NSGraphicsContext(bitmapImageRep: rep)!
NSGraphicsContext.current = ctx
ctx.imageInterpolation = .high
let c = ctx.cgContext
c.scaleBy(x: CGFloat(k), y: CGFloat(k))         // work in 1280x640 units; origin bottom-left

let accent = NSColor(red: 0.24, green: 0.86, blue: 0.59, alpha: 1)

// Background: Vexel's dark green into near-black, a soft green light behind the window.
NSGradient(colors: [NSColor(red: 0.07, green: 0.20, blue: 0.16, alpha: 1), NSColor(red: 0.035, green: 0.045, blue: 0.07, alpha: 1)])!
    .draw(in: NSRect(x: 0, y: 0, width: W, height: H), angle: -35)
NSGradient(colors: [accent.withAlphaComponent(0.20), accent.withAlphaComponent(0)])!
    .draw(fromCenter: NSPoint(x: 980, y: 330), radius: 0, toCenter: NSPoint(x: 980, y: 330), radius: 560, options: [])

// The window: the whole screenshot at its own shape (1.6:1), 900 wide, off the right edge.
let ww: Double = 900, wh: Double = ww * Double(shot.size.height) / Double(shot.size.width)
let win = NSRect(x: 590, y: (Double(H) - wh) / 2 - 6, width: ww, height: wh)
let radius = 14.0
let shape = NSBezierPath(roundedRect: win, xRadius: radius, yRadius: radius)
c.saveGState()
c.setShadow(offset: CGSize(width: 0, height: -18), blur: 50, color: NSColor(white: 0, alpha: 0.6).cgColor)
NSColor.black.setFill(); shape.fill()
c.restoreGState()
c.saveGState(); shape.addClip()
shot.draw(in: win, from: .zero, operation: .sourceOver, fraction: 1)
c.restoreGState()
NSColor(white: 1, alpha: 0.16).setStroke()
let rim = NSBezierPath(roundedRect: win.insetBy(dx: 0.5, dy: 0.5), xRadius: radius, yRadius: radius); rim.lineWidth = 1; rim.stroke()
let scale = ww / 1440                            // the window's points at this size
for (i, col) in [NSColor(red: 1, green: 0.37, blue: 0.34, alpha: 1), NSColor(red: 1, green: 0.74, blue: 0.18, alpha: 1),
                 NSColor(red: 0.16, green: 0.79, blue: 0.25, alpha: 1)].enumerated() {
    let d = 12 * scale
    col.setFill()
    NSBezierPath(ovalIn: NSRect(x: win.minX + (20 + Double(i) * 20) * scale - d / 2, y: win.maxY - 22 * scale - d / 2, width: d, height: d)).fill()
}

// Text: logo and name, the pitch, what it streams, where it runs.
func text(_ s: String, _ font: NSFont, _ color: NSColor, at p: NSPoint, kern: Double = 0) {
    (s as NSString).draw(at: p, withAttributes: [.font: font, .foregroundColor: color, .kern: kern])
}
let left = 72.0
icon.draw(in: NSRect(x: left, y: 470, width: 76, height: 76))
text("Vexel", .systemFont(ofSize: 54, weight: .heavy), .white, at: NSPoint(x: left + 94, y: 474), kern: -1)
text("Every game you play,", .systemFont(ofSize: 40, weight: .bold), .white, at: NSPoint(x: left, y: 372), kern: -0.6)
text("one app.", .systemFont(ofSize: 40, weight: .bold), accent, at: NSPoint(x: left, y: 324), kern: -0.6)

// What it streams: four pills, two rows.
let pillFont = NSFont.systemFont(ofSize: 17, weight: .semibold)
var px = left, py = 248.0
for (i, label) in ["Xbox remote play", "Xbox Cloud Gaming", "Gaming PC", "PlayStation"].enumerated() {
    if i == 2 { px = left; py -= 46 }
    let w = (label as NSString).size(withAttributes: [.font: pillFont]).width + 32
    let pill = NSBezierPath(roundedRect: NSRect(x: px, y: py, width: w, height: 34), xRadius: 17, yRadius: 17)
    NSColor(white: 1, alpha: 0.07).setFill(); pill.fill()
    accent.withAlphaComponent(0.45).setStroke(); pill.lineWidth = 1; pill.stroke()
    text(label, pillFont, .white, at: NSPoint(x: px + 16, y: py + 7))
    px += w + 10
}
text("Free and open source  ·  Windows  ·  Mac  ·  Linux  ·  Steam Deck", .systemFont(ofSize: 16, weight: .medium),
     NSColor(white: 1, alpha: 0.6), at: NSPoint(x: left, y: 96))
NSGraphicsContext.restoreGraphicsState()

// Save at 1280x640.
let out = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: W, pixelsHigh: H, bitsPerSample: 8, samplesPerPixel: 4,
                           hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
NSGraphicsContext.saveGraphicsState()
NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: out)
NSGraphicsContext.current!.imageInterpolation = .high
rep.draw(in: NSRect(x: 0, y: 0, width: W, height: H))
NSGraphicsContext.restoreGraphicsState()
try! out.representation(using: .png, properties: [:])!.write(to: URL(fileURLWithPath: args[3]))
print("Card: \(args[3]) (\(W)x\(H))")
