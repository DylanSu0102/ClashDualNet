import AppKit
import Combine
import Foundation
import SwiftUI

// MARK: - CLI Handling

let args = CommandLine.arguments
if args.contains("--status") {
    let s = NetworkModeManager.shared.refreshStatus()
    let t = TrafficTracker.shared.sample().snapshot
    let autoLaunch = NetworkModeManager.shared.isAutoLaunchEnabled()
    print("mode=\(s.mode.rawValue) (mode_file=\(s.modeFileValue), in_sync=\(s.scriptsInSync))")
    print("rndis_installed=\(s.rndis.daemonInstalled) rndis_running=\(s.rndis.daemonRunning) rndis_enabled=\(s.rndis.daemonEnabled) rndis_device=\(s.rndis.deviceName ?? "none")")
    print("route_daemon_installed=\(s.rndis.routeDaemonInstalled) route_daemon_running=\(s.rndis.routeDaemonRunning)")
    print("usb_ip=\(s.usbIP ?? "none") scoped_route=\(s.usbScopedRouteOK ? (s.usbGateway ?? "ok") : "missing")")
    print("default_route=\(s.defaultInterface ?? "none")->\(s.defaultGateway ?? "none")")
    print("clash_running=\(s.clashRunning) tun_enabled=\(s.tunEnabled.map(String.init) ?? "unknown") node=\(s.currentNode ?? "unknown")")
    print("fail_safe_running=\(s.failSafeRunning)")
    print("today_usb=\(TrafficTracker.formatBytes(t.todayTotal)) cycle_usb=\(TrafficTracker.formatBytes(t.cycleTotal)) (since \(t.cycleStartLabel))")
    print("auto_launch=\(autoLaunch)")
    exit(0)
}

if let idx = args.firstIndex(of: "--mode"), idx + 1 < args.count {
    let raw = args[idx + 1].lowercased()
    guard let target = NetworkMode(rawValue: raw) else {
        fputs("Error: --mode must be 'usb' or 'wifi'\n", stderr)
        exit(2)
    }
    let noRestart = args.contains("--no-restart")
    let res = NetworkModeManager.shared.applyMode(target, restartClashIfRunning: !noRestart)
    print(res.message)
    exit(res.success ? 0 : 1)
}

// MARK: - ViewModel

final class SwitcherViewModel: ObservableObject {
    @Published var selectedTab: AppTab = .overview
    @Published var status = LiveStatus()
    @Published var traffic = TrafficSnapshot()
    @Published var settings: TrafficSettings
    @Published var topConsumers: [TopConsumer] = []
    @Published var autoLaunchEnabled: Bool
    @Published var isBusy = false
    @Published var busyLabel = ""
    @Published var feedback: ApplyResult? = nil
    @Published var testItems: [TestItem] = []
    @Published var showTests = false
    @Published var lastTestTime: Date? = nil
    @Published var availableUpdate: ReleaseInfo? = nil
    @Published var showUpdateSheet = false
    @Published var isCheckingUpdate = false
    @Published var isDownloadingUpdate = false
    @Published var isApplyingUpdate = false
    @Published var updateProgress: Double = 0
    @Published var updateStatusText: String = ""

    private var timer: Timer?
    private var updateCheckTimer: Timer?
    private var tickCount = 0
    private let manager = NetworkModeManager.shared
    private let tracker = TrafficTracker.shared

    init() {
        self.settings = tracker.currentSettings
        self.autoLaunchEnabled = manager.isAutoLaunchEnabled()
        self.traffic = tracker.currentSnapshot()
        refresh()
        timer = Timer.scheduledTimer(withTimeInterval: 2.0, repeats: true) { [weak self] _ in
            self?.onTick()
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 4.0) { [weak self] in
            self?.checkForUpdates(manual: false)
        }
        updateCheckTimer = Timer.scheduledTimer(withTimeInterval: 6 * 3600, repeats: true) { [weak self] _ in
            self?.checkForUpdates(manual: false)
        }
    }

    func checkForUpdates(manual: Bool) {
        guard !isCheckingUpdate && !isDownloadingUpdate && !isApplyingUpdate else { return }
        let now = Date().timeIntervalSince1970
        let df = DateFormatter()
        df.locale = Locale(identifier: "en_US_POSIX")
        df.dateFormat = "yyyy-MM-dd"
        let today = df.string(from: Date())

        if !manual {
            if now - settings.lastUpdateCheckTimestamp < 6 * 3600 { return }
            var s = settings
            s.lastUpdateCheckTimestamp = now
            s.lastUpdateCheckDate = today
            updateSettings(s)
        } else {
            isCheckingUpdate = true
            feedback = ApplyResult(success: true, isWarning: false, message: "正在检查新版本…")
        }

        UpdateChecker.shared.checkForUpdates { [weak self] result in
            guard let self = self else { return }
            self.isCheckingUpdate = false
            switch result {
            case .available(let info):
                self.availableUpdate = info
                if manual || info.version != self.settings.skippedUpdateVersion {
                    self.showUpdateSheet = true
                    if manual {
                        self.feedback = nil
                    }
                }
            case .upToDate(let ver):
                if manual {
                    self.availableUpdate = nil
                    self.feedback = ApplyResult(success: true, isWarning: false, message: "当前已是最新版本 v\(ver)。")
                }
            case .failed(let msg):
                if manual {
                    self.feedback = ApplyResult(success: false, isWarning: true, message: msg)
                }
            }
        }
    }

    func skipUpdate(_ release: ReleaseInfo) {
        var s = settings
        s.skippedUpdateVersion = release.version
        updateSettings(s)
        availableUpdate = nil
        showUpdateSheet = false
    }

    func startUpdateInstall(_ release: ReleaseInfo) {
        guard !isDownloadingUpdate && !isApplyingUpdate else { return }
        isDownloadingUpdate = true
        isApplyingUpdate = false
        updateProgress = 0
        updateStatusText = "准备下载更新…"
        UpdateChecker.shared.downloadAndInstall(
            release: release,
            onProgress: { [weak self] progress, text in
                self?.updateProgress = progress
                self?.updateStatusText = text
            },
            onCompletion: { [weak self] res in
                guard let self = self else { return }
                self.isDownloadingUpdate = false
                self.updateStatusText = res.message
                if res.success && !res.isWarning {
                    self.isApplyingUpdate = true
                } else {
                    self.isApplyingUpdate = false
                    self.feedback = res
                    self.showUpdateSheet = false
                }
            }
        )
    }

    deinit {
        timer?.invalidate()
        updateCheckTimer?.invalidate()
    }

    private func onTick() {
        tickCount += 1
        let refreshLive = (tickCount % 2 == 0) && !isBusy
        let refreshTop = (selectedTab == .traffic) && refreshLive

        DispatchQueue.global(qos: .utility).async {
            let sampleResult = self.tracker.sample()
            let latestStatus = refreshLive ? self.manager.refreshStatus() : nil
            let latestConsumers = refreshTop ? self.manager.fetchTopConsumers(limit: 5) : nil

            var autoStoppedMessage: String? = nil
            if let alert = sampleResult.alert {
                switch alert {
                case .daily100(let used, let limit), .monthly100(let used, let limit):
                    if self.tracker.currentSettings.autoStopOnQuota {
                        let curMode = (latestStatus?.mode) ?? self.manager.detectMode().mode
                        if curMode == .usb && self.manager.disableClashTUN() {
                            autoStoppedMessage = "USB 流量已达限额（\(TrafficTracker.formatBytes(used)) / \(TrafficTracker.formatBytes(limit))），已自动关闭 Clash TUN 防止超额！"
                        }
                    }
                default:
                    break
                }
            }

            DispatchQueue.main.async {
                self.traffic = sampleResult.snapshot
                if let s = latestStatus { self.status = s }
                if let c = latestConsumers { self.topConsumers = c }
                if let alert = sampleResult.alert {
                    self.handleAlert(alert, autoStoppedMessage: autoStoppedMessage)
                }
            }
        }
    }

