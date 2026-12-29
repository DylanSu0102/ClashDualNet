import AppKit
import CoreGraphics
import Foundation

let fm = FileManager.default
let outputDir = CommandLine.arguments.count > 1 ? CommandLine.arguments[1] : "AppIcon.iconset"
let sourcePath = CommandLine.arguments.count > 2 ? CommandLine.arguments[2] : "../assets/icon_source.jpg"
let outputURL = URL(fileURLWithPath: outputDir, isDirectory: true)

guard let sourceImage = NSImage(contentsOfFile: sourcePath) else {
    fputs("Error: Failed to load icon artwork at \(sourcePath)\n", stderr)
    exit(1)
}
var proposedRect = CGRect(origin: .zero, size: sourceImage.size)
guard let cgSource = sourceImage.cgImage(forProposedRect: &proposedRect, context: nil, hints: nil) else {
    fputs("Error: Failed to obtain CGImage from \(sourcePath)\n", stderr)
    exit(1)
}

try? fm.removeItem(at: outputURL)
try fm.createDirectory(at: outputURL, withIntermediateDirectories: true)

func renderIcon(pixelSize: Int) -> Data {
    let size = CGFloat(pixelSize)
    guard let rep = NSBitmapImageRep(
        bitmapDataPlanes: nil,
        pixelsWide: pixelSize,
        pixelsHigh: pixelSize,
        bitsPerSample: 8,
        samplesPerPixel: 4,
        hasAlpha: true,
        isPlanar: false,
        colorSpaceName: .deviceRGB,
        bytesPerRow: 0,
        bitsPerPixel: 0
    ) else {
        fatalError("Failed to create bitmap rep")
    }

    let ctx = NSGraphicsContext(bitmapImageRep: rep)!
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = ctx

    let cg = ctx.cgContext
    cg.clear(CGRect(x: 0, y: 0, width: size, height: size))

    // macOS HIG squircle rect
    let inset = size * 0.08
    let rect = CGRect(x: inset, y: inset, width: size - inset * 2, height: size - inset * 2)
    let cornerRadius = rect.width * 0.225
    let path = CGPath(roundedRect: rect, cornerWidth: cornerRadius, cornerHeight: cornerRadius, transform: nil)

    // Subtle macOS drop shadow
    cg.saveGState()
    cg.setShadow(
        offset: CGSize(width: 0, height: -size * 0.02),
        blur: size * 0.045,
        color: NSColor.black.withAlphaComponent(0.30).cgColor
    )
    cg.addPath(path)
    cg.setFillColor(NSColor(calibratedRed: 0.04, green: 0.07, blue: 0.15, alpha: 1.0).cgColor)
    cg.fillPath()
    cg.restoreGState()

    // Clip to squircle and draw artwork
    cg.saveGState()
    cg.addPath(path)
    cg.clip()
    cg.interpolationQuality = .high
    cg.draw(cgSource, in: rect)
    cg.restoreGState()

    // Delicate inner glass rim border
    cg.saveGState()
    cg.addPath(path)
    cg.setStrokeColor(NSColor.white.withAlphaComponent(0.18).cgColor)
    cg.setLineWidth(max(1.0, size * 0.012))
    cg.strokePath()
    cg.restoreGState()

    NSGraphicsContext.restoreGraphicsState()
    guard let png = rep.representation(using: .png, properties: [:]) else {
        fatalError("Failed to encode PNG")
    }
    return png
}

let entries: [(String, Int)] = [
    ("icon_16x16.png", 16),
    ("icon_16x16@2x.png", 32),
    ("icon_32x32.png", 32),
    ("icon_32x32@2x.png", 64),
    ("icon_128x128.png", 128),
    ("icon_128x128@2x.png", 256),
    ("icon_256x256.png", 256),
    ("icon_256x256@2x.png", 512),
    ("icon_512x512.png", 512),
    ("icon_512x512@2x.png", 1024),
]

for (filename, px) in entries {
    let data = renderIcon(pixelSize: px)
    try data.write(to: outputURL.appendingPathComponent(filename))
}

print("Generated iconset at \(outputURL.path) from \(sourcePath)")
