// Puts a Vexel screenshot in a Mac window frame (rounded corners, the three window buttons) on a soft background with a
// subtle shadow, for the README and release pages.
//
//   swift scripts/frame-screenshot.swift <window.png> <out.png> [width] [plain]
//
// "plain" leaves out the window buttons (couch mode, which runs full screen on a TV).
//
// The window png is what XSTREAM_DEMO_SHOT saves (the window's content at 2x); the output is <width> wide (default 1800).
import AppKit

let args = CommandLine.arguments
guard args.count >= 3, let shot = NSImage(contentsOfFile: args[1]) else {
    print("usage: swift scripts/frame-screenshot.swift <window.png> <out.png> [width]"); exit(1)
}
let outWidth = args.count > 3 ? Double(args[3]) ?? 1800 : 1800
let plain = args.count > 4 && args[4] == "plain"

// Work at the screenshot's own pixel size, then scale down once at the end.
var rect = NSRect(origin: .zero, size: shot.size)
let cg = shot.cgImage(forProposedRect: &rect, context: nil, hints: nil)!
let w = Double(cg.width), h = Double(cg.height)
let scale = w / 1440                       // 2.0 for a 1440-wide window at 2x
let pad = 150 * scale, radius = 12 * scale
let W = Int(w + pad * 2), H = Int(h + pad * 2)

let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: W, pixelsHigh: H, bitsPerSample: 8, samplesPerPixel: 4,
                           hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
NSGraphicsContext.saveGraphicsState()
let ctx = NSGraphicsContext(bitmapImageRep: rep)!
NSGraphicsContext.current = ctx
let c = ctx.cgContext

// Background: Vexel's dark green into near-black, with a soft light behind the window.
let bg = NSGradient(colors: [NSColor(red: 0.07, green: 0.20, blue: 0.16, alpha: 1), NSColor(red: 0.04, green: 0.05, blue: 0.08, alpha: 1)])!
bg.draw(in: NSRect(x: 0, y: 0, width: W, height: H), angle: -60)
let glow = NSGradient(colors: [NSColor(red: 0.24, green: 0.86, blue: 0.59, alpha: 0.16), NSColor(red: 0.24, green: 0.86, blue: 0.59, alpha: 0)])!
glow.draw(fromCenter: NSPoint(x: Double(W) / 2, y: Double(H) * 0.6), radius: 0,
          toCenter: NSPoint(x: Double(W) / 2, y: Double(H) * 0.6), radius: Double(W) * 0.55, options: [])

let win = NSRect(x: pad, y: pad, width: w, height: h)
let shape = NSBezierPath(roundedRect: win, xRadius: radius, yRadius: radius)

// Shadow: soft and low, like macOS's own.
c.saveGState()
c.setShadow(offset: CGSize(width: 0, height: -24 * scale), blur: 70 * scale, color: NSColor(white: 0, alpha: 0.55).cgColor)
NSColor.black.setFill(); shape.fill()
c.restoreGState()

// The window, clipped to its rounded corners.
c.saveGState()
shape.addClip()
c.draw(cg, in: win)
c.restoreGState()

// A hairline border and the three window buttons (the screenshot doesn't include macOS's own).
NSColor(white: 1, alpha: 0.14).setStroke()
let border = NSBezierPath(roundedRect: win.insetBy(dx: 0.5 * scale, dy: 0.5 * scale), xRadius: radius, yRadius: radius)
border.lineWidth = 1 * scale; border.stroke()
let colors = [NSColor(red: 1.0, green: 0.37, blue: 0.34, alpha: 1), NSColor(red: 1.0, green: 0.74, blue: 0.18, alpha: 1),
              NSColor(red: 0.16, green: 0.79, blue: 0.25, alpha: 1)]
for (i, col) in (plain ? [] : colors).enumerated() {
    let d = 12 * scale
    let x = pad + (20 + Double(i) * 20) * scale - d / 2, y = pad + h - 22 * scale - d / 2
    col.setFill(); NSBezierPath(ovalIn: NSRect(x: x, y: y, width: d, height: d)).fill()
}
NSGraphicsContext.restoreGraphicsState()

// Scale to the output width.
let outH = Int(Double(H) * outWidth / Double(W))
let out = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: Int(outWidth), pixelsHigh: outH, bitsPerSample: 8, samplesPerPixel: 4,
                           hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
NSGraphicsContext.saveGraphicsState()
NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: out)
NSGraphicsContext.current!.imageInterpolation = .high
rep.draw(in: NSRect(x: 0, y: 0, width: outWidth, height: Double(outH)))
NSGraphicsContext.restoreGraphicsState()
try! out.representation(using: .png, properties: [:])!.write(to: URL(fileURLWithPath: args[2]))
print("Framed \(args[1]) -> \(args[2]) (\(Int(outWidth))x\(outH))")