    private func handleAlert(_ alert: TrafficAlertEvent, autoStoppedMessage: String?) {
        if let autoMsg = autoStoppedMessage {
            feedback = ApplyResult(success: false, isWarning: true, message: autoMsg)
            return
        }
        switch alert {
        case .daily80(let used, let limit):
            feedback = ApplyResult(success: true, isWarning: true, message: "提醒：今日 USB 流量已达 80%（\(TrafficTracker.formatBytes(used)) / \(TrafficTracker.formatBytes(limit))）。")
        case .daily100(let used, let limit):
            feedback = ApplyResult(success: false, isWarning: true, message: "警告：今日 USB 流量已达限额（\(TrafficTracker.formatBytes(used)) / \(TrafficTracker.formatBytes(limit))）！")
        case .monthly80(let used, let limit):
            feedback = ApplyResult(success: true, isWarning: true, message: "提醒：本周期 USB 流量已达 80%（\(TrafficTracker.formatBytes(used)) / \(TrafficTracker.formatBytes(limit))）。")
        case .monthly100(let used, let limit):
            feedback = ApplyResult(success: false, isWarning: true, message: "警告：本周期 USB 流量已达限额（\(TrafficTracker.formatBytes(used)) / \(TrafficTracker.formatBytes(limit))）！")
        case .spike(let mbps):
            feedback = ApplyResult(success: true, isWarning: true, message: String(format: "大流量告警：USB 网卡持续高速消耗（约 %.2f MB/s），可在「流量与排行」中查看占用程序。", mbps))
        }
    }

    func refresh() {
        DispatchQueue.global(qos: .utility).async {
            let latest = self.manager.refreshStatus()
            let sample = self.tracker.sample().snapshot
            let consumers = self.manager.fetchTopConsumers(limit: 5)
            DispatchQueue.main.async {
                self.status = latest
                self.traffic = sample
                self.topConsumers = consumers
            }
        }
    }

    func refreshTopConsumers() {
        DispatchQueue.global(qos: .userInitiated).async {
            let consumers = self.manager.fetchTopConsumers(limit: 5)
            DispatchQueue.main.async {
                self.topConsumers = consumers
            }
        }
    }

    func closeConsumer(_ consumer: TopConsumer) {
        DispatchQueue.global(qos: .userInitiated).async {
            let ok = self.manager.closeConnections(ids: consumer.connectionIDs)
            Thread.sleep(forTimeInterval: 0.3)
            let consumers = self.manager.fetchTopConsumers(limit: 5)
            DispatchQueue.main.async {
                self.topConsumers = consumers
                self.feedback = ApplyResult(
                    success: ok,
                    isWarning: false,
                    message: ok ? "已断开「\(consumer.host)」的 \(consumer.connectionIDs.count) 个连接。" : "断开连接失败，请确认 Clash Verge 正在运行。"
                )
            }
        }
    }

    func updateSettings(_ newSettings: TrafficSettings) {
        let prevWhitelist = settings.whitelistDirectFallback
        settings = newSettings
        tracker.updateSettings(newSettings)
        traffic = tracker.currentSnapshot()
        if prevWhitelist != newSettings.whitelistDirectFallback {
            if status.mode == .usb {
                switchMode(.usb)
            } else {
                feedback = ApplyResult(
                    success: true,
                    isWarning: false,
                    message: "已保存 USB 白名单直连兜底设置，下次切换到 USB 模式时自动生效。"
                )
            }
        }
    }

    func resetTodayTraffic() {
        tracker.resetToday()
        traffic = tracker.currentSnapshot()
        feedback = ApplyResult(success: true, isWarning: false, message: "已清零今日 USB 流量统计。")
    }

    func resetAllTraffic() {
        tracker.resetAll()
        traffic = tracker.currentSnapshot()
        feedback = ApplyResult(success: true, isWarning: false, message: "已重置全部历史 USB 流量记录。")
    }

    func toggleAutoLaunch(_ enabled: Bool) {
        do {
            try manager.setAutoLaunch(enabled: enabled)
            autoLaunchEnabled = enabled
            feedback = ApplyResult(
                success: true,
                isWarning: false,
                message: enabled ? "已开启登录时自动启动（仅驻留顶部菜单栏）。" : "已关闭登录时自动启动。"
            )
        } catch {
            autoLaunchEnabled = manager.isAutoLaunchEnabled()
            feedback = ApplyResult(success: false, isWarning: false, message: "设置自启动失败：\(error.localizedDescription)")
        }
    }

    func toggleRNDISEnabled(_ enabled: Bool) {
        guard !isBusy else { return }
        isBusy = true
        busyLabel = enabled ? "正在启用内置 USB 驱动…" : "正在停用内置 USB 驱动…"
        feedback = nil
        DispatchQueue.global(qos: .userInitiated).async {
            let result = self.manager.setRNDISEnabled(enabled)
            Thread.sleep(forTimeInterval: 0.6)
            let latest = self.manager.refreshStatus()
            DispatchQueue.main.async {
                self.status = latest
                self.feedback = result
                self.isBusy = false
                self.busyLabel = ""
            }
        }
    }

    func installOrRepairDrivers(force: Bool = false) {
        guard !isBusy else { return }
        isBusy = true
        busyLabel = force ? "正在修复并重装内置 USB 驱动与路由服务…" : "正在安装内置 USB 驱动与路由服务…"
        feedback = nil
        DispatchQueue.global(qos: .userInitiated).async {
            let result = self.manager.installAllComponents(force: force)
            Thread.sleep(forTimeInterval: 1.2)
            let latest = self.manager.refreshStatus()
            DispatchQueue.main.async {
                self.status = latest
                self.feedback = result
                self.isBusy = false
                self.busyLabel = ""
            }
        }
    }

    func uninstallDrivers() {
        guard !isBusy else { return }
        isBusy = true
        busyLabel = "正在卸载系统级 USB 驱动与路由服务…"
        feedback = nil
        DispatchQueue.global(qos: .userInitiated).async {
            let result = self.manager.uninstallAllDrivers()
            Thread.sleep(forTimeInterval: 0.8)
            let latest = self.manager.refreshStatus()
            DispatchQueue.main.async {
                self.status = latest
                self.feedback = result
                self.isBusy = false
                self.busyLabel = ""
            }
        }
    }

    func switchMode(_ mode: NetworkMode) {
        guard !isBusy else { return }
        isBusy = true
        busyLabel = "正在切换为「\(mode.shortBadge)」…"
        feedback = nil
        showTests = false
        testItems = []
        lastTestTime = nil
        DispatchQueue.global(qos: .userInitiated).async {
            let result = self.manager.applyMode(mode, restartClashIfRunning: true)
            let latest = self.manager.refreshStatus()
            DispatchQueue.main.async {
                self.status = latest
                self.feedback = result
                self.isBusy = false
                self.busyLabel = ""
            }
        }
    }

    func startOrRestartClash() {
        guard !isBusy else { return }
        isBusy = true
        busyLabel = status.clashRunning ? "正在重启 Clash Verge…" : "正在启动 Clash Verge…"
        feedback = nil
        showTests = false
        testItems = []
        lastTestTime = nil
        DispatchQueue.global(qos: .userInitiated).async {
            let result = self.manager.startOrRestartClash()
            Thread.sleep(forTimeInterval: 1.5)
            let latest = self.manager.refreshStatus()
            DispatchQueue.main.async {
                self.status = latest
                self.feedback = result
                self.isBusy = false
                self.busyLabel = ""
            }
        }
    }

    func runTests() {
        guard !isBusy else { return }
        isBusy = true
        busyLabel = "正在测试网络连通性…"
        showTests = true
        let intranetTarget = settings.intranetTestHost
        DispatchQueue.global(qos: .userInitiated).async {
            let items = self.manager.runNetworkTest(intranetHostPort: intranetTarget)
            let latest = self.manager.refreshStatus()
            DispatchQueue.main.async {
                self.testItems = items
                self.lastTestTime = Date()
                self.status = latest
                self.isBusy = false
                self.busyLabel = ""
            }
        }
    }

    func saveBeforeQuit() {
        tracker.saveNow()
    }
}

// MARK: - Helpers

func quotaColor(for ratio: Double?) -> Color {
    guard let r = ratio else { return .accentColor }
    if r >= 0.9 { return .red }
    if r >= 0.7 { return .orange }
    return .green
}

// MARK: - SwiftUI Views

struct ContentView: View {
    @ObservedObject var vm: SwitcherViewModel

    var activeColor: Color {
        vm.status.mode == .usb ? Color.accentColor : Color.orange
    }

