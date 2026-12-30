using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ClashNetSwitcher.Models;
using Microsoft.Win32;

namespace ClashNetSwitcher.Services
{
    public sealed class ClashVergeService
    {
        public static readonly ClashVergeService Shared = new ClashVergeService();

        public string ModeFilePath => Path.Combine(AppLogger.DataDir, "network-mode");

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private string? _lastClashExePath;
        private string? _lastLoggedEndpoint;

        private readonly object _apiLock = new object();
        private (bool IsPipe, string Target, string? SecretValue)? _cachedTransport;
        private string? _lastApiErrorLogged;
        public bool LastApiConnected { get; private set; }
        public string LastApiDetail { get; private set; } = "";

        private readonly object _consumerLock = new object();
        private readonly Dictionary<string, (ulong Dl, ulong Ul)> _connLastTotals = new Dictionary<string, (ulong Dl, ulong Ul)>();
        private readonly Dictionary<string, TopConsumer> _sessionConsumers = new Dictionary<string, TopConsumer>(StringComparer.OrdinalIgnoreCase);

        public void InvalidateApiCache()
        {
            lock (_apiLock)
            {
                _cachedTransport = null;
                LastApiConnected = false;
                LastApiDetail = "";
            }
        }

        public void ClearSessionConsumers()
        {
            lock (_consumerLock)
            {
                _connLastTotals.Clear();
                _sessionConsumers.Clear();
            }
        }

