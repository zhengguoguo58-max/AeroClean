using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AeroClean.Models;
using AeroClean.Services;

namespace AeroClean
{
    public partial class MainWindow : Window
    {
        private static readonly SolidColorBrush NavActiveBg = CreateFrozenBrush("#1EFFFFFF");
        private static readonly SolidColorBrush NavActiveBorder = CreateFrozenBrush("#26FFFFFF");
        private static readonly SolidColorBrush NavActiveFg = CreateFrozenBrush("#FFFFFF");
        private static readonly SolidColorBrush NavInactiveFg = CreateFrozenBrush("#A1A1AA");
        private static readonly SolidColorBrush StatusDotBusyBrush = CreateFrozenBrush("#FFFFFF");
        private static readonly SolidColorBrush StatusDotIdleBrush = CreateFrozenBrush("#D4D4D8");

        private static SolidColorBrush CreateFrozenBrush(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        private readonly ObservableCollection<CleanTaskItem> _tasks = new ObservableCollection<CleanTaskItem>();
        private readonly ObservableCollection<LargeFileItem> _largeFiles = new ObservableCollection<LargeFileItem>();

        private List<BrowserTarget> _detectedBrowsers = new List<BrowserTarget>();
        private List<GpuCacheTarget> _detectedGpuCaches = new List<GpuCacheTarget>();
        private List<DevToolTarget> _detectedDevTools = new List<DevToolTarget>();
        private List<string> _detectedWeChatQqNames = new List<string>();
        private List<string> _detectedWeChatQqPaths = new List<string>();

        private CancellationTokenSource? _cts;
        private bool _isBusy;
        private bool _isPreparingClean;
        private bool _isInitializing;
        private bool _isSpotlightVisible;
        private volatile bool _isClosing;
        private long _sessionFreedBytes;
        private double _lastUsedRatio;
        private int _logLineCount;
        private Storyboard? _busyPulseStoryboard;

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        public MainWindow()
        {
            InitializeComponent();
            Loaded += MainWindow_Loaded;
            SizeChanged += (_, __) => UpdateDriveVisuals();
            StateChanged += MainWindow_StateChanged;

            TasksList.ItemsSource = _tasks;
            LargeFilesList.ItemsSource = _largeFiles;
        }

        private void MainWindow_StateChanged(object? sender, EventArgs e)
        {
            if (WindowState == WindowState.Maximized)
            {
                var border = SystemParameters.WindowResizeBorderThickness;
                RootFrame.Margin = new Thickness(
                    Math.Max(6, border.Left),
                    Math.Max(6, border.Top),
                    Math.Max(6, border.Right),
                    Math.Max(6, border.Bottom));
            }
            else
            {
                RootFrame.Margin = new Thickness(0);
            }
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                int dark = 1; // DWMWA_USE_IMMERSIVE_DARK_MODE (Win10 2004+/Win11=20, Win10 1809/1903=19)
                if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
                {
                    DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
                }
                int pref = 2; // DWMWCP_ROUND (Win11+)
                DwmSetWindowAttribute(hwnd, 33, ref pref, sizeof(int));
            }
            catch { }

            FitWindowToWorkArea();

            SidebarDriveTitle.Text = $"系统盘 ({CleanEngine.SystemDriveLetter})";

            if (!CleanEngine.IsAdministrator())
            {
                AdminBadgeText.Text = "非管理员模式";
                AdminBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#28F59E0B"));
                AdminBadge.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#55F59E0B"));
                AdminBadgeText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FBBF24"));
            }

            SetActiveNav("clean");
            RefreshDriveInfo();
            StartAmbientLightMotion();

            _isInitializing = true;
            ScanButton.IsEnabled = false;
            CleanButton.IsEnabled = false;
            SelectRecommendedBtn.IsEnabled = false;
            SelectAllBtn.IsEnabled = false;
            SelectNoneBtn.IsEnabled = false;
            OverallStatusText.Text = "正在检测本机清理环境...";
            BottomStatusText.Text = "正在检测本机清理环境...";

            try
            {
                var env = await Task.Run(() => new
                {
                    Browsers = CleanEngine.DetectBrowsers(),
                    GpuCaches = CleanEngine.DetectGpuCaches(),
                    DevTools = CleanEngine.DetectInstalledDevTools(),
                    WeChatQq = CleanEngine.DetectWeChatQqCaches(),
                    DriverMatches = CleanEngine.GetUnpackedDriverPackageMatches(),
                    HasWindowsOld = CleanEngine.HasWindowsOld(),
                    HiberSize = CleanEngine.GetHiberfilSize()
                });

                if (_isClosing) return;

                _detectedBrowsers = env.Browsers;
                _detectedGpuCaches = env.GpuCaches;
                _detectedDevTools = env.DevTools;
                _detectedWeChatQqNames = env.WeChatQq.AppNames;
                _detectedWeChatQqPaths = env.WeChatQq.CachePaths;

                PopulateTasks(env.DriverMatches, env.HasWindowsOld, env.HiberSize);
                UpdateSelectedCounts();
                OverallStatusText.Text = "轻点“扫描空间”预估可释放体积，或直接“一键清理”";
                AppendLog($"AeroClean v1.2.1 已就绪（系统盘 {CleanEngine.SystemDriveLetter}）。点击“扫描空间”或“一键清理”。");
            }
            catch (Exception ex)
            {
                AppendLog($"初始化清理项时发生异常：{ex.Message}");
            }
            finally
            {
                _isInitializing = false;
                if (!_isClosing && !_isBusy)
                {
                    ScanButton.IsEnabled = true;
                    CleanButton.IsEnabled = true;
                    SelectRecommendedBtn.IsEnabled = true;
                    SelectAllBtn.IsEnabled = true;
                    SelectNoneBtn.IsEnabled = true;
                }
            }
        }

        // --- Environment-Aware Window Sizing & Dynamic Lighting ---
        private void FitWindowToWorkArea()
        {
            try
            {
                var work = SystemParameters.WorkArea;
                if (work.Width <= 0 || work.Height <= 0) return;

                double maxW = Math.Max(640, work.Width - 24);
                double maxH = Math.Max(480, work.Height - 24);

                if (MinWidth > maxW) MinWidth = maxW;
                if (MinHeight > maxH) MinHeight = maxH;
                if (Width > maxW) Width = maxW;
                if (Height > maxH) Height = maxH;

                Left = work.Left + Math.Max(0, (work.Width - Width) / 2);
                Top = work.Top + Math.Max(0, (work.Height - Height) / 2);
            }
            catch { }
        }

        private void StartAmbientLightMotion()
        {
            // Skip continuous ambient orb animation on software-rendered / RDP / low-tier GPU environments
            if ((RenderCapability.Tier >> 16) == 0 || SystemParameters.IsRemoteSession)
            {
                return;
            }
            var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever, AutoReverse = true };
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };

            var orb1X = new DoubleAnimation(0, 140, TimeSpan.FromSeconds(11)) { EasingFunction = ease };
            Storyboard.SetTarget(orb1X, Orb1Transform);
            Storyboard.SetTargetProperty(orb1X, new PropertyPath(TranslateTransform.XProperty));

