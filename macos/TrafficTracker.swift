import Darwin
import Foundation

final class TrafficTracker {
    static let shared = TrafficTracker()

    let ifaceName = "feth0"
    let ledgerPath: String

    private let lock = NSLock()
    private var ledger: TrafficLedger
    private var dirty = false
    private var lastSaveTime: Date = .distantPast

    private var lastRx: UInt64?
    private var lastTx: UInt64?
    private var lastSampleTime: Date?
    private var lastIP: String?

    private var sessionRx: UInt64 = 0
    private var sessionTx: UInt64 = 0
    private var rxSpeed: Double = 0
    private var txSpeed: Double = 0

    private var speedWindow: [Double] = []
    private var lastSpikeAlertTime: Date = .distantPast
    private var firedDaily80Key: String?
    private var firedDaily100Key: String?
    private var firedMonthly80Key: String?
    private var firedMonthly100Key: String?

    private let dayFormatter: DateFormatter = {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "yyyy-MM-dd"
        return f
    }()

    private let shortDayFormatter: DateFormatter = {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "MM/dd"
        return f
    }()

    private init() {
        let home = FileManager.default.homeDirectoryForCurrentUser.path
        let dir = "\(home)/Library/Application Support/Clash Verge"
        self.ledgerPath = "\(dir)/usb-traffic.json"
        try? FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)

