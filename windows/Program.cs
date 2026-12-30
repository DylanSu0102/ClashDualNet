using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ClashNetSwitcher.Models;
using ClashNetSwitcher.Services;
using ClashNetSwitcher.UI;

using Forms = System.Windows.Forms;
using WpfApp = System.Windows.Application;

namespace ClashNetSwitcher
{
    public static class Program
    {
        private static Mutex? _singleMutex;
        private static Forms.NotifyIcon? _trayIcon;
        private static MainWindow? _mainWindow;
        private static DispatcherTimer? _timer;
        private static DispatcherTimer? _updateTimer;

        private static LiveStatus _status = new LiveStatus();
        private static TrafficSnapshot _traffic = new TrafficSnapshot();
        private static List<TopConsumer> _topConsumers = new List<TopConsumer>();
        private static bool _isBusy;
        private static int _tickCount;
        private static int _disconnectMissCount;
        private static bool _wasSecondaryUp;
        private static ReleaseInfo? _availableUpdate;
        private static bool _isCheckingUpdate;

        [STAThread]
        public static void Main(string[] args)
        {
            bool createdNew;
            _singleMutex = new Mutex(true, @"Global\ClashNetSwitcher_SingleInstance", out createdNew);
            if (!createdNew)
            {
                Forms.MessageBox.Show("Clash 网络切换已在运行，请查看右下角系统托盘图标。", "Clash 网络切换", Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Information);
                return;
            }

            AppLogger.Info($"ClashNetSwitcher Windows v{UpdateChecker.Shared.CurrentVersion} starting");
            bool trayOnly = args.Any(a => string.Equals(a, "--tray-only", StringComparison.OrdinalIgnoreCase));

            var app = new WpfApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            _traffic = TrafficTracker.Shared.CurrentSnapshot();

            _mainWindow = new MainWindow(
                getStatus: () => _status,
                getTraffic: () => _traffic,
                getTopConsumers: () => _topConsumers,
                onRefresh: RefreshAllAsync,
                onSwitchMode: SwitchModeAsync,
                onSelectAdapter: SelectAdapter,
                onSetMetric: SetMetricAsync,
                onWriteMerge: WriteMerge,
                onRestartClash: RestartClashAsync,
                onRunTests: RunTestsAsync,
                onRefreshTop: RefreshTopAsync,
                onClearTop: ClearTopConsumers,
                onCloseConsumer: CloseConsumerAsync,
                onUpdateSettings: UpdateSettings,
                onResetToday: ResetToday,
                onResetAll: ResetAll,
                onToggleAutoLaunch: ToggleAutoLaunch,
                onCheckUpdate: () => CheckForUpdatesAsync(manual: true)
            );

            SetupTrayIcon(app);
            RefreshAllAsync();

            _ = Task.Run(async () =>
            {
                await Task.Delay(4000);
                WpfApp.Current?.Dispatcher.Invoke(() => CheckForUpdatesAsync(manual: false));
            });

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _timer.Tick += (s, e) => OnTick();
            _timer.Start();

            _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
            _updateTimer.Tick += (s, e) => CheckForUpdatesAsync(manual: false);
            _updateTimer.Start();

            if (!trayOnly)
            {
                ShowMainWindow();
            }

            app.Exit += (s, e) =>
            {
                TrafficTracker.Shared.SaveNow();
                if (_trayIcon != null)
                {
                    _trayIcon.Visible = false;
                    _trayIcon.Dispose();
                }
                _singleMutex?.ReleaseMutex();
                _singleMutex?.Dispose();
            };

            app.Run();
        }

        private static void SetupTrayIcon(WpfApp app)
        {
            Icon? icon = LoadTrayIcon();
            _trayIcon = new Forms.NotifyIcon
            {
                Icon = icon ?? SystemIcons.Application,
                Visible = true,
                Text = "Clash 网络切换"
            };
            _trayIcon.DoubleClick += (s, e) => ShowMainWindow();
            RebuildTrayMenu(app);
        }