            var orb1Y = new DoubleAnimation(0, 70, TimeSpan.FromSeconds(13)) { EasingFunction = ease };
            Storyboard.SetTarget(orb1Y, Orb1Transform);
            Storyboard.SetTargetProperty(orb1Y, new PropertyPath(TranslateTransform.YProperty));

            var orb1Op = new DoubleAnimation(0.65, 1.0, TimeSpan.FromSeconds(7)) { EasingFunction = ease };
            Storyboard.SetTarget(orb1Op, AmbientOrb1);
            Storyboard.SetTargetProperty(orb1Op, new PropertyPath(OpacityProperty));

            var orb2X = new DoubleAnimation(0, -130, TimeSpan.FromSeconds(12)) { EasingFunction = ease };
            Storyboard.SetTarget(orb2X, Orb2Transform);
            Storyboard.SetTargetProperty(orb2X, new PropertyPath(TranslateTransform.XProperty));

            var orb2Y = new DoubleAnimation(0, -80, TimeSpan.FromSeconds(15)) { EasingFunction = ease };
            Storyboard.SetTarget(orb2Y, Orb2Transform);
            Storyboard.SetTargetProperty(orb2Y, new PropertyPath(TranslateTransform.YProperty));

            var orb2Op = new DoubleAnimation(0.55, 0.95, TimeSpan.FromSeconds(9)) { EasingFunction = ease };
            Storyboard.SetTarget(orb2Op, AmbientOrb2);
            Storyboard.SetTargetProperty(orb2Op, new PropertyPath(OpacityProperty));

