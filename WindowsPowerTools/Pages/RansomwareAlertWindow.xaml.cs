using System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using WindowsPowerTools.Services;

namespace WindowsPowerTools.Pages
{
    /// <summary>
    /// 勒索病毒告警询问窗口：目标进程已由内核暂停，等待用户选择放行或拦截。
    /// 采用 UAC 同款安全桌面样式：全屏遮罩 + 居中圆角卡片，不显示主界面。
    /// </summary>
    public sealed partial class RansomwareAlertWindow : Window
    {
        /// <summary>ZBID_UIACCESS：拦截询问窗口压在其他普通窗口之上。</summary>
        private const uint UiAccessBand = 2;

        private readonly uint _processId;
        private readonly bool _secureDesktop;
        private bool _resolved;

        /// <summary>用户完成选择：放行 / 拦截 / 阻止并隔离。</summary>
        public event Action<RansomwareAction>? Resolved;

        public RansomwareAlertWindow(uint processId)
            : this(processId, secureDesktop: false)
        {
        }

        private RansomwareAlertWindow(uint processId, bool secureDesktop)
        {
            InitializeComponent();

            _processId = processId;
            _secureDesktop = secureDesktop;

            ApplyLanguage();
            ConfigureWindow();

            // 先放一个 PID 占位，进程名/发布者/路径随后异步填入，避免出现空白行
            ProcessNameText.Text = $"PID {_processId}";
            LoadProcessDetailsAsync();

            Activated += (_, _) =>
            {
                BlockButton.Focus(FocusState.Programmatic);
                // 完成一次消息循环后再设置 Z 序层级，避免 HWND 尚未完全就绪
                DispatcherQueue.TryEnqueue(ApplyWindowBand);
            };
        }

        /// <summary>
        /// 安全桌面模式：本进程只显示告警窗口，用户选择后以退出码告知宿主
        /// （0 = 放行，1 = 拦截）。
        /// </summary>
        internal static void RunStandalone(uint processId)
        {
            var window = new RansomwareAlertWindow(processId, secureDesktop: true);
            window.Resolved += action =>
            {
                // 兜底：即使宿主进程已经不在了，也要先把自己所在桌面切回 Default
                SecureDesktopAlertHost.EnsureDefaultDesktop();
                Environment.Exit(action switch
                {
                    RansomwareAction.Block => SecureDesktopAlertHost.BlockExitCode,
                    RansomwareAction.BlockAndQuarantine => SecureDesktopAlertHost.QuarantineExitCode,
                    _ => 0,
                });
            };
            window.Closed += (_, _) =>
            {
                SecureDesktopAlertHost.EnsureDefaultDesktop();
                Environment.Exit(0);
            };
            window.Activate();
            SecureDesktopAlertHost.HelperLog("窗口已 Activate，等待首帧布局");

            // 首帧布局完成后通知宿主：可以切换桌面了，避免用户盯着空桌面等启动
            if (window.Content is FrameworkElement root)
            {
                root.Loaded += (_, _) =>
                {
                    SecureDesktopAlertHost.HelperLog(
                        $"根元素 Loaded，尺寸 {root.ActualWidth}x{root.ActualHeight}");
                    window.DispatcherQueue.TryEnqueue(SecureDesktopAlertHost.SignalReady);

                    // 窗口建在非活动桌面上时 WinUI 不会出帧，桌面切过来之后要重新激活并强制布局
                    _ = System.Threading.Tasks.Task.Run(() =>
                    {
                        bool switched = SecureDesktopAlertHost.WaitSwitched(10_000);
                        SecureDesktopAlertHost.HelperLog($"等待桌面切换：{switched}");
                        if (!switched)
                        {
                            return;
                        }

                        window.DispatcherQueue.TryEnqueue(() =>
                        {
                            window.Activate();
                            root.InvalidateMeasure();
                            root.UpdateLayout();
                            window.AppWindow?.Show();
                            SecureDesktopAlertHost.HelperLog(
                                $"切换后重绘完成，尺寸 {root.ActualWidth}x{root.ActualHeight}");
                        });
                    });
                };
            }
            else
            {
                SecureDesktopAlertHost.HelperLog("根元素不是 FrameworkElement，无法跟踪布局");
            }
        }