        private static void RebuildTrayMenu(WpfApp app)
        {
            if (_trayIcon == null) return;
            var menu = new Forms.ContextMenuStrip();

            var modeText = _status.Mode == NetworkMode.Secondary ? "外网副网卡模式" : "默认网络模式";
            menu.Items.Add(new Forms.ToolStripMenuItem($"当前：{modeText}") { Enabled = false });
            menu.Items.Add(new Forms.ToolStripMenuItem($"副网卡：{_status.SelectedAdapter?.Name ?? "未选择"} ({_status.SelectedAdapter?.IPv4 ?? "无IP"})") { Enabled = false });
            menu.Items.Add(new Forms.ToolStripMenuItem($"今日流量：{TrafficTracker.FormatBytes(_traffic.TodayTotal)}  ↓{TrafficTracker.FormatSpeed(_traffic.RxBytesPerSec)}") { Enabled = false });
            var clashTxt = _status.ClashRunning ? $"运行中 · {(_status.TunEnabled == true ? "TUN 开" : "TUN 关")} · {_status.CurrentNode ?? "-"}" : "未运行";
            menu.Items.Add(new Forms.ToolStripMenuItem($"Clash Verge：{clashTxt}") { Enabled = false });
            menu.Items.Add(new Forms.ToolStripSeparator());

            var secItem = new Forms.ToolStripMenuItem("切换到 外网副网卡模式 (USB / USB Wi-Fi)", null, (s, e) => SwitchModeAsync(NetworkMode.Secondary))
            {
                Checked = _status.Mode == NetworkMode.Secondary && _status.ScriptsInSync,
                Enabled = !_isBusy
            };
            menu.Items.Add(secItem);

            var defItem = new Forms.ToolStripMenuItem("切换到 默认网络模式 (主网卡 / 公司网)", null, (s, e) => SwitchModeAsync(NetworkMode.Default))
            {
                Checked = _status.Mode == NetworkMode.Default && _status.ScriptsInSync,
                Enabled = !_isBusy
            };
            menu.Items.Add(defItem);

            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(new Forms.ToolStripMenuItem("将所选副网卡设为低优先级 (Metric=500)", null, (s, e) => SetMetricAsync(500)) { Enabled = !_isBusy && _status.SelectedAdapter != null });
            menu.Items.Add(new Forms.ToolStripMenuItem(_status.ClashRunning ? "重启 Clash Verge" : "启动 Clash Verge", null, (s, e) => RestartClashAsync()) { Enabled = !_isBusy });
            menu.Items.Add(new Forms.ToolStripMenuItem("立即刷新状态", null, (s, e) => RefreshAllAsync()) { Enabled = !_isBusy });
            menu.Items.Add(new Forms.ToolStripSeparator());

            menu.Items.Add(new Forms.ToolStripMenuItem("查看流量与耗流排行…", null, (s, e) => { _mainWindow?.SetTab(AppTab.Traffic); RefreshTopAsync(); ShowMainWindow(); }));
            menu.Items.Add(new Forms.ToolStripMenuItem("网卡与限额设置…", null, (s, e) => { _mainWindow?.SetTab(AppTab.Settings); ShowMainWindow(); }));
            var updateLabel = _availableUpdate != null
                ? $"发现新版本 v{_availableUpdate.Version}…"
                : $"检查更新 (v{UpdateChecker.Shared.CurrentVersion})…";
            menu.Items.Add(new Forms.ToolStripMenuItem(updateLabel, null, (s, e) => { ShowMainWindow(); CheckForUpdatesAsync(manual: true); }) { Enabled = !_isCheckingUpdate });
            menu.Items.Add(new Forms.ToolStripMenuItem("打开主窗口", null, (s, e) => ShowMainWindow()));
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(new Forms.ToolStripMenuItem("退出 Clash 网络切换", null, (s, e) =>
            {
                if (_mainWindow != null) _mainWindow.AllowClose = true;
                TrafficTracker.Shared.SaveNow();
                app.Shutdown();
            }));

            var old = _trayIcon.ContextMenuStrip;
            _trayIcon.ContextMenuStrip = menu;
            old?.Dispose();

            var tip = $"Clash {( _status.Mode == NetworkMode.Secondary ? "副网卡" : "默认" )} · 今日 {TrafficTracker.FormatCompactBytes(_traffic.TodayTotal)}";
            _trayIcon.Text = tip.Length > 60 ? tip.Substring(0, 60) : tip;
        }

        private static void ShowMainWindow()
        {
            if (_mainWindow == null) return;
            _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
        }