    var body: some View {
        VStack(spacing: 12) {
            headerView

            Picker("", selection: $vm.selectedTab) {
                ForEach(AppTab.allCases) { tab in
                    Text(tab.title).tag(tab)
                }
            }
            .pickerStyle(.segmented)
            .labelsHidden()

            VStack(spacing: 11) {
                switch vm.selectedTab {
                case .overview:
                    overviewTab
                case .traffic:
                    trafficTab
                case .settings:
                    settingsTab
                }

                if vm.isBusy {
                    HStack(spacing: 8) {
                        ProgressView()
                            .controlSize(.small)
                        Text(vm.busyLabel)
                            .font(.caption)
                            .foregroundColor(.secondary)
                        Spacer()
                    }
                    .padding(.horizontal, 12)
                    .padding(.vertical, 7)
                    .background(RoundedRectangle(cornerRadius: 10).fill(Color(NSColor.controlBackgroundColor)))
                } else if let fb = vm.feedback {
                    feedbackBanner(fb)
                }
            }

            Spacer(minLength: 0)

            Text("已内置 ReRNDIS USB 驱动，无需额外安装其他软件 · 关闭窗口后驻留顶部菜单栏。")
                .font(.caption2)
                .foregroundColor(.secondary)
                .frame(maxWidth: .infinity, alignment: .center)
        }
        .padding(16)
        .frame(width: 600, height: 745)
        .sheet(isPresented: $vm.showUpdateSheet) {
            if let rel = vm.availableUpdate {
                updateSheetView(rel)
            }
        }
    }

    private func updateSheetView(_ release: ReleaseInfo) -> some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(spacing: 10) {
                Image(systemName: "arrow.down.circle.fill")
                    .font(.system(size: 28))
                    .foregroundColor(.accentColor)
                VStack(alignment: .leading, spacing: 2) {
                    Text("发现新版本 v\(release.version)")
                        .font(.headline)
                    Text("当前版本 v\(UpdateChecker.shared.currentVersion)  →  v\(release.version)")
                        .font(.caption)
                        .foregroundColor(.secondary)
                }
                Spacer()
            }

            Divider()

            Text("更新内容")
                .font(.caption.weight(.semibold))
                .foregroundColor(.secondary)

            ScrollView {
                Text(release.notes.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? "常规改进与问题修复。" : release.notes)
                    .font(.callout)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .textSelection(.enabled)
            }
            .frame(height: 150)
            .padding(8)
            .background(RoundedRectangle(cornerRadius: 8).fill(Color(NSColor.controlBackgroundColor)))

            if vm.isDownloadingUpdate || vm.isApplyingUpdate || !vm.updateStatusText.isEmpty {
                VStack(alignment: .leading, spacing: 4) {
                    ProgressView(value: vm.updateProgress, total: 1.0)
                    HStack(spacing: 6) {
                        if vm.isApplyingUpdate {
                            ProgressView()
                                .controlSize(.mini)
                        }
                        Text(vm.updateStatusText)
                            .font(.caption)
                            .foregroundColor(.secondary)
                    }
                }
            }

