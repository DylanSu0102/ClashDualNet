using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using ClashNetSwitcher.Models;
using ClashNetSwitcher.Services;

using Wpf = System.Windows;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfImage = System.Windows.Controls.Image;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace ClashNetSwitcher.UI
{
    public sealed class MainWindow : Window
    {
        // Theme palette (clean modern Win11 light)
        private static readonly WpfBrush BgCanvas = Brush("#F4F6F9");
        private static readonly WpfBrush CardBg = Brush("#FFFFFF");
        private static readonly WpfBrush CardBorder = Brush("#E2E8F0");
        private static readonly WpfBrush TextPrimary = Brush("#0F172A");
        private static readonly WpfBrush TextSecondary = Brush("#64748B");
        private static readonly WpfBrush AccentBlue = Brush("#2563EB");
        private static readonly WpfBrush AccentBlueSoft = Brush("#EFF6FF");
        private static readonly WpfBrush AccentOrange = Brush("#EA580C");
        private static readonly WpfBrush AccentOrangeSoft = Brush("#FFF7ED");
        private static readonly WpfBrush GreenOk = Brush("#16A34A");
        private static readonly WpfBrush GreenSoft = Brush("#F0FDF4");
        private static readonly WpfBrush RedErr = Brush("#DC2626");
        private static readonly WpfBrush RedSoft = Brush("#FEF2F2");
        private static readonly WpfBrush DividerBrush = Brush("#E8EDF3");

        private readonly Func<LiveStatus> _getStatus;
        private readonly Func<TrafficSnapshot> _getTraffic;
        private readonly Func<List<TopConsumer>> _getTopConsumers;
        private readonly Action _onRefresh;
        private readonly Action<NetworkMode> _onSwitchMode;
        private readonly Action<string> _onSelectAdapter;
        private readonly Action<int?> _onSetMetric;
        private readonly Action _onWriteMerge;
        private readonly Action _onRestartClash;
        private readonly Action _onRunTests;
        private readonly Action _onRefreshTop;
        private readonly Action _onClearTop;
        private readonly Action<TopConsumer> _onCloseConsumer;
        private readonly Action<TrafficSettings> _onUpdateSettings;
        private readonly Action _onResetToday;
        private readonly Action _onResetAll;
        private readonly Action<bool> _onToggleAutoLaunch;
        private readonly Action _onCheckUpdate;

        public bool AllowClose { get; set; }

        private AppTab _activeTab = AppTab.Overview;
        private readonly Grid _contentHost = new Grid();
        private readonly Button[] _tabButtons = new Button[3];

        // Header refs
        private readonly Ellipse _headerDot = new Ellipse { Width = 7, Height = 7 };
        private readonly TextBlock _headerModeText = new TextBlock();
        private ReleaseInfo? _availableUpdate;
        private Button? _updateBtn;

        // Feedback / busy
        private readonly Border _feedbackBanner = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        private readonly TextBlock _feedbackText = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap };

        private bool _isBusy;
        private string _busyLabel = "";
        private ApplyResult? _feedback;
        private List<TestItem> _testItems = new List<TestItem>();
        private DateTime? _lastTestTime;
        private bool _showTests;

        public MainWindow(
            Func<LiveStatus> getStatus,
            Func<TrafficSnapshot> getTraffic,
            Func<List<TopConsumer>> getTopConsumers,
            Action onRefresh,
            Action<NetworkMode> onSwitchMode,
            Action<string> onSelectAdapter,
            Action<int?> onSetMetric,
            Action onWriteMerge,
            Action onRestartClash,
            Action onRunTests,
            Action onRefreshTop,
            Action onClearTop,
            Action<TopConsumer> onCloseConsumer,
            Action<TrafficSettings> onUpdateSettings,
            Action onResetToday,
            Action onResetAll,
            Action<bool> onToggleAutoLaunch,
            Action onCheckUpdate)
        {
            _getStatus = getStatus;
            _getTraffic = getTraffic;
            _getTopConsumers = getTopConsumers;
            _onRefresh = onRefresh;
            _onSwitchMode = onSwitchMode;
            _onSelectAdapter = onSelectAdapter;
            _onSetMetric = onSetMetric;
            _onWriteMerge = onWriteMerge;
            _onRestartClash = onRestartClash;
            _onRunTests = onRunTests;
            _onRefreshTop = onRefreshTop;
            _onClearTop = onClearTop;
            _onCloseConsumer = onCloseConsumer;
            _onUpdateSettings = onUpdateSettings;
            _onResetToday = onResetToday;
            _onResetAll = onResetAll;
            _onToggleAutoLaunch = onToggleAutoLaunch;
            _onCheckUpdate = onCheckUpdate;

            Title = "ClashDualNet — Clash 双网切换 (Windows)";
            Width = 656;
            Height = 785;
            ResizeMode = ResizeMode.CanMinimize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = BgCanvas;
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI, Sans-Serif");
            Icon = LoadWindowIcon();

            Closing += (s, e) =>
            {
                if (!AllowClose)
                {
                    e.Cancel = true;
                    Hide();
                }
            };

            Content = BuildRootLayout();
            Render();
        }

        public void SetTab(AppTab tab)
        {
            _activeTab = tab;
            Render();
        }

        public void SetBusy(bool busy, string label = "")
        {
            _isBusy = busy;
            _busyLabel = label;
            Render();
        }

        public void SetFeedback(ApplyResult? fb)
        {
            _feedback = fb;
            Render();
        }

        public void SetTestResults(List<TestItem> items, bool show)
        {
            _testItems = items;
            _showTests = show;
            _lastTestTime = show ? DateTime.Now : null;
            Render();
        }

        public void Render()
        {
            var status = _getStatus();
            var traffic = _getTraffic();

            // Header update
            var isSecondary = status.Mode == NetworkMode.Secondary;
            _headerDot.Fill = isSecondary ? AccentBlue : AccentOrange;
            var badge = isSecondary ? "外网副网卡（USB / USB Wi-Fi）" : "默认网络（主网卡）";
            _headerModeText.Text = $"当前：{badge}" + (status.ScriptsInSync ? "" : "（脚本未同步）");
            _headerModeText.Foreground = isSecondary ? AccentBlue : AccentOrange;

            // Tab buttons style
            for (int i = 0; i < 3; i++)
            {
                bool active = (int)_activeTab == i;
                _tabButtons[i].Background = active ? AccentBlue : Brushes.Transparent;
                _tabButtons[i].Foreground = active ? Brushes.White : TextPrimary;
                _tabButtons[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }

            // Tab body (NO ScrollViewer — crisp fixed layout)
            _contentHost.Children.Clear();
            switch (_activeTab)
            {
                case AppTab.Overview:
                    _contentHost.Children.Add(BuildOverviewTab(status, traffic));
                    break;
                case AppTab.Traffic:
                    _contentHost.Children.Add(BuildTrafficTab(status, traffic));
                    break;
                case AppTab.Settings:
                    _contentHost.Children.Add(BuildSettingsTab(status));
                    break;
            }

            // Feedback / busy bar
            if (_isBusy)
            {
                _feedbackBanner.Background = CardBg;
                _feedbackBanner.BorderBrush = CardBorder;
                _feedbackText.Foreground = TextSecondary;
                _feedbackText.Text = $"⏳ {_busyLabel}";
                _feedbackBanner.Visibility = Visibility.Visible;
            }
            else if (_feedback != null)
            {
                if (!_feedback.Success)
                {
                    _feedbackBanner.Background = RedSoft;
                    _feedbackBanner.BorderBrush = Brush("#FCA5A5");
                    _feedbackText.Foreground = RedErr;
                    _feedbackText.Text = $"✖ {_feedback.Message}";
                }
                else if (_feedback.IsWarning)
                {
                    _feedbackBanner.Background = AccentOrangeSoft;
                    _feedbackBanner.BorderBrush = Brush("#FDBA74");
                    _feedbackText.Foreground = AccentOrange;
                    _feedbackText.Text = $"⚠ {_feedback.Message}";
                }
                else
                {
                    _feedbackBanner.Background = GreenSoft;
                    _feedbackBanner.BorderBrush = Brush("#86EFAC");
                    _feedbackText.Foreground = GreenOk;
                    _feedbackText.Text = $"✔ {_feedback.Message}";
                }
                _feedbackBanner.Visibility = Visibility.Visible;
            }
            else
            {
                _feedbackBanner.Visibility = Visibility.Collapsed;
            }
        }

        private UIElement BuildRootLayout()
        {
            var root = new Grid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Header
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Tabs
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Body
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Feedback
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Footer

            var header = BuildHeader();
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            var tabs = BuildTabBar();
            Grid.SetRow(tabs, 1);
            root.Children.Add(tabs);

            Grid.SetRow(_contentHost, 2);
            root.Children.Add(_contentHost);

            _feedbackBanner.Child = _feedbackText;
            Grid.SetRow(_feedbackBanner, 3);
            root.Children.Add(_feedbackBanner);

            var footer = new TextBlock
            {
                Text = "支持 USB 无线网卡 / Android USB 共享 / iPhone USB · 关闭窗口后驻留右下角系统托盘。",
                FontSize = 10.5,
                Foreground = TextSecondary,
                HorizontalAlignment = Wpf.HorizontalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 0)
            };
            Grid.SetRow(footer, 4);
            root.Children.Add(footer);

            return root;
        }

        private UIElement BuildHeader()
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var img = new WpfImage
            {
                Source = LoadWindowIcon(),
                Width = 44,
                Height = 44,
                Margin = new Thickness(0, 0, 12, 0)
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            Grid.SetColumn(img, 0);
            grid.Children.Add(img);

            var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var topRow = new StackPanel { Orientation = WpfOrientation.Horizontal };
            topRow.Children.Add(new TextBlock
            {
                Text = "Clash 网络切换",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                VerticalAlignment = VerticalAlignment.Center
            });
            topRow.Children.Add(new Border
            {
                Background = AccentBlueSoft,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(8, 1, 0, 0),
                Child = new TextBlock { Text = "Windows 通用版", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = AccentBlue }
            });
            topRow.Children.Add(new TextBlock
            {
                Text = $"v{UpdateChecker.Shared.CurrentVersion}",
                FontSize = 10.5,
                Foreground = TextSecondary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 1, 0, 0)
            });
            titleStack.Children.Add(topRow);

            var statusRow = new StackPanel { Orientation = WpfOrientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
            _headerDot.Margin = new Thickness(0, 0, 6, 0);
            _headerDot.VerticalAlignment = VerticalAlignment.Center;
            statusRow.Children.Add(_headerDot);
            _headerModeText.FontSize = 11.5;
            _headerModeText.FontWeight = FontWeights.Medium;
            statusRow.Children.Add(_headerModeText);
            titleStack.Children.Add(statusRow);

            Grid.SetColumn(titleStack, 1);
            grid.Children.Add(titleStack);

            var rightBtns = new StackPanel { Orientation = WpfOrientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _updateBtn = MakeButton("检查更新", isPrimary: false, onClick: _onCheckUpdate);
            _updateBtn.Padding = new Thickness(10, 6, 10, 6);
            _updateBtn.Margin = new Thickness(0, 0, 6, 0);
            UpdateHeaderUpdateButton();
            rightBtns.Children.Add(_updateBtn);

            var refreshBtn = MakeButton("↻ 刷新", isPrimary: false, onClick: _onRefresh);
            refreshBtn.Padding = new Thickness(12, 6, 12, 6);
            rightBtns.Children.Add(refreshBtn);
            Grid.SetColumn(rightBtns, 2);
            grid.Children.Add(rightBtns);

            return grid;
        }

        public void SetAvailableUpdate(ReleaseInfo? release)
        {
            _availableUpdate = release;
            UpdateHeaderUpdateButton();
        }

        private void UpdateHeaderUpdateButton()
        {
            if (_updateBtn == null) return;
            if (_availableUpdate != null)
            {
                _updateBtn.Content = $"↑ v{_availableUpdate.Version}";
                _updateBtn.Background = AccentBlue;
                _updateBtn.Foreground = WpfBrush.Equals(AccentBlue, Brushes.White) ? TextPrimary : Brushes.White;
                _updateBtn.BorderThickness = new Thickness(0);
            }
            else
            {
                _updateBtn.Content = "检查更新";
                _updateBtn.Background = CardBg;
                _updateBtn.Foreground = TextPrimary;
                _updateBtn.BorderBrush = CardBorder;
                _updateBtn.BorderThickness = new Thickness(1);
            }
        }

        public void ShowUpdateDialog(ReleaseInfo release, Action<string> onSkipVersion, Action onRequestShutdown)
        {
            var dlg = new Window
            {
                Title = $"发现新版本 v{release.Version}",
                Width = 480,
                Height = 360,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = IsVisible ? this : null,
                Background = BgCanvas,
                FontFamily = FontFamily,
                Icon = Icon
            };

            var root = new Grid { Margin = new Thickness(18) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var head = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            head.Children.Add(new TextBlock { Text = $"发现新版本 v{release.Version}", FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary });
            head.Children.Add(new TextBlock { Text = $"当前版本 v{UpdateChecker.Shared.CurrentVersion}  →  v{release.Version}", FontSize = 11.5, Foreground = TextSecondary, Margin = new Thickness(0, 3, 0, 0) });
            Grid.SetRow(head, 0);
            root.Children.Add(head);

            var notesLabel = new TextBlock { Text = "更新内容", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = TextSecondary, Margin = new Thickness(0, 0, 0, 4) };
            Grid.SetRow(notesLabel, 1);
            root.Children.Add(notesLabel);

            var notesBox = new TextBox
            {
                Text = string.IsNullOrWhiteSpace(release.Notes) ? "常规改进与问题修复。" : release.Notes,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = CardBg,
                BorderBrush = CardBorder,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8),
                FontSize = 11.5,
                Foreground = TextPrimary
            };
            Grid.SetRow(notesBox, 2);
            root.Children.Add(notesBox);

            var progPanel = new StackPanel { Margin = new Thickness(0, 10, 0, 8), Visibility = Visibility.Collapsed };
            var progBar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 8 };
            var progText = new TextBlock { FontSize = 11, Foreground = TextSecondary, Margin = new Thickness(0, 4, 0, 0) };
            progPanel.Children.Add(progBar);
            progPanel.Children.Add(progText);
            Grid.SetRow(progPanel, 3);
            root.Children.Add(progPanel);

            var btnRow = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            var leftBtns = new StackPanel { Orientation = WpfOrientation.Horizontal, HorizontalAlignment = Wpf.HorizontalAlignment.Left };
            var rightBtnsDlg = new StackPanel { Orientation = WpfOrientation.Horizontal, HorizontalAlignment = Wpf.HorizontalAlignment.Right };

            bool isUpdating = false;
            dlg.Closing += (s, e) => { if (isUpdating) e.Cancel = true; };

            Button? skipBtn = null, laterBtn = null, updateNowBtn = null;
            skipBtn = MakeButton("跳过此版本", isPrimary: false, () => { onSkipVersion(release.Version); dlg.Close(); });
            skipBtn.Margin = new Thickness(0, 0, 6, 0);
            var ghBtn = MakeButton("GitHub", isPrimary: false, () =>
            {
                try { Process.Start(new ProcessStartInfo { FileName = release.HtmlUrl, UseShellExecute = true }); } catch { }
            });
            leftBtns.Children.Add(skipBtn);
            leftBtns.Children.Add(ghBtn);

            laterBtn = MakeButton("稍后", isPrimary: false, () => dlg.Close());
            laterBtn.Margin = new Thickness(0, 0, 6, 0);
            updateNowBtn = MakeButton("立即下载并更新", isPrimary: true, () =>
            {
                isUpdating = true;
                btnRow.Visibility = Visibility.Collapsed;
                progPanel.Visibility = Visibility.Visible;
                progBar.Value = 0;
                progText.Foreground = TextSecondary;
                progText.Text = "准备下载更新…";

                _ = Task.Run(async () =>
                {
                    var res = await UpdateChecker.Shared.DownloadAndApplyAsync(
                        release,
                        (frac, msg) => Dispatcher.Invoke(() => { progBar.Value = frac; progText.Text = msg; }),
                        () => Dispatcher.Invoke(() => { isUpdating = false; dlg.Close(); onRequestShutdown(); })
                    );
                    Dispatcher.Invoke(() =>
                    {
                        if (!res.Success || res.IsWarning)
                        {
                            isUpdating = false;
                            btnRow.Visibility = Visibility.Visible;
                            progText.Text = res.Message;
                            progText.Foreground = RedErr;
                            if (updateNowBtn != null) { updateNowBtn.IsEnabled = true; updateNowBtn.Content = "重试更新"; }
                            SetFeedback(res);
                        }
                    });
                });
            });
            rightBtnsDlg.Children.Add(laterBtn);
            rightBtnsDlg.Children.Add(updateNowBtn);
            btnRow.Children.Add(leftBtns);
            btnRow.Children.Add(rightBtnsDlg);
            Grid.SetRow(btnRow, 4);
            root.Children.Add(btnRow);

            dlg.Content = root;
            dlg.ShowDialog();
        }

        private UIElement BuildTabBar()
        {
            var border = new Border
            {
                Background = Brush("#E9EEF5"),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(3),
                Margin = new Thickness(0, 0, 0, 12)
            };
            var grid = new Grid();
            string[] titles = { "总览与切换", "流量与排行", "网卡与限额" };
            for (int i = 0; i < 3; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var tab = (AppTab)i;
                var btn = new Button
                {
                    Content = titles[i],
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(8, 6, 8, 6),
                    FontSize = 12,
                    Cursor = Cursors.Hand,
                    Style = MakeRoundedButtonStyle(6)
                };
                btn.Click += (s, e) =>
                {
                    _activeTab = tab;
                    if (tab == AppTab.Traffic) _onRefreshTop();
                    Render();
                };
                _tabButtons[i] = btn;
                Grid.SetColumn(btn, i);
                grid.Children.Add(btn);
            }
            border.Child = grid;
            return border;
        }

        // MARK: - Tab 1: Overview

        private UIElement BuildOverviewTab(LiveStatus status, TrafficSnapshot traffic)
        {
            var stack = new StackPanel();

            // Secondary adapter picker bar
            var pickerCard = MakeCard(10);
            pickerCard.Margin = new Thickness(0, 0, 0, 7);
            var pickerStack = new StackPanel();
            pickerStack.Children.Add(new TextBlock { Text = "外网副网卡（支持 USB 无线网卡 / Android USB / iPhone USB）", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = TextSecondary, Margin = new Thickness(0, 0, 0, 6) });

            var pickerRow = new Grid();
            pickerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pickerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var combo = new ComboBox { Height = 28, FontSize = 11.5, VerticalContentAlignment = VerticalAlignment.Center };
            foreach (var a in status.AllAdapters)
            {
                combo.Items.Add(new ComboBoxItem { Content = a.DisplayLabel, Tag = a.Name });
            }
            if (status.SelectedAdapter != null)
            {
                for (int i = 0; i < combo.Items.Count; i++)
                {
                    if ((combo.Items[i] as ComboBoxItem)?.Tag as string == status.SelectedAdapter.Name)
                    {
                        combo.SelectedIndex = i;
                        break;
                    }
                }
            }
            combo.SelectionChanged += (s, e) =>
            {
                if (combo.SelectedItem is ComboBoxItem ci && ci.Tag is string name && name != status.SelectedAdapter?.Name)
                {
                    _onSelectAdapter(name);
                }
            };
            Grid.SetColumn(combo, 0);
            pickerRow.Children.Add(combo);

            var metBtn = MakeButton("设为副网卡 (Metric=500)", isPrimary: false, () => _onSetMetric(500));
            metBtn.Margin = new Thickness(8, 0, 0, 0);
            metBtn.Padding = new Thickness(10, 4, 10, 4);
            metBtn.FontSize = 11;
            metBtn.IsEnabled = status.SelectedAdapter != null;
            Grid.SetColumn(metBtn, 1);
            pickerRow.Children.Add(metBtn);
            pickerStack.Children.Add(pickerRow);

            if (status.HasSubnetConflict && !string.IsNullOrEmpty(status.ConflictDetail))
            {
                pickerStack.Children.Add(new Border
                {
                    Background = AccentOrangeSoft,
                    BorderBrush = Brush("#FDBA74"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 5, 8, 5),
                    Margin = new Thickness(0, 6, 0, 0),
                    Child = new TextBlock { Text = $"⚠ {status.ConflictDetail}", FontSize = 10.5, Foreground = AccentOrange, TextWrapping = TextWrapping.Wrap }
                });
            }
            pickerCard.Child = pickerStack;
            stack.Children.Add(pickerCard);

            // Side-by-side mode cards
            var modeGrid = new Grid { Margin = new Thickness(0, 0, 0, 7) };
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var c1 = BuildModeCard(
                NetworkMode.Secondary,
                status.Mode == NetworkMode.Secondary && status.ScriptsInSync,
                "外网副网卡模式",
                "所有代理强制走所选 USB / USB 无线网卡，不抢公司默认路由并开启断线保护。",
                AccentBlue, AccentBlueSoft);
            Grid.SetColumn(c1, 0);
            modeGrid.Children.Add(c1);

            var c2 = BuildModeCard(
                NetworkMode.Default,
                status.Mode == NetworkMode.Default && status.ScriptsInSync,
                "默认网络模式",
                "解除副网卡绑定，Clash 代理直接走系统主网卡（公司/家庭 Wi-Fi），暂停断线保护。",
                AccentOrange, AccentOrangeSoft);
            Grid.SetColumn(c2, 2);
            modeGrid.Children.Add(c2);
            stack.Children.Add(modeGrid);

            // Compact traffic card
            var trafficCard = MakeCard(10);
            trafficCard.Margin = new Thickness(0, 0, 0, 7);
            var tStack = new StackPanel();
            var tHeader = new Grid();
            tHeader.Children.Add(new TextBlock { Text = $"副网卡流量统计 ({status.SelectedAdapter?.Name ?? "未选择"})", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = TextSecondary });
            var detailLink = MakeLinkButton("详情 →", () => { _activeTab = AppTab.Traffic; _onRefreshTop(); Render(); });
            detailLink.HorizontalAlignment = Wpf.HorizontalAlignment.Right;
            tHeader.Children.Add(detailLink);
            tStack.Children.Add(tHeader);

            var tRow = new Grid { Margin = new Thickness(0, 6, 0, 4) };
            tRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            tRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            tRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var todayStack = new StackPanel { Margin = new Thickness(0, 0, 18, 0) };
            todayStack.Children.Add(new TextBlock { Text = "今日已用", FontSize = 10, Foreground = TextSecondary });
            todayStack.Children.Add(new TextBlock { Text = TrafficTracker.FormatBytes(traffic.TodayTotal), FontSize = 16, FontWeight = FontWeights.Bold, Foreground = QuotaBrush(traffic.DailyRatio) });
            Grid.SetColumn(todayStack, 0);
            tRow.Children.Add(todayStack);

            var cycleStack = new StackPanel();
            cycleStack.Children.Add(new TextBlock { Text = $"本周期 ({traffic.CycleStartLabel}起)", FontSize = 10, Foreground = TextSecondary });
            cycleStack.Children.Add(new TextBlock { Text = TrafficTracker.FormatBytes(traffic.CycleTotal), FontSize = 16, FontWeight = FontWeights.Bold, Foreground = TextPrimary });
            Grid.SetColumn(cycleStack, 1);
            tRow.Children.Add(cycleStack);

            var spdStack = new StackPanel { HorizontalAlignment = Wpf.HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            spdStack.Children.Add(new TextBlock { Text = $"↓ {TrafficTracker.FormatSpeed(traffic.RxBytesPerSec)}", FontSize = 11, Foreground = GreenOk, HorizontalAlignment = Wpf.HorizontalAlignment.Right });
            spdStack.Children.Add(new TextBlock { Text = $"↑ {TrafficTracker.FormatSpeed(traffic.TxBytesPerSec)}", FontSize = 11, Foreground = AccentBlue, HorizontalAlignment = Wpf.HorizontalAlignment.Right });
            Grid.SetColumn(spdStack, 2);
            tRow.Children.Add(spdStack);
            tStack.Children.Add(tRow);

            var settings = TrafficTracker.Shared.CurrentSettings;
            if (traffic.DailyRatio.HasValue)
            {
                var limitBytes = (ulong)(settings.DailyLimitMB * 1_048_576.0);
                tStack.Children.Add(BuildProgressBar(traffic.DailyRatio.Value, "今日限额进度", $"{(int)Math.Min(traffic.DailyRatio.Value * 100, 999)}% · 上限 {TrafficTracker.FormatBytes(limitBytes)}"));
            }
            trafficCard.Child = tStack;
            stack.Children.Add(trafficCard);

            // Live status card
            var statusCard = MakeCard(10);
            statusCard.Margin = new Thickness(0, 0, 0, 7);
            var sStack = new StackPanel();
            sStack.Children.Add(new TextBlock { Text = "实时状态", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = TextSecondary, Margin = new Thickness(0, 0, 0, 6) });

            var selText = status.SelectedAdapter != null
                ? $"{status.SelectedAdapter.Name} · {(status.SelectedAdapter.IPv4 ?? "无IP")}"
                  + (string.IsNullOrEmpty(status.SelectedAdapter.Ssid) ? "" : $" · {status.SelectedAdapter.Ssid}")
                  + (status.SelectedAdapter.Metric.HasValue ? $" · M:{status.SelectedAdapter.Metric}" : "")
                : "未选择";
            var selColor = (status.SelectedAdapter?.IsUp == true && !string.IsNullOrEmpty(status.SelectedAdapter.IPv4)) ? GreenOk : TextSecondary;

            var priText = status.PrimaryAdapter != null
                ? $"{status.PrimaryAdapter.Name} → {status.PrimaryAdapter.Gateway ?? "无网关"}"
                : "未检测到";

            string clashText;
            WpfBrush clashColor;
            if (!status.ClashRunning)
            {
                clashText = "未运行";
                clashColor = TextSecondary;
            }
            else if (!status.MihomoApiConnected)
            {
                clashText = "运行中 · 控制接口未连通";
                clashColor = AccentOrange;
            }
            else
            {
                var parts = new List<string> { "运行中" };
                if (status.TunEnabled.HasValue) parts.Add(status.TunEnabled.Value ? "TUN 开" : "TUN 关");
                if (!string.IsNullOrEmpty(status.CurrentNode)) parts.Add(status.CurrentNode);
                clashText = string.Join(" · ", parts);
                clashColor = GreenOk;
            }

            var protectText = status.Mode == NetworkMode.Default
                ? "默认模式已暂停"
                : (settings.AutoProtectOnDisconnect ? "已启用（断线自动关 TUN）" : "已关闭");

            sStack.Children.Add(MakeStatusRow("所选副网卡", selText, selColor));
            sStack.Children.Add(MakeDivider());
            sStack.Children.Add(MakeStatusRow("系统默认主网卡", priText, TextPrimary));
            sStack.Children.Add(MakeDivider());
            sStack.Children.Add(MakeStatusRow("Clash Verge", clashText, clashColor));
            sStack.Children.Add(MakeDivider());
            sStack.Children.Add(MakeStatusRow("断线防泄漏保护", protectText, status.Mode == NetworkMode.Secondary && settings.AutoProtectOnDisconnect ? GreenOk : AccentOrange));
            statusCard.Child = sStack;
            stack.Children.Add(statusCard);

            // Action buttons
            var btnGrid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var restartBtn = MakeButton(status.ClashRunning ? "↻ 重启 Clash Verge" : "▶ 启动 Clash Verge", isPrimary: true, _onRestartClash);
            restartBtn.Padding = new Thickness(0, 9, 0, 9);
            restartBtn.IsEnabled = !_isBusy;
            Grid.SetColumn(restartBtn, 0);
            btnGrid.Children.Add(restartBtn);

            var testBtn = MakeButton("⚡ 测试当前网络", isPrimary: false, _onRunTests);
            testBtn.Padding = new Thickness(0, 9, 0, 9);
            testBtn.IsEnabled = !_isBusy;
            Grid.SetColumn(testBtn, 2);
            btnGrid.Children.Add(testBtn);
            stack.Children.Add(btnGrid);

            if (_showTests && _testItems.Count > 0)
            {
                stack.Children.Add(BuildTestResultsCard());
            }

            return stack;
        }

        private UIElement BuildModeCard(NetworkMode mode, bool selected, string title, string desc, WpfBrush accent, WpfBrush softBg)
        {
            var border = new Border
            {
                Background = selected ? softBg : CardBg,
                BorderBrush = selected ? accent : CardBorder,
                BorderThickness = new Thickness(selected ? 1.6 : 1),
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(12, 10, 12, 10),
                Cursor = Cursors.Hand
            };
            var s = new StackPanel();
            var top = new Grid();
            top.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary });
            top.Children.Add(new TextBlock
            {
                Text = selected ? "● 当前生效" : "○ 点击切换",
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = selected ? accent : TextSecondary,
                HorizontalAlignment = Wpf.HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            });
            s.Children.Add(top);
            s.Children.Add(new TextBlock { Text = desc, FontSize = 10.5, Foreground = TextSecondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) });
            border.Child = s;

            border.MouseLeftButtonUp += (sender, args) =>
            {
                if (!_isBusy) _onSwitchMode(mode);
            };
            return border;
        }

        private UIElement BuildTestResultsCard()
        {
            var card = MakeCard(8);
            var s = new StackPanel();
            var head = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            var timeNote = _lastTestTime.HasValue ? $" ({_lastTestTime.Value:HH:mm:ss})" : "";
            head.Children.Add(new TextBlock { Text = $"网络连通性测试结果{timeNote}", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = TextSecondary });
            var right = new StackPanel { Orientation = WpfOrientation.Horizontal, HorizontalAlignment = Wpf.HorizontalAlignment.Right };
            var retest = MakeLinkButton("重测", _onRunTests);
            retest.Margin = new Thickness(0, 0, 10, 0);
            right.Children.Add(retest);
            right.Children.Add(MakeLinkButton("收起", () => { _showTests = false; Render(); }));
            head.Children.Add(right);
            s.Children.Add(head);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            int rows = (_testItems.Count + 1) / 2;
            for (int r = 0; r < rows; r++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }

            for (int i = 0; i < _testItems.Count; i++)
            {
                var item = _testItems[i];
                var cell = new Border
                {
                    Background = BgCanvas,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, i >= 2 ? 5 : 0, 0, 0),
                    ToolTip = $"{item.Name}：{item.Detail}"
                };
                var cellStack = new StackPanel();
                cellStack.Children.Add(new TextBlock
                {
                    Text = $"{(item.Ok ? "✔" : "✖")} {item.Name}",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = item.Ok ? GreenOk : RedErr,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                cellStack.Children.Add(new TextBlock
                {
                    Text = item.Detail,
                    FontSize = 9.5,
                    Foreground = TextSecondary,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                cell.Child = cellStack;
                Grid.SetRow(cell, i / 2);
                Grid.SetColumn(cell, (i % 2) == 0 ? 0 : 2);
                grid.Children.Add(cell);
            }

            s.Children.Add(grid);
            card.Child = s;
            return card;
        }

        // MARK: - Tab 2: Traffic & Top Consumers

        private UIElement BuildTrafficTab(LiveStatus status, TrafficSnapshot traffic)
        {
            var settings = TrafficTracker.Shared.CurrentSettings;
            var stack = new StackPanel();

            // 3 Metric Tiles
            var tileGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            for (int i = 0; i < 3; i++)
            {
                tileGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                if (i < 2) tileGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            }
            var t1 = MakeMetricTile("今日已用", TrafficTracker.FormatBytes(traffic.TodayTotal), $"↓{TrafficTracker.FormatCompactBytes(traffic.TodayRx)} ↑{TrafficTracker.FormatCompactBytes(traffic.TodayTx)}", QuotaBrush(traffic.DailyRatio));
            var t2 = MakeMetricTile($"本周期 ({traffic.CycleStartLabel}起)", TrafficTracker.FormatBytes(traffic.CycleTotal), $"↓{TrafficTracker.FormatCompactBytes(traffic.CycleRx)} ↑{TrafficTracker.FormatCompactBytes(traffic.CycleTx)}", QuotaBrush(traffic.MonthlyRatio));
            var t3 = MakeMetricTile("本次打开以来", TrafficTracker.FormatBytes(traffic.SessionTotal), $"↓{TrafficTracker.FormatSpeed(traffic.RxBytesPerSec)}", AccentBlue);
            Grid.SetColumn(t1, 0);
            Grid.SetColumn(t2, 2);
            Grid.SetColumn(t3, 4);
            tileGrid.Children.Add(t1);
            tileGrid.Children.Add(t2);
            tileGrid.Children.Add(t3);
            stack.Children.Add(tileGrid);

            // Side-by-side quota bars
            var quotaCard = MakeCard(10);
            quotaCard.Margin = new Thickness(0, 0, 0, 10);
            var qStack = new StackPanel();
            qStack.Children.Add(new TextBlock { Text = "流量限额进度", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = TextSecondary, Margin = new Thickness(0, 0, 0, 6) });
            var qGrid = new Grid();
            qGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            qGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            qGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            UIElement dBar = traffic.DailyRatio.HasValue
                ? BuildProgressBar(traffic.DailyRatio.Value, "今日限额", $"{TrafficTracker.FormatCompactBytes(traffic.TodayTotal)}/{TrafficTracker.FormatCompactBytes((ulong)(settings.DailyLimitMB * 1_048_576))} ({(int)Math.Min(traffic.DailyRatio.Value * 100, 999)}%)")
                : new TextBlock { Text = "今日限额：未设置", FontSize = 11, Foreground = TextSecondary };
            UIElement mBar = traffic.MonthlyRatio.HasValue
                ? BuildProgressBar(traffic.MonthlyRatio.Value, "月度限额", $"{TrafficTracker.FormatCompactBytes(traffic.CycleTotal)}/{TrafficTracker.FormatCompactBytes((ulong)(settings.MonthlyLimitMB * 1_048_576))} ({(int)Math.Min(traffic.MonthlyRatio.Value * 100, 999)}%)")
                : new TextBlock { Text = "月度限额：未设置", FontSize = 11, Foreground = TextSecondary };
            Grid.SetColumn(dBar, 0);
            Grid.SetColumn(mBar, 2);
            qGrid.Children.Add(dBar);
            qGrid.Children.Add(mBar);
            qStack.Children.Add(qGrid);
            quotaCard.Child = qStack;
            stack.Children.Add(quotaCard);

            // 7-day bar chart
            var chartCard = MakeCard(10);
            chartCard.Margin = new Thickness(0, 0, 0, 10);
            var chStack = new StackPanel();
            chStack.Children.Add(new TextBlock { Text = "最近 7 天副网卡流量趋势", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = TextSecondary, Margin = new Thickness(0, 0, 0, 6) });
            var barGrid = new Grid { Height = 96 };
            ulong maxVal = Math.Max(1UL, traffic.Last7Days.Select(p => p.TotalBytes).DefaultIfEmpty(0UL).Max());
            for (int i = 0; i < traffic.Last7Days.Count; i++)
            {
                barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var pt = traffic.Last7Days[i];
                double barH = Math.Max(4.0, (double)pt.TotalBytes / maxVal * 62.0);
                var col = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = Wpf.HorizontalAlignment.Center };
                col.Children.Add(new TextBlock { Text = pt.TotalBytes > 0 ? TrafficTracker.FormatCompactBytes(pt.TotalBytes) : "0", FontSize = 9, Foreground = TextSecondary, HorizontalAlignment = Wpf.HorizontalAlignment.Center });
                col.Children.Add(new Border
                {
                    Width = 34,
                    Height = barH,
                    CornerRadius = new CornerRadius(4),
                    Background = pt.IsToday ? AccentBlue : Brush("#93C5FD"),
                    Margin = new Thickness(0, 3, 0, 3)
                });
                col.Children.Add(new TextBlock { Text = pt.Label, FontSize = 10, FontWeight = pt.IsToday ? FontWeights.SemiBold : FontWeights.Normal, Foreground = pt.IsToday ? TextPrimary : TextSecondary, HorizontalAlignment = Wpf.HorizontalAlignment.Center });
                Grid.SetColumn(col, i);
                barGrid.Children.Add(col);
            }
            chStack.Children.Add(barGrid);
            chartCard.Child = chStack;
            stack.Children.Add(chartCard);

            // Top 5 consumers
            var topCard = MakeCard(10);
            topCard.Margin = new Thickness(0, 0, 0, 10);
            var topStack = new StackPanel();
            var topHead = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            topHead.Children.Add(new TextBlock { Text = "本次会话耗流 Top 5 域名 / 进程（仅代理连接）", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = TextSecondary });
            var topActions = new StackPanel { Orientation = WpfOrientation.Horizontal, HorizontalAlignment = Wpf.HorizontalAlignment.Right };
            var clearTop = MakeLinkButton("清空", _onClearTop);
            clearTop.Margin = new Thickness(0, 0, 12, 0);
            topActions.Children.Add(clearTop);
            topActions.Children.Add(MakeLinkButton("刷新排行", _onRefreshTop));
            topHead.Children.Add(topActions);
            topStack.Children.Add(topHead);

            var consumers = _getTopConsumers();
            if (!status.ClashRunning)
            {
                topStack.Children.Add(new TextBlock { Text = "Clash Verge 当前未运行，启动后可查看实时耗流排行。", FontSize = 11, Foreground = TextSecondary, HorizontalAlignment = Wpf.HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 14) });
            }
            else if (!status.MihomoApiConnected && consumers.Count == 0)
            {
                var warnStack = new StackPanel { HorizontalAlignment = Wpf.HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 10) };
                warnStack.Children.Add(new TextBlock { Text = "已检测到 Clash Verge 运行，但暂未连上 Mihomo 控制接口（详见 app.log）。", FontSize = 11, Foreground = AccentOrange, HorizontalAlignment = Wpf.HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap });
                if (!string.IsNullOrWhiteSpace(status.MihomoApiDetail))
                {
                    warnStack.Children.Add(new TextBlock { Text = status.MihomoApiDetail, FontSize = 9.5, Foreground = TextSecondary, HorizontalAlignment = Wpf.HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 0) });
                }
                topStack.Children.Add(warnStack);
            }
            else if (consumers.Count == 0)
            {
                topStack.Children.Add(new TextBlock { Text = "已连接 Mihomo 内核，暂未捕捉到代理流量（访问外网后自动累计记录）。", FontSize = 11, Foreground = TextSecondary, HorizontalAlignment = Wpf.HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 14) });
            }
            else
            {
                for (int i = 0; i < consumers.Count; i++)
                {
                    var item = consumers[i];
                    var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var left = new StackPanel();
                    left.Children.Add(new TextBlock { Text = item.Host, FontSize = 11.5, FontWeight = FontWeights.Medium, Foreground = TextPrimary, TextTrimming = TextTrimming.CharacterEllipsis });
                    var subTxt = item.IsActive
                        ? $"{item.Process} · {item.Chain} · 活跃 {item.ConnectionIds.Count} 连接"
                        : $"{item.Process} · {item.Chain} · 已结束";
                    left.Children.Add(new TextBlock { Text = subTxt, FontSize = 9.5, Foreground = TextSecondary });
                    Grid.SetColumn(left, 0);
                    row.Children.Add(left);

                    var sizeLbl = new TextBlock { Text = TrafficTracker.FormatBytes(item.Total), FontSize = 11, FontWeight = FontWeights.Medium, Foreground = TextPrimary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
                    Grid.SetColumn(sizeLbl, 1);
                    row.Children.Add(sizeLbl);

                    var closeBtn = MakeButton(item.IsActive ? "断开" : "已结束", isPrimary: false, () => _onCloseConsumer(item));
                    closeBtn.Padding = new Thickness(8, 2, 8, 2);
                    closeBtn.FontSize = 10.5;
                    closeBtn.VerticalAlignment = VerticalAlignment.Center;
                    closeBtn.IsEnabled = item.IsActive;
                    if (!item.IsActive) closeBtn.Foreground = TextSecondary;
                    Grid.SetColumn(closeBtn, 2);
                    row.Children.Add(closeBtn);

                    topStack.Children.Add(row);
                    if (i < consumers.Count - 1) topStack.Children.Add(MakeDivider());
                }
            }
            topCard.Child = topStack;
            stack.Children.Add(topCard);

            // Reset buttons
            var resetGrid = new Grid();
            resetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            resetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            resetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var r1 = MakeButton("清零今日统计", isPrimary: false, _onResetToday);
            r1.Padding = new Thickness(0, 7, 0, 7);
            Grid.SetColumn(r1, 0);
            resetGrid.Children.Add(r1);
            var r2 = MakeButton("重置全部历史记录", isPrimary: false, _onResetAll);
            r2.Foreground = RedErr;
            r2.Padding = new Thickness(0, 7, 0, 7);
            Grid.SetColumn(r2, 2);
            resetGrid.Children.Add(r2);
            stack.Children.Add(resetGrid);

            return stack;
        }

        // MARK: - Tab 3: Adapter & Quotas

        private UIElement BuildSettingsTab(LiveStatus status)
        {
            var settings = TrafficTracker.Shared.CurrentSettings;
            var stack = new StackPanel();

            // Adapter & Routing Card
            var netCard = MakeCard(9);
            netCard.Margin = new Thickness(0, 0, 0, 8);
            var nStack = new StackPanel();
            nStack.Children.Add(new TextBlock { Text = "副网卡与双网隔离管理（USB Wi-Fi / USB 共享）", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = TextSecondary, Margin = new Thickness(0, 0, 0, 6) });
            var sel = status.SelectedAdapter;
            nStack.Children.Add(MakeStatusRow("当前选中网卡", sel != null ? $"{sel.Name} [{sel.KindBadge}]" : "未选择", sel != null ? TextPrimary : TextSecondary));
            nStack.Children.Add(MakeStatusRow("网卡信息 / 热点", sel != null ? $"{sel.Description}" + (string.IsNullOrEmpty(sel.Ssid) ? "" : $" · SSID: {sel.Ssid} ({sel.SignalPercent ?? 0}%)") : "-", TextSecondary));
            nStack.Children.Add(MakeStatusRow("当前 IPv4 跃点数", sel?.Metric.HasValue == true ? $"Metric = {sel.Metric}" : "未知", sel?.Metric >= 200 ? GreenOk : AccentOrange));

            var nBtns = new StackPanel { Orientation = WpfOrientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            var lowMet = MakeButton("设为低优先级 (Metric=500)", isPrimary: true, () => _onSetMetric(500));
            lowMet.Padding = new Thickness(10, 5, 10, 5);
            lowMet.FontSize = 11;
            lowMet.IsEnabled = sel != null;
            nBtns.Children.Add(lowMet);

            var autoMet = MakeButton("恢复自动跃点数", isPrimary: false, () => _onSetMetric(null));
            autoMet.Margin = new Thickness(8, 0, 0, 0);
            autoMet.Padding = new Thickness(10, 5, 10, 5);
            autoMet.FontSize = 11;
            autoMet.IsEnabled = sel != null;
            nBtns.Children.Add(autoMet);

            var mergeBtn = MakeButton("写入 TUN 内网排除规则", isPrimary: false, _onWriteMerge);
            mergeBtn.Margin = new Thickness(8, 0, 0, 0);
            mergeBtn.Padding = new Thickness(10, 5, 10, 5);
            mergeBtn.FontSize = 11;
            nBtns.Children.Add(mergeBtn);

            var logBtn = MakeButton("打开日志目录", isPrimary: false, () =>
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", AppLogger.DataDir) { UseShellExecute = true }); } catch { }
            });
            logBtn.Margin = new Thickness(8, 0, 0, 0);
            logBtn.Padding = new Thickness(10, 5, 10, 5);
            logBtn.FontSize = 11;
            nBtns.Children.Add(logBtn);
            nStack.Children.Add(nBtns);
            netCard.Child = nStack;
            stack.Children.Add(netCard);

            // Side-by-side Daily & Monthly Quota Cards
            var qRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            qRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            qRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            qRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var dCard = MakeCard(10);
            var dStack = new StackPanel();
            dStack.Children.Add(new TextBlock { Text = "每日副网卡流量限额", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = TextSecondary, Margin = new Thickness(0, 0, 0, 6) });
            var dPresets = new StackPanel { Orientation = WpfOrientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            foreach (var (lbl, mb) in new[] { ("500M", 500.0), ("1G", 1024.0), ("2G", 2048.0), ("5G", 5120.0), ("不限", 0.0) })
            {
                var p = MakePresetButton(lbl, Math.Abs(settings.DailyLimitMB - mb) < 0.5, () => { var s = TrafficTracker.Shared.CurrentSettings; s.DailyLimitMB = mb; _onUpdateSettings(s); });
                p.Margin = new Thickness(0, 0, 4, 0);
                dPresets.Children.Add(p);
            }
            dStack.Children.Add(dPresets);
            var dCustom = new Grid();
            dCustom.Children.Add(new TextBlock { Text = "自定义 (MB，0 不限)", FontSize = 11, Foreground = TextSecondary, VerticalAlignment = VerticalAlignment.Center });
            var dBox = new TextBox { Text = settings.DailyLimitMB.ToString("0"), Width = 78, Height = 24, HorizontalAlignment = Wpf.HorizontalAlignment.Right, VerticalContentAlignment = VerticalAlignment.Center };
            dBox.LostFocus += (s, e) => { if (double.TryParse(dBox.Text, out double v)) { var st = TrafficTracker.Shared.CurrentSettings; st.DailyLimitMB = Math.Max(0, v); _onUpdateSettings(st); } };
            dCustom.Children.Add(dBox);
            dStack.Children.Add(dCustom);
            dCard.Child = dStack;
            Grid.SetColumn(dCard, 0);
            qRow.Children.Add(dCard);

            var mCard = MakeCard(10);
            var mStack = new StackPanel();
            mStack.Children.Add(new TextBlock { Text = "月度账单周期与限额", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = TextSecondary, Margin = new Thickness(0, 0, 0, 6) });
            var mPresets = new StackPanel { Orientation = WpfOrientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            foreach (var (lbl, mb) in new[] { ("5G", 5120.0), ("10G", 10240.0), ("20G", 20480.0), ("50G", 51200.0), ("不限", 0.0) })
            {
                var p = MakePresetButton(lbl, Math.Abs(settings.MonthlyLimitMB - mb) < 0.5, () => { var s = TrafficTracker.Shared.CurrentSettings; s.MonthlyLimitMB = mb; _onUpdateSettings(s); });
                p.Margin = new Thickness(0, 0, 4, 0);
                mPresets.Children.Add(p);
            }
            mStack.Children.Add(mPresets);
            var mCustom = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            mCustom.Children.Add(new TextBlock { Text = "自定义 (GB)", FontSize = 11, Foreground = TextSecondary, VerticalAlignment = VerticalAlignment.Center });
            var mBox = new TextBox { Text = (settings.MonthlyLimitMB / 1024.0).ToString("0.##"), Width = 68, Height = 24, HorizontalAlignment = Wpf.HorizontalAlignment.Right, VerticalContentAlignment = VerticalAlignment.Center };
            mBox.LostFocus += (s, e) => { if (double.TryParse(mBox.Text, out double v)) { var st = TrafficTracker.Shared.CurrentSettings; st.MonthlyLimitMB = Math.Max(0, v * 1024.0); _onUpdateSettings(st); } };
            mCustom.Children.Add(mBox);
            mStack.Children.Add(mCustom);

            var rRow = new Grid();
            rRow.Children.Add(new TextBlock { Text = "每月重置日", FontSize = 11, Foreground = TextSecondary, VerticalAlignment = VerticalAlignment.Center });
            var rCombo = new ComboBox { Width = 104, Height = 24, HorizontalAlignment = Wpf.HorizontalAlignment.Right, FontSize = 11 };
            for (int day = 1; day <= 28; day++) rCombo.Items.Add(new ComboBoxItem { Content = $"每月 {day} 日", Tag = day });
            rCombo.SelectedIndex = Math.Clamp(settings.BillingResetDay - 1, 0, 27);
            rCombo.SelectionChanged += (s, e) => { if (rCombo.SelectedItem is ComboBoxItem ci && ci.Tag is int day) { var st = TrafficTracker.Shared.CurrentSettings; st.BillingResetDay = day; _onUpdateSettings(st); } };
            rRow.Children.Add(rCombo);
            mStack.Children.Add(rRow);
            mCard.Child = mStack;
            Grid.SetColumn(mCard, 2);
            qRow.Children.Add(mCard);
            stack.Children.Add(qRow);

            // Protection & preferences card
            var prefCard = MakeCard(10);
            var pStack = new StackPanel();
            pStack.Children.Add(new TextBlock { Text = "保护与偏好", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = TextSecondary, Margin = new Thickness(0, 0, 0, 6) });

            pStack.Children.Add(MakeToggle("副网卡断开 / 掉线时自动关闭 Clash TUN（防泄漏到主网）", settings.AutoProtectOnDisconnect, v => { var st = TrafficTracker.Shared.CurrentSettings; st.AutoProtectOnDisconnect = v; _onUpdateSettings(st); }));
            pStack.Children.Add(MakeDivider());
            pStack.Children.Add(MakeToggle("副网卡模式下未匹配规则强制直连（防软件升级偷跑流量）", settings.WhitelistDirectFallback, v => { var st = TrafficTracker.Shared.CurrentSettings; st.WhitelistDirectFallback = v; _onUpdateSettings(st); }));
            pStack.Children.Add(MakeDivider());
            pStack.Children.Add(MakeToggle("流量超额 100% 时自动关闭 Clash TUN（仅副网卡模式）", settings.AutoStopOnQuota, v => { var st = TrafficTracker.Shared.CurrentSettings; st.AutoStopOnQuota = v; _onUpdateSettings(st); }));
            pStack.Children.Add(MakeDivider());

            var spikeRow = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            var spikeCheck = MakeToggle("大流量偷跑告警（持续 10 秒超阈值）", settings.SpikeAlertEnabled, v => { var st = TrafficTracker.Shared.CurrentSettings; st.SpikeAlertEnabled = v; _onUpdateSettings(st); });
            spikeRow.Children.Add(spikeCheck);
            var thPanel = new StackPanel { Orientation = WpfOrientation.Horizontal, HorizontalAlignment = Wpf.HorizontalAlignment.Right };
            foreach (var th in new[] { 1.0, 2.0, 5.0 })
            {
                var p = MakePresetButton($"{(int)th}MB/s", Math.Abs(settings.SpikeThresholdMBps - th) < 0.1, () => { var st = TrafficTracker.Shared.CurrentSettings; st.SpikeThresholdMBps = th; _onUpdateSettings(st); });
                p.Margin = new Thickness(4, 0, 0, 0);
                thPanel.Children.Add(p);
            }
            spikeRow.Children.Add(thPanel);
            pStack.Children.Add(spikeRow);
            pStack.Children.Add(MakeDivider());

            pStack.Children.Add(MakeToggle("登录 Windows 时自动启动（仅驻留系统托盘）", WindowsNetworkService.Shared.IsAutoLaunchEnabled(), _onToggleAutoLaunch));
            pStack.Children.Add(MakeDivider());

            var intraRow = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            intraRow.Children.Add(new TextBlock { Text = "可选内网检测地址（如 192.168.1.100:3389）", FontSize = 11.5, Foreground = TextSecondary, VerticalAlignment = VerticalAlignment.Center });
            var intraBox = new TextBox { Text = settings.IntranetTestHost, Width = 185, Height = 24, HorizontalAlignment = Wpf.HorizontalAlignment.Right, VerticalContentAlignment = VerticalAlignment.Center };
            intraBox.LostFocus += (s, e) => { var st = TrafficTracker.Shared.CurrentSettings; st.IntranetTestHost = intraBox.Text.Trim(); _onUpdateSettings(st); };
            intraRow.Children.Add(intraBox);
            pStack.Children.Add(intraRow);
            pStack.Children.Add(MakeDivider());

            var exeRow = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            exeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            exeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            exeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            exeRow.Children.Add(new TextBlock { Text = "Clash Verge 程序路径", FontSize = 11.5, Foreground = TextSecondary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });

            var savedExe = settings.ClashExePath;
            var exePathText = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(savedExe) ? "未设置（自动识别或点击右侧手动选择）" : savedExe,
                FontSize = 11,
                Foreground = string.IsNullOrWhiteSpace(savedExe) ? TextSecondary : TextPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = string.IsNullOrWhiteSpace(savedExe) ? null : savedExe,
                Margin = new Thickness(0, 0, 8, 0)
            };
            Grid.SetColumn(exePathText, 1);
            exeRow.Children.Add(exePathText);

            var browseBtn = MakeButton("浏览选择…", isPrimary: false, () =>
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择 Clash Verge 可执行文件",
                    Filter = "Clash Verge (*.exe)|*.exe|所有文件 (*.*)|*.*"
                };
                if (!string.IsNullOrWhiteSpace(savedExe) && File.Exists(savedExe))
                {
                    dlg.InitialDirectory = System.IO.Path.GetDirectoryName(savedExe);
                }
                if (dlg.ShowDialog(this) == true && File.Exists(dlg.FileName))
                {
                    var st = TrafficTracker.Shared.CurrentSettings;
                    st.ClashExePath = dlg.FileName;
                    _onUpdateSettings(st);
                    AppLogger.Info($"User selected Clash Verge exe path: {dlg.FileName}");
                    SetFeedback(new ApplyResult { Success = true, Message = $"已保存 Clash Verge 路径：{dlg.FileName}" });
                }
            });
            browseBtn.Padding = new Thickness(10, 3, 10, 3);
            browseBtn.FontSize = 11;
            Grid.SetColumn(browseBtn, 2);
            exeRow.Children.Add(browseBtn);
            pStack.Children.Add(exeRow);

            prefCard.Child = pStack;
            stack.Children.Add(prefCard);

            return stack;
        }

        // MARK: - Helpers

        private Border MakeCard(double padding) => new Border
        {
            Background = CardBg,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(padding)
        };

        private UIElement MakeMetricTile(string title, string value, string sub, WpfBrush valColor)
        {
            var card = MakeCard(10);
            var s = new StackPanel();
            s.Children.Add(new TextBlock { Text = title, FontSize = 10, Foreground = TextSecondary });
            s.Children.Add(new TextBlock { Text = value, FontSize = 16, FontWeight = FontWeights.Bold, Foreground = valColor, Margin = new Thickness(0, 2, 0, 2) });
            s.Children.Add(new TextBlock { Text = sub, FontSize = 10, Foreground = TextSecondary });
            card.Child = s;
            return card;
        }

        private UIElement BuildProgressBar(double ratio, string label, string rightText)
        {
            double clamped = Math.Clamp(ratio, 0, 1);
            var stack = new StackPanel { Margin = new Thickness(0, 3, 0, 0) };
            var head = new Grid { Margin = new Thickness(0, 0, 0, 3) };
            head.Children.Add(new TextBlock { Text = label, FontSize = 10, Foreground = TextSecondary });
            head.Children.Add(new TextBlock { Text = rightText, FontSize = 10, Foreground = ratio >= 0.9 ? RedErr : TextSecondary, HorizontalAlignment = Wpf.HorizontalAlignment.Right });
            stack.Children.Add(head);

            var bg = new Border { Background = Brush("#E2E8F0"), CornerRadius = new CornerRadius(4), Height = 7, ClipToBounds = true };
            var fill = new Border
            {
                Background = QuotaBrush(ratio),
                CornerRadius = new CornerRadius(4),
                HorizontalAlignment = Wpf.HorizontalAlignment.Left
            };
            bg.SizeChanged += (s, e) => { fill.Width = Math.Max(0, e.NewSize.Width * clamped); };
            bg.Child = fill;
            stack.Children.Add(bg);
            return stack;
        }

        private UIElement MakeStatusRow(string label, string value, WpfBrush valueColor)
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Foreground = TextSecondary });
            var val = new TextBlock { Text = value, FontSize = 11.5, FontWeight = FontWeights.Medium, Foreground = valueColor, HorizontalAlignment = Wpf.HorizontalAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(12, 0, 0, 0) };
            Grid.SetColumn(val, 1);
            row.Children.Add(val);
            return row;
        }

        private UIElement MakeDivider() => new Border { Height = 1, Background = DividerBrush, Margin = new Thickness(0, 3, 0, 3) };

        private CheckBox MakeToggle(string label, bool isChecked, Action<bool> onChanged)
        {
            var cb = new CheckBox { Content = label, IsChecked = isChecked, FontSize = 11.5, Foreground = TextPrimary, Margin = new Thickness(0, 3, 0, 3) };
            cb.Click += (s, e) => onChanged(cb.IsChecked == true);
            return cb;
        }

        private Button MakeButton(string text, bool isPrimary, Action onClick)
        {
            var btn = new Button
            {
                Content = text,
                FontSize = 12,
                FontWeight = isPrimary ? FontWeights.SemiBold : FontWeights.Normal,
                Background = isPrimary ? AccentBlue : CardBg,
                Foreground = isPrimary ? Brushes.White : TextPrimary,
                BorderBrush = isPrimary ? AccentBlue : CardBorder,
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                Style = MakeRoundedButtonStyle(8)
            };
            btn.Click += (s, e) => onClick();
            return btn;
        }

        private Button MakePresetButton(string text, bool active, Action onClick)
        {
            var btn = new Button
            {
                Content = text,
                FontSize = 10.5,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Padding = new Thickness(7, 3, 7, 3),
                Background = active ? AccentBlueSoft : CardBg,
                Foreground = active ? AccentBlue : TextSecondary,
                BorderBrush = active ? AccentBlue : CardBorder,
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                Style = MakeRoundedButtonStyle(5)
            };
            btn.Click += (s, e) => onClick();
            return btn;
        }

        private Button MakeLinkButton(string text, Action onClick)
        {
            var btn = new Button
            {
                Content = text,
                FontSize = 11,
                Foreground = AccentBlue,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Padding = new Thickness(0)
            };
            btn.Click += (s, e) => onClick();
            return btn;
        }

        private static Style MakeRoundedButtonStyle(double radius)
        {
            var style = new Style(typeof(Button));
            var borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            borderFactory.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            borderFactory.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
            borderFactory.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

            var contentFactory = new FrameworkElementFactory(typeof(ContentPresenter));
            contentFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, Wpf.HorizontalAlignment.Center);
            contentFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            borderFactory.AppendChild(contentFactory);

            var template = new ControlTemplate(typeof(Button)) { VisualTree = borderFactory };
            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            return style;
        }

        private static WpfBrush QuotaBrush(double? ratio)
        {
            if (!ratio.HasValue) return AccentBlue;
            if (ratio.Value >= 0.9) return RedErr;
            if (ratio.Value >= 0.7) return AccentOrange;
            return GreenOk;
        }

        private static WpfBrush Brush(string hex)
        {
            var c = (WpfColor)ColorConverter.ConvertFromString(hex);
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static ImageSource? _cachedWindowIcon;

        private static ImageSource? LoadWindowIcon()
        {
            if (_cachedWindowIcon != null) return _cachedWindowIcon;
            try
            {
                using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AppIcon.ico");
                if (stream == null) return null;
                var ms = new MemoryStream();
                stream.CopyTo(ms);
                ms.Position = 0;
                var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var best = decoder.Frames.OrderByDescending(f => f.PixelWidth).FirstOrDefault();
                if (best != null && best.CanFreeze) best.Freeze();
                _cachedWindowIcon = best;
                return best;
            }
            catch
            {
                return null;
            }
        }
    }
}