        private static void OnTick()
        {
            _tickCount++;
            bool refreshLive = (_tickCount % 2 == 0) && !_isBusy;

            Task.Run(() =>
            {
                var adapters = WindowsNetworkService.Shared.GetAllAdapters();
                var settings = TrafficTracker.Shared.CurrentSettings;
                var selected = ResolveSelectedAdapter(adapters, settings);
                var sample = TrafficTracker.Shared.Sample(selected);

                LiveStatus? latestStatus = null;
                List<TopConsumer>? latestTop = null;
                if (refreshLive)
                {
                    latestStatus = BuildLiveStatus(adapters, selected);
                }
                if (!_isBusy && (latestStatus?.ClashRunning ?? _status.ClashRunning))
                {
                    latestTop = ClashVergeService.Shared.FetchTopConsumers(5);
                }

                // Built-in disconnect fail-safe for USB / USB Wi-Fi adapter
                string? alertMsg = null;
                bool isSecMode = (latestStatus?.Mode ?? _status.Mode) == NetworkMode.Secondary;
                if (isSecMode && settings.AutoProtectOnDisconnect)
                {
                    bool curUp = selected != null && selected.IsUp && !string.IsNullOrEmpty(selected.IPv4);
                    if (curUp)
                    {
                        _wasSecondaryUp = true;
                        _disconnectMissCount = 0;
                    }
                    else if (_wasSecondaryUp)
                    {
                        _disconnectMissCount++;
                        if (_disconnectMissCount >= 2)
                        {
                            ClashVergeService.Shared.DisableClashTun();
                            _wasSecondaryUp = false;
                            _disconnectMissCount = 0;
                            alertMsg = "检测到外网副网卡已断开，已自动关闭 Clash TUN 防止流量泄漏到主网卡。";
                        }
                    }
                }
                else
                {
                    _disconnectMissCount = 0;
                }

                if (alertMsg == null && sample.Alert != null)
                {
                    alertMsg = HandleTrafficAlert(sample.Alert, settings, isSecMode);
                }

                WpfApp.Current?.Dispatcher.Invoke(() =>
                {
                    _traffic = sample.Snapshot;
                    if (latestStatus != null) _status = latestStatus;
                    if (latestTop != null) _topConsumers = latestTop;
                    if (alertMsg != null)
                    {
                        _mainWindow?.SetFeedback(new ApplyResult { Success = true, IsWarning = true, Message = alertMsg });
                        _trayIcon?.ShowBalloonTip(5000, "Clash 网络切换提醒", alertMsg, Forms.ToolTipIcon.Warning);
                    }
                    _mainWindow?.Render();
                    if (WpfApp.Current != null) RebuildTrayMenu(WpfApp.Current);
                });
            });
        }

        private static string HandleTrafficAlert(TrafficAlertEvent alert, TrafficSettings settings, bool isSecMode)
        {
            switch (alert.Kind)
            {
                case TrafficAlertKind.Daily80:
                    return $"提醒：今日副网卡流量已达 80%（{TrafficTracker.FormatBytes(alert.UsedBytes)} / {TrafficTracker.FormatBytes(alert.LimitBytes)}）。";
                case TrafficAlertKind.Daily100:
                    if (settings.AutoStopOnQuota && isSecMode && ClashVergeService.Shared.DisableClashTun())
                        return $"警告：今日副网卡流量已达限额，已自动关闭 Clash TUN！";
                    return $"警告：今日副网卡流量已达限额（{TrafficTracker.FormatBytes(alert.UsedBytes)} / {TrafficTracker.FormatBytes(alert.LimitBytes)}）！";
                case TrafficAlertKind.Monthly80:
                    return $"提醒：本周期副网卡流量已达 80%（{TrafficTracker.FormatBytes(alert.UsedBytes)} / {TrafficTracker.FormatBytes(alert.LimitBytes)}）。";
                case TrafficAlertKind.Monthly100:
                    if (settings.AutoStopOnQuota && isSecMode && ClashVergeService.Shared.DisableClashTun())
                        return $"警告：本周期副网卡流量已达限额，已自动关闭 Clash TUN！";
                    return $"警告：本周期副网卡流量已达限额（{TrafficTracker.FormatBytes(alert.UsedBytes)} / {TrafficTracker.FormatBytes(alert.LimitBytes)}）！";
                case TrafficAlertKind.Spike:
                    return $"大流量告警：副网卡持续高速消耗（约 {alert.SpeedMBps:F2} MB/s），请在「流量与排行」查看占用程序。";
                default:
                    return "";
            }
        }

        private static AdapterInfo? ResolveSelectedAdapter(List<AdapterInfo> adapters, TrafficSettings settings)
        {
            if (!string.IsNullOrEmpty(settings.SelectedAdapterName))
            {
                var matched = adapters.FirstOrDefault(a => string.Equals(a.Name, settings.SelectedAdapterName, StringComparison.OrdinalIgnoreCase));
                if (matched != null) return matched;
            }
            return adapters.FirstOrDefault(a => a.Kind == AdapterKind.UsbWifi || a.Kind == AdapterKind.AndroidRndis || a.Kind == AdapterKind.IphoneUsb)
                ?? adapters.FirstOrDefault();
        }