            if !vm.isDownloadingUpdate && !vm.isApplyingUpdate {
                HStack {
                    Button("跳过此版本") { vm.skipUpdate(release) }
                    Button("GitHub") {
                        if let url = URL(string: release.htmlURL) {
                            NSWorkspace.shared.open(url)
                        }
                    }
                    Spacer()
                    Button("稍后") { vm.showUpdateSheet = false }
                    Button("立即更新") {
                        vm.startUpdateInstall(release)
                    }
                    .buttonStyle(.borderedProminent)
                }
            }
        }
        .padding(18)
        .frame(width: 460)
    }

    // MARK: Header

    private var headerView: some View {
        HStack(spacing: 12) {
            Image(nsImage: NSApp.applicationIconImage)
                .resizable()
                .interpolation(.high)
                .frame(width: 46, height: 46)

            VStack(alignment: .leading, spacing: 3) {
                HStack(spacing: 6) {
                    Text("Clash 网络切换")
                        .font(.system(size: 18, weight: .semibold))
                    Text("一体化版")
                        .font(.caption2.weight(.semibold))
                        .padding(.horizontal, 5)
                        .padding(.vertical, 1)
                        .background(Capsule().fill(Color.accentColor.opacity(0.14)))
                        .foregroundColor(.accentColor)
                    Text("v\(UpdateChecker.shared.currentVersion)")
                        .font(.caption2)
                        .foregroundColor(.secondary)
                }
                HStack(spacing: 6) {
                    Circle()
                        .fill(activeColor)
                        .frame(width: 7, height: 7)
                    Text("当前：\(vm.status.mode.shortBadge)")
                        .font(.caption.weight(.medium))
                        .foregroundColor(activeColor)
                    if !vm.status.scriptsInSync {
                        Text("（脚本未同步）")
                            .font(.caption)
                            .foregroundColor(.red)
                    }
                }
            }

            Spacer()

            if let rel = vm.availableUpdate {
                Button(action: { vm.showUpdateSheet = true }) {
                    Label("新版本 v\(rel.version)", systemImage: "arrow.up.circle.fill")
                        .font(.caption.weight(.medium))
                }
                .buttonStyle(.borderedProminent)
                .controlSize(.small)
            } else {
                Button(action: { vm.checkForUpdates(manual: true) }) {
                    Image(systemName: "arrow.down.circle")
                        .font(.system(size: 13, weight: .medium))
                }
                .buttonStyle(.bordered)
                .help("检查更新")
                .disabled(vm.isBusy || vm.isCheckingUpdate || vm.isDownloadingUpdate)
            }

            Button(action: { vm.refresh() }) {
                Image(systemName: "arrow.clockwise")
                    .font(.system(size: 13, weight: .medium))
            }
            .buttonStyle(.bordered)
            .help("刷新状态")
            .disabled(vm.isBusy)
        }
    }

    // MARK: Tab 1 - Overview

    private var overviewTab: some View {
        VStack(spacing: 11) {
            if vm.status.rndis.needsSetup {
                HStack(alignment: .center, spacing: 10) {
                    Image(systemName: "shippingbox.fill")
                        .font(.system(size: 16))
                        .foregroundColor(.accentColor)
                    VStack(alignment: .leading, spacing: 1) {
                        Text("首次使用：需安装内置 USB 驱动与路由服务")
                            .font(.caption.weight(.semibold))
                        Text("无需额外安装 ReRNDIS，点击右侧输入开机密码即可一键完成。")
                            .font(.caption2)
                            .foregroundColor(.secondary)
                    }
                    Spacer()
                    Button("一键安装初始化") {
                        vm.installOrRepairDrivers(force: false)
                    }
                    .buttonStyle(.borderedProminent)
                    .controlSize(.small)
                    .disabled(vm.isBusy)
                }
                .padding(10)
                .background(RoundedRectangle(cornerRadius: 12, style: .continuous).fill(Color.accentColor.opacity(0.1)))
                .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).stroke(Color.accentColor.opacity(0.35), lineWidth: 1))
            }

            VStack(alignment: .leading, spacing: 6) {
                Text("选择代理出口模式")
                    .font(.caption.weight(.semibold))
                    .foregroundColor(.secondary)

                HStack(alignment: .top, spacing: 10) {
                    ForEach(NetworkMode.allCases) { mode in
                        modeCard(mode)
                    }
                }
                .fixedSize(horizontal: false, vertical: true)
            }

            // Compact USB traffic summary card
            VStack(alignment: .leading, spacing: 7) {
                HStack {
                    Label("USB 手机流量（feth0）", systemImage: "chart.bar.fill")
                        .font(.caption.weight(.semibold))
                        .foregroundColor(.secondary)
                    Spacer()
                    if vm.traffic.isSpikeActive {
                        Text("高速消耗中")
                            .font(.caption2.weight(.semibold))
                            .padding(.horizontal, 6)
                            .padding(.vertical, 2)
                            .background(Capsule().fill(Color.orange.opacity(0.18)))
                            .foregroundColor(.orange)
                    }
                    Button("详情 →") {
                        vm.selectedTab = .traffic
                        vm.refreshTopConsumers()
                    }
                    .font(.caption)
                    .buttonStyle(.link)
                }

                HStack(spacing: 14) {
                    VStack(alignment: .leading, spacing: 1) {
                        Text("今日已用")
                            .font(.caption2)
                            .foregroundColor(.secondary)
                        Text(TrafficTracker.formatBytes(vm.traffic.todayTotal))
                            .font(.system(size: 16, weight: .semibold, design: .rounded))
                            .foregroundColor(quotaColor(for: vm.traffic.dailyRatio))
                    }
                    Divider().frame(height: 26)
                    VStack(alignment: .leading, spacing: 1) {
                        Text("本周期（\(vm.traffic.cycleStartLabel)起）")
                            .font(.caption2)
                            .foregroundColor(.secondary)
                        Text(TrafficTracker.formatBytes(vm.traffic.cycleTotal))
                            .font(.system(size: 16, weight: .semibold, design: .rounded))
                            .foregroundColor(.primary)
                    }
                    Spacer()
                    VStack(alignment: .trailing, spacing: 2) {
                        Text("↓ \(TrafficTracker.formatSpeed(vm.traffic.rxBytesPerSec))")
                            .font(.caption.monospacedDigit())
                            .foregroundColor(.green)
                        Text("↑ \(TrafficTracker.formatSpeed(vm.traffic.txBytesPerSec))")
                            .font(.caption.monospacedDigit())
                            .foregroundColor(.blue)
                    }
                }

                if let ratio = vm.traffic.dailyRatio {
                    progressBar(ratio: ratio, label: "今日限额进度", rightText: "\(Int(min(ratio * 100, 999)))% · 上限 \(TrafficTracker.formatBytes(UInt64(vm.settings.dailyLimitMB * 1_048_576)))")
                }
            }
            .padding(10)
            .cardStyle()

            statusCard
            actionButtons

            if vm.showTests && !vm.testItems.isEmpty {
                testResultsCard
            }
        }
    }

    // MARK: Tab 2 - Traffic & Top Consumers

    private var trafficTab: some View {
        VStack(spacing: 11) {
            HStack(spacing: 10) {
                metricTile(
                    title: "今日已用",
                    value: TrafficTracker.formatBytes(vm.traffic.todayTotal),
                    sub: "↓\(TrafficTracker.formatCompactBytes(vm.traffic.todayRx)) ↑\(TrafficTracker.formatCompactBytes(vm.traffic.todayTx))",
                    color: quotaColor(for: vm.traffic.dailyRatio)
                )
                metricTile(
                    title: "本周期（\(vm.traffic.cycleStartLabel)起）",
                    value: TrafficTracker.formatBytes(vm.traffic.cycleTotal),
                    sub: "↓\(TrafficTracker.formatCompactBytes(vm.traffic.cycleRx)) ↑\(TrafficTracker.formatCompactBytes(vm.traffic.cycleTx))",
                    color: quotaColor(for: vm.traffic.monthlyRatio)
                )
                metricTile(
                    title: "本次打开以来",
                    value: TrafficTracker.formatBytes(vm.traffic.sessionTotal),
                    sub: "↓\(TrafficTracker.formatSpeed(vm.traffic.rxBytesPerSec))",
                    color: .accentColor
                )
            }

            VStack(alignment: .leading, spacing: 8) {
                Text("流量限额进度")
                    .font(.caption.weight(.semibold))
                    .foregroundColor(.secondary)

                HStack(spacing: 14) {
                    if let dRatio = vm.traffic.dailyRatio {
                        let limitBytes = UInt64(vm.settings.dailyLimitMB * 1_048_576)
                        progressBar(ratio: dRatio, label: "今日限额", rightText: "\(TrafficTracker.formatCompactBytes(vm.traffic.todayTotal))/\(TrafficTracker.formatCompactBytes(limitBytes)) (\(Int(min(dRatio * 100, 999)))%)")
                    } else {
                        HStack {
                            Text("今日限额").font(.caption2).foregroundColor(.secondary)
                            Spacer()
                            Text("未设置").font(.caption2).foregroundColor(.secondary)
                        }
                        .frame(maxWidth: .infinity)
                    }

                    if let mRatio = vm.traffic.monthlyRatio {
                        let limitBytes = UInt64(vm.settings.monthlyLimitMB * 1_048_576)
                        progressBar(ratio: mRatio, label: "月度限额", rightText: "\(TrafficTracker.formatCompactBytes(vm.traffic.cycleTotal))/\(TrafficTracker.formatCompactBytes(limitBytes)) (\(Int(min(mRatio * 100, 999)))%)")
                    } else {
                        HStack {
                            Text("月度限额").font(.caption2).foregroundColor(.secondary)
                            Spacer()
                            Text("未设置").font(.caption2).foregroundColor(.secondary)
                        }
                        .frame(maxWidth: .infinity)
                    }
                }
            }
            .padding(10)
            .cardStyle()

            VStack(alignment: .leading, spacing: 6) {
                Text("最近 7 天 USB 流量趋势")
                    .font(.caption.weight(.semibold))
                    .foregroundColor(.secondary)

                let maxVal = max(vm.traffic.last7Days.map(\.totalBytes).max() ?? 1, 1)
                HStack(alignment: .bottom, spacing: 10) {
                    ForEach(vm.traffic.last7Days) { point in
                        let h = max(4.0, CGFloat(Double(point.totalBytes) / Double(maxVal)) * 58.0)
                        VStack(spacing: 3) {
                            Text(point.totalBytes > 0 ? TrafficTracker.formatCompactBytes(point.totalBytes) : "0")
                                .font(.system(size: 9))
                                .foregroundColor(.secondary)
                                .lineLimit(1)
                            RoundedRectangle(cornerRadius: 4, style: .continuous)
                                .fill(point.isToday ? Color.accentColor : Color.accentColor.opacity(0.42))
                                .frame(height: h)
                            Text(point.label)
                                .font(.system(size: 10, weight: point.isToday ? .semibold : .regular))
                                .foregroundColor(point.isToday ? .primary : .secondary)
                        }
                        .frame(maxWidth: .infinity)
                    }
                }
                .frame(height: 92, alignment: .bottom)
            }
            .padding(10)
            .cardStyle()

            VStack(alignment: .leading, spacing: 6) {
                HStack {
                    Text("当前耗流 Top 5 域名 / 进程（仅代理连接）")
                        .font(.caption.weight(.semibold))
                        .foregroundColor(.secondary)
                    Spacer()
                    Button("刷新排行") {
                        vm.refreshTopConsumers()
                    }
                    .font(.caption)
                    .buttonStyle(.link)
                }

                if !vm.status.clashRunning {
                    Text("Clash Verge 当前未运行，启动后可查看实时耗流排行。")
                        .font(.caption)
                        .foregroundColor(.secondary)
                        .frame(maxWidth: .infinity, alignment: .center)
                        .padding(.vertical, 8)
                } else if vm.topConsumers.isEmpty {
                    Text("当前没有活跃的代理连接。")
                        .font(.caption)
                        .foregroundColor(.secondary)
                        .frame(maxWidth: .infinity, alignment: .center)
                        .padding(.vertical, 8)
                } else {
                    VStack(spacing: 5) {
                        ForEach(vm.topConsumers) { item in
                            HStack(spacing: 8) {
                                VStack(alignment: .leading, spacing: 1) {
                                    Text(item.host)
                                        .font(.caption.weight(.medium))
                                        .lineLimit(1)
                                        .truncationMode(.middle)
                                    Text("\(item.process) · \(item.chain) · \(item.connectionIDs.count) 连接")
                                        .font(.caption2)
                                        .foregroundColor(.secondary)
                                        .lineLimit(1)
                                }
                                Spacer()
                                Text(TrafficTracker.formatBytes(item.total))
                                    .font(.caption.monospacedDigit().weight(.medium))
                                Button("断开") {
                                    vm.closeConsumer(item)
                                }
                                .font(.caption2)
                                .buttonStyle(.bordered)
                                .controlSize(.mini)
                            }
                            if item.id != vm.topConsumers.last?.id {
                                Divider()
                            }
                        }
                    }
                }
            }
            .padding(10)
            .cardStyle()

            HStack(spacing: 10) {
                Button("清零今日统计") {
                    vm.resetTodayTraffic()
                }
                .buttonStyle(.bordered)
                .frame(maxWidth: .infinity)

                Button("重置全部历史记录") {
                    vm.resetAllTraffic()
                }
                .buttonStyle(.bordered)
                .foregroundColor(.red)
                .frame(maxWidth: .infinity)
            }
        }
    }

    // MARK: Tab 3 - Settings & Embedded Drivers

    private var settingsTab: some View {
        VStack(spacing: 11) {
            // Embedded ReRNDIS + Route Daemon Manager
            VStack(alignment: .leading, spacing: 8) {
                HStack {
                    Text("内置 USB 驱动管理（ReRNDIS + 自愈路由）")
                        .font(.caption.weight(.semibold))
                        .foregroundColor(.secondary)
                    Spacer()
                    Text(vm.status.rndis.needsSetup ? "待安装" : "已就绪")
                        .font(.caption2.weight(.semibold))
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(Capsule().fill((vm.status.rndis.needsSetup ? Color.orange : Color.green).opacity(0.15)))
                        .foregroundColor(vm.status.rndis.needsSetup ? .orange : .green)
                }

                VStack(spacing: 5) {
                    statusRow(
                        icon: "cpu",
                        label: "ReRNDIS 驱动服务",
                        value: vm.status.rndis.daemonRunning ? (vm.status.rndis.daemonEnabled ? "运行中 · 已启用" : "运行中 · 已停用") : (vm.status.rndis.daemonInstalled ? "已安装（未运行）" : "未安装"),
                        color: vm.status.rndis.daemonRunning ? (vm.status.rndis.daemonEnabled ? .green : .orange) : .red
                    )
                    statusRow(
                        icon: "arrow.triangle.branch",
                        label: "feth0 自愈路由服务",
                        value: vm.status.rndis.routeDaemonRunning ? "运行中" : (vm.status.rndis.routeDaemonInstalled ? "已安装（未运行）" : "未安装"),
                        color: vm.status.rndis.routeDaemonRunning ? .green : .red
                    )
                    statusRow(
                        icon: "iphone.gen1",
                        label: "当前 USB 设备",
                        value: vm.status.rndis.deviceName ?? "未连接手机",
                        color: vm.status.rndis.deviceName != nil ? .primary : .secondary
                    )
                }

                HStack(spacing: 8) {
                    if vm.status.rndis.daemonRunning {
                        Button(vm.status.rndis.daemonEnabled ? "停用 USB 驱动" : "启用 USB 驱动") {
                            vm.toggleRNDISEnabled(!vm.status.rndis.daemonEnabled)
                        }
                        .buttonStyle(.bordered)
                        .controlSize(.small)
                        .disabled(vm.isBusy)
                    }

                    Button(vm.status.rndis.needsSetup ? "一键安装驱动" : "修复 / 重装驱动") {
                        vm.installOrRepairDrivers(force: !vm.status.rndis.needsSetup)
                    }
                    .buttonStyle(.borderedProminent)
                    .controlSize(.small)
                    .disabled(vm.isBusy)

                    Spacer()

                    if !vm.status.rndis.needsSetup {
                        Button("卸载系统驱动") {
                            vm.uninstallDrivers()
                        }
                        .buttonStyle(.bordered)
                        .controlSize(.small)
                        .foregroundColor(.red)
                        .disabled(vm.isBusy)
                    }
                }
            }
            .padding(10)
            .cardStyle()

            // Side-by-side Daily & Monthly Quota Cards
            HStack(alignment: .top, spacing: 10) {
                VStack(alignment: .leading, spacing: 8) {
                    Text("每日 USB 流量限额")
                        .font(.caption.weight(.semibold))
                        .foregroundColor(.secondary)

                    HStack(spacing: 4) {
                        compactPreset("500M", active: vm.settings.dailyLimitMB == 500) {
                            var s = vm.settings; s.dailyLimitMB = 500; vm.updateSettings(s)
                        }
                        compactPreset("1G", active: vm.settings.dailyLimitMB == 1024) {
                            var s = vm.settings; s.dailyLimitMB = 1024; vm.updateSettings(s)
                        }
                        compactPreset("2G", active: vm.settings.dailyLimitMB == 2048) {
                            var s = vm.settings; s.dailyLimitMB = 2048; vm.updateSettings(s)
                        }
                        compactPreset("5G", active: vm.settings.dailyLimitMB == 5120) {
                            var s = vm.settings; s.dailyLimitMB = 5120; vm.updateSettings(s)
                        }
                        compactPreset("不限", active: vm.settings.dailyLimitMB == 0) {
                            var s = vm.settings; s.dailyLimitMB = 0; vm.updateSettings(s)
                        }
                    }

                    HStack {
                        Text("自定义 (MB，0 不限)")
                            .font(.caption2)
                            .foregroundColor(.secondary)
                        Spacer()
                        TextField("MB", value: Binding(
                            get: { vm.settings.dailyLimitMB },
                            set: { var s = vm.settings; s.dailyLimitMB = max(0, $0); vm.updateSettings(s) }
                        ), formatter: NumberFormatter())
                        .textFieldStyle(.roundedBorder)
                        .controlSize(.small)
                        .frame(width: 72)
                    }
                }
                .padding(10)
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                .cardStyle()

                VStack(alignment: .leading, spacing: 8) {
                    Text("月度账单周期与限额")
                        .font(.caption.weight(.semibold))
                        .foregroundColor(.secondary)

                    HStack(spacing: 4) {
                        compactPreset("5G", active: vm.settings.monthlyLimitMB == 5120) {
                            var s = vm.settings; s.monthlyLimitMB = 5120; vm.updateSettings(s)
                        }
                        compactPreset("10G", active: vm.settings.monthlyLimitMB == 10240) {
                            var s = vm.settings; s.monthlyLimitMB = 10240; vm.updateSettings(s)
                        }
                        compactPreset("20G", active: vm.settings.monthlyLimitMB == 20480) {
                            var s = vm.settings; s.monthlyLimitMB = 20480; vm.updateSettings(s)
                        }
                        compactPreset("50G", active: vm.settings.monthlyLimitMB == 51200) {
                            var s = vm.settings; s.monthlyLimitMB = 51200; vm.updateSettings(s)
                        }
                        compactPreset("不限", active: vm.settings.monthlyLimitMB == 0) {
                            var s = vm.settings; s.monthlyLimitMB = 0; vm.updateSettings(s)
                        }
                    }

                    HStack {
                        Text("自定义 (GB)")
                            .font(.caption2)
                            .foregroundColor(.secondary)
                        Spacer()
                        TextField("GB", value: Binding(
                            get: { vm.settings.monthlyLimitMB / 1024.0 },
                            set: { var s = vm.settings; s.monthlyLimitMB = max(0, $0 * 1024.0); vm.updateSettings(s) }
                        ), formatter: {
                            let nf = NumberFormatter()
                            nf.maximumFractionDigits = 2
                            return nf
                        }())
                        .textFieldStyle(.roundedBorder)
                        .controlSize(.small)
                        .frame(width: 64)
                    }

                    HStack {
                        Text("重置日")
                            .font(.caption2)
                            .foregroundColor(.secondary)
                        Spacer()
                        Picker("", selection: Binding(
                            get: { vm.settings.billingResetDay },
                            set: { var s = vm.settings; s.billingResetDay = $0; vm.updateSettings(s) }
                        )) {
                            ForEach(1...28, id: \.self) { day in
                                Text("每月 \(day) 日").tag(day)
                            }
                        }
                        .controlSize(.small)
                        .frame(width: 102)
                    }
                }
                .padding(10)
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                .cardStyle()
            }
            .fixedSize(horizontal: false, vertical: true)

            VStack(alignment: .leading, spacing: 7) {
                Text("保护与偏好")
                    .font(.caption.weight(.semibold))
                    .foregroundColor(.secondary)

                Toggle("USB 模式下未匹配规则强制直连（防软件升级偷跑流量）", isOn: Binding(
                    get: { vm.settings.whitelistDirectFallback },
                    set: { var s = vm.settings; s.whitelistDirectFallback = $0; vm.updateSettings(s) }
                ))
                .font(.callout)

                Divider()

                Toggle("超额 100% 时自动关闭 Clash TUN（仅 USB 模式）", isOn: Binding(
                    get: { vm.settings.autoStopOnQuota },
                    set: { var s = vm.settings; s.autoStopOnQuota = $0; vm.updateSettings(s) }
                ))
                .font(.callout)

                Divider()

                HStack {
                    Toggle("大流量偷跑告警（持续 10 秒）", isOn: Binding(
                        get: { vm.settings.spikeAlertEnabled },
                        set: { var s = vm.settings; s.spikeAlertEnabled = $0; vm.updateSettings(s) }
                    ))
                    .font(.callout)
                    Spacer()
                    if vm.settings.spikeAlertEnabled {
                        ForEach([1.0, 2.0, 5.0], id: \.self) { th in
                            compactPreset("\(Int(th))MB/s", active: vm.settings.spikeThresholdMBps == th) {
                                var s = vm.settings; s.spikeThresholdMBps = th; vm.updateSettings(s)
                            }
                        }
                    }
                }

                Divider()

                Toggle("顶部菜单栏显示今日 USB 用量", isOn: Binding(
                    get: { vm.settings.showUsageInMenuBar },
                    set: { var s = vm.settings; s.showUsageInMenuBar = $0; vm.updateSettings(s) }
                ))
                .font(.callout)

                Divider()

                Toggle("登录 Mac 时自动启动（仅驻留菜单栏）", isOn: Binding(
                    get: { vm.autoLaunchEnabled },
                    set: { vm.toggleAutoLaunch($0) }
                ))
                .font(.callout)

                Divider()

                HStack {
                    Text("可选内网检测地址")
                        .font(.callout)
                        .foregroundColor(.secondary)
                    Spacer()
                    TextField("如 192.168.1.100:3389", text: Binding(
                        get: { vm.settings.intranetTestHost },
                        set: { var s = vm.settings; s.intranetTestHost = $0; vm.updateSettings(s) }
                    ))
                    .textFieldStyle(.roundedBorder)
                    .controlSize(.small)
                    .frame(width: 190)
                }
            }
            .padding(10)
            .cardStyle()
        }
    }

    // MARK: Shared Components

    private func metricTile(title: String, value: String, sub: String, color: Color) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(title)
                .font(.caption2)
                .foregroundColor(.secondary)
                .lineLimit(1)
            Text(value)
                .font(.system(size: 16, weight: .bold, design: .rounded))
                .foregroundColor(color)
                .lineLimit(1)
            Text(sub)
                .font(.system(size: 10).monospacedDigit())
                .foregroundColor(.secondary)
                .lineLimit(1)
        }
        .padding(10)
        .frame(maxWidth: .infinity, alignment: .leading)
        .cardStyle()
    }

    private func progressBar(ratio: Double, label: String, rightText: String) -> some View {
        let clamped = min(max(ratio, 0), 1)
        let color = quotaColor(for: ratio)
        return VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(label)
                    .font(.caption2)
                    .foregroundColor(.secondary)
                Spacer()
                Text(rightText)
                    .font(.caption2.monospacedDigit())
                    .foregroundColor(ratio >= 0.9 ? .red : .secondary)
            }
            GeometryReader { geo in
                ZStack(alignment: .leading) {
                    Capsule().fill(Color.secondary.opacity(0.18))
                    Capsule().fill(color).frame(width: geo.size.width * CGFloat(clamped))
                }
            }
            .frame(height: 7)
        }
    }

    private func presetButton(_ title: String, active: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(title)
                .font(.caption.weight(active ? .semibold : .regular))
                .padding(.horizontal, 8)
                .padding(.vertical, 4)
        }
        .buttonStyle(.bordered)
        .tint(active ? .accentColor : .secondary)
    }

    private func compactPreset(_ title: String, active: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(title)
                .font(.caption2.weight(active ? .semibold : .regular))
                .padding(.horizontal, 5)
                .padding(.vertical, 3)
        }
        .buttonStyle(.bordered)
        .controlSize(.small)
        .tint(active ? .accentColor : .secondary)
    }

    private func modeCard(_ mode: NetworkMode) -> some View {
        let isSelected = (vm.status.mode == mode && vm.status.scriptsInSync)
        let accent: Color = (mode == .usb) ? .accentColor : .orange
        let shortDesc = (mode == .usb)
            ? "强制走 feth0 手机网络与网关 DNS，防泄漏并开启拔线保护。"
            : "解除 USB 绑定，直接走当前默认 Wi‑Fi，暂停拔线保护。"

        return Button(action: {
            if vm.status.mode != mode || !vm.status.scriptsInSync || vm.status.modeFileValue != mode.rawValue {
                vm.switchMode(mode)
            }
        }) {
            VStack(alignment: .leading, spacing: 6) {
                HStack(spacing: 8) {
                    ZStack {
                        Circle()
                            .fill(isSelected ? accent.opacity(0.18) : Color.secondary.opacity(0.12))
                            .frame(width: 28, height: 28)
                        Image(systemName: mode.symbolName)
                            .font(.system(size: 13, weight: .semibold))
                            .foregroundColor(isSelected ? accent : .secondary)
                    }

                    Text(mode.title)
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundColor(.primary)
                        .lineLimit(1)

                    Spacer(minLength: 2)

                    Image(systemName: isSelected ? "checkmark.circle.fill" : "circle")
                        .font(.system(size: 16))
                        .foregroundColor(isSelected ? accent : Color.secondary.opacity(0.45))
                }

                Text(shortDesc)
                    .font(.caption2)
                    .foregroundColor(.secondary)
                    .multilineTextAlignment(.leading)
                    .lineLimit(2)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(10)
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            .background(
                RoundedRectangle(cornerRadius: 12, style: .continuous)
                    .fill(Color(NSColor.controlBackgroundColor))
            )
            .overlay(
                RoundedRectangle(cornerRadius: 12, style: .continuous)
                    .stroke(isSelected ? accent.opacity(0.85) : Color.secondary.opacity(0.22), lineWidth: isSelected ? 1.5 : 1)
            )
        }
        .buttonStyle(.plain)
        .disabled(vm.isBusy)
    }

    private var statusCard: some View {
        VStack(alignment: .leading, spacing: 6) {
            Text("实时状态")
                .font(.caption.weight(.semibold))
                .foregroundColor(.secondary)

            VStack(spacing: 6) {
                statusRow(
                    icon: "cpu",
                    label: "USB 驱动 (ReRNDIS)",
                    value: rndisSummaryText,
                    color: vm.status.rndis.daemonRunning && vm.status.rndis.daemonEnabled ? .green : (vm.status.rndis.needsSetup ? .red : .orange)
                )
                Divider()
                statusRow(
                    icon: "cable.connector",
                    label: "USB 网卡 (feth0)",
                    value: usbStatusText,
                    color: vm.status.usbIP != nil ? .green : .secondary
                )
                Divider()
                statusRow(
                    icon: "network",
                    label: "系统默认路由",
                    value: defaultRouteText,
                    color: vm.status.defaultInterface != nil ? .primary : .secondary
                )
                Divider()
                statusRow(
                    icon: "bolt.shield",
                    label: "Clash Verge",
                    value: clashStatusText,
                    color: vm.status.clashRunning ? .green : .secondary
                )
                Divider()
                statusRow(
                    icon: "shield.lefthalf.filled",
                    label: "USB 断线保护",
                    value: failSafeText,
                    color: (vm.status.mode == .usb && vm.status.failSafeRunning) ? .green : .orange
                )
            }
            .padding(10)
            .cardStyle()
        }
    }

    private func statusRow(icon: String, label: String, value: String, color: Color) -> some View {
        HStack(spacing: 10) {
            Image(systemName: icon)
                .font(.system(size: 12))
                .foregroundColor(.secondary)
                .frame(width: 16)
            Text(label)
                .font(.callout)
                .foregroundColor(.secondary)
            Spacer()
            Text(value)
                .font(.callout.weight(.medium))
                .foregroundColor(color)
                .lineLimit(1)
                .truncationMode(.middle)
        }
    }

    private var rndisSummaryText: String {
        if vm.status.rndis.needsSetup {
            return "未安装（点击上方一键安装）"
        }
        if !vm.status.rndis.daemonRunning {
            return "服务未运行"
        }
        if !vm.status.rndis.daemonEnabled {
            return "已停用"
        }
        if let dev = vm.status.rndis.deviceName {
            return "已启用 · \(dev)"
        }
        return "已启用（等待手机连接）"
    }

    private var usbStatusText: String {
        if let ip = vm.status.usbIP {
            let routeNote = vm.status.usbScopedRouteOK ? "路由正常" : "无路由"
            return "\(ip) · \(routeNote)"
        }
        return "未连接 / 无 IPv4"
    }

    private var defaultRouteText: String {
        if let iface = vm.status.defaultInterface, let gw = vm.status.defaultGateway {
            return "\(iface) → \(gw)"
        }
        return "未检测到"
    }

    private var clashStatusText: String {
        if !vm.status.clashRunning {
            return "未运行"
        }
        var parts = ["运行中"]
        if let tun = vm.status.tunEnabled {
            parts.append(tun ? "TUN 开" : "TUN 关")
        }
        if let node = vm.status.currentNode, !node.isEmpty {
            parts.append(node)
        }
        return parts.joined(separator: " · ")
    }

    private var failSafeText: String {
        if vm.status.mode == .wifi {
            return "Wi‑Fi 模式已暂停"
        }
        return vm.status.failSafeRunning ? "已启用" : "未运行"
    }

    private var actionButtons: some View {
        HStack(spacing: 10) {
            Button(action: { vm.startOrRestartClash() }) {
                Label(
                    vm.status.clashRunning ? "重启 Clash Verge" : "启动 Clash Verge",
                    systemImage: vm.status.clashRunning ? "arrow.triangle.2.circlepath" : "play.fill"
                )
                .frame(maxWidth: .infinity)
            }
            .buttonStyle(.borderedProminent)
            .controlSize(.large)
            .disabled(vm.isBusy)

            Button(action: { vm.runTests() }) {
                Label("测试当前网络", systemImage: "waveform.path.ecg")
                    .frame(maxWidth: .infinity)
            }
            .buttonStyle(.bordered)
            .controlSize(.large)
            .disabled(vm.isBusy)
        }
    }

    private func feedbackBanner(_ fb: ApplyResult) -> some View {
        let icon: String
        let color: Color
        if !fb.success {
            icon = "xmark.octagon.fill"
            color = .red
        } else if fb.isWarning {
            icon = "exclamationmark.triangle.fill"
            color = .orange
        } else {
            icon = "checkmark.circle.fill"
            color = .green
        }

        return HStack(alignment: .top, spacing: 8) {
            Image(systemName: icon)
                .foregroundColor(color)
                .padding(.top, 1)
            Text(fb.message)
                .font(.caption)
                .foregroundColor(.primary)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 0)
        }
        .padding(10)
        .background(
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .fill(color.opacity(0.1))
        )
        .overlay(
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .stroke(color.opacity(0.35), lineWidth: 1)
        )
    }

    private var testResultsCard: some View {
        let timeStr: String = {
            guard let t = vm.lastTestTime else { return "" }
            let f = DateFormatter()
            f.dateFormat = "HH:mm:ss"
            return " (\(f.string(from: t)))"
        }()
        return VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text("网络连通性测试结果\(timeStr)")
                    .font(.caption.weight(.semibold))
                    .foregroundColor(.secondary)
                Spacer()
                Button("重测") {
                    vm.runTests()
                }
                .font(.caption)
                .buttonStyle(.link)
                .disabled(vm.isBusy)
                Button("收起") {
                    vm.showTests = false
                }
                .font(.caption)
                .buttonStyle(.link)
            }

            VStack(spacing: 6) {
                ForEach(vm.testItems) { item in
                    HStack(spacing: 8) {
                        Image(systemName: item.ok ? "checkmark.circle.fill" : "xmark.circle.fill")
                            .font(.system(size: 12))
                            .foregroundColor(item.ok ? .green : .red)
                        Text(item.name)
                            .font(.caption)
                            .foregroundColor(.primary)
                        Spacer()
                        Text(item.detail)
                            .font(.caption.monospacedDigit())
                            .foregroundColor(.secondary)
                            .lineLimit(1)
                            .truncationMode(.middle)
                    }
                }
            }
            .padding(10)
            .cardStyle()
        }
    }
}