        private void ApplyLanguage()
        {
            Title = Localization.T("RansomwareTitle");
            TitleText.Text = Localization.T("RansomwareTitle");
            SuspectText.Text = Localization.T("RansomwareSuspect");
            AllowButton.Content = Localization.T("RansomwareAllow");
            BlockButton.Content = Localization.T("RansomwareBlock");
            QuarantineButton.Content = Localization.T("RansomwareQuarantine");
            HintText.Text = Localization.T(
                _secureDesktop ? "RansomwareSecureDesktopHint" : "RansomwareHint");
            ToolTipService.SetToolTip(CopyButton, Localization.T("RansomwareCopyPath"));
        }

        private void ConfigureWindow()
        {
            if (Content is FrameworkElement root)
            {
                root.RequestedTheme = AppSettings.Theme;
            }

            try
            {
                AppWindow.Title = Localization.T("RansomwareTitle");

                if (AppWindow.Presenter is OverlappedPresenter presenter)
                {
                    presenter.IsMaximizable = false;
                    presenter.IsMinimizable = false;
                    presenter.IsResizable = false;
                    presenter.IsAlwaysOnTop = true;
                }

                // 安全桌面样式：铺满整个主显示器
                DisplayArea area = DisplayArea.GetFromPoint(
                    new PointInt32(0, 0), DisplayAreaFallback.Primary);
                AppWindow.MoveAndResize(area.OuterBounds);

                // 全屏窗口不要边框与标题栏（圆角由内部卡片提供）
                WindowFrameService.RemoveBorder(this);
            }
            catch (Exception ex)
            {
                AppLog.Error("勒索病毒告警窗口初始化失败", ex);
            }

            // 用户未做出选择前禁止关闭窗口
            AppWindow.Closing += (_, args) => args.Cancel = !_resolved;
        }

        /// <summary>驱动可用时把拦截询问窗口提升到 UIAccess 层级。</summary>
        private void ApplyWindowBand()
        {
            if (!DriverClient.IsDriverRunning())
            {
                return;
            }

            try
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                if (hwnd == 0)
                {
                    return;
                }

                DriverCallState state = DriverClient.SetWindowBand(
                    hwnd, UiAccessBand, out int status, out _, out _);
                if (state != DriverCallState.Success)
                {
                    AppLog.Debug($"勒索病毒告警窗口：UIAccess 层级设置失败（{state}，状态 {status}）");
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("勒索病毒告警窗口：设置 UIAccess 层级异常", ex);
            }
        }

        /// <summary>
        /// 进程信息放到后台读取：发布者校验（Authenticode）可能耗时几百毫秒，
        /// 放在构造函数里会拖慢窗口出现。
        /// </summary>
        private void LoadProcessDetailsAsync()
        {
            uint processId = _processId;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                string name = processId.ToString();
                string publisher = string.Empty;
                string path = string.Empty;

                try
                {
                    using var process = System.Diagnostics.Process.GetProcessById((int)processId);
                    name = process.ProcessName;
                }
                catch
                {
                    // 进程可能已退出或权限不足
                }

                try
                {
                    ProcessSnapshot snapshot = ProcessInfoService.ReadSnapshot(processId);
                    publisher = snapshot.Publisher;
                    path = snapshot.ExecutablePath;
                }
                catch
                {
                    // 读取发布者 / 路径失败时保留空值
                }

                DispatcherQueue.TryEnqueue(() =>
                {
                    ProcessNameText.Text = $"{name}  (PID {processId})";
                    PublisherText.Text = string.IsNullOrEmpty(publisher)
                        ? Localization.T("RansomwareUnknownPublisher")
                        : publisher;
                    PathBox.Text = path;
                });
            });
        }

        private void AllowButton_Click(object sender, RoutedEventArgs e) =>
            Finish(RansomwareAction.Allow);

        private void BlockButton_Click(object sender, RoutedEventArgs e) =>
            Finish(RansomwareAction.Block);

        private void QuarantineButton_Click(object sender, RoutedEventArgs e) =>
            Finish(RansomwareAction.BlockAndQuarantine);

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var package = new DataPackage();
                package.SetText(PathBox.Text ?? string.Empty);
                Clipboard.SetContent(package);
            }
            catch (Exception ex)
            {
                AppLog.Error("勒索病毒告警窗口：复制路径失败", ex);
            }
        }

        private void Finish(RansomwareAction action)
        {
            if (_resolved)
            {
                return;
            }

            _resolved = true;
            Resolved?.Invoke(action);
            Close();
        }
    }
}