        private static LiveStatus BuildLiveStatus(List<AdapterInfo> adapters, AdapterInfo? selected)
        {
            var modeInfo = ClashVergeService.Shared.DetectMode();
            var primary = WindowsNetworkService.Shared.DetectPrimaryAdapter(adapters);
            var conflict = WindowsNetworkService.Shared.CheckSubnetConflict(primary, selected);
            bool clashRunning = ClashVergeService.Shared.IsClashRunning();
            var coreState = clashRunning ? ClashVergeService.Shared.QueryCoreState() : (null, null);

            return new LiveStatus
            {
                Mode = modeInfo.Mode,
                ModeFileValue = ClashVergeService.Shared.ReadModeFile(),
                ScriptsInSync = modeInfo.InSync,
                SelectedAdapter = selected,
                PrimaryAdapter = primary,
                AllAdapters = adapters,
                HasSubnetConflict = conflict.Conflict,
                ConflictDetail = conflict.Detail,
                ClashRunning = clashRunning,
                MihomoApiConnected = clashRunning && ClashVergeService.Shared.LastApiConnected,
                MihomoApiDetail = ClashVergeService.Shared.LastApiDetail,
                TunEnabled = coreState.Item1,
                CurrentNode = coreState.Item2,
                ClashDirFound = ClashVergeService.Shared.FindClashConfigDir() != null,
                IsAdmin = WindowsNetworkService.Shared.IsAdministrator(),
                LastUpdated = DateTime.Now
            };
        }

        private static void RefreshAllAsync()
        {
            Task.Run(() =>
            {
                var adapters = WindowsNetworkService.Shared.GetAllAdapters();
                var settings = TrafficTracker.Shared.CurrentSettings;
                var selected = ResolveSelectedAdapter(adapters, settings);
                var st = BuildLiveStatus(adapters, selected);
                var snap = TrafficTracker.Shared.Sample(selected).Snapshot;
                var top = st.ClashRunning ? ClashVergeService.Shared.FetchTopConsumers(5) : new List<TopConsumer>();

                WpfApp.Current?.Dispatcher.Invoke(() =>
                {
                    _status = st;
                    _traffic = snap;
                    _topConsumers = top;
                    _mainWindow?.Render();
                    if (WpfApp.Current != null) RebuildTrayMenu(WpfApp.Current);
                });
            });
        }

        private static void SwitchModeAsync(NetworkMode mode)
        {
            if (_isBusy) return;
            _isBusy = true;
            _mainWindow?.SetTestResults(new List<TestItem>(), false);
            _mainWindow?.SetBusy(true, mode == NetworkMode.Secondary ? "正在切换为外网副网卡模式…" : "正在切换为默认网络模式…");
            Task.Run(() =>
            {
                var res = ClashVergeService.Shared.ApplyMode(mode, _status.SelectedAdapter, restartClashIfRunning: true);
                var adapters = WindowsNetworkService.Shared.GetAllAdapters();
                var selected = ResolveSelectedAdapter(adapters, TrafficTracker.Shared.CurrentSettings);
                var st = BuildLiveStatus(adapters, selected);
                WpfApp.Current?.Dispatcher.Invoke(() =>
                {
                    _status = st;
                    _isBusy = false;
                    _mainWindow?.SetBusy(false);
                    _mainWindow?.SetFeedback(res);
                    if (WpfApp.Current != null) RebuildTrayMenu(WpfApp.Current);
                });
            });
        }

        private static void SelectAdapter(string name)
        {
            var st = TrafficTracker.Shared.CurrentSettings;
            st.SelectedAdapterName = name;
            TrafficTracker.Shared.UpdateSettings(st);
            RefreshAllAsync();
        }

        private static void SetMetricAsync(int? metric)
        {
            var sel = _status.SelectedAdapter;
            if (sel == null || _isBusy) return;
            _isBusy = true;
            _mainWindow?.SetBusy(true, "正在调整网卡跃点数…");
            Task.Run(() =>
            {
                var res = WindowsNetworkService.Shared.SetAdapterMetric(sel.Name, metric);
                var adapters = WindowsNetworkService.Shared.GetAllAdapters();
                var selected = ResolveSelectedAdapter(adapters, TrafficTracker.Shared.CurrentSettings);
                var st = BuildLiveStatus(adapters, selected);
                WpfApp.Current?.Dispatcher.Invoke(() =>
                {
                    _status = st;
                    _isBusy = false;
                    _mainWindow?.SetBusy(false);
                    _mainWindow?.SetFeedback(res);
                });
            });
        }

