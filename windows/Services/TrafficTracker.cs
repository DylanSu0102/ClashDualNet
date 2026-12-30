using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ClashNetSwitcher.Models;

namespace ClashNetSwitcher.Services
{
    public sealed class TrafficTracker
    {
        public static readonly TrafficTracker Shared = new TrafficTracker();

        public string LedgerPath { get; }

        private readonly object _lock = new object();
        private TrafficLedger _ledger;
        private bool _dirty;
        private DateTime _lastSaveTime = DateTime.MinValue;

        private string? _lastAdapterId;
        private ulong? _lastRx;
        private ulong? _lastTx;
        private DateTime? _lastSampleTime;

        private ulong _sessionRx;
        private ulong _sessionTx;
        private double _rxSpeed;
        private double _txSpeed;

        private readonly List<double> _speedWindow = new List<double>();
        private DateTime _lastSpikeAlertTime = DateTime.MinValue;
        private string? _firedDaily80Key;
        private string? _firedDaily100Key;
        private string? _firedMonthly80Key;
        private string? _firedMonthly100Key;

        private TrafficTracker()
        {
            LedgerPath = Path.Combine(AppLogger.DataDir, "traffic-ledger.json");
            try
            {
                if (File.Exists(LedgerPath))
                {
                    var json = File.ReadAllText(LedgerPath);
                    var decoded = JsonSerializer.Deserialize<TrafficLedger>(json);
                    if (decoded != null)
                    {
                        decoded.Settings ??= new TrafficSettings();
                        decoded.Settings.BillingResetDay = Math.Clamp(decoded.Settings.BillingResetDay, 1, 28);
                        decoded.Daily ??= new Dictionary<string, DailyTrafficRecord>();
                        _ledger = decoded;
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("Failed to read traffic ledger", ex);
            }

            _ledger = new TrafficLedger();
            SaveLocked(force: true);
        }

        public TrafficSettings CurrentSettings
        {
            get
            {
                lock (_lock)
                {
                    var s = _ledger.Settings;
                    return new TrafficSettings
                    {
                        DailyLimitMB = s.DailyLimitMB,
                        MonthlyLimitMB = s.MonthlyLimitMB,
                        BillingResetDay = s.BillingResetDay,
                        AutoStopOnQuota = s.AutoStopOnQuota,
                        AutoProtectOnDisconnect = s.AutoProtectOnDisconnect,
                        WhitelistDirectFallback = s.WhitelistDirectFallback,
                        SpikeAlertEnabled = s.SpikeAlertEnabled,
                        SpikeThresholdMBps = s.SpikeThresholdMBps,
                        SelectedAdapterName = s.SelectedAdapterName,
                        IntranetTestHost = s.IntranetTestHost,
                        ShowUsageInTray = s.ShowUsageInTray,
                        ClashExePath = s.ClashExePath ?? "",
                        SkippedUpdateVersion = s.SkippedUpdateVersion ?? "",
                        LastUpdateCheckDate = s.LastUpdateCheckDate ?? "",
                        LastUpdateCheckTimestamp = s.LastUpdateCheckTimestamp
                    };
                }
            }
        }

        public void UpdateSettings(TrafficSettings newSettings)
        {
            lock (_lock)
            {
                newSettings.BillingResetDay = Math.Clamp(newSettings.BillingResetDay, 1, 28);
                newSettings.DailyLimitMB = Math.Max(0, newSettings.DailyLimitMB);
                newSettings.MonthlyLimitMB = Math.Max(0, newSettings.MonthlyLimitMB);
                newSettings.SpikeThresholdMBps = Math.Max(0.2, newSettings.SpikeThresholdMBps);
                newSettings.SelectedAdapterName ??= "";
                newSettings.IntranetTestHost ??= "";
                newSettings.ClashExePath ??= "";
                newSettings.SkippedUpdateVersion ??= "";
                newSettings.LastUpdateCheckDate ??= "";

                if (!string.Equals(_ledger.Settings.SelectedAdapterName, newSettings.SelectedAdapterName, StringComparison.OrdinalIgnoreCase))
                {
                    // Reset baseline when switching tracked adapter so old bytes don't create a fake spike
                    _lastAdapterId = null;
                    _lastRx = null;
                    _lastTx = null;
                    _lastSampleTime = null;
                    _rxSpeed = 0;
                    _txSpeed = 0;
                    _speedWindow.Clear();
                }

                _ledger.Settings = newSettings;
                _dirty = true;
                SaveLocked(force: true);
            }
        }

        public void ResetToday()
        {
            lock (_lock)
            {
                var key = DateTime.Now.ToString("yyyy-MM-dd");
                _ledger.Daily[key] = new DailyTrafficRecord { Date = key, RxBytes = 0, TxBytes = 0 };
                _sessionRx = 0;
                _sessionTx = 0;
                _firedDaily80Key = null;
                _firedDaily100Key = null;
                _dirty = true;
                SaveLocked(force: true);
            }
        }

        public void ResetAll()
        {
            lock (_lock)
            {
                _ledger.Daily.Clear();
                _sessionRx = 0;
                _sessionTx = 0;
                _firedDaily80Key = null;
                _firedDaily100Key = null;
                _firedMonthly80Key = null;
                _firedMonthly100Key = null;
                _dirty = true;
                SaveLocked(force: true);
            }
        }

        public void SaveNow()
        {
            lock (_lock)
            {
                SaveLocked(force: true);
            }
        }

        public TrafficSnapshot CurrentSnapshot()
        {
            lock (_lock)
            {
                return BuildSnapshotLocked(DateTime.Now, _lastSampleTime != null, IsSpikeLocked());
            }
        }

        public (TrafficSnapshot Snapshot, TrafficAlertEvent? Alert) Sample(AdapterInfo? adapter)
        {
            lock (_lock)
            {
                var now = DateTime.Now;
                var todayKey = now.ToString("yyyy-MM-dd");
                TrafficAlertEvent? alert = null;

                if (adapter != null && adapter.IsUp && !string.IsNullOrEmpty(adapter.IPv4))
                {
                    if (_lastAdapterId == adapter.Id && _lastRx.HasValue && _lastTx.HasValue && _lastSampleTime.HasValue)
                    {
                        ulong dRx = adapter.RxBytes >= _lastRx.Value ? adapter.RxBytes - _lastRx.Value : adapter.RxBytes;
                        ulong dTx = adapter.TxBytes >= _lastTx.Value ? adapter.TxBytes - _lastTx.Value : adapter.TxBytes;
                        double dt = Math.Max((now - _lastSampleTime.Value).TotalSeconds, 0.1);

                        _rxSpeed = dRx / dt;
                        _txSpeed = dTx / dt;

                        if (dRx > 0 || dTx > 0)
                        {
                            _sessionRx += dRx;
                            _sessionTx += dTx;
                            if (!_ledger.Daily.TryGetValue(todayKey, out var rec))
                            {
                                rec = new DailyTrafficRecord { Date = todayKey };
                                _ledger.Daily[todayKey] = rec;
                            }
                            rec.RxBytes += dRx;
                            rec.TxBytes += dTx;
                            _dirty = true;
                        }

                        _speedWindow.Add(_rxSpeed + _txSpeed);
                        if (_speedWindow.Count > 5)
                        {
                            _speedWindow.RemoveRange(0, _speedWindow.Count - 5);
                        }
                    }
                    else
                    {
                        _rxSpeed = 0;
                        _txSpeed = 0;
                        _speedWindow.Clear();
                    }

                    _lastAdapterId = adapter.Id;
                    _lastRx = adapter.RxBytes;
                    _lastTx = adapter.TxBytes;
                    _lastSampleTime = now;
                }
                else
                {
                    _lastAdapterId = null;
                    _lastRx = null;
                    _lastTx = null;
                    _lastSampleTime = null;
                    _rxSpeed = 0;
                    _txSpeed = 0;
                    _speedWindow.Clear();
                }

                if (_dirty && (now - _lastSaveTime).TotalSeconds >= 10.0)
                {
                    SaveLocked(force: false);
                }

                var isSpike = IsSpikeLocked();
                var snap = BuildSnapshotLocked(now, _lastSampleTime != null, isSpike);

                ulong dailyLimitBytes = (ulong)(_ledger.Settings.DailyLimitMB * 1_048_576.0);
                ulong monthlyLimitBytes = (ulong)(_ledger.Settings.MonthlyLimitMB * 1_048_576.0);
                string cycleKey = CycleStartDateLocked(now).ToString("yyyy-MM-dd");

                if (dailyLimitBytes > 0)
                {
                    if (snap.TodayTotal >= dailyLimitBytes && _firedDaily100Key != todayKey)
                    {
                        _firedDaily100Key = todayKey;
                        _firedDaily80Key = todayKey;
                        alert = new TrafficAlertEvent { Kind = TrafficAlertKind.Daily100, UsedBytes = snap.TodayTotal, LimitBytes = dailyLimitBytes };
                    }
                    else if (snap.TodayTotal >= dailyLimitBytes * 0.8 && _firedDaily80Key != todayKey)
                    {
                        _firedDaily80Key = todayKey;
                        alert = new TrafficAlertEvent { Kind = TrafficAlertKind.Daily80, UsedBytes = snap.TodayTotal, LimitBytes = dailyLimitBytes };
                    }
                }

                if (alert == null && monthlyLimitBytes > 0)
                {
                    if (snap.CycleTotal >= monthlyLimitBytes && _firedMonthly100Key != cycleKey)
                    {
                        _firedMonthly100Key = cycleKey;
                        _firedMonthly80Key = cycleKey;
                        alert = new TrafficAlertEvent { Kind = TrafficAlertKind.Monthly100, UsedBytes = snap.CycleTotal, LimitBytes = monthlyLimitBytes };
                    }
                    else if (snap.CycleTotal >= monthlyLimitBytes * 0.8 && _firedMonthly80Key != cycleKey)
                    {
                        _firedMonthly80Key = cycleKey;
                        alert = new TrafficAlertEvent { Kind = TrafficAlertKind.Monthly80, UsedBytes = snap.CycleTotal, LimitBytes = monthlyLimitBytes };
                    }
                }

                if (alert == null && isSpike && (now - _lastSpikeAlertTime).TotalSeconds >= 180.0)
                {
                    _lastSpikeAlertTime = now;
                    double avgMbps = (_speedWindow.Average()) / 1_048_576.0;
                    alert = new TrafficAlertEvent { Kind = TrafficAlertKind.Spike, SpeedMBps = avgMbps };
                }

                return (snap, alert);
            }
        }

        private bool IsSpikeLocked()
        {
            if (!_ledger.Settings.SpikeAlertEnabled || _speedWindow.Count < 5) return false;
            double threshold = _ledger.Settings.SpikeThresholdMBps * 1_048_576.0;
            return _speedWindow.All(v => v >= threshold);
        }

        private DateTime CycleStartDateLocked(DateTime now)
        {
            int resetDay = Math.Clamp(_ledger.Settings.BillingResetDay, 1, 28);
            if (now.Day >= resetDay)
            {
                return new DateTime(now.Year, now.Month, resetDay);
            }
            var prev = now.AddMonths(-1);
            return new DateTime(prev.Year, prev.Month, resetDay);
        }

        private TrafficSnapshot BuildSnapshotLocked(DateTime now, bool ifaceActive, bool isSpike)
        {
            string todayKey = now.ToString("yyyy-MM-dd");
            _ledger.Daily.TryGetValue(todayKey, out var todayRec);
            todayRec ??= new DailyTrafficRecord { Date = todayKey };

            var cycleStart = CycleStartDateLocked(now);
            string cycleStartKey = cycleStart.ToString("yyyy-MM-dd");

            ulong cycleRx = 0;
            ulong cycleTx = 0;
            foreach (var kv in _ledger.Daily)
            {
                if (string.CompareOrdinal(kv.Key, cycleStartKey) >= 0 && string.CompareOrdinal(kv.Key, todayKey) <= 0)
                {
                    cycleRx += kv.Value.RxBytes;
                    cycleTx += kv.Value.TxBytes;
                }
            }

            var bars = new List<DayBarPoint>();
            for (int offset = 6; offset >= 0; offset--)
            {
                var d = now.AddDays(-offset);
                var k = d.ToString("yyyy-MM-dd");
                _ledger.Daily.TryGetValue(k, out var r);
                bars.Add(new DayBarPoint
                {
                    Id = k,
                    Label = offset == 0 ? "今日" : d.ToString("MM/dd"),
                    TotalBytes = r?.TotalBytes ?? 0,
                    IsToday = offset == 0
                });
            }

            double dailyLimitBytes = _ledger.Settings.DailyLimitMB * 1_048_576.0;
            double monthlyLimitBytes = _ledger.Settings.MonthlyLimitMB * 1_048_576.0;

            return new TrafficSnapshot
            {
                TodayRx = todayRec.RxBytes,
                TodayTx = todayRec.TxBytes,
                TodayTotal = todayRec.TotalBytes,
                CycleRx = cycleRx,
                CycleTx = cycleTx,
                CycleTotal = cycleRx + cycleTx,
                CycleStartLabel = cycleStart.ToString("MM/dd"),
                SessionRx = _sessionRx,
                SessionTx = _sessionTx,
                SessionTotal = _sessionRx + _sessionTx,
                RxBytesPerSec = _rxSpeed,
                TxBytesPerSec = _txSpeed,
                Last7Days = bars,
                DailyRatio = dailyLimitBytes > 0 ? todayRec.TotalBytes / dailyLimitBytes : null,
                MonthlyRatio = monthlyLimitBytes > 0 ? (cycleRx + cycleTx) / monthlyLimitBytes : null,
                IsSpikeActive = isSpike,
                IfaceActive = ifaceActive
            };
        }

        private void SaveLocked(bool force)
        {
            if (!force && !_dirty) return;
            try
            {
                var json = JsonSerializer.Serialize(_ledger, new JsonSerializerOptions { WriteIndented = true });
                var tmp = LedgerPath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, LedgerPath, overwrite: true);
                _dirty = false;
                _lastSaveTime = DateTime.Now;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Failed to save traffic ledger", ex);
            }
        }

        public static string FormatBytes(ulong bytes)
        {
            double b = bytes;
            if (b < 1024) return $"{bytes} B";
            if (b < 1_048_576) return $"{b / 1024.0:F1} KB";
            if (b < 1_073_741_824) return $"{b / 1_048_576.0:F1} MB";
            return $"{b / 1_073_741_824.0:F2} GB";
        }

        public static string FormatCompactBytes(ulong bytes)
        {
            double b = bytes;
            if (b < 1_048_576) return $"{b / 1024.0:F0}KB";
            if (b < 1_073_741_824)
            {
                double mb = b / 1_048_576.0;
                return mb >= 100 ? $"{mb:F0}MB" : $"{mb:F1}MB";
            }
            return $"{b / 1_073_741_824.0:F2}GB";
        }

        public static string FormatSpeed(double bytesPerSec)
        {
            if (bytesPerSec < 1024) return "0 KB/s";
            if (bytesPerSec < 1_048_576) return $"{bytesPerSec / 1024.0:F0} KB/s";
            return $"{bytesPerSec / 1_048_576.0:F2} MB/s";
        }
    }
}