        if let data = try? Data(contentsOf: URL(fileURLWithPath: ledgerPath)),
           let decoded = try? JSONDecoder().decode(TrafficLedger.self, from: data) {
            self.ledger = decoded
            self.ledger.settings.billingResetDay = max(1, min(28, decoded.settings.billingResetDay))
        } else {
            self.ledger = TrafficLedger()
            saveLocked(force: true)
        }
    }

    // MARK: - Kernel Counter Reader

    private func readInterfaceCounters(name: String) -> (rx: UInt64, tx: UInt64, hasIPv4: Bool)? {
        var ifaddrPtr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddrPtr) == 0, let first = ifaddrPtr else {
            return nil
        }
        defer { freeifaddrs(ifaddrPtr) }

        var foundLink = false
        var rx: UInt64 = 0
        var tx: UInt64 = 0
        var hasIPv4 = false

        var cursor: UnsafeMutablePointer<ifaddrs>? = first
        while let current = cursor {
            let ifa = current.pointee
            let curName = String(cString: ifa.ifa_name)
            if curName == name, let addr = ifa.ifa_addr {
                let family = Int32(addr.pointee.sa_family)
                if family == AF_LINK, let dataPtr = ifa.ifa_data {
                    let netData = dataPtr.assumingMemoryBound(to: if_data.self).pointee
                    rx = UInt64(netData.ifi_ibytes)
                    tx = UInt64(netData.ifi_obytes)
                    foundLink = true
                } else if family == AF_INET {
                    hasIPv4 = true
                }
            }
            cursor = ifa.ifa_next
        }

        if !foundLink {
            return nil
        }
        return (rx, tx, hasIPv4)
    }

    private func computeDelta(current: UInt64, previous: UInt64) -> UInt64 {
        if current >= previous {
            return current - previous
        }
        let halfWrap = UInt64(UInt32.max / 2)
        if previous - current > halfWrap {
            // 32-bit counter wrap-around
            return (UInt64(UInt32.max) + 1 - previous) + current
        }
        // Interface counter reset after USB replug
        return current
    }

    // MARK: - Public API

    var currentSettings: TrafficSettings {
        lock.lock()
        defer { lock.unlock() }
        return ledger.settings
    }

    func updateSettings(_ newSettings: TrafficSettings) {
        lock.lock()
        var s = newSettings
        s.billingResetDay = max(1, min(28, s.billingResetDay))
        s.dailyLimitMB = max(0, s.dailyLimitMB)
        s.monthlyLimitMB = max(0, s.monthlyLimitMB)
        s.spikeThresholdMBps = max(0.2, s.spikeThresholdMBps)
        ledger.settings = s
        dirty = true
        saveLocked(force: true)
        lock.unlock()
    }

    func resetToday() {
        lock.lock()
        let key = dayFormatter.string(from: Date())
        ledger.daily[key] = DailyTrafficRecord(date: key, rxBytes: 0, txBytes: 0)
        sessionRx = 0
        sessionTx = 0
        firedDaily80Key = nil
        firedDaily100Key = nil
        dirty = true
        saveLocked(force: true)
        lock.unlock()
    }

    func resetAll() {
        lock.lock()
        ledger.daily = [:]
        sessionRx = 0
        sessionTx = 0
        firedDaily80Key = nil
        firedDaily100Key = nil
        firedMonthly80Key = nil
        firedMonthly100Key = nil
        dirty = true
        saveLocked(force: true)
        lock.unlock()
    }

    func saveNow() {
        lock.lock()
        saveLocked(force: true)
        lock.unlock()
    }

    func currentSnapshot() -> TrafficSnapshot {
        lock.lock()
        defer { lock.unlock() }
        let now = Date()
        return buildSnapshotLocked(now: now, ifaceActive: lastSampleTime != nil, isSpike: isSpikeLocked())
    }

    @discardableResult
    func sample() -> (snapshot: TrafficSnapshot, alert: TrafficAlertEvent?) {
        lock.lock()
        defer { lock.unlock() }

        let now = Date()
        let todayKey = dayFormatter.string(from: now)
        var alert: TrafficAlertEvent? = nil

        if let counters = readInterfaceCounters(name: ifaceName), counters.hasIPv4 {
            if let prevRx = lastRx, let prevTx = lastTx, let prevTime = lastSampleTime {
                let dRx = computeDelta(current: counters.rx, previous: prevRx)
                let dTx = computeDelta(current: counters.tx, previous: prevTx)
                let dt = max(now.timeIntervalSince(prevTime), 0.1)

                rxSpeed = Double(dRx) / dt
                txSpeed = Double(dTx) / dt

                if dRx > 0 || dTx > 0 {
                    sessionRx += dRx
                    sessionTx += dTx
                    var rec = ledger.daily[todayKey] ?? DailyTrafficRecord(date: todayKey, rxBytes: 0, txBytes: 0)
                    rec.rxBytes += dRx
                    rec.txBytes += dTx
                    ledger.daily[todayKey] = rec
                    dirty = true
                }

                let totalBps = rxSpeed + txSpeed
                speedWindow.append(totalBps)
                if speedWindow.count > 5 {
                    speedWindow.removeFirst(speedWindow.count - 5)
                }
            } else {
                // First baseline sample: do not count pre-existing kernel bytes
                rxSpeed = 0
                txSpeed = 0
                speedWindow.removeAll()
            }

            lastRx = counters.rx
            lastTx = counters.tx
            lastSampleTime = now
            lastIP = "active"
        } else {
            lastRx = nil
            lastTx = nil
            lastSampleTime = nil
            lastIP = nil
            rxSpeed = 0
            txSpeed = 0
            speedWindow.removeAll()
        }

        if dirty && now.timeIntervalSince(lastSaveTime) >= 10.0 {
            saveLocked(force: false)
        }

        let isSpike = isSpikeLocked()
        let snap = buildSnapshotLocked(now: now, ifaceActive: lastIP != nil, isSpike: isSpike)

        // Alert checks (deduplicated)
        let dailyLimitBytes = UInt64(ledger.settings.dailyLimitMB * 1_048_576.0)
        let monthlyLimitBytes = UInt64(ledger.settings.monthlyLimitMB * 1_048_576.0)
        let cycleKey = cycleStartDateStringLocked(now: now)

        if dailyLimitBytes > 0 {
            if snap.todayTotal >= dailyLimitBytes && firedDaily100Key != todayKey {
                firedDaily100Key = todayKey
                firedDaily80Key = todayKey
                alert = .daily100(usedBytes: snap.todayTotal, limitBytes: dailyLimitBytes)
            } else if Double(snap.todayTotal) >= Double(dailyLimitBytes) * 0.8 && firedDaily80Key != todayKey {
                firedDaily80Key = todayKey
                alert = .daily80(usedBytes: snap.todayTotal, limitBytes: dailyLimitBytes)
            }
        }

        if alert == nil && monthlyLimitBytes > 0 {
            if snap.cycleTotal >= monthlyLimitBytes && firedMonthly100Key != cycleKey {
                firedMonthly100Key = cycleKey
                firedMonthly80Key = cycleKey
                alert = .monthly100(usedBytes: snap.cycleTotal, limitBytes: monthlyLimitBytes)
            } else if Double(snap.cycleTotal) >= Double(monthlyLimitBytes) * 0.8 && firedMonthly80Key != cycleKey {
                firedMonthly80Key = cycleKey
                alert = .monthly80(usedBytes: snap.cycleTotal, limitBytes: monthlyLimitBytes)
            }
        }

        if alert == nil && isSpike && now.timeIntervalSince(lastSpikeAlertTime) >= 180.0 {
            lastSpikeAlertTime = now
            let avgMbps = (speedWindow.reduce(0, +) / Double(max(speedWindow.count, 1))) / 1_048_576.0
            alert = .spike(mbps: avgMbps)
        }

        return (snap, alert)
    }

    // MARK: - Helpers

    private func isSpikeLocked() -> Bool {
        guard ledger.settings.spikeAlertEnabled, speedWindow.count >= 5 else {
            return false
        }
        let threshold = ledger.settings.spikeThresholdMBps * 1_048_576.0
        return speedWindow.allSatisfy { $0 >= threshold }
    }

    private func cycleStartDateLocked(now: Date) -> Date {
        let cal = Calendar.current
        let comps = cal.dateComponents([.year, .month, .day], from: now)
        let year = comps.year ?? 2026
        let month = comps.month ?? 1
        let day = comps.day ?? 1
        let resetDay = max(1, min(28, ledger.settings.billingResetDay))

        var startComps = DateComponents()
        startComps.day = resetDay
        if day >= resetDay {
            startComps.year = year
            startComps.month = month
        } else if month == 1 {
            startComps.year = year - 1
            startComps.month = 12
        } else {
            startComps.year = year
            startComps.month = month - 1
        }
        return cal.date(from: startComps) ?? now
    }

    private func cycleStartDateStringLocked(now: Date) -> String {
        dayFormatter.string(from: cycleStartDateLocked(now: now))
    }

    private func buildSnapshotLocked(now: Date, ifaceActive: Bool, isSpike: Bool) -> TrafficSnapshot {
        let todayKey = dayFormatter.string(from: now)
        let todayRec = ledger.daily[todayKey] ?? DailyTrafficRecord(date: todayKey, rxBytes: 0, txBytes: 0)

        let cycleStartDate = cycleStartDateLocked(now: now)
        let cycleStartKey = dayFormatter.string(from: cycleStartDate)
        let cycleStartLabel = shortDayFormatter.string(from: cycleStartDate)

        var cycleRx: UInt64 = 0
        var cycleTx: UInt64 = 0
        for (k, rec) in ledger.daily where k >= cycleStartKey && k <= todayKey {
            cycleRx += rec.rxBytes
            cycleTx += rec.txBytes
        }

        let cal = Calendar.current
        var bars: [DayBarPoint] = []
        for offset in stride(from: 6, through: 0, by: -1) {
            let d = cal.date(byAdding: .day, value: -offset, to: now) ?? now
            let k = dayFormatter.string(from: d)
            let label = shortDayFormatter.string(from: d)
            let total = ledger.daily[k]?.totalBytes ?? 0
            bars.append(DayBarPoint(id: k, label: offset == 0 ? "今日" : label, totalBytes: total, isToday: offset == 0))
        }

        let dailyLimitBytes = ledger.settings.dailyLimitMB * 1_048_576.0
        let monthlyLimitBytes = ledger.settings.monthlyLimitMB * 1_048_576.0

        return TrafficSnapshot(
            todayRx: todayRec.rxBytes,
            todayTx: todayRec.txBytes,
            todayTotal: todayRec.totalBytes,
            cycleRx: cycleRx,
            cycleTx: cycleTx,
            cycleTotal: cycleRx + cycleTx,
            cycleStartLabel: cycleStartLabel,
            sessionRx: sessionRx,
            sessionTx: sessionTx,
            sessionTotal: sessionRx + sessionTx,
            rxBytesPerSec: rxSpeed,
            txBytesPerSec: txSpeed,
            last7Days: bars,
            dailyRatio: dailyLimitBytes > 0 ? Double(todayRec.totalBytes) / dailyLimitBytes : nil,
            monthlyRatio: monthlyLimitBytes > 0 ? Double(cycleRx + cycleTx) / monthlyLimitBytes : nil,
            isSpikeActive: isSpike,
            ifaceActive: ifaceActive
        )
    }

    private func saveLocked(force: Bool) {
        if !force && !dirty { return }
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        guard let data = try? encoder.encode(ledger) else { return }
        do {
            try data.write(to: URL(fileURLWithPath: ledgerPath), options: .atomic)
            dirty = false
            lastSaveTime = Date()
        } catch {
            // Keep dirty flag so we retry on next cycle
        }
    }

    // MARK: - Formatters

    static func formatBytes(_ bytes: UInt64) -> String {
        let b = Double(bytes)
        if b < 1024 { return "\(bytes) B" }
        if b < 1_048_576 { return String(format: "%.1f KB", b / 1024.0) }
        if b < 1_073_741_824 { return String(format: "%.1f MB", b / 1_048_576.0) }
        return String(format: "%.2f GB", b / 1_073_741_824.0)
    }

    static func formatCompactBytes(_ bytes: UInt64) -> String {
        let b = Double(bytes)
        if b < 1_048_576 { return String(format: "%.0fKB", b / 1024.0) }
        if b < 1_073_741_824 {
            let mb = b / 1_048_576.0
            return mb >= 100 ? String(format: "%.0fMB", mb) : String(format: "%.1fMB", mb)
        }
        return String(format: "%.2fGB", b / 1_073_741_824.0)
    }

    static func formatSpeed(_ bytesPerSec: Double) -> String {
        if bytesPerSec < 1024 { return "0 KB/s" }
        if bytesPerSec < 1_048_576 { return String(format: "%.0f KB/s", bytesPerSec / 1024.0) }
        return String(format: "%.2f MB/s", bytesPerSec / 1_048_576.0)
    }
}
