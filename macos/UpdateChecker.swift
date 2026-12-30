import AppKit
import CryptoKit
import Darwin
import Foundation

struct ReleaseInfo: Identifiable {
    var id: String { tagName }
    let version: String
    let tagName: String
    let name: String
    let notes: String
    let htmlURL: String
    let assetName: String
    let assetURL: String
    let assetSize: Int64
    let checksumsURL: String?
}

enum UpdateCheckResult {
    case available(ReleaseInfo)
    case upToDate(currentVersion: String)
    case failed(String)
}

private final class DownloadProgressDelegate: NSObject, URLSessionDownloadDelegate {
    private let onProgress: (Double, Int64, Int64) -> Void
    private var continuation: ((URL?, URLResponse?, Error?) -> Void)?
    private var movedURL: URL?
    private let destURL: URL

    init(destURL: URL, onProgress: @escaping (Double, Int64, Int64) -> Void) {
        self.destURL = destURL
        self.onProgress = onProgress
    }

    func download(session: URLSession, url: URL, completion: @escaping (URL?, URLResponse?, Error?) -> Void) {
        self.continuation = completion
        let task = session.downloadTask(with: url)
        task.resume()
    }

    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didWriteData bytesWritten: Int64, totalBytesWritten: Int64, totalBytesExpectedToWrite: Int64) {
        guard totalBytesExpectedToWrite > 0 else { return }
        let fraction = min(1.0, max(0.0, Double(totalBytesWritten) / Double(totalBytesExpectedToWrite)))
        onProgress(fraction, totalBytesWritten, totalBytesExpectedToWrite)
    }

    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didFinishDownloadingTo location: URL) {
        let fm = FileManager.default
        try? fm.removeItem(at: destURL)
        do {
            try fm.moveItem(at: location, to: destURL)
            movedURL = destURL
        } catch {
            movedURL = nil
            continuation?(nil, downloadTask.response, error)
            continuation = nil
        }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        guard let cb = continuation else { return }
        continuation = nil
        if let err = error {
            cb(nil, task.response, err)
        } else {
            cb(movedURL, task.response, nil)
        }
    }
}

final class UpdateChecker: NSObject {
    static let shared = UpdateChecker()
    static let repo = "DylanSu0102/ClashDualNet"

    var currentVersion: String {
        Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "3.1.1"
    }

    static func normalizeVersion(_ raw: String) -> String {
        var v = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if v.hasPrefix("v") || v.hasPrefix("V") {
            v.removeFirst()
        }
        if let dash = v.firstIndex(of: "-") {
            v = String(v[..<dash])
        }
        return v
    }

    static func compareSemVer(_ a: String, _ b: String) -> Int {
        func parse(_ s: String) -> [Int] {
            let parts = normalizeVersion(s).split(separator: ".").map { Int($0) ?? 0 }
            var padded = parts
            while padded.count < 3 { padded.append(0) }
            return Array(padded.prefix(3))
        }
        let pa = parse(a)
        let pb = parse(b)
        for i in 0..<3 {
            if pa[i] < pb[i] { return -1 }
            if pa[i] > pb[i] { return 1 }
        }
        return 0
    }

    // MARK: - Local Clash Proxy Detection

    private func isLocalPortOpen(_ port: Int) -> Bool {
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { return false }
        defer { close(fd) }

        var flags = fcntl(fd, F_GETFL, 0)
        if flags >= 0 {
            _ = fcntl(fd, F_SETFL, flags | O_NONBLOCK)
        }

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = in_port_t(port).bigEndian
        inet_pton(AF_INET, "127.0.0.1", &addr.sin_addr)

        let rc = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                connect(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if rc == 0 { return true }
        if errno != EINPROGRESS { return false }

        var pfd = pollfd(fd: fd, events: Int16(POLLOUT), revents: 0)
        let pr = poll(&pfd, 1, 150)
        if pr <= 0 { return false }

        var soError: Int32 = 0
        var len = socklen_t(MemoryLayout<Int32>.size)
        if getsockopt(fd, SOL_SOCKET, SO_ERROR, &soError, &len) == 0 {
            return soError == 0
        }
        return false
    }

    private func detectLocalProxyPort() -> Int? {
        let sockPath = "/var/run/clash-verge-service/users/\(getuid())/verge-mihomo.sock"
        if FileManager.default.fileExists(atPath: sockPath) {
            let proc = Process()
            proc.executableURL = URL(fileURLWithPath: "/usr/bin/curl")
            proc.arguments = ["-s", "--max-time", "1", "--unix-socket", sockPath, "http://localhost/configs"]
            let pipe = Pipe()
            proc.standardOutput = pipe
            proc.standardError = Pipe()
            if (try? proc.run()) != nil {
                proc.waitUntilExit()
                let data = pipe.fileHandleForReading.readDataToEndOfFile()
                if let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] {
                    if let mp = obj["mixed-port"] as? Int, mp > 0, isLocalPortOpen(mp) { return mp }
                    if let p = obj["port"] as? Int, p > 0, isLocalPortOpen(p) { return p }
                }
            }
        }
        for candidate in [7897, 7890] {
            if isLocalPortOpen(candidate) {
                return candidate
            }
        }
        return nil
    }