private extension View {
    func cardStyle() -> some View {
        self
            .background(
                RoundedRectangle(cornerRadius: 12, style: .continuous)
                    .fill(Color(NSColor.controlBackgroundColor))
            )
            .overlay(
                RoundedRectangle(cornerRadius: 12, style: .continuous)
                    .stroke(Color.secondary.opacity(0.18), lineWidth: 1)
            )
    }
}

// MARK: - AppKit Host

final class AppDelegate: NSObject, NSApplicationDelegate, NSWindowDelegate, NSMenuDelegate {
    let vm = SwitcherViewModel()
    var window: NSWindow!
    var statusItem: NSStatusItem!
    var statusMenu = NSMenu()
    private var cancellables = Set<AnyCancellable>()

    func applicationDidFinishLaunching(_ notification: Notification) {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        statusMenu.delegate = self
        statusMenu.autoenablesItems = false
        statusItem.menu = statusMenu

        let hostingView = NSHostingView(rootView: ContentView(vm: vm))
        let window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 600, height: 745),
            styleMask: [.titled, .closable, .miniaturizable],
            backing: .buffered,
            defer: false
        )
        window.title = "Clash 网络切换"
        window.contentView = hostingView
        window.center()
        window.isReleasedWhenClosed = false
        window.delegate = self
        self.window = window

        updateStatusItemButton()
        rebuildMenu()

        Publishers.Merge3(
            vm.$status.map { _ in () }.eraseToAnyPublisher(),
            vm.$traffic.map { _ in () }.eraseToAnyPublisher(),
            vm.$isBusy.map { _ in () }.eraseToAnyPublisher()
        )
        .receive(on: DispatchQueue.main)
        .sink { [weak self] _ in
            self?.updateStatusItemButton()
            self?.rebuildMenu()
        }
        .store(in: &cancellables)

        vm.$settings
            .receive(on: DispatchQueue.main)
            .sink { [weak self] _ in
                self?.updateStatusItemButton()
                self?.rebuildMenu()
            }
            .store(in: &cancellables)

        vm.$feedback
            .receive(on: DispatchQueue.main)
            .sink { [weak self] fb in
                guard let self = self, let fb = fb else { return }
                if (!fb.success || fb.isWarning) && !self.window.isVisible {
                    self.openMainWindow()
                }
            }
            .store(in: &cancellables)

        if CommandLine.arguments.contains("--menubar-only") {
            NSApp.setActivationPolicy(.accessory)
        } else {
            openMainWindow()
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        vm.saveBeforeQuit()
    }

    func updateStatusItemButton() {
        guard let button = statusItem.button else { return }
        let symbolName: String
        let title: String
        let tip: String

        let todayCompact = TrafficTracker.formatCompactBytes(vm.traffic.todayTotal)
        let usageSuffix = vm.settings.showUsageInMenuBar ? " · \(todayCompact)" : ""
        let isAlert = vm.traffic.isSpikeActive || (vm.traffic.dailyRatio ?? 0) >= 0.9 || (vm.traffic.monthlyRatio ?? 0) >= 0.9

        if vm.isBusy {
            symbolName = "arrow.triangle.2.circlepath"
            title = " 切换中"
            tip = vm.busyLabel.isEmpty ? "正在处理…" : vm.busyLabel
        } else if vm.status.mode == .usb {
            if let ip = vm.status.usbIP {
                symbolName = isAlert ? "exclamationmark.triangle.fill" : "cable.connector"
                title = " USB\(usageSuffix)"
                let routeNote = vm.status.usbScopedRouteOK ? "路由正常" : "无路由"
                let devNote = vm.status.rndis.deviceName.map { " · \($0)" } ?? ""
                tip = "Clash 网络切换 · USB (\(ip), \(routeNote)\(devNote)) · 今日已用 \(TrafficTracker.formatBytes(vm.traffic.todayTotal))"
            } else {
                symbolName = "cable.connector.slash"
                title = " USB!\(usageSuffix)"
                tip = "Clash 网络切换 · USB 模式（未检测到手机 USB 网络）· 今日已用 \(TrafficTracker.formatBytes(vm.traffic.todayTotal))"
            }
        } else {
            symbolName = "wifi"
            title = " Wi-Fi"
            tip = "Clash 网络切换 · Wi‑Fi / 默认网络模式 · 今日 USB 已用 \(TrafficTracker.formatBytes(vm.traffic.todayTotal))"
        }

        let config = NSImage.SymbolConfiguration(pointSize: 13, weight: .medium)
        if let image = NSImage(systemSymbolName: symbolName, accessibilityDescription: "Clash 网络切换")?
            .withSymbolConfiguration(config) {
            image.isTemplate = true
            button.image = image
            button.imagePosition = .imageLeading
        }
        button.title = title
        button.toolTip = tip
    }

    func menuWillOpen(_ menu: NSMenu) {
        vm.refresh()
        rebuildMenu()
    }

    func rebuildMenu() {
        statusMenu.removeAllItems()

        let modeText = "当前模式：\(vm.status.mode.shortBadge)\(vm.status.scriptsInSync ? "" : "（未同步）")"
        addDisabledInfo(modeText)

        let devText: String
        if vm.status.rndis.needsSetup {
            devText = "RNDIS 驱动未安装"
        } else if let dev = vm.status.rndis.deviceName {
            devText = dev
        } else if vm.status.rndis.daemonEnabled {
            devText = "未连接手机"
        } else {
            devText = "驱动已停用"
        }
        addDisabledInfo("USB 设备：\(devText)")

        let usbSummary: String
        if let ip = vm.status.usbIP {
            usbSummary = "\(ip) · \(vm.status.usbScopedRouteOK ? "路由正常" : "无路由")"
        } else {
            usbSummary = "未连接 / 无 IPv4"
        }
        addDisabledInfo("USB 网卡：\(usbSummary)")

        let todayText = "今日 USB：\(TrafficTracker.formatBytes(vm.traffic.todayTotal)) · ↓\(TrafficTracker.formatSpeed(vm.traffic.rxBytesPerSec)) / ↑\(TrafficTracker.formatSpeed(vm.traffic.txBytesPerSec))"
        addDisabledInfo(todayText)

        var cycleText = "本周期 USB：\(TrafficTracker.formatBytes(vm.traffic.cycleTotal))"
        if let mRatio = vm.traffic.monthlyRatio {
            let limitBytes = UInt64(vm.settings.monthlyLimitMB * 1_048_576)
            cycleText += " / \(TrafficTracker.formatBytes(limitBytes)) (\(Int(min(mRatio * 100, 999)))%)"
        }
        addDisabledInfo(cycleText)

        let clashSummary: String
        if vm.status.clashRunning {
            var parts = ["运行中"]
            if let tun = vm.status.tunEnabled {
                parts.append(tun ? "TUN 开" : "TUN 关")
            }
            if let node = vm.status.currentNode, !node.isEmpty {
                parts.append(node)
            }
            clashSummary = parts.joined(separator: " · ")
        } else {
            clashSummary = "未运行"
        }
        addDisabledInfo("Clash Verge：\(clashSummary)")

        statusMenu.addItem(NSMenuItem.separator())

        let usbSwitch = NSMenuItem(title: "切换到 USB 手机网络模式", action: #selector(selectUSBMode), keyEquivalent: "")
        usbSwitch.target = self
        usbSwitch.state = (vm.status.mode == .usb && vm.status.scriptsInSync) ? .on : .off
        usbSwitch.isEnabled = !vm.isBusy
        statusMenu.addItem(usbSwitch)

        let wifiSwitch = NSMenuItem(title: "切换到 Wi‑Fi / 默认网络模式", action: #selector(selectWiFiMode), keyEquivalent: "")
        wifiSwitch.target = self
        wifiSwitch.state = (vm.status.mode == .wifi && vm.status.scriptsInSync) ? .on : .off
        wifiSwitch.isEnabled = !vm.isBusy
        statusMenu.addItem(wifiSwitch)

        statusMenu.addItem(NSMenuItem.separator())

        if vm.status.rndis.needsSetup {
            let installItem = NSMenuItem(title: "一键安装 USB 驱动…", action: #selector(installDriversFromMenu), keyEquivalent: "")
            installItem.target = self
            installItem.isEnabled = !vm.isBusy
            statusMenu.addItem(installItem)
        } else if vm.status.rndis.daemonRunning {
            let toggleTitle = vm.status.rndis.daemonEnabled ? "停用 USB 驱动" : "启用 USB 驱动"
            let toggleItem = NSMenuItem(title: toggleTitle, action: #selector(toggleRNDISFromMenu), keyEquivalent: "")
            toggleItem.target = self
            toggleItem.isEnabled = !vm.isBusy
            statusMenu.addItem(toggleItem)
        }

        let clashActionItem = NSMenuItem(
            title: vm.status.clashRunning ? "重启 Clash Verge" : "启动 Clash Verge",
            action: #selector(restartOrStartClash),
            keyEquivalent: ""
        )
        clashActionItem.target = self
        clashActionItem.isEnabled = !vm.isBusy
        statusMenu.addItem(clashActionItem)

        let refreshItem = NSMenuItem(title: "立即刷新状态", action: #selector(refreshNow), keyEquivalent: "")
        refreshItem.target = self
        refreshItem.isEnabled = !vm.isBusy
        statusMenu.addItem(refreshItem)

        statusMenu.addItem(NSMenuItem.separator())

        let trafficItem = NSMenuItem(title: "查看流量与耗流排行…", action: #selector(openTrafficTab), keyEquivalent: "")
        trafficItem.target = self
        statusMenu.addItem(trafficItem)

        let openItem = NSMenuItem(title: "打开主窗口", action: #selector(openMainWindow), keyEquivalent: "")
        openItem.target = self
        statusMenu.addItem(openItem)

        let settingsItem = NSMenuItem(title: "限额与驱动设置…", action: #selector(openSettingsTab), keyEquivalent: ",")
        settingsItem.target = self
        statusMenu.addItem(settingsItem)

        let updateTitle = vm.availableUpdate.map { "发现新版本 v\($0.version)…" } ?? "检查更新 (v\(UpdateChecker.shared.currentVersion))…"
        let updateItem = NSMenuItem(title: updateTitle, action: #selector(checkUpdatesFromMenu), keyEquivalent: "")
        updateItem.target = self
        updateItem.isEnabled = !vm.isCheckingUpdate && !vm.isDownloadingUpdate
        statusMenu.addItem(updateItem)

        statusMenu.addItem(NSMenuItem.separator())

        let quitItem = NSMenuItem(title: "退出 Clash 网络切换", action: #selector(quitApp), keyEquivalent: "q")
        quitItem.target = self
        statusMenu.addItem(quitItem)
    }

    private func addDisabledInfo(_ title: String) {
        let item = NSMenuItem(title: title, action: nil, keyEquivalent: "")
        item.isEnabled = false
        statusMenu.addItem(item)
    }

    @objc func selectUSBMode() {
        guard !vm.isBusy else { return }
        if vm.status.mode != .usb || !vm.status.scriptsInSync || vm.status.modeFileValue != NetworkMode.usb.rawValue {
            vm.switchMode(.usb)
        }
    }

    @objc func selectWiFiMode() {
        guard !vm.isBusy else { return }
        if vm.status.mode != .wifi || !vm.status.scriptsInSync || vm.status.modeFileValue != NetworkMode.wifi.rawValue {
            vm.switchMode(.wifi)
        }
    }

    @objc func installDriversFromMenu() {
        vm.selectedTab = .settings
        openMainWindow()
        vm.installOrRepairDrivers(force: false)
    }

    @objc func toggleRNDISFromMenu() {
        guard !vm.isBusy else { return }
        vm.toggleRNDISEnabled(!vm.status.rndis.daemonEnabled)
    }

    @objc func restartOrStartClash() {
        guard !vm.isBusy else { return }
        vm.startOrRestartClash()
    }

    @objc func refreshNow() {
        guard !vm.isBusy else { return }
        vm.refresh()
    }

    @objc func openTrafficTab() {
        vm.selectedTab = .traffic
        vm.refreshTopConsumers()
        openMainWindow()
    }

    @objc func openSettingsTab() {
        vm.selectedTab = .settings
        openMainWindow()
    }

    @objc func checkUpdatesFromMenu() {
        openMainWindow()
        if vm.availableUpdate != nil {
            vm.showUpdateSheet = true
        } else {
            vm.checkForUpdates(manual: true)
        }
    }

    @objc func openMainWindow() {
        NSApp.setActivationPolicy(.regular)
        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    @objc func quitApp() {
        vm.saveBeforeQuit()
        NSApp.terminate(nil)
    }

    func windowWillClose(_ notification: Notification) {
        NSApp.setActivationPolicy(.accessory)
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        openMainWindow()
        return true
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        false
    }
}

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.run()
