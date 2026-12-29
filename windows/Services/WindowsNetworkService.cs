using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using ClashNetSwitcher.Models;
using Microsoft.Win32;

namespace ClashNetSwitcher.Services
{
    public sealed class WindowsNetworkService
    {
        public static readonly WindowsNetworkService Shared = new WindowsNetworkService();

        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "ClashNetSwitcher";

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetBestInterface(uint dwDestAddr, out uint pdwBestIfIndex);

        public bool IsAdministrator()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        public bool IsAutoLaunchEnabled()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
                return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
            }
            catch
            {
                return false;
            }
        }

        public void SetAutoLaunch(bool enabled)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, true);
            if (!enabled)
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
                return;
            }
            var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                key.SetValue(RunValueName, $"\"{exePath}\" --tray-only");
            }
        }

        public List<AdapterInfo> GetAllAdapters()
        {
            var wlanInfo = QueryWlanInterfaces();
            var metrics = QueryInterfaceMetrics();
            var result = new List<AdapterInfo>();

            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ShouldSkipAdapter(ni)) continue;

                var info = new AdapterInfo
                {
                    Id = ni.Id,
                    Name = ni.Name,
                    Description = ni.Description ?? "",
                    IsUp = ni.OperationalStatus == OperationalStatus.Up
                };

                try
                {
                    var ipProps = ni.GetIPProperties();
                    var v4 = ipProps.UnicastAddresses
                        .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address));
                    if (v4 != null)
                    {
                        var ipStr = v4.Address.ToString();
                        if (!ipStr.StartsWith("169.254."))
                        {
                            info.IPv4 = ipStr;
                            info.SubnetMask = v4.IPv4Mask?.ToString();
                            info.SubnetCidr = ComputeSubnetCidr(v4.Address, v4.IPv4Mask);
                        }
                    }

                    var gw = ipProps.GatewayAddresses
                        .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                    if (gw != null)
                    {
                        info.Gateway = gw.Address.ToString();
                    }

                    foreach (var dns in ipProps.DnsAddresses)
                    {
                        if (dns.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(dns))
                        {
                            info.DnsServers.Add(dns.ToString());
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn($"Error reading IP props for {ni.Name}: {ex.Message}");
                }

                try
                {
                    var stats = ni.GetIPStatistics();
                    info.RxBytes = (ulong)Math.Max(0, stats.BytesReceived);
                    info.TxBytes = (ulong)Math.Max(0, stats.BytesSent);
                }
                catch
                {
                    // Ignore stats errors on virtual/disconnected adapters
                }

                if (wlanInfo.TryGetValue(ni.Name, out var wl))
                {
                    info.Ssid = wl.Ssid;
                    info.SignalPercent = wl.Signal;
                }

                if (metrics.TryGetValue(ni.Name, out var metric))
                {
                    info.Metric = metric;
                }

                info.Kind = ClassifyAdapter(ni, info);
                result.Add(info);
            }

            // Order: UsbWifi / AndroidRndis / IphoneUsb first, then connected adapters
            return result
                .OrderByDescending(a => IsPreferredSecondary(a.Kind))
                .ThenByDescending(a => a.IsUp && !string.IsNullOrEmpty(a.IPv4))
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool IsPreferredSecondary(AdapterKind kind)
        {
            return kind == AdapterKind.UsbWifi || kind == AdapterKind.AndroidRndis || kind == AdapterKind.IphoneUsb;
        }

        private static bool ShouldSkipAdapter(NetworkInterface ni)
        {
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
            {
                return true;
            }

            var combined = $"{ni.Name} {ni.Description}".ToLowerInvariant();
            string[] ignored =
            {
                "wintun", "mihomo", "clash", "meta tunnel", "tap-windows", "tap-provider",
                "vethernet", "hyper-v", "vmware", "virtualbox", "npcap", "loopback",
                "teredo", "isatap", "6to4", "bluetooth", "miniport", "wi-fi direct", "virtual"
            };
            return ignored.Any(combined.Contains);
        }

        private static AdapterKind ClassifyAdapter(NetworkInterface ni, AdapterInfo info)
        {
            var name = ni.Name.ToLowerInvariant();
            var desc = (ni.Description ?? "").ToLowerInvariant();
            var combined = $"{name} {desc}";

            if (combined.Contains("rndis") || combined.Contains("android") || combined.Contains("remote ndis"))
            {
                return AdapterKind.AndroidRndis;
            }
            if (combined.Contains("apple mobile device") || combined.Contains("iphone"))
            {
                return AdapterKind.IphoneUsb;
            }

            bool isWifi = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                || !string.IsNullOrEmpty(info.Ssid)
                || combined.Contains("wi-fi") || combined.Contains("wlan") || combined.Contains("wireless") || combined.Contains("802.11");

            if (isWifi)
            {
                bool looksUsb = combined.Contains("usb") || combined.Contains("ugreen") || combined.Contains("aic")
                    || combined.Contains("ax900") || combined.Contains("archer") || combined.Contains("tl-wn")
                    || combined.Contains("tp-link") || combined.Contains("mercury") || combined.Contains("tenda")
                    || combined.Contains("comfast") || combined.Contains("realtek 88") || combined.Contains("rtl8")
                    || combined.Contains("mt76") || combined.Contains("mt79") || combined.Contains("mediatek")
                    || Regex.IsMatch(name, @"(wlan|wi-fi)\s*[2-9]");
                return looksUsb ? AdapterKind.UsbWifi : AdapterKind.Wifi;
            }

            if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet || ni.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet)
            {
                return AdapterKind.Ethernet;
            }

            return AdapterKind.Other;
        }

        public AdapterInfo? DetectPrimaryAdapter(List<AdapterInfo> adapters)
        {
            try
            {
                uint dest = BitConverter.ToUInt32(IPAddress.Parse("223.5.5.5").GetAddressBytes(), 0);
                if (GetBestInterface(dest, out uint bestIndex) == 0)
                {
                    foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        try
                        {
                            var idx = ni.GetIPProperties()?.GetIPv4Properties()?.Index;
                            if (idx.HasValue && (uint)idx.Value == bestIndex)
                            {
                                var match = adapters.FirstOrDefault(a => a.Id == ni.Id);
                                if (match != null) return match;
                            }
                        }
                        catch
                        {
                            // Continue
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"GetBestInterface failed: {ex.Message}");
            }

            // Fallback: connected adapter with gateway and lowest metric
            return adapters
                .Where(a => a.IsUp && !string.IsNullOrEmpty(a.IPv4) && !string.IsNullOrEmpty(a.Gateway))
                .OrderBy(a => a.Metric ?? 9999)
                .FirstOrDefault();
        }

        public (bool Conflict, string? Detail) CheckSubnetConflict(AdapterInfo? primary, AdapterInfo? secondary)
        {
            if (primary == null || secondary == null || primary.Id == secondary.Id)
                return (false, null);
            if (string.IsNullOrEmpty(primary.SubnetCidr) || string.IsNullOrEmpty(secondary.SubnetCidr))
                return (false, null);

            if (string.Equals(primary.SubnetCidr, secondary.SubnetCidr, StringComparison.OrdinalIgnoreCase))
            {
                return (true, $"主网卡「{primary.Name}」与副网卡「{secondary.Name}」网段冲突（都是 {primary.SubnetCidr}），可能导致路由混乱，建议修改手机热点网段。");
            }
            return (false, null);
        }

        public ApplyResult SetAdapterMetric(string adapterAlias, int? metric)
        {
            var metricArg = metric.HasValue ? $"metric={metric.Value}" : "metric=automatic";
            var args = $"interface ipv4 set interface name=\"{adapterAlias}\" {metricArg}";
            AppLogger.Info($"Setting metric: netsh {args}");

            try
            {
                var psi = new ProcessStartInfo("netsh", args)
                {
                    UseShellExecute = !IsAdministrator(),
                    CreateNoWindow = IsAdministrator(),
                    WindowStyle = IsAdministrator() ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal
                };
                if (!IsAdministrator())
                {
                    psi.Verb = "runas";
                }

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    return new ApplyResult { Success = false, IsWarning = true, Message = "未能启动 netsh 命令。" };
                }
                proc.WaitForExit(15000);
                if (proc.ExitCode == 0)
                {
                    var label = metric.HasValue ? $"低优先级 (Metric={metric.Value})" : "自动跃点数";
                    return new ApplyResult { Success = true, Message = $"已将网卡「{adapterAlias}」设置为{label}。" };
                }
                return new ApplyResult { Success = false, IsWarning = true, Message = $"修改网卡跃点数失败（退出码 {proc.ExitCode}）。请确认已允许管理员权限。" };
            }
            catch (Exception ex)
            {
                AppLogger.Error("SetAdapterMetric failed", ex);
                return new ApplyResult { Success = false, IsWarning = true, Message = $"修改网卡跃点数失败或已取消授权：{ex.Message}" };
            }
        }

        private static string? ComputeSubnetCidr(IPAddress ip, IPAddress? mask)
        {
            if (mask == null) return null;
            var ipBytes = ip.GetAddressBytes();
            var maskBytes = mask.GetAddressBytes();
            if (ipBytes.Length != 4 || maskBytes.Length != 4) return null;

            var netBytes = new byte[4];
            int prefix = 0;
            for (int i = 0; i < 4; i++)
            {
                netBytes[i] = (byte)(ipBytes[i] & maskBytes[i]);
                byte b = maskBytes[i];
                while (b != 0)
                {
                    prefix += (b & 1);
                    b >>= 1;
                }
            }
            return $"{new IPAddress(netBytes)}/{prefix}";
        }

        private Dictionary<string, (string? Ssid, int? Signal)> QueryWlanInterfaces()
        {
            var map = new Dictionary<string, (string? Ssid, int? Signal)>(StringComparer.OrdinalIgnoreCase);
            var output = RunNetsh("wlan show interfaces");
            if (string.IsNullOrWhiteSpace(output)) return map;

            string? curName = null;
            string? curSsid = null;
            int? curSignal = null;

            void Flush()
            {
                if (!string.IsNullOrEmpty(curName))
                {
                    map[curName] = (curSsid, curSignal);
                }
            }

            foreach (var rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                int sep = line.IndexOf(':');
                if (sep <= 0) continue;

                var key = line.Substring(0, sep).Trim();
                var val = line.Substring(sep + 1).Trim();

                if (key.Equals("Name", StringComparison.OrdinalIgnoreCase) || key == "名称")
                {
                    Flush();
                    curName = val;
                    curSsid = null;
                    curSignal = null;
                }
                else if (key.Equals("SSID", StringComparison.OrdinalIgnoreCase) && !key.Equals("BSSID", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(val)) curSsid = val;
                }
                else if (key.Equals("Signal", StringComparison.OrdinalIgnoreCase) || key == "信号")
                {
                    var digits = new string(val.TakeWhile(char.IsDigit).ToArray());
                    if (int.TryParse(digits, out int pct)) curSignal = pct;
                }
            }
            Flush();
            return map;
        }

        private Dictionary<string, int> QueryInterfaceMetrics()
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var output = RunNetsh("interface ipv4 show interfaces");
            if (string.IsNullOrWhiteSpace(output)) return map;

            foreach (var rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                // Format: Idx  Met  MTU  State  Name
                var m = Regex.Match(line, @"^\d+\s+(\d+)\s+\d+\s+\S+\s+(.+)$");
                if (m.Success && int.TryParse(m.Groups[1].Value, out int met))
                {
                    var name = m.Groups[2].Value.Trim();
                    map[name] = met;
                }
            }
            return map;
        }

        private static string RunNetsh(string args)
        {
            try
            {
                var psi = new ProcessStartInfo("cmd.exe", $"/c \"chcp 65001 >nul && netsh {args}\"")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                using var proc = Process.Start(psi);
                if (proc == null) return "";
                var output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(3000);
                return output;
            }
            catch
            {
                return "";
            }
        }
    }
}