    private func makeSession(proxyPort: Int?, timeout: TimeInterval) -> URLSession {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = timeout
        cfg.timeoutIntervalForResource = max(timeout, 180)
        cfg.httpAdditionalHeaders = [
            "User-Agent": "ClashDualNet/\(currentVersion)",
            "Accept": "application/vnd.github+json"
        ]
        if let port = proxyPort {
            cfg.connectionProxyDictionary = [
                kCFNetworkProxiesHTTPEnable as String: 1,
                kCFNetworkProxiesHTTPProxy as String: "127.0.0.1",
                kCFNetworkProxiesHTTPPort as String: port,
                "HTTPSEnable": 1,
                "HTTPSProxy": "127.0.0.1",
                "HTTPSPort": port
            ]
        }
        return URLSession(configuration: cfg)
    }

    private func fetchDataSync(url: URL, timeout: TimeInterval) -> (Data?, Error?) {
        let attempts: [Int?] = {
            if let port = detectLocalProxyPort() {
                return [nil, port]
            }
            return [nil]
        }()

        var lastError: Error?
        for proxyPort in attempts {
            let sem = DispatchSemaphore(value: 0)
            let session = makeSession(proxyPort: proxyPort, timeout: timeout)
            var outData: Data?
            var outError: Error?

            let task = session.dataTask(with: url) { data, response, error in
                if let err = error {
                    outError = err
                } else if let http = response as? HTTPURLResponse, !(200...299).contains(http.statusCode) {
                    outError = NSError(
                        domain: "UpdateChecker",
                        code: http.statusCode,
                        userInfo: [NSLocalizedDescriptionKey: "HTTP \(http.statusCode)"]
                    )
                } else {
                    outData = data
                }
                sem.signal()
            }
            task.resume()
            sem.wait()
            session.invalidateAndCancel()

            if let data = outData {
                return (data, nil)
            }
            lastError = outError
        }
        return (nil, lastError)
    }

    // MARK: - Check Updates

    func checkForUpdates(completion: @escaping (UpdateCheckResult) -> Void) {
        DispatchQueue.global(qos: .userInitiated).async {
            guard let url = URL(string: "https://api.github.com/repos/\(Self.repo)/releases/latest") else {
                DispatchQueue.main.async { completion(.failed("更新地址无效。")) }
                return
            }

            let (dataOpt, err) = self.fetchDataSync(url: url, timeout: 12)
            guard let data = dataOpt else {
                let msg = err?.localizedDescription ?? "网络请求失败"
                DispatchQueue.main.async { completion(.failed("检查更新失败：\(msg)")) }
                return
            }

            guard let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let tagName = json["tag_name"] as? String else {
                DispatchQueue.main.async { completion(.failed("解析 GitHub Release 信息失败。")) }
                return
            }

            let latestVersion = Self.normalizeVersion(tagName)
            let releaseName = (json["name"] as? String) ?? tagName
            let notes = (json["body"] as? String) ?? ""
            let htmlURL = (json["html_url"] as? String) ?? "https://github.com/\(Self.repo)/releases/latest"
            let assets = (json["assets"] as? [[String: Any]]) ?? []

            var macAsset: [String: Any]?
            var checksumsURL: String?

            for asset in assets {
                guard let name = asset["name"] as? String,
                      let dl = asset["browser_download_url"] as? String else { continue }
                let lower = name.lowercased()
                if lower == "checksums.txt" {
                    checksumsURL = dl
                } else if name.hasSuffix("-macOS-Universal.zip") || (lower.contains("macos") && lower.hasSuffix(".zip")) {
                    macAsset = asset
                }
            }

            let curVer = self.currentVersion
            if Self.compareSemVer(latestVersion, curVer) <= 0 {
                DispatchQueue.main.async { completion(.upToDate(currentVersion: curVer)) }
                return
            }

            guard let chosen = macAsset,
                  let assetName = chosen["name"] as? String,
                  let assetURL = chosen["browser_download_url"] as? String else {
                DispatchQueue.main.async { completion(.failed("发现新版本 \(tagName)，但未找到 macOS 安装包。")) }
                return
            }

            let assetSize = (chosen["size"] as? NSNumber)?.int64Value ?? 0
            let info = ReleaseInfo(
                version: latestVersion,
                tagName: tagName,
                name: releaseName,
                notes: notes,
                htmlURL: htmlURL,
                assetName: assetName,
                assetURL: assetURL,
                assetSize: assetSize,
                checksumsURL: checksumsURL
            )
            DispatchQueue.main.async { completion(.available(info)) }
        }
    }