            sb.Children.Add(orb1X);
            sb.Children.Add(orb1Y);
            sb.Children.Add(orb1Op);
            sb.Children.Add(orb2X);
            sb.Children.Add(orb2Y);
            sb.Children.Add(orb2Op);
            sb.Begin();
        }

        private void RootFrame_MouseMove(object sender, MouseEventArgs e)
        {
            var pos = e.GetPosition(RootFrame);
            SpotlightTransform.X = pos.X - 230;
            SpotlightTransform.Y = pos.Y - 230;
            if (!_isSpotlightVisible)
            {
                _isSpotlightVisible = true;
                CursorSpotlight.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220)));
            }
        }

        private void RootFrame_MouseLeave(object sender, MouseEventArgs e)
        {
            if (_isSpotlightVisible)
            {
                _isSpotlightVisible = false;
                CursorSpotlight.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(380)));
            }
        }

        private void SetBusyLightPulse(bool active)
        {
            if (active)
            {
                if (_busyPulseStoryboard == null)
                {
                    var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever, AutoReverse = true };
                    var ease = new SineEase { EasingMode = EasingMode.EaseInOut };

                    var ringPulse = new DoubleAnimation(0.18, 0.68, TimeSpan.FromSeconds(0.95)) { EasingFunction = ease };
                    Storyboard.SetTarget(ringPulse, RingGlowEffect);
                    Storyboard.SetTargetProperty(ringPulse, new PropertyPath(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty));

                    var dotPulse = new DoubleAnimation(0.35, 1.0, TimeSpan.FromSeconds(0.8)) { EasingFunction = ease };
                    Storyboard.SetTarget(dotPulse, StatusDot);
                    Storyboard.SetTargetProperty(dotPulse, new PropertyPath(OpacityProperty));

                    sb.Children.Add(ringPulse);
                    sb.Children.Add(dotPulse);
                    _busyPulseStoryboard = sb;
                }
                _busyPulseStoryboard.Begin();
            }
            else
            {
                _busyPulseStoryboard?.Stop();
                RingGlowEffect.Opacity = 0.22;
                StatusDot.Opacity = 1.0;
            }
        }

        private void PopulateTasks(List<DriverPackageMatch> unpackedDriverMatches, bool hasWindowsOld, long hiberSize)
        {
            _tasks.Clear();
            string sysLetter = CleanEngine.SystemDriveLetter;

            // --- Default Recommended Items ---
            _tasks.Add(new CleanTaskItem
            {
                Id = "recycle",
                Title = $"{sysLetter} 盘回收站",
                Subtitle = $"仅清空系统盘 ({sysLetter}) 回收站，不影响其他磁盘",
                IconGlyph = "\uE74D",
                IsSelected = true,
                IsRecommended = true
            });

            _tasks.Add(new CleanTaskItem
            {
                Id = "temp",
                Title = "用户与系统临时文件",
                Subtitle = @"%TEMP% 与 Windows\Temp（保护近 10 分钟新建/修改的文件与新建目录）",
                IconGlyph = "\uE8B7",
                IsSelected = true,
                IsRecommended = true
            });

            _tasks.Add(new CleanTaskItem
            {
                Id = "cbs",
                Title = "CBS 系统安装日志",
                Subtitle = @"Windows\Logs\CBS（自动暂停并恢复 TrustedInstaller，防止日志异常膨胀）",
                IconGlyph = "\uE9F9",
                IsSelected = true,
                IsRecommended = true
            });

            _tasks.Add(new CleanTaskItem
            {
                Id = "wer",
                Title = "系统错误报告与崩溃转储",
                Subtitle = "Windows 错误报告 (WER)、CrashDumps 与 Minidump 日志",
                IconGlyph = "\uE7BA",
                IsSelected = true,
                IsRecommended = true
            });

            _tasks.Add(new CleanTaskItem
            {
                Id = "thumb_dx",
                Title = "缩略图与 DirectX 缓存",
                Subtitle = "资源管理器缩略图缓存 (thumbcache) 与 DirectX 着色器缓存",
                IconGlyph = "\uEB9F",
                IsSelected = true,
                IsRecommended = true
            });

            _tasks.Add(new CleanTaskItem
            {
                Id = "delivery",
                Title = "Windows 传递优化缓存",
                Subtitle = "清理系统更新 P2P 分发缓存 (Delete-DeliveryOptimizationCache)",
                IconGlyph = "\uE896",
                IsSelected = true,
                IsRecommended = true
            });

            _tasks.Add(new CleanTaskItem
            {
                Id = "wucache",
                Title = "Windows 更新下载缓存",
                Subtitle = @"SoftwareDistribution\Download（自动暂停并恢复更新服务）",
                IconGlyph = "\uE777",
                IsSelected = true,
                IsRecommended = true
            });

            _tasks.Add(new CleanTaskItem
            {
                Id = "drivers",
                Title = "旧驱动安装包与冗余驱动",
                Subtitle = unpackedDriverMatches.Count > 0
                    ? $"已识别 {unpackedDriverMatches.Count} 个经签名校验的驱动安装包子目录（默认不勾选，执行前需确认路径）"
                    : "仅清理经数字签名与结构双重校验的驱动安装包子目录（默认不勾选），并移除闲置旧版驱动",
                IconGlyph = "\uE964",
                IsSelected = false,
                IsRecommended = false,
                StatusDetail = FormatDriverMatchesTooltip(unpackedDriverMatches)
            });

            if (_detectedBrowsers.Count > 0)
            {
                _tasks.Add(new CleanTaskItem
                {
                    Id = "browsers",
                    Title = "主流浏览器缓存",
                    Subtitle = "已检测到: " + string.Join(" / ", _detectedBrowsers.Select(b => b.DisplayName)) + "（绝不碰登录态与书签）",
                    IconGlyph = "\uE774",
                    IsSelected = true,
                    IsRecommended = true,
                    StatusDetail = FormatTargetPathsTooltip("待清理浏览器缓存路径", _detectedBrowsers.SelectMany(b => b.CachePaths))
                });
            }

            if (_detectedGpuCaches.Count > 0)
            {
                _tasks.Add(new CleanTaskItem
                {
                    Id = "gpu",
                    Title = "显卡着色器缓存",
                    Subtitle = "已检测到: " + string.Join(" / ", _detectedGpuCaches.Select(g => g.VendorName)) + "（删除后游戏/应用会自动重建）",
                    IconGlyph = "\uE7F4",
                    IsSelected = true,
                    IsRecommended = true,
                    StatusDetail = FormatTargetPathsTooltip("待清理显卡着色器路径", _detectedGpuCaches.SelectMany(g => g.CachePaths))
                });
            }

            if (_detectedWeChatQqPaths.Count > 0)
            {
                _tasks.Add(new CleanTaskItem
                {
                    Id = "wechat_qq",
                    Title = $"{string.Join(" / ", _detectedWeChatQqNames)} 纯缓存",
                    Subtitle = $"已识别 {_detectedWeChatQqPaths.Count} 个纯缓存子目录（悬停查看具体路径），绝不动聊天记录与文件",
                    IconGlyph = "\uE8BD",
                    IsSelected = true,
                    IsRecommended = true,
                    StatusDetail = FormatTargetPathsTooltip("待清理微信/QQ 缓存路径", _detectedWeChatQqPaths)
                });
            }

            if (_detectedDevTools.Count > 0)
            {
                _tasks.Add(new CleanTaskItem
                {
                    Id = "devtools",
                    Title = "开发工具包缓存",
                    Subtitle = "已检测到: " + string.Join(" / ", _detectedDevTools.Select(d => d.Name)),
                    IconGlyph = "\uE756",
                    IsSelected = true,
                    IsRecommended = true,
                    SizeText = $"{_detectedDevTools.Count} 项工具"
                });
            }

            // --- Advanced / Optional Items (Default Unchecked) ---
            if (hasWindowsOld)
            {
                _tasks.Add(new CleanTaskItem
                {
                    Id = "winold",
                    Title = "旧版 Windows 系统备份 (Windows.old)",
                    Subtitle = "大版本升级残留（通常 10~30 GB；删除后无法一键回退旧版系统）",
                    IconGlyph = "\uE770",
                    IsSelected = false,
                    IsRecommended = false,
                    IsSlowTask = true
                });
            }

            _tasks.Add(new CleanTaskItem
            {
                Id = "restorepoints",
                Title = "旧系统还原点（保留最新 1 个）",
                Subtitle = "仅删除更早的卷影副本，自动保留最近一次系统还原点",
                IconGlyph = "\uE81C",
                IsSelected = false,
                IsRecommended = false,
                IsSlowTask = true,
                SizeText = "卷影副本"
            });

            if (hiberSize > 0)
            {
                _tasks.Add(new CleanTaskItem
                {
                    Id = "hibernation",
                    Title = "关闭休眠并删除休眠文件 (hiberfil.sys)",
                    Subtitle = "关闭后将禁用“休眠”和“快速启动”（随时可用 powercfg /h on 恢复）",
                    IconGlyph = "\uE708",
                    IsSelected = false,
                    IsRecommended = false,
                    IsSlowTask = true,
                    SizeText = $"约 {CleanEngine.FormatBytes(hiberSize)}"
                });
            }

            _tasks.Add(new CleanTaskItem
            {
                Id = "dism",
                Title = "DISM 系统组件瘦身 (WinSxS)",
                Subtitle = "DISM /Online /Cleanup-Image /StartComponentCleanup（耗时约 2~5 分钟）",
                IconGlyph = "\uE90F",
                IsSelected = false,
                IsRecommended = false,
                IsSlowTask = true,
                SizeText = "系统组件"
            });
        }

        // --- Sidebar Navigation ---
        private static void ApplyNavStyle(Button btn, bool active)
        {
            btn.Background = active ? NavActiveBg : Brushes.Transparent;
            btn.BorderBrush = active ? NavActiveBorder : Brushes.Transparent;
            btn.Foreground = active ? NavActiveFg : NavInactiveFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium;
        }

        private void SetActiveNav(string target)
        {
            CleanerView.Visibility = target == "clean" ? Visibility.Visible : Visibility.Collapsed;
            LargeFileView.Visibility = target == "large" ? Visibility.Visible : Visibility.Collapsed;
            LogView.Visibility = target == "log" ? Visibility.Visible : Visibility.Collapsed;
            AboutView.Visibility = target == "about" ? Visibility.Visible : Visibility.Collapsed;

            ApplyNavStyle(NavCleanBtn, target == "clean");
            ApplyNavStyle(NavLargeFilesBtn, target == "large");
            ApplyNavStyle(NavLogBtn, target == "log");
            ApplyNavStyle(NavAboutBtn, target == "about");

            switch (target)
            {
                case "clean":
                    PageHeaderTitle.Text = "空间清理";
                    PageHeaderSub.Text = "仅清无用缓存与系统冗余，绝不碰个人文档与聊天记录（常规清理不触碰注册表）";
                    break;
                case "large":
                    PageHeaderTitle.Text = "大文件分析";
                    PageHeaderSub.Text = $"扫描 {CleanEngine.SystemDriveLetter} 盘最占空间的 Top 80 文件，删除时仅安全移入回收站";
                    break;
                case "log":
                    PageHeaderTitle.Text = "运行日志";
                    PageHeaderSub.Text = "记录每一次扫描、清理与 CLI 工具输出的完整过程";
                    break;
                default:
                    PageHeaderTitle.Text = "关于我们";
                    PageHeaderSub.Text = "Aero Studio · 一个人的独立开发工作室";
                    break;
            }
        }

        private void NavClean_Click(object sender, RoutedEventArgs e)
        {
            if (!_isBusy) SetActiveNav("clean");
        }

        private void NavLargeFiles_Click(object sender, RoutedEventArgs e)
        {
            if (!_isBusy) SetActiveNav("large");
        }

        private void NavLog_Click(object sender, RoutedEventArgs e)
        {
            SetActiveNav("log");
        }

        private void NavAbout_Click(object sender, RoutedEventArgs e)
        {
            SetActiveNav("about");
        }

        private void OpenUrl_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string url && !string.IsNullOrWhiteSpace(url))
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    AppendLog($"无法打开链接 {url}：{ex.Message}");
                }
            }
        }

        // --- Drive Info & Radial Ring Gauge ---
        private void RefreshDriveInfo()
        {
            try
            {
                var (free, total) = CleanEngine.GetSystemDriveSpace();
                long used = Math.Max(0, total - free);
                _lastUsedRatio = total > 0 ? (double)used / total : 0;

                HeroFreeSpaceText.Text = $"{CleanEngine.FormatBytes(free)} 可用";
                DriveSpaceText.Text = $"系统盘 ({CleanEngine.SystemDriveLetter}) · 已用 {CleanEngine.FormatBytes(used)} / 共 {CleanEngine.FormatBytes(total)}";
                RingPercentText.Text = $"{_lastUsedRatio * 100:F0}%";
                SidebarDrivePercent.Text = $"{_lastUsedRatio * 100:F0}%";
                SidebarDriveSub.Text = $"剩余 {CleanEngine.FormatBytes(free)} / {CleanEngine.FormatBytes(total)}";

                UpdateDriveVisuals();
            }
            catch (Exception ex)
            {
                DriveSpaceText.Text = $"无法读取系统盘信息：{ex.Message}";
            }
        }

        private void UpdateDriveVisuals()
        {
            double clamped = Math.Max(0.0, Math.Min(1.0, _lastUsedRatio));

            // Sidebar mini bar
            if (SidebarDriveBar.Parent is FrameworkElement sbContainer && sbContainer.ActualWidth > 0)
                SidebarDriveBar.Width = sbContainer.ActualWidth * clamped;

            // Hero radial ring arc (74x74 box, stroke 7 -> center 37,37, radius 33.5)
            DrawRingArc(clamped);
        }

        private void DrawRingArc(double ratio)
        {
            const double cx = 38.0, cy = 38.0, r = 34.5;
            double clamped = Math.Max(0.001, Math.Min(0.9999, ratio));
            double angle = clamped * 360.0;
            double rad = (angle - 90.0) * Math.PI / 180.0;

            var start = new Point(cx, cy - r);
            var end = new Point(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad));
            bool isLargeArc = angle > 180.0;

            var fig = new PathFigure { StartPoint = start, IsClosed = false };
            fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, isLargeArc, SweepDirection.Clockwise, true));

            var geom = new PathGeometry();
            geom.Figures.Add(fig);
            DiskRingArc.Data = geom;
        }

        private void UpdateSelectedCounts()
        {
            int count = _tasks.Count(t => t.IsSelected);
            NavCleanCountText.Text = count.ToString();
            SelectedSummaryText.Text = $"已勾选 {count} / {_tasks.Count} 项";
        }

        private void SetBusy(bool busy, string? status = null)
        {
            _isBusy = busy;
            ScanButton.IsEnabled = !busy;
            SelectRecommendedBtn.IsEnabled = !busy;
            SelectAllBtn.IsEnabled = !busy;
            SelectNoneBtn.IsEnabled = !busy;
            TasksList.IsEnabled = !busy;
            NavCleanBtn.IsEnabled = !busy;
            NavLargeFilesBtn.IsEnabled = !busy;
            MinSizeCombo.IsEnabled = !busy;
            IncludeSystemDirsCheck.IsEnabled = !busy;

            HeroProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            StatusDot.Fill = busy ? StatusDotBusyBrush : StatusDotIdleBrush;
            SetBusyLightPulse(busy);

            CleanButton.Content = busy ? "取消操作" : "一键清理";
            ScanLargeFilesBtn.Content = busy ? "取消扫描" : "扫描大文件";
            UpdateRecycleButtonState();

            if (status != null)
            {
                OverallStatusText.Text = status;
                BottomStatusText.Text = status;
            }
        }

        private void AppendLog(string message)
        {
            App.LogRun(message);

            if (_isClosing || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return;

            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_isClosing) return;
                    if (LogTextBox.Text.Length > 200_000)
                    {
                        string currentText = LogTextBox.Text;
                        int keepIndex = currentText.IndexOf('\n', currentText.Length / 2);
                        LogTextBox.Text = keepIndex > 0
                            ? "…（早期日志已自动折叠，完整日志见 %LOCALAPPDATA%\\AeroClean\\logs\\run.log）" + currentText.Substring(keepIndex)
                            : string.Empty;
                    }

                    string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
                    if (LogTextBox.Text.Length > 0)
                        LogTextBox.AppendText(Environment.NewLine + line);
                    else
                        LogTextBox.AppendText(line);
                    LogTextBox.ScrollToEnd();

                    _logLineCount++;
                    NavLogCountText.Text = _logLineCount.ToString();
                    BottomStatusText.Text = message;
                }));
            }
            catch
            {
            }
        }

        // --- Cleaner Scan & Execute ---
        private async void Scan_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy || _isPreparingClean || _isInitializing) return;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            SetBusy(true, $"正在扫描 {CleanEngine.SystemDriveLetter} 盘可清理缓存...");
            AppendLog("开始扫描可清理空间...");

            long totalScanned = 0;

            try
            {
                foreach (var task in _tasks)
                {
                    ct.ThrowIfCancellationRequested();
                    task.State = TaskRunState.Scanning;
                    task.StatusText = "扫描中";

                    long bytes = await Task.Run(() => ScanTaskBytes(task.Id, ct), ct);
                    task.ScannedBytes = bytes;

                    if (task.Id == "devtools")
                    {
                        task.SizeText = $"{_detectedDevTools.Count} 项工具";
                        task.StatusText = "就绪";
                        task.StatusDetail = null;
                        task.State = TaskRunState.Idle;
                    }
                    else if (task.Id == "dism")
                    {
                        task.SizeText = "系统组件";
                        task.StatusText = "可选";
                        task.StatusDetail = null;
                        task.State = TaskRunState.Idle;
                    }
                    else if (task.Id == "restorepoints")
                    {
                        task.SizeText = "卷影副本";
                        task.StatusText = "可选";
                        task.StatusDetail = null;
                        task.State = TaskRunState.Idle;
                    }
                    else
                    {
                        if (task.IsSelected) totalScanned += bytes;
                        task.SizeText = bytes > 0 ? $"约 {CleanEngine.FormatBytes(bytes)}" : "0 B";
                        task.StatusText = bytes > 0 ? "预估可清" : "很干净";
                        string? pathList = GetTaskTargetPathsTooltip(task.Id);
                        string? estimateLine = bytes > 0
                            ? $"扫描预估：{CleanEngine.FormatBytes(bytes)}（可能包含运行中进程锁定或受保护的文件）"
                            : null;
                        task.StatusDetail = CombineTooltipLines(estimateLine, pathList);
                        task.State = TaskRunState.Idle;
                    }
                }

                OverallStatusText.Text = $"扫描完成，已勾选项目预估约 {CleanEngine.FormatBytes(totalScanned)}（含可能被占用项）";
                AppendLog($"扫描完成：已勾选项目预估可清理约 {CleanEngine.FormatBytes(totalScanned)}（实际释放量可能因文件占用或访问权限而有所不同）。");
            }
            catch (OperationCanceledException)
            {
                OverallStatusText.Text = "扫描已取消";
                AppendLog("扫描已取消。");
            }
            finally
            {
                foreach (var t in _tasks.Where(x => x.State == TaskRunState.Scanning))
                {
                    t.State = TaskRunState.Idle;
                    t.StatusText = "就绪";
                }
                SetBusy(false);
                _cts?.Dispose();
                _cts = null;
            }
        }

        private long ScanTaskBytes(string id, CancellationToken ct)
        {
            switch (id)
            {
                case "recycle":
                    return CleanEngine.GetSystemRecycleBinSize();

                case "temp":
                    return CleanEngine.GetDirectorySize(Path.GetTempPath(), ct)
                         + CleanEngine.GetDirectorySize(Path.Combine(CleanEngine.WindowsDir, "Temp"), ct);

                case "cbs":
                    return CleanEngine.GetDirectorySize(CleanEngine.CbsLogsPath, ct);

                case "wer":
                    return CleanEngine.GetDirectorySize(Path.Combine(CleanEngine.ProgramData, "Microsoft", "Windows", "WER", "ReportQueue"), ct)
                         + CleanEngine.GetDirectorySize(Path.Combine(CleanEngine.ProgramData, "Microsoft", "Windows", "WER", "ReportArchive"), ct)
                         + CleanEngine.GetDirectorySize(Path.Combine(CleanEngine.LocalAppData, "CrashDumps"), ct)
                         + CleanEngine.GetDirectorySize(Path.Combine(CleanEngine.WindowsDir, "Minidump"), ct);

                case "thumb_dx":
                    return CleanEngine.GetPatternFilesSize(Path.Combine(CleanEngine.LocalAppData, "Microsoft", "Windows", "Explorer"), "thumbcache_*.db", ct)
                         + CleanEngine.GetDirectorySize(Path.Combine(CleanEngine.LocalAppData, "D3DSCache"), ct);

                case "delivery":
                    return CleanEngine.GetDirectorySize(
                        Path.Combine(CleanEngine.WindowsDir, "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache"), ct);

                case "wucache":
                    return CleanEngine.GetDirectorySize(Path.Combine(CleanEngine.WindowsDir, "SoftwareDistribution", "Download"), ct);

                case "drivers":
                    return CleanEngine.GetUnpackedDriverDirs().Sum(d => CleanEngine.GetDirectorySize(d, ct));

                case "browsers":
                    return _detectedBrowsers.SelectMany(b => b.CachePaths).Sum(p => CleanEngine.GetDirectorySize(p, ct));

                case "gpu":
                    return _detectedGpuCaches.SelectMany(g => g.CachePaths).Sum(p => CleanEngine.GetDirectorySize(p, ct));

                case "wechat_qq":
                    return _detectedWeChatQqPaths.Sum(p => CleanEngine.GetDirectorySize(p, ct));

                case "winold":
                    return CleanEngine.GetDirectorySize(CleanEngine.WindowsOldPath, ct);

                case "hibernation":
                    return CleanEngine.GetHiberfilSize();

                default:
                    return 0;
            }
        }

        private async void Clean_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy)
            {
                _cts?.Cancel();
                AppendLog("正在取消当前任务...");
                return;
            }

            if (_isPreparingClean || _isInitializing) return;

            var selected = _tasks.Where(t => t.IsSelected).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("请至少勾选一个清理项目。", "AeroClean", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _isPreparingClean = true;
            try
            {
                if (selected.Any(t => t.Id == "drivers"))
                {
                    var driverMatches = CleanEngine.GetUnpackedDriverPackageMatches();
                    if (driverMatches.Count > 0)
                    {
                        const int maxPreview = 8;
                        var pathLines = driverMatches.Take(maxPreview)
                            .Select(m => $"• {m.Path}\n  依据：{m.MatchEvidence}")
                            .ToList();
                        if (driverMatches.Count > maxPreview)
                            pathLines.Add($"… 以及其余 {driverMatches.Count - maxPreview} 个目录");

                        var r = MessageBox.Show(
                            $"你勾选了「旧驱动安装包与冗余驱动」。\n即将清空以下经签名与结构校验的驱动安装包子目录（请确认其中未存放个人文件）：\n\n{string.Join("\n", pathLines)}\n\n此外还会通过 pnputil 安全移除闲置的旧版重复驱动包。\n确定继续吗？",
                            "AeroClean - 驱动清理路径确认",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Warning);
                        if (r != MessageBoxResult.Yes) return;
                    }
                }

                if (selected.Any(t => t.Id == "winold"))
                {
                    var r = MessageBox.Show(
                        "你勾选了「旧版 Windows 系统备份 (Windows.old)」。\n删除后将无法通过系统设置一键回退到升级前的 Windows 版本。\n\n确定要清理吗？",
                        "AeroClean - 进阶清理确认",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);
                    if (r != MessageBoxResult.Yes) return;
                }

                if (selected.Any(t => t.Id == "hibernation"))
                {
                    var r = MessageBox.Show(
                        "你勾选了「关闭休眠并删除 hiberfil.sys」。\n关闭后将禁用系统的“休眠”和“快速启动”功能（日后可随时通过 powercfg /h on 恢复）。\n\n确定要关闭休眠吗？",
                        "AeroClean - 进阶清理确认",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);
                    if (r != MessageBoxResult.Yes) return;
                }

                if (selected.Any(t => t.Id == "browsers") && _detectedBrowsers.Count > 0)
                {
                    var runningBrowsers = CleanEngine.GetRunningBrowsers(_detectedBrowsers);
                    if (runningBrowsers.Count > 0)
                    {
                        string names = string.Join("、", runningBrowsers.Select(b => b.DisplayName));
                        var res = MessageBox.Show(
                            $"检测到以下浏览器正在运行（含后台进程）：\n{names}\n\n是否先请求这些浏览器正常退出，以便更彻底地清理缓存？\n选择“否”将继续清理未锁定的文件。",
                            "AeroClean - 浏览器正在运行",
                            MessageBoxButton.YesNoCancel,
                            MessageBoxImage.Question);

                        if (res == MessageBoxResult.Cancel) return;
                        if (res == MessageBoxResult.Yes)
                        {
                            AppendLog($"正在请求浏览器正常退出：{names}...");
                            var stillRunning = await Task.Run(() => CleanEngine.RequestGracefulBrowserClose(runningBrowsers, 5000));
                            if (_isClosing) return;
                            if (stillRunning.Count > 0)
                            {
                                string remainingNames = string.Join("、", stillRunning.Select(b => b.DisplayName));
                                var forceRes = MessageBox.Show(
                                    $"以下浏览器在等待 5 秒后仍未完全退出（可能存在未保存页面或后台常驻进程）：\n{remainingNames}\n\n是否强制结束这些浏览器进程？\n• 选择“是”：强制结束（可能导致未保存内容丢失）\n• 选择“否”：不强制结束，仅清理未锁定的缓存\n• 选择“取消”：取消本次清理",
                                    "AeroClean - 浏览器未完全退出",
                                    MessageBoxButton.YesNoCancel,
                                    MessageBoxImage.Warning);

                                if (forceRes == MessageBoxResult.Cancel) return;
                                if (forceRes == MessageBoxResult.Yes)
                                {
                                    AppendLog($"用户确认强制结束浏览器进程：{remainingNames}...");
                                    await Task.Run(() => CleanEngine.ForceCloseBrowserProcesses(stillRunning));
                                    if (_isClosing) return;
                                }
                                else
                                {
                                    AppendLog($"保留运行中的浏览器（{remainingNames}），将继续清理未锁定的缓存。");
                                }
                            }
                            else
                            {
                                AppendLog($"浏览器已正常退出：{names}。");
                            }
                        }
                    }
                }
            }
            finally
            {
                _isPreparingClean = false;
            }

            if (_isClosing) return;

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            SetBusy(true, "正在清理选中的项目...");
            var (freeBefore, _) = CleanEngine.GetSystemDriveSpace();
            AppendLog($"开始清理（共 {selected.Count} 项），当前 {CleanEngine.SystemDriveLetter} 盘可用 {CleanEngine.FormatBytes(freeBefore)}。");

            int failedCount = 0;
            int warningCount = 0;
            long totalAttempted = 0;
            long totalTaskFreed = 0;

            try
            {
                foreach (var task in _tasks)
                {
                    if (!task.IsSelected)
                    {
                        task.State = TaskRunState.Skipped;
                        task.StatusText = "已跳过";
                        continue;
                    }

                    ct.ThrowIfCancellationRequested();
                    task.State = TaskRunState.Running;
                    task.StatusText = "清理中";
                    task.StatusDetail = null;
                    OverallStatusText.Text = $"正在清理：{task.Title}...";
                    AppendLog($"-> 正在执行：{task.Title}");

                    try
                    {
                        CleanOperationResult result = await ExecuteCleanTaskAsync(task.Id, ct);
                        long attempted = result.AttemptedBytes > 0 ? result.AttemptedBytes : task.ScannedBytes;
                        task.AttemptedBytes = attempted;
                        task.FreedBytes = result.FreedBytes;
                        totalAttempted += attempted;
                        totalTaskFreed += result.FreedBytes;

                        if (result.HasWarning)
                        {
                            warningCount++;
                            task.State = TaskRunState.Warning;
                            task.StatusText = "需注意";
                        }
                        else
                        {
                            task.State = TaskRunState.Done;
                            task.StatusText = "已完成";
                        }

                        if (result.FreedBytes > 0)
                        {
                            task.SizeText = attempted > result.FreedBytes && result.TotalSkippedCount > 0
                                ? $"实释 {CleanEngine.FormatBytes(result.FreedBytes)} / 试 {CleanEngine.FormatBytes(attempted)}"
                                : $"实释 {CleanEngine.FormatBytes(result.FreedBytes)}";
                        }
                        else if (attempted > 0)
                        {
                            task.SizeText = $"实释 0 B / 试 {CleanEngine.FormatBytes(attempted)}";
                        }
                        else
                        {
                            task.SizeText = result.HasWarning ? "已完成(有警告)" : "已完成";
                        }

                        var detailParts = new List<string>();
                        if (attempted > 0 || result.FreedBytes > 0)
                        {
                            detailParts.Add($"尝试清理：{CleanEngine.FormatBytes(attempted)}");
                            detailParts.Add($"实际释放：{CleanEngine.FormatBytes(result.FreedBytes)}");
                        }
                        if (result.TotalSkippedCount > 0)
                        {
                            detailParts.Add($"跳过/失败统计：{FormatSkipBreakdown(result)}");
                        }
                        if (result.HasWarning)
                        {
                            detailParts.Add($"警告：{result.WarningMessage}");
                        }
                        task.StatusDetail = detailParts.Count > 0 ? string.Join("\n", detailParts) : null;

                        string skipNote = result.TotalSkippedCount > 0
                            ? $"，{FormatSkipBreakdown(result)}"
                            : string.Empty;
                        string warnNote = result.HasWarning
                            ? $" [警告：{result.WarningMessage}]"
                            : string.Empty;
                        AppendLog($"   完成 {task.Title}（尝试清理 {CleanEngine.FormatBytes(attempted)}，实际释放 {CleanEngine.FormatBytes(result.FreedBytes)}{skipNote}）{warnNote}");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failedCount++;
                        task.State = TaskRunState.Error;
                        task.StatusText = "失败";
                        task.SizeText = "执行失败";
                        task.StatusDetail = ex.Message;
                        AppendLog($"   [失败] {task.Title}: {ex.Message}");
                    }

                    RefreshDriveInfo();
                }

                var (freeAfter, _) = CleanEngine.GetSystemDriveSpace();
                long actualDelta = Math.Max(0, freeAfter - freeBefore);
                _sessionFreedBytes += actualDelta;

                FreedBadge.Visibility = Visibility.Visible;
                FreedBadgeText.Text = $"本次已释放 {CleanEngine.FormatBytes(_sessionFreedBytes)}";
                if (failedCount > 0 || warningCount > 0)
                {
                    var issueParts = new List<string>();
                    if (failedCount > 0) issueParts.Add($"{failedCount} 项失败");
                    if (warningCount > 0) issueParts.Add($"{warningCount} 项需注意");
                    OverallStatusText.Text = $"清理完成（{string.Join("，", issueParts)}），{CleanEngine.SystemDriveLetter} 盘实际净释放 {CleanEngine.FormatBytes(actualDelta)}";
                }
                else
                {
                    OverallStatusText.Text = $"清理完成！{CleanEngine.SystemDriveLetter} 盘实际净释放 {CleanEngine.FormatBytes(actualDelta)}";
                }
                AppendLog($"全部清理完成（失败 {failedCount} 项，警告 {warningCount} 项）！尝试清理约 {CleanEngine.FormatBytes(totalAttempted)}，任务实际释放 {CleanEngine.FormatBytes(totalTaskFreed)}，{CleanEngine.SystemDriveLetter} 盘净释放 {CleanEngine.FormatBytes(actualDelta)}（剩余 {CleanEngine.FormatBytes(freeAfter)}）。");
            }
            catch (OperationCanceledException)
            {
                OverallStatusText.Text = "清理已取消";
                AppendLog("清理已由用户取消。");
            }
            finally
            {
                foreach (var t in _tasks.Where(x => x.State == TaskRunState.Running))
                {
                    t.State = TaskRunState.Idle;
                    t.StatusText = "已取消";
                }
                if (!_isClosing)
                {
                    RefreshDriveInfo();
                    SetBusy(false);
                }
                _cts?.Dispose();
                _cts = null;
            }
        }

        private static string FormatSkipBreakdown(CleanOperationResult result)
        {
            var parts = new List<string>();
            if (result.SkippedFileCount > 0) parts.Add($"文件跳过/锁定 {result.SkippedFileCount} 个");
            if (result.SkippedDirAccessCount > 0) parts.Add($"目录访问失败 {result.SkippedDirAccessCount} 个");
            if (result.SkippedDirDeleteCount > 0) parts.Add($"目录删除失败 {result.SkippedDirDeleteCount} 个");
            return string.Join("，", parts);
        }

        private static string? FormatTargetPathsTooltip(string header, IEnumerable<string> paths)
        {
            var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (list.Count == 0) return null;
            const int maxShown = 8;
            var lines = new List<string> { $"{header}（共 {list.Count} 处）：" };
            foreach (var p in list.Take(maxShown))
                lines.Add($"• {p}");
            if (list.Count > maxShown)
                lines.Add($"… 以及其余 {list.Count - maxShown} 处路径");
            return string.Join("\n", lines);
        }

        private static string? FormatDriverMatchesTooltip(IEnumerable<DriverPackageMatch> matches)
        {
            var list = matches.ToList();
            if (list.Count == 0) return null;
            const int maxShown = 8;
            var lines = new List<string> { $"待清理驱动安装包子目录（共 {list.Count} 处）：" };
            foreach (var m in list.Take(maxShown))
                lines.Add($"• {m.Path}（{m.MatchEvidence}）");
            if (list.Count > maxShown)
                lines.Add($"… 以及其余 {list.Count - maxShown} 处路径");
            return string.Join("\n", lines);
        }

        private string? GetTaskTargetPathsTooltip(string taskId)
        {
            switch (taskId)
            {
                case "drivers":
                    return FormatDriverMatchesTooltip(CleanEngine.GetUnpackedDriverPackageMatches());
                case "browsers":
                    return FormatTargetPathsTooltip("待清理浏览器缓存路径", _detectedBrowsers.SelectMany(b => b.CachePaths));
                case "gpu":
                    return FormatTargetPathsTooltip("待清理显卡着色器路径", _detectedGpuCaches.SelectMany(g => g.CachePaths));
                case "wechat_qq":
                    return FormatTargetPathsTooltip("待清理微信/QQ 缓存路径", _detectedWeChatQqPaths);
                default:
                    return null;
            }
        }

        private static string? CombineTooltipLines(string? first, string? second)
        {
            if (string.IsNullOrWhiteSpace(first)) return second;
            if (string.IsNullOrWhiteSpace(second)) return first;
            return first + "\n" + second;
        }

        private async Task<CleanOperationResult> ExecuteCleanTaskAsync(string id, CancellationToken ct)
        {
            switch (id)
            {
                case "recycle":
                    return await Task.Run(() => CleanEngine.EmptySystemRecycleBin(), ct);

                case "temp":
                {
                    var minAge = TimeSpan.FromMinutes(10);
                    return await Task.Run(() =>
                        CleanEngine.ClearDirectoryContents(Path.GetTempPath(), ct, minAge)
                      + CleanEngine.ClearDirectoryContents(Path.Combine(CleanEngine.WindowsDir, "Temp"), ct, minAge), ct);
                }

                case "cbs":
                    return await CleanEngine.CleanCbsLogsAsync(AppendLog, ct);

                case "wer":
                    return await Task.Run(() =>
                        CleanEngine.ClearDirectoryContents(Path.Combine(CleanEngine.ProgramData, "Microsoft", "Windows", "WER", "ReportQueue"), ct)
                      + CleanEngine.ClearDirectoryContents(Path.Combine(CleanEngine.ProgramData, "Microsoft", "Windows", "WER", "ReportArchive"), ct)
                      + CleanEngine.ClearDirectoryContents(Path.Combine(CleanEngine.LocalAppData, "CrashDumps"), ct)
                      + CleanEngine.ClearDirectoryContents(Path.Combine(CleanEngine.WindowsDir, "Minidump"), ct), ct);

                case "thumb_dx":
                    return await Task.Run(() =>
                        CleanEngine.ClearPatternFiles(Path.Combine(CleanEngine.LocalAppData, "Microsoft", "Windows", "Explorer"), "thumbcache_*.db", ct)
                      + CleanEngine.ClearDirectoryContents(Path.Combine(CleanEngine.LocalAppData, "D3DSCache"), ct), ct);

                case "delivery":
                    return await CleanEngine.CleanDeliveryOptimizationAsync(AppendLog, ct);

                case "wucache":
                    return await CleanEngine.CleanWindowsUpdateCacheAsync(AppendLog, ct);

                case "drivers":
                    return await CleanEngine.CleanOldDriversAsync(AppendLog, ct);

                case "browsers":
                    return await Task.Run(() =>
                    {
                        var total = CleanOperationResult.Empty;
                        foreach (var b in _detectedBrowsers)
                            foreach (var p in b.CachePaths)
                                total += CleanEngine.ClearDirectoryContents(p, ct);
                        return total;
                    }, ct);

                case "gpu":
                    return await Task.Run(() =>
                    {
                        var total = CleanOperationResult.Empty;
                        foreach (var g in _detectedGpuCaches)
                            foreach (var p in g.CachePaths)
                                total += CleanEngine.ClearDirectoryContents(p, ct);
                        return total;
                    }, ct);

                case "wechat_qq":
                    return await Task.Run(() =>
                    {
                        var total = CleanOperationResult.Empty;
                        foreach (var p in _detectedWeChatQqPaths)
                            total += CleanEngine.ClearDirectoryContents(p, ct);
                        return total;
                    }, ct);

                case "devtools":
                {
                    var (beforeFree, _) = CleanEngine.GetSystemDriveSpace();
                    var failedTools = new List<string>();
                    foreach (var tool in _detectedDevTools)
                    {
                        ct.ThrowIfCancellationRequested();
                        AppendLog($"   运行 {tool.Name} {tool.Arguments}...");
                        try
                        {
                            var res = await CleanEngine.RunHiddenCommandWithResultAsync(tool.FileName, tool.Arguments, line => AppendLog($"   [{tool.Name}] {line}"), ct);
                            if (!res.Succeeded)
                            {
                                string detail = string.IsNullOrWhiteSpace(res.DiagnosticSummary) ? string.Empty : $" - {res.DiagnosticSummary}";
                                failedTools.Add($"{tool.Name}(退出码 {res.ExitCode})");
                                AppendLog($"   [警告] {tool.Name} 清理未成功（退出码 {res.ExitCode}{detail}）");
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            failedTools.Add($"{tool.Name}({ex.Message})");
                            AppendLog($"   [警告] {tool.Name} 执行异常：{ex.Message}");
                        }
                    }
                    var (afterFree, _) = CleanEngine.GetSystemDriveSpace();
                    return new CleanOperationResult
                    {
                        FreedBytes = Math.Max(0, afterFree - beforeFree),
                        SkippedFileCount = failedTools.Count,
                        WarningMessage = failedTools.Count > 0
                            ? $"部分开发工具清理未成功：{string.Join("、", failedTools)}"
                            : null
                    };
                }

                case "winold":
                    return await CleanEngine.CleanWindowsOldAsync(AppendLog, ct);

                case "restorepoints":
                    return await CleanEngine.CleanOldRestorePointsAsync(AppendLog, ct);

                case "hibernation":
                    return await CleanEngine.DisableHibernationAsync(AppendLog, ct);

                case "dism":
                {
                    var (beforeFree, _) = CleanEngine.GetSystemDriveSpace();
                    AppendLog("   正在运行 DISM 组件清理，可能需要几分钟...");
                    var res = await CleanEngine.RunHiddenCommandWithResultAsync(
                        "DISM.exe",
                        "/Online /Cleanup-Image /StartComponentCleanup",
                        line => AppendLog($"   [DISM] {line}"),
                        ct,
                        timeoutSeconds: 900);
                    // 0 = success, 3010 = ERROR_SUCCESS_REBOOT_REQUIRED
                    CleanEngine.EnsureCommandSucceeded(res, "DISM 组件清理", 3010);
                    if (res.ExitCode == 3010)
                        AppendLog("   [提示] DISM 组件清理已完成，需要重启系统以彻底生效。");
                    var (afterFree, _) = CleanEngine.GetSystemDriveSpace();
                    return new CleanOperationResult
                    {
                        FreedBytes = Math.Max(0, afterFree - beforeFree)
                    };
                }

                default:
                    return CleanOperationResult.Empty;
            }
        }

        // --- Large File Analyzer ---
        private async void ScanLargeFiles_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy)
            {
                _cts?.Cancel();
                AppendLog("正在取消当前任务...");
                return;
            }
            if (_isPreparingClean || _isInitializing) return;

            long minMb = 100;
            if (MinSizeCombo.SelectedItem is ComboBoxItem item && long.TryParse(item.Tag?.ToString(), out long parsed))
                minMb = parsed;

            bool includeSys = IncludeSystemDirsCheck.IsChecked == true;
            long minBytes = minMb * 1024L * 1024L;

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _largeFiles.Clear();
            LargeFileEmptyHint.Visibility = Visibility.Collapsed;

            SetBusy(true, $"正在扫描 {CleanEngine.SystemDriveLetter} 盘大于 {minMb} MB 的文件...");
            AppendLog($"开始大文件分析（阈值 >= {minMb} MB，含系统目录: {(includeSys ? "是" : "否")}）...");

            try
            {
                var found = await Task.Run(() =>
                    CleanEngine.ScanLargeFiles(
                        minBytes,
                        80,
                        includeSys,
                        msg => Dispatcher.BeginInvoke(new Action(() => BottomStatusText.Text = msg)),
                        ct), ct);

                foreach (var f in found)
                    _largeFiles.Add(f);

                long sum = found.Sum(f => f.SizeBytes);
                LargeFileEmptyHint.Visibility = found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (found.Count == 0) LargeFileEmptyText.Text = $"未找到大于 {minMb} MB 的文件";

                NavLargeCountBadge.Visibility = Visibility.Visible;
                NavLargeCountText.Text = found.Count.ToString();
                LargeFileSummaryText.Text = $"共找到 {found.Count} 个大文件，合计占用 {CleanEngine.FormatBytes(sum)}";
                AppendLog($"大文件分析完成：列出 Top {found.Count}，合计 {CleanEngine.FormatBytes(sum)}。");
            }
            catch (OperationCanceledException)
            {
                AppendLog("大文件扫描已取消。");
            }
            finally
            {
                SetBusy(false);
                _cts?.Dispose();
                _cts = null;
            }
        }

        private void LargeFileCheck_Click(object sender, RoutedEventArgs e) => UpdateRecycleButtonState();

        private void UpdateRecycleButtonState()
        {
            int count = _largeFiles.Count(f => f.IsSelected);
            RecycleLargeFilesBtn.IsEnabled = !_isBusy && count > 0;
            RecycleLargeFilesBtn.Content = count > 0 ? $"移入回收站 ({count})" : "移入回收站";
        }

        private void OpenFileLocation_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string path)
            {
                try { CleanEngine.OpenFileLocation(path); }
                catch (Exception ex) { AppendLog($"打开位置失败：{ex.Message}"); }
            }
        }

        private async void RecycleLargeFiles_Click(object sender, RoutedEventArgs e)
        {
            var targets = _largeFiles.Where(f => f.IsSelected).ToList();
            if (targets.Count == 0) return;

            long totalSize = targets.Sum(t => t.SizeBytes);
            var confirm = MessageBox.Show(
                $"确定将选中的 {targets.Count} 个大文件（共 {CleanEngine.FormatBytes(totalSize)}）移入回收站吗？\n\n可在回收站中随时还原，彻底释放空间请再清空回收站。",
                "AeroClean - 移入回收站",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes) return;

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            SetBusy(true, "正在将选中的大文件移入回收站...");
            int moved = 0;

            try
            {
                await Task.Run(() =>
                {
                    foreach (var f in targets)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            CleanEngine.MoveFileToRecycleBin(f.FullPath);
                            moved++;
                            AppendLog($"已移入回收站：{f.FullPath}");
                        }
                        catch (Exception ex)
                        {
                            AppendLog($"[跳过] 无法移入回收站 {f.FileName}: {ex.Message}");
                        }
                    }
                }, ct);
            }
            catch (OperationCanceledException)
            {
                AppendLog("移入回收站操作已取消。");
            }
            finally
            {
                foreach (var f in targets.Where(t => !File.Exists(t.FullPath)))
                    _largeFiles.Remove(f);

                NavLargeCountText.Text = _largeFiles.Count.ToString();
                if (_largeFiles.Count == 0)
                {
                    LargeFileEmptyHint.Visibility = Visibility.Visible;
                    LargeFileEmptyText.Text = "列表中的大文件已全部处理";
                }
                if (!_isClosing)
                {
                    RefreshDriveInfo();
                    SetBusy(false, $"已将 {moved} 个大文件移入回收站");
                    LargeFileSummaryText.Text = $"剩余 {_largeFiles.Count} 个大文件，合计占用 {CleanEngine.FormatBytes(_largeFiles.Sum(f => f.SizeBytes))}";
                }
                _cts?.Dispose();
                _cts = null;
            }
        }

        // --- Quick Selection, Logs & Window Controls ---
        private void TaskCheck_Click(object sender, RoutedEventArgs e) => UpdateSelectedCounts();

        private void SelectRecommended_Click(object sender, RoutedEventArgs e)
        {
            foreach (var t in _tasks) t.IsSelected = t.IsRecommended;
            UpdateSelectedCounts();
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var t in _tasks) t.IsSelected = true;
            UpdateSelectedCounts();
        }

        private void SelectNone_Click(object sender, RoutedEventArgs e)
        {
            foreach (var t in _tasks) t.IsSelected = false;
            UpdateSelectedCounts();
        }

        private void CopyLog_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!string.IsNullOrEmpty(LogTextBox.Text))
                {
                    Clipboard.SetText(LogTextBox.Text);
                    BottomStatusText.Text = "日志已复制到剪贴板";
                }
            }
            catch { }
        }

        private void ClearLog_Click(object sender, RoutedEventArgs e)
        {
            LogTextBox.Clear();
            _logLineCount = 0;
            NavLogCountText.Text = "0";
        }

        private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_isBusy)
            {
                var res = MessageBox.Show("当前正在执行任务，确定要中止并退出吗？", "AeroClean",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (res != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                _isClosing = true;
                try { _cts?.Cancel(); } catch { }
            }
            else
            {
                _isClosing = true;
            }
            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            _isClosing = true;
            try { _cts?.Cancel(); } catch { }
            (Application.Current as App)?.ReleaseSingleInstanceLock();
            base.OnClosed(e);
        }
    }
}