        private static void WriteMerge()
        {
            var res = ClashVergeService.Shared.EnsureMergeYamlExclusions(_status.SelectedAdapter?.SubnetCidr);
            _mainWindow?.SetFeedback(res);
        }

        private static void RestartClashAsync()
        {
            if (_isBusy) return;
            _isBusy = true;
            _mainWindow?.SetTestResults(new List<TestItem>(), false);
            _mainWindow?.SetBusy(true, _status.ClashRunning ? "正在重启 Clash Verge…" : "正在启动 Clash Verge…");
            Task.Run(() =>
            {
                var res = ClashVergeService.Shared.StartOrRestartClash(_status.Mode, _status.SelectedAdapter);
                Thread.Sleep(1500);
                var adapters = WindowsNetworkService.Shared.GetAllAdapters();
                var selected = ResolveSelectedAdapter(adapters, TrafficTracker.Shared.CurrentSettings);
                var st = BuildLiveStatus(adapters, selected);
                WpfApp.Current?.Dispatcher.Invoke(() =>
                {
                    _status = st;
                    _isBusy = false;
                    _mainWindow?.SetBusy(false);
                    _mainWindow?.SetFeedback(res);
                });
            });
        }

        private static void RunTestsAsync()
        {
            if (_isBusy) return;
            _isBusy = true;
            _mainWindow?.SetBusy(true, "正在测试网络连通性…");
            var host = TrafficTracker.Shared.CurrentSettings.IntranetTestHost;
            Task.Run(() =>
            {
                var items = ClashVergeService.Shared.RunNetworkTest(_status.SelectedAdapter, host);
                WpfApp.Current?.Dispatcher.Invoke(() =>
                {
                    _isBusy = false;
                    _mainWindow?.SetBusy(false);
                    _mainWindow?.SetTestResults(items, true);
                });
            });
        }

        private static void RefreshTopAsync()
        {
            Task.Run(() =>
            {
                var top = ClashVergeService.Shared.FetchTopConsumers(5);
                WpfApp.Current?.Dispatcher.Invoke(() =>
                {
                    _topConsumers = top;
                    _mainWindow?.Render();
                });
            });
        }

        private static void ClearTopConsumers()
        {
            ClashVergeService.Shared.ClearSessionConsumers();
            _topConsumers = new List<TopConsumer>();
            _mainWindow?.SetFeedback(new ApplyResult { Success = true, Message = "已清空本次会话耗流排行。" });
        }

        private static void CloseConsumerAsync(TopConsumer consumer)
        {
            Task.Run(() =>
            {
                bool ok = ClashVergeService.Shared.CloseConnections(consumer.ConnectionIds);
                Thread.Sleep(250);
                var top = ClashVergeService.Shared.FetchTopConsumers(5);
                WpfApp.Current?.Dispatcher.Invoke(() =>
                {
                    _topConsumers = top;
                    _mainWindow?.SetFeedback(new ApplyResult { Success = ok, Message = ok ? $"已断开「{consumer.Host}」的连接。" : "断开连接失败，请确认 Clash Verge 正在运行。" });
                });
            });
        }

        private static void UpdateSettings(TrafficSettings s)
        {
            bool prevWhitelist = TrafficTracker.Shared.CurrentSettings.WhitelistDirectFallback;
            TrafficTracker.Shared.UpdateSettings(s);
            _traffic = TrafficTracker.Shared.CurrentSnapshot();
            _mainWindow?.Render();
            if (prevWhitelist != s.WhitelistDirectFallback)
            {
                if (_status.Mode == NetworkMode.Secondary)
                {
                    SwitchModeAsync(NetworkMode.Secondary);
                }
                else
                {
                    _mainWindow?.SetFeedback(new ApplyResult
                    {
                        Success = true,
                        Message = "已保存副网卡白名单直连兜底设置，下次切换到外网副网卡模式时自动生效。"
                    });
                }
            }
        }

        private static void ResetToday()
        {
            TrafficTracker.Shared.ResetToday();
            ClashVergeService.Shared.ClearSessionConsumers();
            _topConsumers = new List<TopConsumer>();
            _traffic = TrafficTracker.Shared.CurrentSnapshot();
            _mainWindow?.SetFeedback(new ApplyResult { Success = true, Message = "已清零今日流量统计。" });
        }