    // MARK: - Download, Verify & In-Place Install

    private func downloadFileSync(url: URL, destURL: URL, onProgress: @escaping (Double, String) -> Void, assetName: String) -> Error? {
        let attempts: [Int?] = {
            if let port = detectLocalProxyPort() {
                return [nil, port]
            }
            return [nil]
        }()

        var lastError: Error?
        for proxyPort in attempts {
            let sem = DispatchSemaphore(value: 0)
            let delegate = DownloadProgressDelegate(destURL: destURL) { fraction, _, _ in
                let pct = Int((fraction * 100).rounded())
                DispatchQueue.main.async {
                    onProgress(fraction, "正在下载 \(assetName)… \(pct)%")
                }
            }
            let cfg = URLSessionConfiguration.ephemeral
            cfg.timeoutIntervalForRequest = 20
            cfg.timeoutIntervalForResource = 300
            cfg.httpAdditionalHeaders = ["User-Agent": "ClashDualNet/\(currentVersion)"]
            if let port = proxyPort {
                cfg.connectionProxyDictionary = [
                    kCFNetworkProxiesHTTPEnable as String: 1,
                    kCFNetworkProxiesHTTPProxy as String: "127.0.0.1",
                    kCFNetworkProxiesHTTPPort as String: port,
                    "HTTPSEnable": 1,
                    "HTTPSProxy": "127.0.0.1",
                    "HTTPSPort": port
                ]
            }
            let session = URLSession(configuration: cfg, delegate: delegate, delegateQueue: nil)
            var outErr: Error?
            var gotURL: URL?

            delegate.download(session: session, url: url) { localURL, response, error in
                if let err = error {
                    outErr = err
                } else if let http = response as? HTTPURLResponse, !(200...299).contains(http.statusCode) {
                    outErr = NSError(
                        domain: "UpdateChecker",
                        code: http.statusCode,
                        userInfo: [NSLocalizedDescriptionKey: "下载失败（HTTP \(http.statusCode)）"]
                    )
                } else if localURL == nil {
                    outErr = NSError(
                        domain: "UpdateChecker",
                        code: -1,
                        userInfo: [NSLocalizedDescriptionKey: "下载文件保存失败"]
                    )
                } else {
                    gotURL = localURL
                }
                sem.signal()
            }
            sem.wait()
            session.finishTasksAndInvalidate()

            if gotURL != nil && outErr == nil {
                return nil
            }
            lastError = outErr
        }
        return lastError
    }

    private func computeSHA256(fileURL: URL) throws -> String {
        let data = try Data(contentsOf: fileURL)
        let digest = SHA256.hash(data: data)
        return digest.map { String(format: "%02x", $0) }.joined()
    }

