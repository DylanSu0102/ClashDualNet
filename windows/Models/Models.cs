using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace ClashNetSwitcher.Models
{
    public enum NetworkMode
    {
        Secondary,
        Default
    }

    public enum AppTab
    {
        Overview,
        Traffic,
        Settings
    }

    public enum AdapterKind
    {
        UsbWifi,
        Wifi,
        AndroidRndis,
        IphoneUsb,
        Ethernet,
        Other
    }

    public sealed class AdapterInfo
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public AdapterKind Kind { get; set; } = AdapterKind.Other;
        public bool IsUp { get; set; }
        public string? IPv4 { get; set; }
        public string? SubnetMask { get; set; }
        public string? SubnetCidr { get; set; }
        public string? Gateway { get; set; }
        public List<string> DnsServers { get; set; } = new List<string>();
        public string? Ssid { get; set; }
        public int? SignalPercent { get; set; }
        public int? Metric { get; set; }
        public ulong RxBytes { get; set; }
        public ulong TxBytes { get; set; }

        public string KindBadge
        {
            get
            {
                switch (Kind)
                {
                    case AdapterKind.UsbWifi: return "USB Wi-Fi";
                    case AdapterKind.Wifi: return "Wi-Fi";
                    case AdapterKind.AndroidRndis: return "Android USB";
                    case AdapterKind.IphoneUsb: return "iPhone USB";
                    case AdapterKind.Ethernet: return "有线网卡";
                    default: return "其他网卡";
                }
            }
        }

        public string DisplayLabel
        {
            get
            {
                var parts = new List<string> { Name, $"[{KindBadge}]" };
                if (!string.IsNullOrEmpty(Ssid))
                {
                    parts.Add($"SSID:{Ssid}");
                }
                if (!string.IsNullOrEmpty(IPv4))
                {
                    parts.Add(IPv4);
                }
                else
                {
                    parts.Add(IsUp ? "无IP" : "未连接");
                }
                return string.Join(" · ", parts);
            }
        }
    }

    public sealed class LiveStatus
    {
        public NetworkMode Mode { get; set; } = NetworkMode.Secondary;
        public string ModeFileValue { get; set; } = "secondary";
        public bool ScriptsInSync { get; set; } = true;
        public AdapterInfo? SelectedAdapter { get; set; }
        public AdapterInfo? PrimaryAdapter { get; set; }
        public List<AdapterInfo> AllAdapters { get; set; } = new List<AdapterInfo>();
        public bool HasSubnetConflict { get; set; }
        public string? ConflictDetail { get; set; }
        public bool ClashRunning { get; set; }
        public bool MihomoApiConnected { get; set; }
        public string? MihomoApiDetail { get; set; }
        public bool? TunEnabled { get; set; }
        public string? CurrentNode { get; set; }
        public bool ClashDirFound { get; set; }
        public bool IsAdmin { get; set; }
        public DateTime LastUpdated { get; set; } = DateTime.Now;
    }

    public sealed class TrafficSettings
    {
        [JsonPropertyName("dailyLimitMB")]
        public double DailyLimitMB { get; set; } = 1024;

        [JsonPropertyName("monthlyLimitMB")]
        public double MonthlyLimitMB { get; set; } = 10240;

        [JsonPropertyName("billingResetDay")]
        public int BillingResetDay { get; set; } = 1;

        [JsonPropertyName("autoStopOnQuota")]
        public bool AutoStopOnQuota { get; set; } = false;

        [JsonPropertyName("autoProtectOnDisconnect")]
        public bool AutoProtectOnDisconnect { get; set; } = true;

        [JsonPropertyName("whitelistDirectFallback")]
        public bool WhitelistDirectFallback { get; set; } = true;

        [JsonPropertyName("spikeAlertEnabled")]
        public bool SpikeAlertEnabled { get; set; } = true;

        [JsonPropertyName("spikeThresholdMBps")]
        public double SpikeThresholdMBps { get; set; } = 2.0;

        [JsonPropertyName("selectedAdapterName")]
        public string SelectedAdapterName { get; set; } = "";

        [JsonPropertyName("intranetTestHost")]
        public string IntranetTestHost { get; set; } = "";

        [JsonPropertyName("showUsageInTray")]
        public bool ShowUsageInTray { get; set; } = true;

        [JsonPropertyName("clashExePath")]
        public string ClashExePath { get; set; } = "";

        [JsonPropertyName("skippedUpdateVersion")]
        public string SkippedUpdateVersion { get; set; } = "";

        [JsonPropertyName("lastUpdateCheckDate")]
        public string LastUpdateCheckDate { get; set; } = "";

        [JsonPropertyName("lastUpdateCheckTimestamp")]
        public double LastUpdateCheckTimestamp { get; set; } = 0;
    }

    public sealed class DailyTrafficRecord
    {
        [JsonPropertyName("date")]
        public string Date { get; set; } = "";

        [JsonPropertyName("rxBytes")]
        public ulong RxBytes { get; set; }

        [JsonPropertyName("txBytes")]
        public ulong TxBytes { get; set; }

        [JsonIgnore]
        public ulong TotalBytes => RxBytes + TxBytes;
    }

    public sealed class TrafficLedger
    {
        [JsonPropertyName("daily")]
        public Dictionary<string, DailyTrafficRecord> Daily { get; set; } = new Dictionary<string, DailyTrafficRecord>();

        [JsonPropertyName("settings")]
        public TrafficSettings Settings { get; set; } = new TrafficSettings();
    }

    public sealed class DayBarPoint
    {
        public string Id { get; set; } = "";
        public string Label { get; set; } = "";
        public ulong TotalBytes { get; set; }
        public bool IsToday { get; set; }
    }

    public sealed class TrafficSnapshot
    {
        public ulong TodayRx { get; set; }
        public ulong TodayTx { get; set; }
        public ulong TodayTotal { get; set; }
        public ulong CycleRx { get; set; }
        public ulong CycleTx { get; set; }
        public ulong CycleTotal { get; set; }
        public string CycleStartLabel { get; set; } = "--/--";
        public ulong SessionRx { get; set; }
        public ulong SessionTx { get; set; }
        public ulong SessionTotal { get; set; }
        public double RxBytesPerSec { get; set; }
        public double TxBytesPerSec { get; set; }
        public List<DayBarPoint> Last7Days { get; set; } = new List<DayBarPoint>();
        public double? DailyRatio { get; set; }
        public double? MonthlyRatio { get; set; }
        public bool IsSpikeActive { get; set; }
        public bool IfaceActive { get; set; }
    }

    public enum TrafficAlertKind
    {
        Daily80,
        Daily100,
        Monthly80,
        Monthly100,
        Spike
    }

    public sealed class TrafficAlertEvent
    {
        public TrafficAlertKind Kind { get; set; }
        public ulong UsedBytes { get; set; }
        public ulong LimitBytes { get; set; }
        public double SpeedMBps { get; set; }
    }

    public sealed class TopConsumer
    {
        public string Id { get; set; } = "";
        public string Host { get; set; } = "";
        public string Process { get; set; } = "";
        public string Chain { get; set; } = "";
        public ulong Download { get; set; }
        public ulong Upload { get; set; }
        public List<string> ConnectionIds { get; set; } = new List<string>();
        public DateTime LastSeen { get; set; } = DateTime.Now;
        public bool IsActive => ConnectionIds.Count > 0;
        public ulong Total => Download + Upload;
    }

    public sealed class TestItem
    {
        public string Name { get; set; } = "";
        public bool Ok { get; set; }
        public string Detail { get; set; } = "";
    }

    public sealed class ApplyResult
    {
        public bool Success { get; set; }
        public bool IsWarning { get; set; }
        public string Message { get; set; } = "";
    }
}