        private static void ResetAll()
        {
            TrafficTracker.Shared.ResetAll();
            ClashVergeService.Shared.ClearSessionConsumers();
            _topConsumers = new List<TopConsumer>();
            _traffic = TrafficTracker.Shared.CurrentSnapshot();
            _mainWindow?.SetFeedback(new ApplyResult { Success = true, Message = "已重置全部历史流量记录。" });
        }

        private static void CheckForUpdatesAsync(bool manual)
        {
            if (_isCheckingUpdate) return;
            var today = DateTime.Now.ToString("yyyy-MM-dd");
            var settings = TrafficTracker.Shared.CurrentSettings;

            if (!manual)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (now - settings.LastUpdateCheckTimestamp < 6 * 3600) return;
                settings.LastUpdateCheckTimestamp = now;
                settings.LastUpdateCheckDate = today;
                TrafficTracker.Shared.UpdateSettings(settings);
            }
            else if (_availableUpdate != null)
            {
                OpenUpdateDialog(_availableUpdate);
                return;
            }
            else
            {
                _mainWindow?.SetFeedback(new ApplyResult { Success = true, Message = "正在检查新版本…" });
            }

            _isCheckingUpdate = true;
            if (WpfApp.Current != null) RebuildTrayMenu(WpfApp.Current);

            Task.Run(async () =>
            {
                var res = await UpdateChecker.Shared.CheckForUpdatesAsync();
                WpfApp.Current?.Dispatcher.Invoke(() =>
                {
                    _isCheckingUpdate = false;
                    if (res.IsAvailable && res.Release != null)
                    {
                        _availableUpdate = res.Release;
                        _mainWindow?.SetAvailableUpdate(res.Release);
                        if (manual || !string.Equals(res.Release.Version, TrafficTracker.Shared.CurrentSettings.SkippedUpdateVersion, StringComparison.Ordinal))
                        {
                            OpenUpdateDialog(res.Release);
                        }
                    }
                    else if (manual)
                    {
                        if (!string.IsNullOrEmpty(res.ErrorMessage))
                        {
                            _mainWindow?.SetFeedback(new ApplyResult { Success = false, IsWarning = true, Message = res.ErrorMessage! });
                        }
                        else
                        {
                            _availableUpdate = null;
                            _mainWindow?.SetAvailableUpdate(null);
                            _mainWindow?.SetFeedback(new ApplyResult { Success = true, Message = $"当前已是最新版本 v{res.CurrentVersion}。" });
                        }
                    }
                    if (WpfApp.Current != null) RebuildTrayMenu(WpfApp.Current);
                });
            });
        }

        private static void OpenUpdateDialog(ReleaseInfo release)
        {
            ShowMainWindow();
            _mainWindow?.ShowUpdateDialog(
                release,
                onSkipVersion: ver =>
                {
                    var st = TrafficTracker.Shared.CurrentSettings;
                    st.SkippedUpdateVersion = ver;
                    TrafficTracker.Shared.UpdateSettings(st);
                    _availableUpdate = null;
                    _mainWindow?.SetAvailableUpdate(null);
                    if (WpfApp.Current != null) RebuildTrayMenu(WpfApp.Current);
                },
                onRequestShutdown: () =>
                {
                    if (_mainWindow != null) _mainWindow.AllowClose = true;
                    TrafficTracker.Shared.SaveNow();
                    WpfApp.Current?.Shutdown();
                    _ = Task.Delay(600).ContinueWith(_ => Environment.Exit(0));
                }
            );
        }

        private static void ToggleAutoLaunch(bool enabled)
        {
            try
            {
                WindowsNetworkService.Shared.SetAutoLaunch(enabled);
                _mainWindow?.SetFeedback(new ApplyResult { Success = true, Message = enabled ? "已开启登录 Windows 自动启动（仅驻留系统托盘）。" : "已关闭登录 Windows 自动启动。" });
            }
            catch (Exception ex)
            {
                _mainWindow?.SetFeedback(new ApplyResult { Success = false, Message = $"设置开机自启失败：{ex.Message}" });
            }
        }

        private static Icon? LoadTrayIcon()
        {
            try
            {
                using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AppIcon.ico");
                if (stream == null) return null;
                return new Icon(stream);
            }
            catch
            {
                return null;
            }
        }
    }
}