    private func runProcess(_ launchPath: String, _ args: [String]) -> (status: Int32, output: String) {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: launchPath)
        proc.arguments = args
        let pipe = Pipe()
        proc.standardOutput = pipe
        proc.standardError = pipe
        do {
            try proc.run()
            proc.waitUntilExit()
            let data = pipe.fileHandleForReading.readDataToEndOfFile()
            return (proc.terminationStatus, String(data: data, encoding: .utf8) ?? "")
        } catch {
            return (-1, error.localizedDescription)
        }
    }

    private func shellQuote(_ value: String) -> String {
        "'" + value.replacingOccurrences(of: "'", with: "'\\''") + "'"
    }

    func downloadAndInstall(
        release: ReleaseInfo,
        onProgress: @escaping (Double, String) -> Void,
        onCompletion: @escaping (ApplyResult) -> Void
    ) {
        DispatchQueue.global(qos: .userInitiated).async {
            let fm = FileManager.default
            let workDir = URL(fileURLWithPath: "/tmp/ClashDualNet-update")
            let zipURL = workDir.appendingPathComponent(release.assetName)
            let extractDir = workDir.appendingPathComponent("extracted")

            do {
                try? fm.removeItem(at: workDir)
                try fm.createDirectory(at: extractDir, withIntermediateDirectories: true)
            } catch {
                DispatchQueue.main.async {
                    onCompletion(ApplyResult(success: false, isWarning: false, message: "创建临时目录失败：\(error.localizedDescription)"))
                }
                return
            }

            guard let assetURL = URL(string: release.assetURL) else {
                DispatchQueue.main.async {
                    onCompletion(ApplyResult(success: false, isWarning: false, message: "安装包下载地址无效。"))
                }
                return
            }

            DispatchQueue.main.async { onProgress(0.0, "正在下载 \(release.assetName)…") }
            if let dlErr = self.downloadFileSync(url: assetURL, destURL: zipURL, onProgress: onProgress, assetName: release.assetName) {
                DispatchQueue.main.async {
                    onCompletion(ApplyResult(success: false, isWarning: false, message: "下载失败：\(dlErr.localizedDescription)"))
                }
                return
            }

            // SHA-256 verification when checksums.txt is provided
            if let csURLStr = release.checksumsURL, let csURL = URL(string: csURLStr) {
                DispatchQueue.main.async { onProgress(1.0, "正在校验 SHA-256…") }
                let (csDataOpt, csErr) = self.fetchDataSync(url: csURL, timeout: 15)
                guard let csData = csDataOpt, let csText = String(data: csData, encoding: .utf8) else {
                    let msg = csErr?.localizedDescription ?? "无法下载校验文件"
                    DispatchQueue.main.async {
                        onCompletion(ApplyResult(success: false, isWarning: false, message: "获取 checksums.txt 失败：\(msg)"))
                    }
                    return
                }

                var expectedHash: String?
                for line in csText.components(separatedBy: .newlines) {
                    let parts = line.trimmingCharacters(in: .whitespaces)
                        .split(whereSeparator: { $0 == " " || $0 == "\t" })
                        .map(String.init)
                    if parts.count >= 2 && (parts[1] == release.assetName || parts[1] == "*\(release.assetName)") {
                        expectedHash = parts[0].lowercased()
                        break
                    }
                }

                guard let expected = expectedHash else {
                    DispatchQueue.main.async {
                        onCompletion(ApplyResult(success: false, isWarning: false, message: "checksums.txt 中未找到 \(release.assetName) 的校验值。"))
                    }
                    return
                }

                do {
                    let actual = try self.computeSHA256(fileURL: zipURL)
                    if actual != expected {
                        DispatchQueue.main.async {
                            onCompletion(ApplyResult(success: false, isWarning: false, message: "SHA-256 校验失败，安装包可能已损坏，请重试。"))
                        }
                        return
                    }
                } catch {
                    DispatchQueue.main.async {
                        onCompletion(ApplyResult(success: false, isWarning: false, message: "计算 SHA-256 失败：\(error.localizedDescription)"))
                    }
                    return
                }
            }

            DispatchQueue.main.async { onProgress(1.0, "正在解压并验证签名…") }
            let unzip = self.runProcess("/usr/bin/ditto", ["-x", "-k", zipURL.path, extractDir.path])
            guard unzip.status == 0 else {
                DispatchQueue.main.async {
                    onCompletion(ApplyResult(success: false, isWarning: false, message: "解压安装包失败：\(unzip.output)"))
                }
                return
            }

            let candidateNewApp = extractDir.appendingPathComponent("ClashDualNet.app").path
            let newAppPath: String
            if fm.fileExists(atPath: candidateNewApp) {
                newAppPath = candidateNewApp
            } else if let found = (try? fm.contentsOfDirectory(atPath: extractDir.path))?.first(where: { $0.hasSuffix(".app") }) {
                newAppPath = extractDir.appendingPathComponent(found).path
            } else {
                DispatchQueue.main.async {
                    onCompletion(ApplyResult(success: false, isWarning: false, message: "压缩包内未找到 ClashDualNet.app。"))
                }
                return
            }

            let sign = self.runProcess("/usr/bin/codesign", ["--verify", "--deep", "--strict", newAppPath])
            guard sign.status == 0 else {
                DispatchQueue.main.async {
                    onCompletion(ApplyResult(success: false, isWarning: false, message: "新版应用签名校验失败：\(sign.output)"))
                }
                return
            }

            let targetApp = Bundle.main.bundlePath
            guard targetApp.hasSuffix(".app") else {
                NSWorkspace.shared.open(extractDir)
                DispatchQueue.main.async {
                    onCompletion(ApplyResult(success: true, isWarning: true, message: "当前非 .app Bundle 运行环境，已在访达中打开解压目录，请手动替换。"))
                }
                return
            }

            let scriptPath = workDir.appendingPathComponent("apply-update.sh").path
            let script = """
            #!/bin/sh
            set -u
            OLD_PID="$1"
            NEW_APP="$2"
            TARGET_APP="$3"
            WORK_DIR="$4"
            i=0
            while kill -0 "$OLD_PID" 2>/dev/null && [ "$i" -lt 30 ]; do
              sleep 0.2
              i=$((i + 1))
            done
            if kill -0 "$OLD_PID" 2>/dev/null; then
              kill "$OLD_PID" 2>/dev/null || true
              sleep 0.5
            fi
            BACKUP_APP="${TARGET_APP}.bak-update"
            rm -rf "$BACKUP_APP"
            if ! mv "$TARGET_APP" "$BACKUP_APP"; then
              exit 1
            fi
            if cp -R "$NEW_APP" "$TARGET_APP"; then
              xattr -cr "$TARGET_APP" 2>/dev/null || true
              rm -rf "$BACKUP_APP" "$WORK_DIR"
              open "$TARGET_APP"
            else
              mv "$BACKUP_APP" "$TARGET_APP"
              exit 1
            fi
            """
            do {
                try script.write(toFile: scriptPath, atomically: true, encoding: .utf8)
                try fm.setAttributes([.posixPermissions: 0o755], ofItemAtPath: scriptPath)
            } catch {
                DispatchQueue.main.async {
                    onCompletion(ApplyResult(success: false, isWarning: false, message: "生成更新脚本失败：\(error.localizedDescription)"))
                }
                return
            }

            DispatchQueue.main.async { onProgress(1.0, "准备替换并重启应用…") }
            let pidStr = String(getpid())
            let parentDir = (targetApp as NSString).deletingLastPathComponent
            if fm.isWritableFile(atPath: parentDir) {
                let proc = Process()
                proc.executableURL = URL(fileURLWithPath: "/bin/sh")
                proc.arguments = [scriptPath, pidStr, newAppPath, targetApp, workDir.path]
                proc.standardOutput = Pipe()
                proc.standardError = Pipe()
                do {
                    try proc.run()
                } catch {
                    DispatchQueue.main.async {
                        onCompletion(ApplyResult(success: false, isWarning: false, message: "启动更新脚本失败：\(error.localizedDescription)"))
                    }
                    return
                }
            } else {
                let cmd = "nohup /bin/sh \(self.shellQuote(scriptPath)) \(pidStr) \(self.shellQuote(newAppPath)) \(self.shellQuote(targetApp)) \(self.shellQuote(workDir.path)) >/dev/null 2>&1 &"
                let escaped = cmd
                    .replacingOccurrences(of: "\\", with: "\\\\")
                    .replacingOccurrences(of: "\"", with: "\\\"")
                let appleScript = "do shell script \"\(escaped)\" with administrator privileges"
                let res = self.runProcess("/usr/bin/osascript", ["-e", appleScript])
                guard res.status == 0 else {
                    DispatchQueue.main.async {
                        onCompletion(ApplyResult(success: false, isWarning: false, message: "未能获得管理员权限以替换应用：\(res.output)"))
                    }
                    return
                }
            }

            DispatchQueue.main.async {
                onCompletion(ApplyResult(success: true, isWarning: false, message: "正在应用更新并重启 ClashDualNet…"))
                TrafficTracker.shared.saveNow()
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.35) {
                    for w in NSApp.windows {
                        for sheet in w.sheets {
                            w.endSheet(sheet)
                        }
                        w.orderOut(nil)
                    }
                    NSApp.terminate(nil)
                    DispatchQueue.main.asyncAfter(deadline: .now() + 0.25) {
                        Darwin.exit(0)
                    }
                }
            }
        }
    }
}
