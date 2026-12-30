import Foundation

final class NetworkModeManager {
    static let shared = NetworkModeManager()

    let home = FileManager.default.homeDirectoryForCurrentUser.path
    lazy var supportDir = "\(home)/Library/Application Support/Clash Verge"
    lazy var modeFile = "\(supportDir)/network-mode"
    lazy var clashVergeDir = "\(home)/Library/Application Support/io.github.clash-verge-rev.clash-verge-rev"
    lazy var profilesDir = "\(clashVergeDir)/profiles"
    lazy var profilesYaml = "\(clashVergeDir)/profiles.yaml"
    lazy var mergeYaml = "\(profilesDir)/Merge.yaml"
    lazy var launchAgentPlist = "\(home)/Library/LaunchAgents/com.clashdualnet.app.plist"
    lazy var failSafePlist = "\(home)/Library/LaunchAgents/com.clashdualnet.usb-fail-safe.plist"
    lazy var failSafeScriptDst = "\(supportDir)/usb-fail-safe.sh"

    let rndisDaemonBin = "/Library/PrivilegedHelperTools/be.zvz.rerndis.daemon"
    let rndisDaemonPlist = "/Library/LaunchDaemons/be.zvz.rerndis.daemon.plist"
    let rndisCtlSystem = "/usr/local/bin/rerndisctl"
    let routeDaemonBin = "/usr/local/sbin/feth0-scoped-route.sh"
    let routeDaemonPlist = "/Library/LaunchDaemons/com.clashdualnet.feth0-scoped-route.plist"

    var bundledPayloadDir: String {
        if let res = Bundle.main.resourcePath {
            let p = "\(res)/Payload"
            if FileManager.default.fileExists(atPath: p) {
                return p
            }
        }
        return "\(supportDir)/ClashNetSwitcher/Payload"
    }

    var rndisCtlPath: String {
        let bundled = "\(bundledPayloadDir)/rerndisctl"
        if FileManager.default.isExecutableFile(atPath: bundled) {
            return bundled
        }
        return rndisCtlSystem
    }

    var mihomoSocketPath: String {
        let uid = getuid()
        let dynamicPath = "/var/run/clash-verge-service/users/\(uid)/verge-mihomo.sock"
        if FileManager.default.fileExists(atPath: dynamicPath) {
            return dynamicPath
        }
        return "/var/run/clash-verge-service/users/501/verge-mihomo.sock"
    }

    private func makeUSBScriptTemplate(gateway: String, whitelistDirectFallback: Bool) -> String {
        let ruleGuardBlock = whitelistDirectFallback ? """
          if (Array.isArray(config.rules)) {
            const cleaned = [];
            for (const rule of config.rules) {
              if (typeof rule !== 'string') continue;
              const trimmed = rule.trim();
              if (!trimmed) continue;
              const parts = trimmed.split(',').map((s) => s.trim());
              const rType = (parts[0] || '').toUpperCase();
              if (rType === 'MATCH' || rType === 'FINAL') {
                continue;
              }
              if (rType === 'DOMAIN-SUFFIX') {
                const payload = parts[1] || '';
                if (!payload || payload.startsWith('.') || payload.startsWith('-') || payload.endsWith('-')) {
                  continue;
                }
              }
              cleaned.push(trimmed);
            }
            cleaned.push('MATCH,DIRECT');
            config.rules = cleaned;
          }

          if (!config.sniffer || typeof config.sniffer !== 'object') {
            config.sniffer = {};
          }
          config.sniffer.enable = true;
          config.sniffer['parse-pure-ip'] = true;
          config.sniffer['override-destination'] = true;
          if (!config.sniffer.sniff || typeof config.sniffer.sniff !== 'object') {
            config.sniffer.sniff = {
              TLS: { ports: [443, 8443] },
              HTTP: { ports: [80, '8080-8880'], 'override-destination': true },
            };
          }

        """ : ""
        return """
        // Bind every proxy node and proxy-provider to the USB network interface (feth0)
        // and resolve proxy server domains over the USB gateway DNS.

        function main(config, profileName) {
          if (Array.isArray(config.proxies)) {
            for (const proxy of config.proxies) {
              if (proxy && typeof proxy === 'object') {
                proxy['interface-name'] = 'feth0';
                proxy['ip-version'] = 'ipv4';
              }
            }
          }

          if (config['proxy-providers'] && typeof config['proxy-providers'] === 'object') {
            for (const provider of Object.values(config['proxy-providers'])) {
              if (provider && typeof provider === 'object') {
                provider.override = Object.assign({}, provider.override, {
                  'interface-name': 'feth0',
                  'ip-version': 'ipv4',
                });
              }
            }
          }

          if (!config.dns || typeof config.dns !== 'object') {
            config.dns = {};
          }
          config.dns['proxy-server-nameserver'] = ['\(gateway)'];

        \(ruleGuardBlock)  return config;
        }

        """
    }

