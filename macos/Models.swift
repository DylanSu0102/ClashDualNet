import Foundation

enum NetworkMode: String, CaseIterable, Identifiable {
    case usb
    case wifi

    var id: String { rawValue }

    var title: String {
        switch self {
        case .usb: return "USB 手机网络模式"
        case .wifi: return "Wi‑Fi / 默认网络模式"
        }
    }

    var shortBadge: String {
        switch self {
        case .usb: return "USB 手机网络"
        case .wifi: return "Wi‑Fi 默认网络"
        }
    }

    var subtitle: String {
        switch self {
        case .usb:
            return "所有 Clash 代理强制走 feth0（Android USB），代理 DNS 走手机网关，不泄漏到单位 Wi‑Fi，开启 USB 断线自动保护。"
        case .wifi:
            return "解除 feth0 绑定，Clash 代理直接走当前默认 Wi‑Fi（如单位或家里 Wi‑Fi），暂停 USB 断线保护。"
        }
    }

    var symbolName: String {
        switch self {
        case .usb: return "cable.connector"
        case .wifi: return "wifi"
        }
    }
}

enum AppTab: String, CaseIterable, Identifiable {
    case overview
    case traffic
    case settings

    var id: String { rawValue }

    var title: String {
        switch self {
        case .overview: return "总览与切换"
        case .traffic: return "流量与排行"
        case .settings: return "限额与驱动"
        }
    }
}

struct RNDISStatus {
    var daemonInstalled: Bool = false
    var daemonRunning: Bool = false
    var daemonEnabled: Bool = false
    var routeDaemonInstalled: Bool = false
    var routeDaemonRunning: Bool = false
    var deviceName: String? = nil
    var linkUp: Bool = false
    var rawSummary: String = ""

    var needsSetup: Bool {
        !daemonInstalled || !routeDaemonInstalled
    }
}

struct LiveStatus {
    var mode: NetworkMode = .usb
    var modeFileValue: String = "usb"
    var scriptsInSync: Bool = true
    var usbIP: String? = nil
    var usbScopedRouteOK: Bool = false
    var usbGateway: String? = nil
    var defaultInterface: String? = nil
    var defaultGateway: String? = nil
    var clashRunning: Bool = false
    var tunEnabled: Bool? = nil
    var currentNode: String? = nil
    var failSafeRunning: Bool = false
    var rndis = RNDISStatus()
    var lastUpdated: Date = Date()
}

struct TestItem: Identifiable {
    let id = UUID()
    let name: String
    let ok: Bool
    let detail: String
}

struct ApplyResult {
    let success: Bool
    let isWarning: Bool
    let message: String
}

// MARK: - Traffic Models

struct TrafficSettings: Codable, Equatable {
    var dailyLimitMB: Double = 1024        // 0 = 不限
    var monthlyLimitMB: Double = 10240     // 0 = 不限
    var billingResetDay: Int = 1           // 1...28
    var autoStopOnQuota: Bool = false
    var whitelistDirectFallback: Bool = true
    var spikeAlertEnabled: Bool = true
    var spikeThresholdMBps: Double = 2.0
    var showUsageInMenuBar: Bool = true
    var intranetTestHost: String = ""      // 可选 host:port，留空则跳过内网测试
    var skippedUpdateVersion: String = ""
    var lastUpdateCheckDate: String = ""
    var lastUpdateCheckTimestamp: Double = 0

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.dailyLimitMB = try c.decodeIfPresent(Double.self, forKey: .dailyLimitMB) ?? 1024
        self.monthlyLimitMB = try c.decodeIfPresent(Double.self, forKey: .monthlyLimitMB) ?? 10240
        self.billingResetDay = max(1, min(28, try c.decodeIfPresent(Int.self, forKey: .billingResetDay) ?? 1))
        self.autoStopOnQuota = try c.decodeIfPresent(Bool.self, forKey: .autoStopOnQuota) ?? false
        self.whitelistDirectFallback = try c.decodeIfPresent(Bool.self, forKey: .whitelistDirectFallback) ?? true
        self.spikeAlertEnabled = try c.decodeIfPresent(Bool.self, forKey: .spikeAlertEnabled) ?? true
        self.spikeThresholdMBps = try c.decodeIfPresent(Double.self, forKey: .spikeThresholdMBps) ?? 2.0
        self.showUsageInMenuBar = try c.decodeIfPresent(Bool.self, forKey: .showUsageInMenuBar) ?? true
        self.intranetTestHost = try c.decodeIfPresent(String.self, forKey: .intranetTestHost) ?? ""
        self.skippedUpdateVersion = try c.decodeIfPresent(String.self, forKey: .skippedUpdateVersion) ?? ""
        self.lastUpdateCheckDate = try c.decodeIfPresent(String.self, forKey: .lastUpdateCheckDate) ?? ""
        self.lastUpdateCheckTimestamp = try c.decodeIfPresent(Double.self, forKey: .lastUpdateCheckTimestamp) ?? 0
    }
}

struct DailyTrafficRecord: Codable {
    var date: String       // yyyy-MM-dd
    var rxBytes: UInt64
    var txBytes: UInt64

    var totalBytes: UInt64 { rxBytes + txBytes }
}

struct TrafficLedger: Codable {
    var daily: [String: DailyTrafficRecord] = [:]
    var settings: TrafficSettings = TrafficSettings()
}

struct DayBarPoint: Identifiable {
    let id: String
    let label: String
    let totalBytes: UInt64
    let isToday: Bool
}

struct TrafficSnapshot {
    var todayRx: UInt64 = 0
    var todayTx: UInt64 = 0
    var todayTotal: UInt64 = 0

    var cycleRx: UInt64 = 0
    var cycleTx: UInt64 = 0
    var cycleTotal: UInt64 = 0
    var cycleStartLabel: String = "--/--"

    var sessionRx: UInt64 = 0
    var sessionTx: UInt64 = 0
    var sessionTotal: UInt64 = 0

    var rxBytesPerSec: Double = 0
    var txBytesPerSec: Double = 0
    var last7Days: [DayBarPoint] = []

    var dailyRatio: Double? = nil
    var monthlyRatio: Double? = nil
    var isSpikeActive: Bool = false
    var ifaceActive: Bool = false
}

enum TrafficAlertEvent {
    case daily80(usedBytes: UInt64, limitBytes: UInt64)
    case daily100(usedBytes: UInt64, limitBytes: UInt64)
    case monthly80(usedBytes: UInt64, limitBytes: UInt64)
    case monthly100(usedBytes: UInt64, limitBytes: UInt64)
    case spike(mbps: Double)
}

struct TopConsumer: Identifiable {
    let id: String
    let host: String
    let process: String
    let chain: String
    var download: UInt64
    var upload: UInt64
    var connectionIDs: [String]

    var total: UInt64 { download + upload }
}