        public string? FindClashConfigDir()
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] candidates =
            {
                Path.Combine(appData, "io.github.clash-verge-rev.clash-verge-rev"),
                Path.Combine(userProfile, ".config", "clash-verge"),
                Path.Combine(appData, "clash-verge")
            };
            return candidates.FirstOrDefault(Directory.Exists);
        }

        public string? FindClashExecutable()
        {
            // 1. Saved user/auto-detected path (and in-memory cache)
            var saved = TrafficTracker.Shared.CurrentSettings.ClashExePath;
            if (!string.IsNullOrWhiteSpace(saved) && File.Exists(saved))
            {
                _lastClashExePath = saved;
                return saved;
            }
            if (!string.IsNullOrWhiteSpace(_lastClashExePath) && File.Exists(_lastClashExePath))
            {
                PersistClashExePath(_lastClashExePath);
                return _lastClashExePath;
            }

            // 2. Live running process (works even if Clash Verge runs elevated as Admin)
            var fromProc = CaptureRunningClashPath();
            if (fromProc != null)
            {
                AppLogger.Info($"Found Clash Verge via running process: {fromProc}");
                return fromProc;
            }

            // 3. Windows Registry (protocol handlers + uninstall keys)
            var fromReg = FindClashExecutableFromRegistry();
            if (fromReg != null)
            {
                PersistClashExePath(fromReg);
                AppLogger.Info($"Found Clash Verge via Registry: {fromReg}");
                return fromReg;
            }

            // 4. Common install paths across all fixed drives
            var fromDrives = FindClashExecutableAcrossDrives();
            if (fromDrives != null)
            {
                PersistClashExePath(fromDrives);
                AppLogger.Info($"Found Clash Verge via fixed drive scan: {fromDrives}");
                return fromDrives;
            }

            // 5. Start Menu shortcut (.lnk) scan fallback
            var fromShortcut = FindClashExecutableFromStartMenu();
            if (fromShortcut != null)
            {
                PersistClashExePath(fromShortcut);
                AppLogger.Info($"Found Clash Verge via Start Menu shortcut: {fromShortcut}");
                return fromShortcut;
            }

            AppLogger.Warn("FindClashExecutable could not locate Clash Verge executable in any layer.");
            return null;
        }

        private void PersistClashExePath(string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;
            _lastClashExePath = exePath;
            var s = TrafficTracker.Shared.CurrentSettings;
            if (!string.Equals(s.ClashExePath, exePath, StringComparison.OrdinalIgnoreCase))
            {
                s.ClashExePath = exePath;
                TrafficTracker.Shared.UpdateSettings(s);
                AppLogger.Info($"Persisted Clash Verge exe path: {exePath}");
            }
        }

        private static string? TryGetProcessExecutablePath(Process p)
        {
            IntPtr hProcess = IntPtr.Zero;
            try
            {
                hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, p.Id);
                if (hProcess != IntPtr.Zero)
                {
                    var sb = new StringBuilder(1024);
                    int size = sb.Capacity;
                    if (QueryFullProcessImageName(hProcess, 0, sb, ref size) && size > 0)
                    {
                        var path = sb.ToString();
                        if (File.Exists(path)) return path;
                    }
                }
            }
            catch
            {
                // Fallback below
            }
            finally
            {
                if (hProcess != IntPtr.Zero) CloseHandle(hProcess);
            }

            try
            {
                var path = p.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) return path;
            }
            catch
            {
                // Access denied or exited
            }
            return null;
        }

        private string? CaptureRunningClashPath()
        {
            foreach (var name in new[] { "clash-verge", "Clash Verge" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        using (p)
                        {
                            var exePath = TryGetProcessExecutablePath(p);
                            if (!string.IsNullOrWhiteSpace(exePath))
                            {
                                PersistClashExePath(exePath);
                                return exePath;
                            }
                        }
                    }
                }
                catch
                {
                    // Ignore
                }
            }
            return null;
        }

        private static string? ParseExePathFromCommand(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var s = raw.Trim();
            string candidate;
            if (s.StartsWith("\"", StringComparison.Ordinal))
            {
                int endQuote = s.IndexOf('"', 1);
                candidate = endQuote > 1 ? s.Substring(1, endQuote - 1) : s.Trim('"');
            }
            else
            {
                var m = Regex.Match(s, @"^(.+?\.exe)(?:\s|,|$)", RegexOptions.IgnoreCase);
                candidate = m.Success ? m.Groups[1].Value.Trim() : s;
            }
            return !string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate) ? candidate : null;
        }

        private static string? FindClashExecutableFromRegistry()
        {
            try
            {
                (RegistryKey Root, string SubKey)[] protocolKeys =
                {
                    (Registry.CurrentUser, @"Software\Classes\clash\shell\open\command"),
                    (Registry.CurrentUser, @"Software\Classes\clash-verge\shell\open\command"),
                    (Registry.ClassesRoot, @"clash\shell\open\command"),
                    (Registry.ClassesRoot, @"clash-verge\shell\open\command")
                };

                foreach (var (root, subKey) in protocolKeys)
                {
                    try
                    {
                        using var key = root.OpenSubKey(subKey, false);
                        var parsed = ParseExePathFromCommand(key?.GetValue(null) as string);
                        if (parsed != null) return parsed;
                    }
                    catch
                    {
                        // Continue
                    }
                }

                (RegistryKey Root, string BaseKey)[] uninstallRoots =
                {
                    (Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
                    (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                    (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall")
                };

                foreach (var (root, baseKey) in uninstallRoots)
                {
                    try
                    {
                        using var parent = root.OpenSubKey(baseKey, false);
                        if (parent == null) continue;
                        foreach (var subName in parent.GetSubKeyNames())
                        {
                            try
                            {
                                using var sub = parent.OpenSubKey(subName, false);
                                var displayName = sub?.GetValue("DisplayName") as string;
                                if (string.IsNullOrEmpty(displayName) || !displayName.Contains("Clash Verge", StringComparison.OrdinalIgnoreCase))
                                    continue;

                                var fromIcon = ParseExePathFromCommand(sub?.GetValue("DisplayIcon") as string);
                                if (fromIcon != null) return fromIcon;

                                var installLoc = sub?.GetValue("InstallLocation") as string;
                                if (!string.IsNullOrWhiteSpace(installLoc))
                                {
                                    var dir = installLoc.Trim().Trim('"');
                                    foreach (var exeName in new[] { "Clash Verge.exe", "clash-verge.exe" })
                                    {
                                        var candidate = Path.Combine(dir, exeName);
                                        if (File.Exists(candidate)) return candidate;
                                    }
                                }
                            }
                            catch
                            {
                                // Continue
                            }
                        }
                    }
                    catch
                    {
                        // Continue
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Registry lookup failed: {ex.Message}");
            }
            return null;
        }

        private static string? FindClashExecutableAcrossDrives()
        {
            string[] exeNames = { "Clash Verge.exe", "clash-verge.exe" };
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] userDirs =
            {
                Path.Combine(localAppData, "Programs", "Clash Verge"),
                Path.Combine(localAppData, "Programs", "Clash Verge Rev"),
                Path.Combine(localAppData, "Clash Verge"),
                Path.Combine(localAppData, "Clash Verge Rev")
            };

            foreach (var dir in userDirs)
            {
                foreach (var exe in exeNames)
                {
                    var p = Path.Combine(dir, exe);
                    if (File.Exists(p)) return p;
                }
            }

            try
            {
                string[] relDirs =
                {
                    Path.Combine("Program Files", "Clash Verge"),
                    Path.Combine("Program Files", "Clash Verge Rev"),
                    Path.Combine("Program Files (x86)", "Clash Verge"),
                    Path.Combine("Program Files (x86)", "Clash Verge Rev"),
                    "Clash Verge",
                    "Clash Verge Rev"
                };

                foreach (var drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                        var root = drive.RootDirectory.FullName;
                        foreach (var rel in relDirs)
                        {
                            foreach (var exe in exeNames)
                            {
                                var p = Path.Combine(root, rel, exe);
                                if (File.Exists(p)) return p;
                            }
                        }
                    }
                    catch
                    {
                        // Skip inaccessible drives
                    }
                }
            }
            catch
            {
                // Ignore
            }
            return null;
        }

        private static string? FindClashExecutableFromStartMenu()
        {
            var regex = new Regex(@"[A-Za-z]:\\[^\0\r\n""<>|?*]+?clash[\s_-]*verge\.exe", RegexOptions.IgnoreCase);
            string[] roots =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
            };

            foreach (var root in roots)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                try
                {
                    foreach (var lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                    {
                        var fileName = Path.GetFileName(lnk);
                        if (!fileName.Contains("clash", StringComparison.OrdinalIgnoreCase)) continue;
                        try
                        {
                            var bytes = File.ReadAllBytes(lnk);
                            foreach (var enc in new[] { Encoding.Latin1, Encoding.Unicode })
                            {
                                var text = enc.GetString(bytes);
                                foreach (Match m in regex.Matches(text))
                                {
                                    var candidate = m.Value.Trim();
                                    if (File.Exists(candidate)) return candidate;
                                }
                            }
                        }
                        catch
                        {
                            // Skip unreadable shortcut
                        }
                    }
                }
                catch
                {
                    // Skip inaccessible directory
                }
            }
            return null;
        }

        public bool IsClashRunning()
        {
            try
            {
                return Process.GetProcessesByName("clash-verge").Length > 0
                    || Process.GetProcessesByName("Clash Verge").Length > 0;
            }
            catch
            {
                return false;
            }
        }

        public List<string> TargetScriptFiles(string configDir)
        {
            var files = new List<string> { "Script.js" };
            var profilesYaml = Path.Combine(configDir, "profiles.yaml");
            if (!File.Exists(profilesYaml)) return files;

            try
            {
                string? currentUid = null;
                string? activeUid = null;
                var uidToFile = new Dictionary<string, string>();
                var uidToScriptUid = new Dictionary<string, string>();

                foreach (var rawLine in File.ReadAllLines(profilesYaml))
                {
                    var trimmed = rawLine.Trim();
                    if (trimmed.StartsWith("current:", StringComparison.Ordinal))
                    {
                        currentUid = trimmed.Substring("current:".Length).Trim();
                    }
                    else if (trimmed.StartsWith("- uid:", StringComparison.Ordinal))
                    {
                        activeUid = trimmed.Substring("- uid:".Length).Trim();
                    }
                    else if (activeUid != null && trimmed.StartsWith("file:", StringComparison.Ordinal))
                    {
                        uidToFile[activeUid] = trimmed.Substring("file:".Length).Trim();
                    }
                    else if (activeUid != null && trimmed.StartsWith("script:", StringComparison.Ordinal))
                    {
                        uidToScriptUid[activeUid] = trimmed.Substring("script:".Length).Trim();
                    }
                }

                if (currentUid != null &&
                    uidToScriptUid.TryGetValue(currentUid, out var sUid) &&
                    uidToFile.TryGetValue(sUid, out var sFile) &&
                    !string.IsNullOrWhiteSpace(sFile) &&
                    !files.Contains(sFile, StringComparer.OrdinalIgnoreCase))
                {
                    files.Add(sFile);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Failed to parse profiles.yaml: {ex.Message}");
            }
            return files;
        }

        public (NetworkMode Mode, bool InSync) DetectMode()
        {
            var configDir = FindClashConfigDir();
            if (configDir == null) return (NetworkMode.Default, false);

            var profilesDir = Path.Combine(configDir, "profiles");
            var files = TargetScriptFiles(configDir);
            var detected = new List<NetworkMode>();

            foreach (var f in files)
            {
                var p = Path.Combine(profilesDir, f);
                if (File.Exists(p))
                {
                    var content = File.ReadAllText(p);
                    detected.Add(content.Contains("interface-name") ? NetworkMode.Secondary : NetworkMode.Default);
                }
            }

            if (detected.Count == 0) return (NetworkMode.Default, false);
            var first = detected[0];
            bool inSync = detected.Count == files.Count && detected.All(m => m == first);
            return (first, inSync);
        }

        public string ReadModeFile()
        {
            try
            {
                if (File.Exists(ModeFilePath))
                {
                    var s = File.ReadAllText(ModeFilePath).Trim();
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            catch
            {
                // Ignore
            }
            return "secondary";
        }

        private static string EscapeJsSingleQuote(string input)
            => input.Replace("\\", "\\\\").Replace("'", "\\'");

        private static string BuildSecondaryScript(AdapterInfo adapter, bool whitelistDirectFallback)
        {
            var escapedName = EscapeJsSingleQuote(adapter.Name);
            var dnsList = new List<string>();
            if (!string.IsNullOrWhiteSpace(adapter.Gateway))
            {
                dnsList.Add($"'{EscapeJsSingleQuote(adapter.Gateway)}'");
            }
            foreach (var dns in adapter.DnsServers.Take(2))
            {
                var item = $"'{EscapeJsSingleQuote(dns)}'";
                if (!dnsList.Contains(item)) dnsList.Add(item);
            }
            if (!dnsList.Contains("'223.5.5.5'"))
            {
                dnsList.Add("'223.5.5.5'");
            }
            var dnsArray = string.Join(", ", dnsList);

            var ruleGuardBlock = whitelistDirectFallback
                ? @"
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
"
                : "";

            return $@"// Bind every proxy node and proxy-provider to the selected secondary adapter ({adapter.Name})
// Generated by Clash 网络切换 (Windows)

function main(config, profileName) {{
  if (Array.isArray(config.proxies)) {{
    for (const proxy of config.proxies) {{
      if (proxy && typeof proxy === 'object') {{
        proxy['interface-name'] = '{escapedName}';
        proxy['ip-version'] = 'ipv4';
      }}
    }}
  }}

  if (config['proxy-providers'] && typeof config['proxy-providers'] === 'object') {{
    for (const provider of Object.values(config['proxy-providers'])) {{
      if (provider && typeof provider === 'object') {{
        provider.override = Object.assign({{}}, provider.override, {{
          'interface-name': '{escapedName}',
          'ip-version': 'ipv4',
        }});
      }}
    }}
  }}

  if (!config.dns || typeof config.dns !== 'object') {{
    config.dns = {{}};
  }}
  config.dns['proxy-server-nameserver'] = [{dnsArray}];
{ruleGuardBlock}
  return config;
}}
";
        }

        private const string DefaultScript = @"// Default system network mode (no interface binding).

function main(config, profileName) {
  return config;
}
";

        public ApplyResult EnsureMergeYamlExclusions(string? secondarySubnetCidr = null)
        {
            var configDir = FindClashConfigDir();
            if (configDir == null)
            {
                return new ApplyResult { Success = false, IsWarning = true, Message = "未找到 Clash Verge 配置目录，请先启动一次 Clash Verge。" };
            }
            var profilesDir = Path.Combine(configDir, "profiles");
            Directory.CreateDirectory(profilesDir);
            var mergePath = Path.Combine(profilesDir, "Merge.yaml");

            try
            {
                if (File.Exists(mergePath))
                {
                    var bak = mergePath + ".bak-auto";
                    if (!File.Exists(bak)) File.Copy(mergePath, bak);
                }

                var excludes = new List<string>
                {
                    "192.168.0.0/16",
                    "10.0.0.0/8",
                    "172.16.0.0/12"
                };
                if (!string.IsNullOrWhiteSpace(secondarySubnetCidr) &&
                    !secondarySubnetCidr.StartsWith("192.168.") &&
                    !secondarySubnetCidr.StartsWith("10."))
                {
                    excludes.Add(secondarySubnetCidr);
                }

                var sb = new StringBuilder();
                sb.AppendLine("# Profile Enhancement Merge Template for Clash Verge");
                sb.AppendLine();
                sb.AppendLine("profile:");
                sb.AppendLine("  store-selected: true");
                sb.AppendLine();
                sb.AppendLine("tun:");
                sb.AppendLine("  auto-route: true");
                sb.AppendLine("  auto-detect-interface: true");
                sb.AppendLine("  strict-route: false");
                sb.AppendLine("  route-exclude-address:");
                foreach (var ex in excludes)
                {
                    sb.AppendLine($"    - {ex}");
                }

                File.WriteAllText(mergePath, sb.ToString(), new UTF8Encoding(false));
                return new ApplyResult { Success = true, Message = "已写入 Clash TUN 内网排除规则（Merge.yaml）。" };
            }
            catch (Exception ex)
            {
                AppLogger.Error("EnsureMergeYamlExclusions failed", ex);
                return new ApplyResult { Success = false, IsWarning = false, Message = $"写入 Merge.yaml 失败：{ex.Message}" };
            }
        }

        public ApplyResult ApplyMode(NetworkMode mode, AdapterInfo? selectedAdapter, bool restartClashIfRunning)
        {
            var configDir = FindClashConfigDir();
            if (configDir == null)
            {
                return new ApplyResult { Success = false, IsWarning = true, Message = "未检测到 Clash Verge 配置目录（%APPDATA%\\io.github.clash-verge-rev.clash-verge-rev），请先安装并打开一次 Clash Verge。" };
            }

            if (mode == NetworkMode.Secondary && selectedAdapter == null)
            {
                return new ApplyResult { Success = false, IsWarning = true, Message = "请先在上方选择一张外网副网卡（如 USB 无线网卡或 Android USB 共享）。" };
            }

            try
            {
                File.WriteAllText(ModeFilePath, mode == NetworkMode.Secondary ? "secondary" : "default");
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Failed writing mode file: {ex.Message}");
            }

            var profilesDir = Path.Combine(configDir, "profiles");
            Directory.CreateDirectory(profilesDir);
            var whitelistDirect = TrafficTracker.Shared.CurrentSettings.WhitelistDirectFallback;
            var scriptContent = mode == NetworkMode.Secondary ? BuildSecondaryScript(selectedAdapter!, whitelistDirect) : DefaultScript;
            var files = TargetScriptFiles(configDir);

            try
            {
                foreach (var f in files)
                {
                    File.WriteAllText(Path.Combine(profilesDir, f), scriptContent, new UTF8Encoding(false));
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("Failed writing Script.js", ex);
                return new ApplyResult { Success = false, IsWarning = false, Message = $"写入 Clash Verge 扩展脚本失败：{ex.Message}" };
            }

            if (!restartClashIfRunning)
            {
                var label = mode == NetworkMode.Secondary ? $"外网副网卡（{selectedAdapter!.Name}）" : "默认网络";
                return new ApplyResult { Success = true, Message = $"已切换为「{label}」模式（未重启 Clash Verge）。" };
            }

            bool wasRunning = IsClashRunning();
            if (mode == NetworkMode.Secondary && (!selectedAdapter!.IsUp || string.IsNullOrEmpty(selectedAdapter.IPv4)))
            {
                if (wasRunning) QuitClashGracefully();
                return new ApplyResult
                {
                    Success = true,
                    IsWarning = true,
                    Message = $"已切换为外网副网卡模式（{selectedAdapter.Name}），但该网卡当前未连接或无 IPv4。请连接热点/开启 USB 共享后再启动 Clash Verge。"
                };
            }

            if (wasRunning)
            {
                QuitClashGracefully();
                bool ok = LaunchClash();
                var label = mode == NetworkMode.Secondary ? $"外网副网卡（{selectedAdapter!.Name}）" : "默认网络";
                return ok
                    ? new ApplyResult { Success = true, Message = $"已切换为「{label}」模式，并已重启 Clash Verge 使配置生效。" }
                    : new ApplyResult { Success = true, IsWarning = true, Message = $"已切换为「{label}」模式，但自动重启 Clash Verge 失败，请手动启动。" };
            }

            var modeName = mode == NetworkMode.Secondary ? $"外网副网卡（{selectedAdapter!.Name}）" : "默认网络";
            return new ApplyResult { Success = true, Message = $"已切换为「{modeName}」模式（Clash Verge 当前未运行，点击下方按钮可启动）。" };
        }

        public ApplyResult StartOrRestartClash(NetworkMode mode, AdapterInfo? selectedAdapter)
        {
            if (mode == NetworkMode.Secondary && (selectedAdapter == null || !selectedAdapter.IsUp || string.IsNullOrEmpty(selectedAdapter.IPv4)))
            {
                return new ApplyResult
                {
                    Success = false,
                    IsWarning = true,
                    Message = "当前为外网副网卡模式，但所选副网卡未连接或无 IPv4。请先连接 USB 无线热点/开启手机共享，或先切换到默认网络模式。"
                };
            }

            if (IsClashRunning())
            {
                QuitClashGracefully();
            }
            if (LaunchClash())
            {
                return new ApplyResult { Success = true, Message = "正在启动 Clash Verge…" };
            }
            return new ApplyResult { Success = false, IsWarning = true, Message = "未自动找到 Clash Verge.exe，请手动启动 Clash Verge。" };
        }

        private void QuitClashGracefully()
        {
            // Always capture the live executable path BEFORE stopping Clash Verge
            CaptureRunningClashPath();
            InvalidateApiCache();

            try
            {
                foreach (var name in new[] { "clash-verge", "Clash Verge" })
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try
                        {
                            if (!p.CloseMainWindow()) p.Kill();
                            p.WaitForExit(3500);
                            if (!p.HasExited) p.Kill();
                        }
                        catch
                        {
                            // Ignore
                        }
                    }
                }
                Thread.Sleep(500);
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"QuitClashGracefully error: {ex.Message}");
            }
        }

        private bool LaunchClash()
        {
            var exe = FindClashExecutable();
            if (exe == null) return false;
            try
            {
                AppLogger.Info($"Launching Clash Verge: {exe}");
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Error("LaunchClash failed", ex);
                return false;
            }
        }

        // MARK: - Dual Mihomo API (Named Pipe + HTTP)

        private (string? HttpBase, string? Secret, string PipeName, int MixedPort) ReadMihomoEndpoint()
        {
            string? controller = null;
            string? secret = null;
            string pipeName = "verge-mihomo";
            int mixedPort = 7897;

            var configDir = FindClashConfigDir();
            if (configDir != null)
            {
                foreach (var fname in new[] { "clash-verge.yaml", "config.yaml" })
                {
                    var p = Path.Combine(configDir, fname);
                    if (!File.Exists(p)) continue;
                    foreach (var rawLine in File.ReadLines(p))
                    {
                        var trimmed = rawLine.Trim();
                        if (controller == null && trimmed.StartsWith("external-controller:", StringComparison.Ordinal))
                        {
                            var v = trimmed.Substring("external-controller:".Length).Trim().Trim('\'', '"');
                            if (!string.IsNullOrEmpty(v)) controller = v;
                        }
                        else if (secret == null && trimmed.StartsWith("secret:", StringComparison.Ordinal))
                        {
                            var v = trimmed.Substring("secret:".Length).Trim().Trim('\'', '"');
                            if (!string.IsNullOrEmpty(v) && !v.Equals("null", StringComparison.OrdinalIgnoreCase) && v != "~") secret = v;
                        }
                        else if (trimmed.StartsWith("external-controller-pipe:", StringComparison.Ordinal))
                        {
                            var v = trimmed.Substring("external-controller-pipe:".Length).Trim().Trim('\'', '"');
                            if (!string.IsNullOrEmpty(v))
                            {
                                pipeName = v.Replace(@"\\.\pipe\", "", StringComparison.OrdinalIgnoreCase);
                            }
                        }
                        else if (trimmed.StartsWith("mixed-port:", StringComparison.Ordinal))
                        {
                            var v = trimmed.Substring("mixed-port:".Length).Trim();
                            if (int.TryParse(v, out int port) && port > 0) mixedPort = port;
                        }
                    }
                }
            }

            string httpBase;
            if (!string.IsNullOrEmpty(controller))
            {
                var normalized = controller;
                if (normalized.StartsWith(":", StringComparison.Ordinal))
                    normalized = "127.0.0.1" + normalized;
                else if (normalized.StartsWith("0.0.0.0:", StringComparison.Ordinal))
                    normalized = "127.0.0.1:" + normalized.Substring("0.0.0.0:".Length);
                httpBase = normalized.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? normalized : $"http://{normalized}";
            }
            else
            {
                httpBase = "http://127.0.0.1:9097";
            }

            var epSummary = $"http={httpBase}, pipe={pipeName}, hasSecret={!string.IsNullOrEmpty(secret)}, mixedPort={mixedPort}";
            if (!string.Equals(_lastLoggedEndpoint, epSummary, StringComparison.Ordinal))
            {
                _lastLoggedEndpoint = epSummary;
                AppLogger.Info($"Mihomo endpoint resolved: {epSummary}");
            }

            return (httpBase, secret, pipeName, mixedPort);
        }

        private HttpClient CreatePipeClient(string pipeName)
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectCallback = async (context, ct) =>
                {
                    var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.None);
                    try
                    {
                        await pipe.ConnectAsync(500, ct).ConfigureAwait(false);
                        return pipe;
                    }
                    catch
                    {
                        pipe.Dispose();
                        throw;
                    }
                }
            };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(1.8) };
        }

        private static List<string> DiscoverMihomoPipes(string configuredPipe)
        {
            var result = new List<string>();
            void AddUnique(string? p)
            {
                if (string.IsNullOrWhiteSpace(p)) return;
                var clean = p.Trim().Replace(@"\\.\pipe\", "", StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(clean) && !result.Contains(clean, StringComparer.OrdinalIgnoreCase))
                {
                    result.Add(clean);
                }
            }

            AddUnique(configuredPipe);
            AddUnique("verge-mihomo");
            AddUnique("clash-verge-mihomo");

            try
            {
                foreach (var full in Directory.GetFiles(@"\\.\pipe\"))
                {
                    var name = Path.GetFileName(full);
                    if (!string.IsNullOrEmpty(name) && name.Contains("mihomo", StringComparison.OrdinalIgnoreCase))
                    {
                        AddUnique(name);
                    }
                }
            }
            catch
            {
                // Pipe enumeration may be restricted on some environments
            }

            return result;
        }

        private async Task<(bool Ok, HttpStatusCode? Status, string? Body, string? Error)> SendViaTransportAsync(
            bool isPipe, string target, string? secret, HttpMethod method, string path, string? jsonBody)
        {
            try
            {
                HttpClient client;
                string url;
                if (isPipe)
                {
                    client = CreatePipeClient(target);
                    url = "http://localhost" + path;
                }
                else
                {
                    var handler = new SocketsHttpHandler { UseProxy = false };
                    client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(1.5) };
                    url = target.TrimEnd('/') + path;
                }

                using (client)
                using (var req = new HttpRequestMessage(method, url))
                {
                    if (!string.IsNullOrEmpty(secret))
                    {
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                    }
                    if (jsonBody != null)
                    {
                        req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                    }
                    using var resp = await client.SendAsync(req).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode)
                    {
                        var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        return (true, resp.StatusCode, body, null);
                    }
                    return (false, resp.StatusCode, null, $"HTTP {(int)resp.StatusCode}");
                }
            }
            catch (Exception ex)
            {
                return (false, null, null, ex.Message);
            }
        }

        private async Task<string?> MihomoRequestAsync(HttpMethod method, string path, string? jsonBody = null)
        {
            // Fast path: reuse last working transport
            (bool IsPipe, string Target, string? SecretValue)? cached;
            lock (_apiLock) { cached = _cachedTransport; }

            if (cached.HasValue)
            {
                var c = cached.Value;
                var fast = await SendViaTransportAsync(c.IsPipe, c.Target, c.SecretValue, method, path, jsonBody).ConfigureAwait(false);
                if (fast.Ok)
                {
                    lock (_apiLock)
                    {
                        LastApiConnected = true;
                    }
                    return fast.Body;
                }
                lock (_apiLock)
                {
                    _cachedTransport = null;
                }
            }

            var ep = ReadMihomoEndpoint();
            var errors = new List<string>();

            // 1. Named Pipe discovery first (default for Clash Verge Rev v2.x)
            var pipes = DiscoverMihomoPipes(ep.PipeName);
            foreach (var pipeName in pipes)
            {
                var res = await SendViaTransportAsync(true, pipeName, null, method, path, jsonBody).ConfigureAwait(false);
                if (res.Ok)
                {
                    lock (_apiLock)
                    {
                        _cachedTransport = (true, pipeName, null);
                        LastApiConnected = true;
                        LastApiDetail = $"Pipe: {pipeName}";
                        _lastApiErrorLogged = null;
                    }
                    AppLogger.Info($"Mihomo API connected via Named Pipe: {pipeName}");
                    return res.Body;
                }
                if (res.Status == HttpStatusCode.Unauthorized)
                {
                    var secretToTry = !string.IsNullOrEmpty(ep.Secret) ? ep.Secret : "set-your-secret";
                    var retry = await SendViaTransportAsync(true, pipeName, secretToTry, method, path, jsonBody).ConfigureAwait(false);
                    if (retry.Ok)
                    {
                        lock (_apiLock)
                        {
                            _cachedTransport = (true, pipeName, secretToTry);
                            LastApiConnected = true;
                            LastApiDetail = $"Pipe: {pipeName} (auth)";
                            _lastApiErrorLogged = null;
                        }
                        AppLogger.Info($"Mihomo API connected via Named Pipe (auth): {pipeName}");
                        return retry.Body;
                    }
                    errors.Add($"pipe:{pipeName}={retry.Error}");
                }
                else
                {
                    errors.Add($"pipe:{pipeName}={res.Error}");
                }
            }

            // 2. Local HTTP external-controller fallback (with UseProxy = false)
            var httpCandidates = new[] { ep.HttpBase, "http://127.0.0.1:9097", "http://127.0.0.1:9090" }
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Select(u => u!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var baseUrl in httpCandidates)
            {
                var res = await SendViaTransportAsync(false, baseUrl, ep.Secret, method, path, jsonBody).ConfigureAwait(false);
                if (res.Ok)
                {
                    lock (_apiLock)
                    {
                        _cachedTransport = (false, baseUrl, ep.Secret);
                        LastApiConnected = true;
                        LastApiDetail = $"HTTP: {baseUrl}";
                        _lastApiErrorLogged = null;
                    }
                    AppLogger.Info($"Mihomo API connected via HTTP: {baseUrl}");
                    return res.Body;
                }
                if (res.Status == HttpStatusCode.Unauthorized)
                {
                    var altSecrets = new List<string?> { null };
                    if (!string.Equals(ep.Secret, "set-your-secret", StringComparison.Ordinal))
                    {
                        altSecrets.Add("set-your-secret");
                    }
                    bool connected = false;
                    foreach (var alt in altSecrets)
                    {
                        var retry = await SendViaTransportAsync(false, baseUrl, alt, method, path, jsonBody).ConfigureAwait(false);
                        if (retry.Ok)
                        {
                            lock (_apiLock)
                            {
                                _cachedTransport = (false, baseUrl, alt);
                                LastApiConnected = true;
                                LastApiDetail = $"HTTP: {baseUrl}";
                                _lastApiErrorLogged = null;
                            }
                            AppLogger.Info($"Mihomo API connected via HTTP (alt auth): {baseUrl}");
                            return retry.Body;
                        }
                        res = retry;
                    }
                    if (!connected) errors.Add($"http:{baseUrl}={res.Error}");
                }
                else
                {
                    errors.Add($"http:{baseUrl}={res.Error}");
                }
            }

            var shortDetail = $"已尝试管道 {string.Join(", ", pipes)} 及本地 HTTP";
            var fullErr = $"{shortDetail} | {string.Join("; ", errors)}";
            lock (_apiLock)
            {
                LastApiConnected = false;
                LastApiDetail = shortDetail;
                if (!string.Equals(_lastApiErrorLogged, fullErr, StringComparison.Ordinal))
                {
                    _lastApiErrorLogged = fullErr;
                    AppLogger.Warn($"Mihomo API unreachable: {fullErr}");
                }
            }
            return null;
        }

        public (bool? TunEnabled, string? ActiveNode) QueryCoreState()
        {
            bool? tunEnabled = null;
            string? activeNode = null;

            try
            {
                var cfgJson = MihomoRequestAsync(HttpMethod.Get, "/configs").GetAwaiter().GetResult();
                if (!string.IsNullOrEmpty(cfgJson))
                {
                    using var doc = JsonDocument.Parse(cfgJson);
                    if (doc.RootElement.TryGetProperty("tun", out var tunObj) &&
                        tunObj.TryGetProperty("enable", out var enableEl))
                    {
                        tunEnabled = enableEl.GetBoolean();
                    }
                }

                var proxiesJson = MihomoRequestAsync(HttpMethod.Get, "/proxies").GetAwaiter().GetResult();
                if (!string.IsNullOrEmpty(proxiesJson))
                {
                    using var doc = JsonDocument.Parse(proxiesJson);
                    if (doc.RootElement.TryGetProperty("proxies", out var proxies))
                    {
                        if ((proxies.TryGetProperty("PROXY", out var pr) && pr.TryGetProperty("now", out var prNow)) ||
                            (proxies.TryGetProperty("节点选择", out pr) && pr.TryGetProperty("now", out prNow)))
                        {
                            activeNode = prNow.GetString();
                        }
                        else
                        {
                            foreach (var prop in proxies.EnumerateObject().OrderBy(p => p.Name))
                            {
                                if (prop.Name == "GLOBAL") continue;
                                if (prop.Value.TryGetProperty("type", out var tEl) &&
                                    tEl.GetString() == "Selector" &&
                                    prop.Value.TryGetProperty("now", out var nowEl))
                                {
                                    activeNode = nowEl.GetString();
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"QueryCoreState error: {ex.Message}");
            }

            return (tunEnabled, activeNode);
        }

        public List<TopConsumer> FetchTopConsumers(int limit = 5)
        {
            try
            {
                var json = MihomoRequestAsync(HttpMethod.Get, "/connections").GetAwaiter().GetResult();
                if (!string.IsNullOrEmpty(json))
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("connections", out var conns) && conns.ValueKind == JsonValueKind.Array)
                    {
                        var seenIds = new HashSet<string>(StringComparer.Ordinal);
                        var now = DateTime.Now;

                        lock (_consumerLock)
                        {
                            foreach (var existing in _sessionConsumers.Values)
                            {
                                existing.ConnectionIds.Clear();
                            }

                            foreach (var c in conns.EnumerateArray())
                            {
                                bool bypassed = false;
                                string? firstChain = null;
                                if (c.TryGetProperty("chains", out var chArr) && chArr.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var ch in chArr.EnumerateArray())
                                    {
                                        var s = ch.GetString();
                                        if (string.IsNullOrEmpty(s)) continue;
                                        firstChain ??= s;
                                        if (s.Equals("DIRECT", StringComparison.OrdinalIgnoreCase) ||
                                            s.Equals("REJECT", StringComparison.OrdinalIgnoreCase) ||
                                            s.Equals("REJECT-DROP", StringComparison.OrdinalIgnoreCase) ||
                                            s.Equals("PASS", StringComparison.OrdinalIgnoreCase))
                                        {
                                            bypassed = true;
                                            break;
                                        }
                                    }
                                }
                                if (bypassed) continue;

                                var id = c.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                                if (string.IsNullOrEmpty(id)) continue;
                                seenIds.Add(id);

                                string host = "未知目标";
                                string proc = "系统/未知";
                                if (c.TryGetProperty("metadata", out var meta))
                                {
                                    if (meta.TryGetProperty("host", out var hEl) && !string.IsNullOrEmpty(hEl.GetString()))
                                        host = hEl.GetString()!;
                                    else if (meta.TryGetProperty("sniffHost", out var shEl) && !string.IsNullOrEmpty(shEl.GetString()))
                                        host = shEl.GetString()!;
                                    else if (meta.TryGetProperty("destinationIP", out var ipEl) && !string.IsNullOrEmpty(ipEl.GetString()))
                                        host = ipEl.GetString()!;

                                    if (meta.TryGetProperty("process", out var pEl) && !string.IsNullOrEmpty(pEl.GetString()))
                                        proc = pEl.GetString()!;
                                    else if (meta.TryGetProperty("processPath", out var ppEl) && !string.IsNullOrEmpty(ppEl.GetString()))
                                        proc = Path.GetFileName(ppEl.GetString()!);
                                }

                                ulong dl = c.TryGetProperty("download", out var dlEl) && dlEl.TryGetUInt64(out var dVal) ? dVal : 0;
                                ulong ul = c.TryGetProperty("upload", out var ulEl) && ulEl.TryGetUInt64(out var uVal) ? uVal : 0;

                                ulong dDl = dl;
                                ulong dUl = ul;
                                if (_connLastTotals.TryGetValue(id, out var prev))
                                {
                                    dDl = dl >= prev.Dl ? dl - prev.Dl : 0;
                                    dUl = ul >= prev.Ul ? ul - prev.Ul : 0;
                                }
                                _connLastTotals[id] = (dl, ul);

                                var chain = firstChain ?? "代理";
                                var key = $"{host}|{proc}";
                                if (_sessionConsumers.TryGetValue(key, out var rec))
                                {
                                    rec.Download += dDl;
                                    rec.Upload += dUl;
                                    rec.Chain = chain;
                                    rec.LastSeen = now;
                                    rec.ConnectionIds.Add(id);
                                }
                                else
                                {
                                    _sessionConsumers[key] = new TopConsumer
                                    {
                                        Id = key,
                                        Host = host,
                                        Process = proc,
                                        Chain = chain,
                                        Download = dDl,
                                        Upload = dUl,
                                        LastSeen = now,
                                        ConnectionIds = new List<string> { id }
                                    };
                                }
                            }

                            var staleIds = _connLastTotals.Keys.Where(k => !seenIds.Contains(k)).ToList();
                            foreach (var stale in staleIds)
                            {
                                _connLastTotals.Remove(stale);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"FetchTopConsumers error: {ex.Message}");
            }

            lock (_consumerLock)
            {
                return _sessionConsumers.Values
                    .OrderByDescending(x => x.Total)
                    .ThenByDescending(x => x.IsActive)
                    .ThenByDescending(x => x.LastSeen)
                    .Take(limit)
                    .Select(x => new TopConsumer
                    {
                        Id = x.Id,
                        Host = x.Host,
                        Process = x.Process,
                        Chain = x.Chain,
                        Download = x.Download,
                        Upload = x.Upload,
                        LastSeen = x.LastSeen,
                        ConnectionIds = new List<string>(x.ConnectionIds)
                    })
                    .ToList();
            }
        }

        public bool CloseConnections(List<string> ids)
        {
            if (ids.Count == 0) return false;
            bool allOk = true;
            foreach (var id in ids)
            {
                var res = MihomoRequestAsync(HttpMethod.Delete, $"/connections/{id}").GetAwaiter().GetResult();
                if (res == null) allOk = false;
            }
            return allOk;
        }

        public bool DisableClashTun()
        {
            var res = MihomoRequestAsync(HttpMethod.Put, "/configs", "{\"tun\":{\"enable\":false}}").GetAwaiter().GetResult();
            return res != null;
        }

        public List<TestItem> RunNetworkTest(AdapterInfo? selectedAdapter, string intranetHostPort)
        {
            var items = new List<TestItem>();

            // 1. Baidu direct
            try
            {
                using var handler = new HttpClientHandler { UseProxy = false };
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
                using var resp = client.GetAsync("https://www.baidu.com", HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                items.Add(new TestItem
                {
                    Name = "百度直连",
                    Ok = resp.IsSuccessStatusCode,
                    Detail = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}"
                });
            }
            catch (Exception ex)
            {
                items.Add(new TestItem { Name = "百度直连", Ok = false, Detail = ex.Message });
            }

            // 2. Optional intranet TCP check
            var target = (intranetHostPort ?? "").Trim();
            if (!string.IsNullOrEmpty(target))
            {
                var parts = target.Split(':');
                if (parts.Length == 2 && int.TryParse(parts[1], out int port))
                {
                    try
                    {
                        using var tcp = new TcpClient();
                        var connectTask = tcp.ConnectAsync(parts[0], port);
                        bool ok = connectTask.Wait(TimeSpan.FromSeconds(2)) && tcp.Connected;
                        items.Add(new TestItem
                        {
                            Name = $"内网检测 ({target})",
                            Ok = ok,
                            Detail = ok ? "端口可达" : "连接超时"
                        });
                    }
                    catch (Exception ex)
                    {
                        items.Add(new TestItem { Name = $"内网检测 ({target})", Ok = false, Detail = ex.Message });
                    }
                }
            }

            // 3. Secondary adapter readiness
            if (selectedAdapter != null && selectedAdapter.IsUp && !string.IsNullOrEmpty(selectedAdapter.IPv4))
            {
                var metText = selectedAdapter.Metric.HasValue ? $"Metric {selectedAdapter.Metric}" : "Metric 未知";
                var gwText = !string.IsNullOrEmpty(selectedAdapter.Gateway) ? $"GW {selectedAdapter.Gateway}" : "无网关";
                items.Add(new TestItem
                {
                    Name = $"副网卡 ({selectedAdapter.Name})",
                    Ok = !string.IsNullOrEmpty(selectedAdapter.Gateway),
                    Detail = $"{selectedAdapter.IPv4} · {gwText} · {metText}"
                });
            }
            else
            {
                items.Add(new TestItem
                {
                    Name = "外网副网卡",
                    Ok = false,
                    Detail = "未选择或当前未连接/无 IPv4"
                });
            }

            // 4. Clash proxy exit
            if (IsClashRunning())
            {
                var ep = ReadMihomoEndpoint();
                try
                {
                    using var handler = new HttpClientHandler
                    {
                        UseProxy = true,
                        Proxy = new WebProxy($"http://127.0.0.1:{ep.MixedPort}")
                    };
                    using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
                    var body = client.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace").GetAwaiter().GetResult();
                    var kv = new Dictionary<string, string>();
                    foreach (var line in body.Split('\n'))
                    {
                        var eq = line.IndexOf('=');
                        if (eq > 0) kv[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                    }
                    items.Add(new TestItem
                    {
                        Name = "Clash 代理出口",
                        Ok = kv.ContainsKey("ip"),
                        Detail = kv.ContainsKey("ip")
                            ? $"{kv["ip"]} ({kv.GetValueOrDefault("loc", "-")} / {kv.GetValueOrDefault("colo", "-")})"
                            : "返回异常"
                    });
                }
                catch
                {
                    items.Add(new TestItem
                    {
                        Name = "Clash 代理出口",
                        Ok = false,
                        Detail = $"超时或无法通过 127.0.0.1:{ep.MixedPort} 出网"
                    });
                }
            }
            else
            {
                items.Add(new TestItem { Name = "Clash 代理出口", Ok = false, Detail = "Clash Verge 当前未运行" });
            }

            return items;
        }
    }
}