    let wifiScriptTemplate = """
    // Default Wi-Fi / system network mode (no interface binding).

    function main(config, profileName) {
      return config;
    }

    """

    private func runCmd(_ launchPath: String, _ args: [String], timeout: TimeInterval = 10) -> (status: Int32, output: String) {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: launchPath)
        proc.arguments = args

        let pipe = Pipe()
        proc.standardOutput = pipe
        proc.standardError = pipe

        do {
            try proc.run()
        } catch {
            return (-1, error.localizedDescription)
        }

        let sem = DispatchSemaphore(value: 0)
        proc.terminationHandler = { _ in sem.signal() }
        if sem.wait(timeout: .now() + timeout) == .timedOut {
            proc.terminate()
            return (124, "timeout")
        }

        let data = pipe.fileHandleForReading.readDataToEndOfFile()
        let out = String(data: data, encoding: .utf8) ?? ""
        return (proc.terminationStatus, out.trimmingCharacters(in: .whitespacesAndNewlines))
    }

    private func shellQuote(_ value: String) -> String {
        return "'" + value.replacingOccurrences(of: "'", with: "'\\''") + "'"
    }

    private func runAdminShellScript(_ command: String) -> (status: Int32, output: String) {
        let escaped = command
            .replacingOccurrences(of: "\\", with: "\\\\")
            .replacingOccurrences(of: "\"", with: "\\\"")
        let script = "do shell script \"\(escaped)\" with administrator privileges"
        return runCmd("/usr/bin/osascript", ["-e", script], timeout: 120)
    }

    // MARK: - Dynamic Clash Verge Profile Detection

    func targetScriptFiles() -> [String] {
        var files: [String] = ["Script.js"]
        guard let raw = try? String(contentsOfFile: profilesYaml, encoding: .utf8) else {
            return files
        }

        var currentUID: String?
        var uidToFile: [String: String] = [:]
        var uidToScriptUID: [String: String] = [:]
        var activeUID: String?

        for line in raw.components(separatedBy: .newlines) {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if trimmed.hasPrefix("current:") {
                currentUID = trimmed.replacingOccurrences(of: "current:", with: "").trimmingCharacters(in: .whitespaces)
            } else if trimmed.hasPrefix("- uid:") {
                activeUID = trimmed.replacingOccurrences(of: "- uid:", with: "").trimmingCharacters(in: .whitespaces)
            } else if let uid = activeUID, trimmed.hasPrefix("file:") {
                let f = trimmed.replacingOccurrences(of: "file:", with: "").trimmingCharacters(in: .whitespaces)
                uidToFile[uid] = f
            } else if let uid = activeUID, trimmed.hasPrefix("script:") {
                let s = trimmed.replacingOccurrences(of: "script:", with: "").trimmingCharacters(in: .whitespaces)
                uidToScriptUID[uid] = s
            }
        }

        if let cur = currentUID,
           let scriptUID = uidToScriptUID[cur],
           let scriptFile = uidToFile[scriptUID],
           !scriptFile.isEmpty,
           !files.contains(scriptFile) {
            files.append(scriptFile)
        }
        return files
    }

    private func parseScriptMode(_ content: String) -> NetworkMode {
        if content.contains("interface-name") && content.contains("feth0") {
            return .usb
        }
        return .wifi
    }

    func detectMode() -> (mode: NetworkMode, inSync: Bool) {
        let files = targetScriptFiles()
        var detected: [NetworkMode] = []
        for file in files {
            let path = "\(profilesDir)/\(file)"
            if let content = try? String(contentsOfFile: path, encoding: .utf8) {
                detected.append(parseScriptMode(content))
            }
        }
        guard let first = detected.first else {
            return (.usb, false)
        }
        let inSync = detected.count == files.count && detected.allSatisfy { $0 == first }
        return (first, inSync)
    }

    func readModeFile() -> String {
        if let raw = try? String(contentsOfFile: modeFile, encoding: .utf8) {
            let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            if !trimmed.isEmpty { return trimmed }
        }
        return "usb"
    }

    func getUSBIP() -> String? {
        let res = runCmd("/sbin/ifconfig", ["feth0"])
        guard res.status == 0 else { return nil }
        for line in res.output.components(separatedBy: .newlines) {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if trimmed.hasPrefix("inet ") {
                let parts = trimmed.split(separator: " ")
                if parts.count >= 2 { return String(parts[1]) }
            }
        }
        return nil
    }

    func getRouteInfo(args: [String]) -> (interface: String?, gateway: String?) {
        let res = runCmd("/sbin/route", args)
        guard res.status == 0 else { return (nil, nil) }
        var iface: String?
        var gw: String?
        for line in res.output.components(separatedBy: .newlines) {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if trimmed.hasPrefix("interface:") {
                iface = trimmed.replacingOccurrences(of: "interface:", with: "").trimmingCharacters(in: .whitespaces)
            } else if trimmed.hasPrefix("gateway:") {
                gw = trimmed.replacingOccurrences(of: "gateway:", with: "").trimmingCharacters(in: .whitespaces)
            }
        }
        return (iface, gw)
    }

    func detectUSBGateway() -> String {
        let r = getRouteInfo(args: ["-n", "get", "-ifscope", "feth0", "1.1.1.1"])
        if r.interface == "feth0", let gw = r.gateway, !gw.isEmpty {
            return gw
        }
        return "192.168.42.129"
    }

    func isClashRunning() -> Bool {
        let res = runCmd("/usr/bin/pgrep", ["-x", "clash-verge"])
        return res.status == 0 && !res.output.isEmpty
    }

    func isFailSafeRunning() -> Bool {
        let res = runCmd("/usr/bin/pgrep", ["-f", "usb-fail-safe.sh"])
        return res.status == 0 && !res.output.isEmpty
    }

    // MARK: - Bundled ReRNDIS Status & Control

    func queryRNDISStatus() -> RNDISStatus {
        let fm = FileManager.default
        var st = RNDISStatus()
        st.daemonInstalled = fm.fileExists(atPath: rndisDaemonBin) && fm.fileExists(atPath: rndisDaemonPlist)
        st.routeDaemonInstalled = fm.fileExists(atPath: routeDaemonBin) && fm.fileExists(atPath: routeDaemonPlist)

        let daemonProc = runCmd("/usr/bin/pgrep", ["-f", "be.zvz.rerndis.daemon"])
        st.daemonRunning = (daemonProc.status == 0 && !daemonProc.output.isEmpty)

        let routeProc = runCmd("/usr/bin/pgrep", ["-f", "feth0-scoped-route.sh"])
        st.routeDaemonRunning = (routeProc.status == 0 && !routeProc.output.isEmpty)

        let ctl = rndisCtlPath
        if st.daemonRunning && fm.isExecutableFile(atPath: ctl) {
            let res = runCmd(ctl, ["status"], timeout: 3)
            if res.status == 0 {
                st.rawSummary = res.output
                let lines = res.output.components(separatedBy: .newlines)
                if let first = lines.first {
                    st.daemonEnabled = first.contains("[enabled]")
                }
                if lines.count >= 2 {
                    let devLine = lines[1].trimmingCharacters(in: .whitespaces)
                    if let colonRange = devLine.range(of: ":") {
                        let name = String(devLine[..<colonRange.lowerBound]).trimmingCharacters(in: .whitespaces)
                        if !name.isEmpty && !name.lowercased().contains("no device") {
                            st.deviceName = name
                        }
                    }
                    st.linkUp = devLine.contains("link up")
                }
            }
        }
        return st
    }

    func setRNDISEnabled(_ enabled: Bool) -> ApplyResult {
        let ctl = rndisCtlPath
        guard FileManager.default.isExecutableFile(atPath: ctl) else {
            return ApplyResult(success: false, isWarning: false, message: "未找到内置 rerndisctl 工具。")
        }
        let sub = enabled ? "enable" : "disable"
        let res = runCmd(ctl, [sub], timeout: 5)
        if res.status == 0 {
            return ApplyResult(
                success: true,
                isWarning: false,
                message: enabled ? "已启用内置 USB 驱动（ReRNDIS）。" : "已停用内置 USB 驱动（ReRNDIS）。"
            )
        }
        return ApplyResult(success: false, isWarning: false, message: "操作 USB 驱动失败：\(res.output)")
    }

    func ensureUserFailSafeAgent() throws {
        let fm = FileManager.default
        let src = "\(bundledPayloadDir)/usb-fail-safe.sh"
        try fm.createDirectory(atPath: supportDir, withIntermediateDirectories: true)
        if fm.fileExists(atPath: src) {
            if fm.fileExists(atPath: failSafeScriptDst) {
                try fm.removeItem(atPath: failSafeScriptDst)
            }
            try fm.copyItem(atPath: src, toPath: failSafeScriptDst)
            try fm.setAttributes([.posixPermissions: 0o755], ofItemAtPath: failSafeScriptDst)
        }

        let agentDir = (failSafePlist as NSString).deletingLastPathComponent
        try fm.createDirectory(atPath: agentDir, withIntermediateDirectories: true)
        let plist = """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key>
          <string>com.clashdualnet.usb-fail-safe</string>
          <key>ProgramArguments</key>
          <array>
            <string>/bin/zsh</string>
            <string>\(failSafeScriptDst)</string>
          </array>
          <key>KeepAlive</key>
          <true/>
          <key>ProcessType</key>
          <string>Background</string>
          <key>RunAtLoad</key>
          <true/>
        </dict>
        </plist>

        """
        try plist.write(toFile: failSafePlist, atomically: true, encoding: .utf8)

        let uid = getuid()
        _ = runCmd("/bin/launchctl", ["bootout", "gui/\(uid)/com.clashdualnet.usb-fail-safe"])
        _ = runCmd("/bin/launchctl", ["bootstrap", "gui/\(uid)", failSafePlist])
        _ = runCmd("/bin/launchctl", ["kickstart", "-k", "gui/\(uid)/com.clashdualnet.usb-fail-safe"])
    }

    private func ensureClashMergeYAML() {
        let fm = FileManager.default
        guard fm.fileExists(atPath: profilesDir) else { return }

        if fm.fileExists(atPath: mergeYaml),
           let existing = try? String(contentsOfFile: mergeYaml, encoding: .utf8),
           existing.contains("192.168.42.0/24") {
            return
        }

        if fm.fileExists(atPath: mergeYaml) {
            let bak = "\(mergeYaml).bak-auto"
            if !fm.fileExists(atPath: bak) {
                try? fm.copyItem(atPath: mergeYaml, toPath: bak)
            }
        }

        let content = """
        # Profile Enhancement Merge Template for Clash Verge

        profile:
          store-selected: true

        tun:
          auto-route: true
          auto-detect-interface: true
          dns-mode: disabled
          dns-hijack: []
          route-exclude-address:
            - 192.168.0.0/16
            - 10.0.0.0/8
            - 172.16.0.0/12
            - 192.168.42.0/24
          strict-route: false
          mtu: 1500

        """
        try? content.write(toFile: mergeYaml, atomically: true, encoding: .utf8)
    }

    func installAllComponents(force: Bool = false) -> ApplyResult {
        let installer = "\(bundledPayloadDir)/install-drivers.sh"
        guard FileManager.default.fileExists(atPath: installer) else {
            return ApplyResult(success: false, isWarning: false, message: "应用内缺少 Payload/install-drivers.sh，请重新获取完整安装包。")
        }

        do {
            try ensureUserFailSafeAgent()
        } catch {
            return ApplyResult(success: false, isWarning: false, message: "安装用户级断线保护脚本失败：\(error.localizedDescription)")
        }

        ensureClashMergeYAML()

        let cmd = "/bin/bash \(shellQuote(installer))\(force ? " --force" : "")"
        let res = runAdminShellScript(cmd)
        if res.status == 0 {
            return ApplyResult(
                success: true,
                isWarning: false,
                message: "内置 USB 驱动（ReRNDIS）、feth0 自愈路由和断线保护已安装/修复完成！现在插上安卓手机并开启 USB 网络共享即可直接使用。"
            )
        }
        return ApplyResult(
            success: false,
            isWarning: true,
            message: "安装系统驱动失败或已取消授权：\(res.output)"
        )
    }

    func uninstallAllDrivers() -> ApplyResult {
        let uninstaller = "\(bundledPayloadDir)/uninstall-drivers.sh"
        guard FileManager.default.fileExists(atPath: uninstaller) else {
            return ApplyResult(success: false, isWarning: false, message: "应用内缺少 Payload/uninstall-drivers.sh。")
        }

        let uid = getuid()
        _ = runCmd("/bin/launchctl", ["bootout", "gui/\(uid)/com.clashdualnet.usb-fail-safe"])
        try? FileManager.default.removeItem(atPath: failSafePlist)

        let res = runAdminShellScript("/bin/bash \(shellQuote(uninstaller))")
        if res.status == 0 {
            return ApplyResult(success: true, isWarning: false, message: "已卸载系统级 ReRNDIS 驱动、feth0 自愈路由与断线保护。")
        }
        return ApplyResult(success: false, isWarning: true, message: "卸载系统驱动失败或已取消授权：\(res.output)")
    }

    // MARK: - Mihomo API

    private func queryMihomoJSON(path: String) -> [String: Any]? {
        let sock = mihomoSocketPath
        guard FileManager.default.fileExists(atPath: sock) else { return nil }
        let res = runCmd("/usr/bin/curl", ["-s", "--max-time", "2", "--unix-socket", sock, "http://localhost\(path)"])
        guard res.status == 0, let data = res.output.data(using: .utf8) else { return nil }
        return (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
    }

    private func detectActiveSelectorNode() -> String? {
        guard let json = queryMihomoJSON(path: "/proxies"),
              let proxies = json["proxies"] as? [String: Any] else {
            return nil
        }
        for preferred in ["PROXY", "节点选择"] {
            if let group = proxies[preferred] as? [String: Any],
               let now = group["now"] as? String,
               !now.isEmpty {
                return now
            }
        }
        let sortedKeys = proxies.keys.sorted()
        for key in sortedKeys where key != "GLOBAL" {
            if let entry = proxies[key] as? [String: Any],
               (entry["type"] as? String) == "Selector",
               let now = entry["now"] as? String,
               !now.isEmpty {
                return now
            }
        }
        return nil
    }

    func refreshStatus() -> LiveStatus {
        var s = LiveStatus()
        let detected = detectMode()
        s.mode = detected.mode
        s.scriptsInSync = detected.inSync
        s.modeFileValue = readModeFile()
        s.usbIP = getUSBIP()

        let fethRoute = getRouteInfo(args: ["-n", "get", "-ifscope", "feth0", "1.1.1.1"])
        s.usbScopedRouteOK = (fethRoute.interface == "feth0" && fethRoute.gateway != nil)
        s.usbGateway = fethRoute.gateway

        let defRoute = getRouteInfo(args: ["-n", "get", "default"])
        s.defaultInterface = defRoute.interface
        s.defaultGateway = defRoute.gateway

        s.clashRunning = isClashRunning()
        s.failSafeRunning = isFailSafeRunning()
        s.rndis = queryRNDISStatus()

        if s.clashRunning {
            if let cfg = queryMihomoJSON(path: "/configs"),
               let tun = cfg["tun"] as? [String: Any],
               let enabled = tun["enable"] as? Bool {
                s.tunEnabled = enabled
            }
            s.currentNode = detectActiveSelectorNode()
        }
        s.lastUpdated = Date()
        return s
    }

    func fetchTopConsumers(limit: Int = 5) -> [TopConsumer] {
        guard let json = queryMihomoJSON(path: "/connections"),
              let conns = json["connections"] as? [[String: Any]] else {
            return []
        }

        var map: [String: TopConsumer] = [:]
        for c in conns {
            let chains = c["chains"] as? [String] ?? []
            if chains.contains("DIRECT") || chains.contains("REJECT") {
                continue
            }
            guard let id = c["id"] as? String else { continue }
            let meta = c["metadata"] as? [String: Any] ?? [:]
            let rawHost = (meta["host"] as? String).flatMap { $0.isEmpty ? nil : $0 }
                ?? (meta["destinationIP"] as? String)
                ?? "未知目标"
            let rawProc = (meta["process"] as? String).flatMap { $0.isEmpty ? nil : $0 }
                ?? "系统/未知"
            let dl = (c["download"] as? NSNumber)?.uint64Value ?? 0
            let ul = (c["upload"] as? NSNumber)?.uint64Value ?? 0
            let chain = chains.first ?? "代理"
            let key = "\(rawHost)|\(rawProc)"

            if var existing = map[key] {
                existing.download += dl
                existing.upload += ul
                existing.connectionIDs.append(id)
                map[key] = existing
            } else {
                map[key] = TopConsumer(
                    id: key,
                    host: rawHost,
                    process: rawProc,
                    chain: chain,
                    download: dl,
                    upload: ul,
                    connectionIDs: [id]
                )
            }
        }

        return map.values
            .sorted { $0.total > $1.total }
            .prefix(limit)
            .map { $0 }
    }

    func closeConnections(ids: [String]) -> Bool {
        let sock = mihomoSocketPath
        guard FileManager.default.fileExists(atPath: sock), !ids.isEmpty else { return false }
        var allOK = true
        for id in ids {
            let res = runCmd("/usr/bin/curl", ["-s", "--max-time", "2", "--unix-socket", sock, "-X", "DELETE", "http://localhost/connections/\(id)"])
            if res.status != 0 { allOK = false }
        }
        return allOK
    }

    func disableClashTUN() -> Bool {
        let sock = mihomoSocketPath
        guard FileManager.default.fileExists(atPath: sock) else { return false }
        let res = runCmd("/usr/bin/curl", [
            "-s", "--max-time", "3",
            "--unix-socket", sock,
            "-X", "PUT",
            "-H", "Content-Type: application/json",
            "--data-binary", "{\"tun\":{\"enable\":false}}",
            "http://localhost/configs"
        ])
        return res.status == 0
    }

    // MARK: - Auto-Launch Login Agent

    func isAutoLaunchEnabled() -> Bool {
        FileManager.default.fileExists(atPath: launchAgentPlist)
    }

    func setAutoLaunch(enabled: Bool) throws {
        let fm = FileManager.default
        if !enabled {
            if fm.fileExists(atPath: launchAgentPlist) {
                try fm.removeItem(atPath: launchAgentPlist)
            }
            return
        }

        let dir = (launchAgentPlist as NSString).deletingLastPathComponent
        try fm.createDirectory(atPath: dir, withIntermediateDirectories: true)

        let execPath = Bundle.main.executablePath ?? "/Applications/ClashDualNet.app/Contents/MacOS/ClashDualNet"
        let plistContent = """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key>
          <string>com.clashdualnet.app</string>
          <key>ProgramArguments</key>
          <array>
            <string>\(execPath)</string>
            <string>--menubar-only</string>
          </array>
          <key>RunAtLoad</key>
          <true/>
          <key>KeepAlive</key>
          <false/>
          <key>ProcessType</key>
          <string>Interactive</string>
        </dict>
        </plist>

        """
        try plistContent.write(toFile: launchAgentPlist, atomically: true, encoding: .utf8)
    }

    // MARK: - Mode Switching

    private func quitClashGracefully() {
        _ = runCmd("/usr/bin/osascript", ["-e", "tell application \"Clash Verge\" to quit"], timeout: 5)
        let deadline = Date().addingTimeInterval(6.0)
        while Date() < deadline {
            if !isClashRunning() { break }
            Thread.sleep(forTimeInterval: 0.25)
        }
        Thread.sleep(forTimeInterval: 0.5)
    }

    private func launchClash() -> Bool {
        let res = runCmd("/usr/bin/open", ["-a", "Clash Verge"], timeout: 5)
        return res.status == 0
    }

    func applyMode(_ mode: NetworkMode, restartClashIfRunning: Bool) -> ApplyResult {
        let fm = FileManager.default
        do {
            try fm.createDirectory(atPath: supportDir, withIntermediateDirectories: true)
            try "\(mode.rawValue)\n".write(toFile: modeFile, atomically: true, encoding: .utf8)
        } catch {
            return ApplyResult(success: false, isWarning: false, message: "写入模式状态文件失败：\(error.localizedDescription)")
        }

        let gw = detectUSBGateway()
        let whitelistDirect = TrafficTracker.shared.currentSettings.whitelistDirectFallback
        let content = (mode == .usb) ? makeUSBScriptTemplate(gateway: gw, whitelistDirectFallback: whitelistDirect) : wifiScriptTemplate
        let files = targetScriptFiles()
        for file in files {
            let path = "\(profilesDir)/\(file)"
            do {
                try fm.createDirectory(atPath: profilesDir, withIntermediateDirectories: true)
                try content.write(toFile: path, atomically: true, encoding: .utf8)
            } catch {
                return ApplyResult(success: false, isWarning: false, message: "写入脚本 \(file) 失败：\(error.localizedDescription)")
            }
        }

        let wasRunning = isClashRunning()
        guard restartClashIfRunning else {
            return ApplyResult(
                success: true,
                isWarning: false,
                message: "已切换为「\(mode.shortBadge)」模式（未重启 Clash Verge）。"
            )
        }

        if wasRunning {
            if mode == .usb && getUSBIP() == nil {
                quitClashGracefully()
                return ApplyResult(
                    success: true,
                    isWarning: true,
                    message: "已切换为 USB 模式并安全退出 Clash Verge，但当前未检测到 Android USB 网络（feth0 无 IPv4）。请先开启手机 USB 网络共享后再启动 Clash Verge。"
                )
            }
            quitClashGracefully()
            let ok = launchClash()
            if ok {
                return ApplyResult(
                    success: true,
                    isWarning: false,
                    message: "已切换为「\(mode.shortBadge)」模式，并已重启 Clash Verge 使配置生效。"
                )
            } else {
                return ApplyResult(
                    success: true,
                    isWarning: true,
                    message: "配置已切换为「\(mode.shortBadge)」模式，但自动重启 Clash Verge 失败，请手动启动。"
                )
            }
        } else {
            if mode == .usb && getUSBIP() == nil {
                return ApplyResult(
                    success: true,
                    isWarning: true,
                    message: "已切换为 USB 模式（Clash Verge 未运行）。当前未检测到 Android USB 网络（feth0 无 IPv4），请先开启手机 USB 网络共享后再启动。"
                )
            }
            return ApplyResult(
                success: true,
                isWarning: false,
                message: "已切换为「\(mode.shortBadge)」模式（Clash Verge 当前未运行，点击下方按钮可启动）。"
            )
        }
    }

    func startOrRestartClash() -> ApplyResult {
        let detected = detectMode().mode
        if detected == .usb && getUSBIP() == nil {
            return ApplyResult(
                success: false,
                isWarning: true,
                message: "当前为 USB 模式，但未检测到 Android USB 网络（feth0 无 IPv4）。请先插好数据线并开启 USB 网络共享，或先切换到 Wi‑Fi 模式。"
            )
        }
        if isClashRunning() {
            quitClashGracefully()
        }
        if launchClash() {
            return ApplyResult(success: true, isWarning: false, message: "正在启动 Clash Verge（\(detected.shortBadge)）…")
        }
        return ApplyResult(success: false, isWarning: false, message: "无法启动 Clash Verge，请确认应用位于 /Applications。")
    }

    func runNetworkTest(intranetHostPort: String = "") -> [TestItem] {
        var items: [TestItem] = []

        // 1. Baidu direct
        let baidu = runCmd("/usr/bin/curl", ["-sI", "--max-time", "4", "https://www.baidu.com"], timeout: 6)
        let baiduLine = baidu.output.components(separatedBy: .newlines).first ?? ""
        let baiduOK = (baidu.status == 0 && baiduLine.contains("200"))
        items.append(TestItem(
            name: "百度直连",
            ok: baiduOK,
            detail: baiduOK ? "HTTP 200 OK" : (baiduLine.isEmpty ? "连接失败 (exit \(baidu.status))" : baiduLine)
        ))

        // 2. Optional custom intranet host:port
        let trimmedTarget = intranetHostPort.trimmingCharacters(in: .whitespacesAndNewlines)
        if !trimmedTarget.isEmpty {
            let parts = trimmedTarget.split(separator: ":")
            if parts.count == 2 {
                let host = String(parts[0])
                let port = String(parts[1])
                let tcp = runCmd("/usr/bin/nc", ["-vz", "-w", "2", host, port], timeout: 4)
                let tcpOK = (tcp.status == 0)
                items.append(TestItem(
                    name: "内网测试 (\(trimmedTarget))",
                    ok: tcpOK,
                    detail: tcpOK ? "端口可达" : "无法连接"
                ))
            }
        }

        // 3. feth0 scoped route (wait once for self-heal if feth0 exists but was mid-drop from configd)
        var fethRoute = getRouteInfo(args: ["-n", "get", "-ifscope", "feth0", "1.1.1.1"])
        var routeOK = (fethRoute.interface == "feth0" && fethRoute.gateway != nil)
        if !routeOK && runCmd("/sbin/ifconfig", ["feth0"]).status == 0 {
            Thread.sleep(forTimeInterval: 2.5)
            fethRoute = getRouteInfo(args: ["-n", "get", "-ifscope", "feth0", "1.1.1.1"])
            routeOK = (fethRoute.interface == "feth0" && fethRoute.gateway != nil)
        }
        items.append(TestItem(
            name: "USB 作用域路由 (feth0)",
            ok: routeOK,
            detail: routeOK ? "gateway: \(fethRoute.gateway!)" : "当前未建立（USB 未连接或无 IP）"
        ))

        // 4. Clash proxy exit
        if isClashRunning() {
            let trace = runCmd("/usr/bin/curl", [
                "-s", "--max-time", "6",
                "-x", "http://127.0.0.1:7897",
                "https://www.cloudflare.com/cdn-cgi/trace"
            ], timeout: 8)
            if trace.status == 0 && trace.output.contains("ip=") {
                var kv: [String: String] = [:]
                for line in trace.output.components(separatedBy: .newlines) {
                    let parts = line.split(separator: "=", maxSplits: 1)
                    if parts.count == 2 { kv[String(parts[0])] = String(parts[1]) }
                }
                let ip = kv["ip"] ?? "-"
                let loc = kv["loc"] ?? "-"
                let colo = kv["colo"] ?? "-"
                items.append(TestItem(name: "Clash 代理出口", ok: true, detail: "\(ip) (\(loc) / \(colo))"))
            } else {
                items.append(TestItem(name: "Clash 代理出口", ok: false, detail: "超时或无法通过 127.0.0.1:7897 出网"))
            }
        } else {
            items.append(TestItem(name: "Clash 代理出口", ok: false, detail: "Clash Verge 当前未运行"))
        }

        return items
    }
}
