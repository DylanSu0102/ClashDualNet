import AppKit
import CoreGraphics
import Foundation

let srcPath = CommandLine.arguments.count > 1
    ? CommandLine.arguments[1]
    : "../assets/icon_source.jpg"
let dstPath = CommandLine.arguments.count > 2
    ? CommandLine.arguments[2]
    : "Assets/AppIcon.ico"

guard let sourceImage = NSImage(contentsOfFile: srcPath) else {
    fputs("Error: cannot load \(srcPath)\n", stderr)
    exit(1)
}
var proposedRect = CGRect(origin: .zero, size: sourceImage.size)
guard let cgSource = sourceImage.cgImage(forProposedRect: &proposedRect, context: nil, hints: nil) else {
    fputs("Error: cannot extract CGImage from \(srcPath)\n", stderr)
    exit(1)
}

func renderPNG(pixelSize: Int) -> Data {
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
        fatalError("bitmap create failed")
    }
    let ctx = NSGraphicsContext(bitmapImageRep: rep)!
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = ctx

    let cg = ctx.cgContext
    cg.clear(CGRect(x: 0, y: 0, width: size, height: size))

    let inset = size * 0.04
    let rect = CGRect(x: inset, y: inset, width: size - inset * 2, height: size - inset * 2)
    let cornerRadius = rect.width * 0.22
    let path = CGPath(roundedRect: rect, cornerWidth: cornerRadius, cornerHeight: cornerRadius, transform: nil)

    cg.saveGState()
    cg.addPath(path)
    cg.clip()
    cg.interpolationQuality = .high
    cg.draw(cgSource, in: rect)
    cg.restoreGState()

    cg.saveGState()
    cg.addPath(path)
    cg.setStrokeColor(NSColor.white.withAlphaComponent(0.18).cgColor)
    cg.setLineWidth(max(1.0, size * 0.015))
    cg.strokePath()
    cg.restoreGState()

    NSGraphicsContext.restoreGraphicsState()
    guard let png = rep.representation(using: .png, properties: [:]) else {
        fatalError("png encode failed")
    }
    return png
}

let sizes = [16, 24, 32, 48, 64, 128, 256]
let images: [(Int, Data)] = sizes.map { ($0, renderPNG(pixelSize: $0)) }

func appendU16(_ data: inout Data, _ v: UInt16) {
    var le = v.littleEndian
    data.append(Data(bytes: &le, count: 2))
}
func appendU32(_ data: inout Data, _ v: UInt32) {
    var le = v.littleEndian
    data.append(Data(bytes: &le, count: 4))
}

// Multi-size PNG-in-ICO container
var ico = Data()
appendU16(&ico, 0)                      // reserved
appendU16(&ico, 1)                      // type: icon
appendU16(&ico, UInt16(images.count))   // count

var offset = UInt32(6 + images.count * 16)
for (sz, png) in images {
    let dim: UInt8 = sz >= 256 ? 0 : UInt8(sz)
    ico.append(dim)                     // width
    ico.append(dim)                     // height
    ico.append(0)                       // color count
    ico.append(0)                       // reserved
    appendU16(&ico, 1)                  // planes
    appendU16(&ico, 32)                 // bpp
    appendU32(&ico, UInt32(png.count))  // size
    appendU32(&ico, offset)             // offset
    offset += UInt32(png.count)
}
for (_, png) in images {
    ico.append(png)
}

let dstURL = URL(fileURLWithPath: dstPath)
try FileManager.default.createDirectory(at: dstURL.deletingLastPathComponent(), withIntermediateDirectories: true)
try ico.write(to: dstURL)
print("Generated ICO at \(dstPath) (\(ico.count) bytes, \(images.count) sizes)")
