using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Storage;
using Windows.Storage.Pickers;
using WindowsPowerTools.Services;

namespace WindowsPowerTools.Pages
{
    /// <summary>
        /// 软件隔离页（仅在内核开关开启时显示在侧边栏）：列出已保存的规则，
    /// 并通过两步向导添加新规则。规则保存在 <see cref="AppSettings.IsolationRules"/> 中，
    /// 保存后立即由 <see cref="IsolationSyncService.Apply"/> 同步给内核驱动。
    /// </summary>
    public sealed partial class IsolationPage : Page
    {
        /// <summary>当前显示的视图。</summary>
        private enum View
        {
            Rules,
            Target,
            Name,
        }

        // 低级钩子常量
        private const int WhKeyboardLl = 13;
        private const int WhMouseLl = 14;
        private const int WmKeyDown = 0x0100;
        private const int WmLeftButtonDown = 0x0201;
        private const int WmQuit = 0x0012;
        private const int VkMenu = 0x12;
        private const int VkEscape = 0x1B;
        private const uint GaRoot = 2;

        private readonly SolidColorBrush _errorBrush = new(Microsoft.UI.Colors.OrangeRed);
        private readonly SolidColorBrush _normalBrush = new(Microsoft.UI.Colors.Gray);
        private readonly List<RuleView> _rules = new();
        private readonly List<ProcessItem> _processes = new();
        private readonly List<IsolationDiskEntry> _diskEntries = new();

        /// <summary>正在编辑的规则；为 null 表示新增。</summary>
        private IsolationRule? _editingRule;

        private View _view = View.Rules;
        private bool _initialized;

        // 向导第一步的临时状态
        private string _targetImagePath = string.Empty;
        private string _targetProcessName = string.Empty;

        // 窗口拾取：鼠标 / 键盘低级钩子挂在独立线程上（钩子回调需要该线程有消息循环）
        private readonly HookProc _mouseProc;
        private readonly HookProc _keyboardProc;
        private Thread? _pickThread;
        private uint _pickThreadId;
        private nint _mouseHook;
        private nint _keyboardHook;
        private volatile bool _picking;
        private volatile bool _pickStopRequested;

        public IsolationPage()
        {
            InitializeComponent();

            _mouseProc = MouseHookCallback;
            _keyboardProc = KeyboardHookCallback;

            ApplyLanguage();

            _initialized = true;
            RebuildRules();
            SetView(View.Rules);

            // 驱动未运行时说明规则只是先存下来
            ShowStatus(
                Localization.T(DriverClient.IsDriverRunning() ? "IsolationDriverReady" : "IsolationDriverNotRunning"),
                isError: false);

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Localization.LanguageChanged += ApplyLanguage;
            ApplyLanguage();

            // 离开页面期间规则或驱动状态可能变化，重新进入时刷新
            RebuildRules();
            ShowStatus(
                Localization.T(DriverClient.IsDriverRunning() ? "IsolationDriverReady" : "IsolationDriverNotRunning"),
                isError: false);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            Localization.LanguageChanged -= ApplyLanguage;
            StopWindowPick();
        }

        // ------------------------------------------------------------------
        // 语言与页面外观
        // ------------------------------------------------------------------

        private void ApplyLanguage()
        {
            HeaderText.Text = Localization.T("IsolationTitle");
            HeaderHintText.Text = Localization.T("IsolationHeaderHint");

            EmptyText.Text = Localization.T("IsolationListEmpty");

            TargetSectionText.Text = Localization.T("IsolationTargetSection");
            ProcessModeRadio.Content = Localization.T("IsolationTargetProcess");
            WindowModeRadio.Content = Localization.T("IsolationTargetWindow");
            SearchBox.PlaceholderText = Localization.T("IsolationSearchPlaceholder");
            ProcessEmptyText.Text = Localization.T("IsolationProcessEmpty");
            ManualPathBox.PlaceholderText = Localization.T("IsolationManualPathPlaceholder");
            ManualPathApplyButton.Content = Localization.T("IsolationManualPathApply");
            PickWindowButton.Content = Localization.T("IsolationPickWindow");
            PickWindowHintText.Text = Localization.T("IsolationPickWindowHint");
            TargetInfoText.Text = Localization.T("IsolationTargetNotSelected");

            ScopeSectionText.Text = Localization.T("IsolationScopeSection");
            ScopeSameDirRadio.Content = Localization.T("IsolationScopeSameDir");
            ScopeParentDirRadio.Content = Localization.T("IsolationScopeParentDir");
            ScopeSameNameRadio.Content = Localization.T("IsolationScopeSameName");

            DiskSectionText.Text = Localization.T("IsolationDiskSection");
            DiskHintText.Text = Localization.T("IsolationDiskHint");
            DiskBlacklistRadio.Content = Localization.T("IsolationDiskBlacklist");
            DiskWhitelistRadio.Content = Localization.T("IsolationDiskWhitelist");
            DiskEmptyText.Text = Localization.T("IsolationDiskEmpty");
            AddFileButton.Content = Localization.T("IsolationAddFile");
            AddFolderButton.Content = Localization.T("IsolationAddFolder");
            AddManualPathButton.Content = Localization.T("IsolationManualPath");

            WindowPolicySectionText.Text = Localization.T("IsolationWindowPolicySection");
            WindowHintText.Text = Localization.T("IsolationWindowHint");
            WindowPolicyNormalItem.Content = Localization.T("IsolationPolicyNormal");
            WindowPolicyDenyItem.Content = Localization.T("IsolationPolicyDeny");
            WindowPolicyEmptyItem.Content = Localization.T("IsolationPolicyEmpty");
            WindowPolicyCustomItem.Content = Localization.T("IsolationPolicyCustom");
            WindowStatusBox.PlaceholderText = Localization.T("IsolationStatusPlaceholder");

            ProcessPolicySectionText.Text = Localization.T("IsolationProcessPolicySection");
            ProcessHintText.Text = Localization.T("IsolationProcessHint");
            ProcessPolicyNormalItem.Content = Localization.T("IsolationPolicyNormal");
            ProcessPolicyDenyItem.Content = Localization.T("IsolationPolicyDeny");
            ProcessPolicyEmptyItem.Content = Localization.T("IsolationPolicyEmpty");
            ProcessPolicyCustomItem.Content = Localization.T("IsolationPolicyCustom");
            ProcessStatusBox.PlaceholderText = Localization.T("IsolationStatusPlaceholder");

            NameSectionText.Text = Localization.T("IsolationNameSection");
            RuleNameBox.PlaceholderText = Localization.T("IsolationNamePlaceholder");
            SummarySectionText.Text = Localization.T("IsolationSummarySection");
            RuleSummaryBox.PlaceholderText = Localization.T("IsolationSummaryPlaceholder");

            StatusText.Foreground = _normalBrush;
            SetView(_view);
        }

        // ------------------------------------------------------------------
        // 规则列表
        // ------------------------------------------------------------------

        /// <summary>一条规则的展示数据（列表行绑定用）。</summary>
        public sealed class RuleView
        {
            public RuleView(IsolationRule rule)
            {
                Rule = rule;
                Name = rule.Name;
                Summary = rule.Summary;
                SummaryVisibility = string.IsNullOrWhiteSpace(rule.Summary)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                TargetText = string.Format(
                    Localization.T("IsolationTargetLine"),
                    string.IsNullOrWhiteSpace(rule.ProcessName) ? rule.ImagePath : rule.ProcessName,
                    ScopeText(rule.Scope));
                Enabled = rule.Enabled;
                RowOpacity = rule.Enabled ? 1.0 : 0.5;
            }

            /// <summary>对应的规则对象（删除时按引用移除）。</summary>
            public IsolationRule Rule { get; }

            /// <summary>规则是否启用（绑定左侧开关）。</summary>
            public bool Enabled { get; }

            /// <summary>停用规则的文字与内容整体变淡。</summary>
            public double RowOpacity { get; }

            public string Name { get; }

            public string Summary { get; }

            public Visibility SummaryVisibility { get; }

            public string TargetText { get; }
        }

        /// <summary>进程列表的一行：名称 + 完整路径 + PID。</summary>
        public sealed class ProcessItem
        {
            public ProcessItem(uint processId, string name, string path)
            {
                ProcessId = processId;
                Name = name.Length > 0 ? name : $"PID {processId}";
                Path = path;
            }

            public uint ProcessId { get; }

            public string Name { get; }

            public string Path { get; }

            public string DisplayName => $"{Name}  (PID {ProcessId})";

            public string PathText => Path.Length > 0 ? Path : Localization.T("IsolationNoPath");
        }

        /// <summary>磁盘条目列表的一行：路径 + 已启用权限的摘要 + 「权限」按钮文案。</summary>
        public sealed class DiskEntryView
        {
            public DiskEntryView(IsolationDiskEntry entry)
            {
                Entry = entry;
            }

            /// <summary>对应的条目（修改权限 / 删除时按引用操作）。</summary>
            public IsolationDiskEntry Entry { get; }

            public string PathText => Entry.Path;

            public string PermissionText => PermissionSummary(Entry.Permissions);

            public string PermissionButtonText => Localization.T("IsolationPermissionButton");
        }

        /// <summary>把权限位翻译成「读 写 重命名 移动」摘要；没有勾选任何一项时为「不限制」。</summary>
        private static string PermissionSummary(uint permissions)
        {
            var parts = new List<string>();

            if ((permissions & IsolationPermissions.Read) != 0)
            {
                parts.Add(Localization.T("IsolationPermShortRead"));
            }

            if ((permissions & IsolationPermissions.Write) != 0)
            {
                parts.Add(Localization.T("IsolationPermShortWrite"));
            }

            if ((permissions & IsolationPermissions.Rename) != 0)
            {
                parts.Add(Localization.T("IsolationPermShortRename"));
            }

            if ((permissions & IsolationPermissions.Move) != 0)
            {
                parts.Add(Localization.T("IsolationPermShortMove"));
            }

            if ((permissions & IsolationPermissions.Traverse) != 0)
            {
                parts.Add(Localization.T("IsolationPermShortTraverse"));
            }

            if ((permissions & IsolationPermissions.HideFromListing) != 0)
            {
                parts.Add(Localization.T("IsolationPermShortHide"));
            }

            return parts.Count == 0
                ? Localization.T("IsolationPermNone")
                : string.Join(" ", parts);
        }

        private static string ScopeText(uint scope) => scope switch
        {
            IsolationRule.ScopeParentDir => Localization.T("IsolationScopeParentDir"),
            IsolationRule.ScopeSameName => Localization.T("IsolationScopeSameName"),
            _ => Localization.T("IsolationScopeSameDir"),
        };

        /// <summary>按设置重新生成列表。</summary>
        private void RebuildRules()
        {
            _rules.Clear();
            foreach (IsolationRule rule in AppSettings.IsolationRules)
            {
                _rules.Add(new RuleView(rule));
            }

            RuleList.ItemsSource = null;
            RuleList.ItemsSource = _rules;
            EmptyText.Visibility = _rules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void DeleteRuleButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement element || element.DataContext is not RuleView view)
            {
                return;
            }

            if (!AppSettings.IsolationRules.Remove(view.Rule))
            {
                return;
            }

            AppSettings.Save();
            IsolationSyncService.Apply();
            RebuildRules();

            AppLog.Operation($"软件隔离：删除规则「{view.Rule.Name}」");
            ShowStatus(Localization.T("IsolationRuleDeleted"), isError: false);
        }

        private void RuleEnabledToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleSwitch toggle || toggle.DataContext is not RuleView view)
            {
                return;
            }

            bool enabled = toggle.IsOn;
            if (view.Rule.Enabled == enabled)
            {
                return;
            }

            view.Rule.Enabled = enabled;
            AppSettings.Save();
            IsolationSyncService.Apply();
            RebuildRules();

            AppLog.Operation($"软件隔离：{(enabled ? "启用" : "停用")}规则「{view.Rule.Name}」");
            ShowStatus(
                Localization.T(enabled ? "IsolationRuleEnabled" : "IsolationRuleDisabled"),
                isError: false);
        }

        private void AddButton_Click(object sender, RoutedEventArgs e) => StartWizard();

        private void EditRuleButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement element || element.DataContext is not RuleView view)
            {
                return;
            }

            StartWizard(view.Rule);
        }

        // ------------------------------------------------------------------
        // 视图切换
        // ------------------------------------------------------------------

        private void SetView(View view)
        {
            _view = view;

            RulesView.Visibility = view == View.Rules ? Visibility.Visible : Visibility.Collapsed;
            TargetView.Visibility = view == View.Target ? Visibility.Visible : Visibility.Collapsed;
            NameView.Visibility = view == View.Name ? Visibility.Visible : Visibility.Collapsed;

            PrimaryButton.Visibility = view == View.Rules ? Visibility.Collapsed : Visibility.Visible;
            PrimaryButton.Content = view == View.Name
                ? Localization.T("IsolationSave")
                : Localization.T("IsolationNext");

            // 作为页面嵌入主窗口后规则列表不需要「关闭」按钮，直接由侧边栏切换
            SecondaryButton.Visibility = view == View.Rules ? Visibility.Collapsed : Visibility.Visible;
            SecondaryButton.Content = view switch
            {
                View.Rules => Localization.T("IsolationClose"),
                View.Target => Localization.T("IsolationCancel"),
                _ => Localization.T("IsolationBack"),
            };

            StepText.Text = view switch
            {
                View.Target => Localization.T("IsolationStepOne"),
                View.Name => Localization.T("IsolationStepTwo"),
                _ => string.Empty,
            };

            if (view != View.Target)
            {
                StopWindowPick();
                PickWindowButton.Content = Localization.T("IsolationPickWindow");
            }
        }

        private void SecondaryButton_Click(object sender, RoutedEventArgs e)
        {
            switch (_view)
            {
                case View.Rules:
                    SetView(View.Rules);
                    break;
                case View.Target:
                    _editingRule = null;
                    SetView(View.Rules);
                    break;
                default:
                    SetView(View.Target);
                    break;
            }
        }

        private void PrimaryButton_Click(object sender, RoutedEventArgs e)
        {
            switch (_view)
            {
                case View.Target:
                    if (!ValidateTarget())
                    {
                        return;
                    }

                    SummaryTargetText.Text = string.Format(
                        Localization.T("IsolationTargetSelected"), _targetProcessName, _targetImagePath);
                    SetView(View.Name);
                    RuleNameBox.Focus(FocusState.Programmatic);
                    break;

                case View.Name:
                    SaveRule();
                    break;
            }
        }

        private void ShowStatus(string message, bool isError)
        {
            StatusText.Text = message;
            StatusText.Foreground = isError ? _errorBrush : _normalBrush;
        }

        // ------------------------------------------------------------------
        // 向导第一步：目标
        // ------------------------------------------------------------------

        /// <summary>进入添加 / 编辑向导；传入规则表示编辑已有规则。</summary>
        private void StartWizard(IsolationRule? rule = null)
        {
            _editingRule = rule;
            _targetImagePath = string.Empty;
            _targetProcessName = string.Empty;
            _diskEntries.Clear();
            _processes.Clear();

            ProcessList.ItemsSource = null;
            ProcessModeRadio.IsChecked = true;
            UpdateTargetMode();

            ScopeSameDirRadio.IsChecked = true;
            DiskToggle.IsOn = false;
            DiskDetailsPanel.Visibility = Visibility.Collapsed;
            DiskBlacklistRadio.IsChecked = true;

            WindowPolicyCombo.SelectedIndex = (int)IsolationRule.PolicyNormal;
            ProcessPolicyCombo.SelectedIndex = (int)IsolationRule.PolicyNormal;
            WindowToggle.IsOn = false;
            ProcessToggle.IsOn = false;
            WindowDetailsPanel.Visibility = Visibility.Collapsed;
            ProcessDetailsPanel.Visibility = Visibility.Collapsed;
            WindowStatusBox.Text = string.Empty;
            ProcessStatusBox.Text = string.Empty;
            WindowStatusBox.Visibility = Visibility.Collapsed;
            ProcessStatusBox.Visibility = Visibility.Collapsed;
            RuleNameBox.Text = string.Empty;
            RuleSummaryBox.Text = string.Empty;
            SummaryTargetText.Text = string.Empty;
            SearchBox.Text = string.Empty;
            ManualPathBox.Text = string.Empty;
            PickWindowButton.Content = Localization.T("IsolationPickWindow");

            if (rule is not null)
            {
                LoadRuleIntoWizard(rule);
            }

            UpdateDiskList();
            SetView(View.Target);
            ShowStatus(string.Empty, isError: false);

            _ = LoadProcessesAsync();
        }

        /// <summary>把已有规则的字段回填到向导第一步 / 第二步的控件。</summary>
        private void LoadRuleIntoWizard(IsolationRule rule)
        {
            _targetImagePath = rule.ImagePath;
            _targetProcessName = rule.ProcessName;
            ManualPathBox.Text = rule.ImagePath;
            TargetInfoText.Text = string.Format(
                Localization.T("IsolationTargetSelected"), rule.ProcessName, rule.ImagePath);
            SummaryTargetText.Text = TargetInfoText.Text;

            switch (rule.Scope)
            {
                case IsolationRule.ScopeParentDir:
                    ScopeParentDirRadio.IsChecked = true;
                    break;
                case IsolationRule.ScopeSameName:
                    ScopeSameNameRadio.IsChecked = true;
                    break;
                default:
                    ScopeSameDirRadio.IsChecked = true;
                    break;
            }

            DiskToggle.IsOn = rule.DiskMode != IsolationRule.DiskOff;
            DiskDetailsPanel.Visibility = DiskToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            DiskBlacklistRadio.IsChecked = rule.DiskMode != IsolationRule.DiskWhitelist;
            DiskWhitelistRadio.IsChecked = rule.DiskMode == IsolationRule.DiskWhitelist;

            foreach (IsolationDiskEntry entry in rule.DiskEntries)
            {
                _diskEntries.Add(new IsolationDiskEntry
                {
                    Path = entry.Path,
                    Permissions = entry.Permissions,
                    IsDirectory = entry.IsDirectory,
                });
            }

            WindowPolicyCombo.SelectedIndex = (int)Math.Min(rule.WindowPolicy, (uint)IsolationRule.PolicyCustom);
            ProcessPolicyCombo.SelectedIndex = (int)Math.Min(rule.ProcessPolicy, (uint)IsolationRule.PolicyCustom);

            if (rule.WindowPolicy == IsolationRule.PolicyCustom)
            {
                WindowStatusBox.Text = rule.WindowStatus.ToString("X8");
            }

            if (rule.ProcessPolicy == IsolationRule.PolicyCustom)
            {
                ProcessStatusBox.Text = rule.ProcessStatus.ToString("X8");
            }

            WindowStatusBox.Visibility = rule.WindowPolicy == IsolationRule.PolicyCustom
                ? Visibility.Visible
                : Visibility.Collapsed;
            ProcessStatusBox.Visibility = rule.ProcessPolicy == IsolationRule.PolicyCustom
                ? Visibility.Visible
                : Visibility.Collapsed;

            WindowToggle.IsOn = rule.WindowPolicy != IsolationRule.PolicyNormal;
            ProcessToggle.IsOn = rule.ProcessPolicy != IsolationRule.PolicyNormal;
            WindowDetailsPanel.Visibility = WindowToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            ProcessDetailsPanel.Visibility = ProcessToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;

            RuleNameBox.Text = rule.Name;
            RuleSummaryBox.Text = rule.Summary;
        }

        private void TargetMode_Checked(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            UpdateTargetMode();
        }

        /// <summary>切换「进程名 / 窗口归属」：隐藏另一块面板，并清空已选目标。</summary>
        private void UpdateTargetMode()
        {
            bool byProcess = ProcessModeRadio.IsChecked == true;

            ProcessPanel.Visibility = byProcess ? Visibility.Visible : Visibility.Collapsed;
            WindowPanel.Visibility = byProcess ? Visibility.Collapsed : Visibility.Visible;

            _targetImagePath = string.Empty;
            _targetProcessName = string.Empty;
            ProcessList.SelectedItem = null;
            ManualPathBox.Text = string.Empty;
            TargetInfoText.Text = Localization.T("IsolationTargetNotSelected");

            if (byProcess)
            {
                StopWindowPick();
            }
        }

        private async Task LoadProcessesAsync()
        {
            List<ProcessItem> items = await Task.Run(EnumerateProcesses);

            // 用户可能已经离开第一步，此时不再回填
            if (_view != View.Target)
            {
                return;
            }

            _processes.Clear();
            _processes.AddRange(items);
            ApplyProcessFilter();
        }

        /// <summary>在后台线程枚举进程：路径读不到（权限不足 / 已退出）时容错成空串。</summary>
        private static List<ProcessItem> EnumerateProcesses()
        {
            var items = new List<ProcessItem>();

            Process[] processes;
            try
            {
                processes = Process.GetProcesses();
            }
            catch (Exception ex)
            {
                AppLog.Error("软件隔离：枚举进程失败", ex);
                return items;
            }

            foreach (Process process in processes)
            {
                try
                {
                    uint processId = (uint)process.Id;

                    string name;
                    try
                    {
                        name = process.ProcessName;
                    }
                    catch
                    {
                        name = string.Empty;
                    }

                    string path;
                    try
                    {
                        path = process.MainModule?.FileName ?? string.Empty;
                    }
                    catch
                    {
                        // 受保护进程 / 位数不匹配时读不到主模块路径
                        path = string.Empty;
                    }

                    items.Add(new ProcessItem(processId, name, path));
                }
                catch
                {
                    // 进程在枚举过程中退出
                }
                finally
                {
                    process.Dispose();
                }
            }

            items.Sort((left, right) => string.Compare(
                left.Name, right.Name, StringComparison.OrdinalIgnoreCase));
            return items;
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            ApplyProcessFilter();
        }

        private void ApplyProcessFilter()
        {
            string query = SearchBox.Text.Trim();
            var filtered = new List<ProcessItem>();

            foreach (ProcessItem item in _processes)
            {
                if (query.Length == 0
                    || item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || item.Path.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    filtered.Add(item);
                }
            }

            ProcessList.ItemsSource = null;
            ProcessList.ItemsSource = filtered;
            ProcessEmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ProcessList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ProcessList.SelectedItem is not ProcessItem item)
            {
                return;
            }

            if (item.ProcessId == (uint)Environment.ProcessId)
            {
                _targetImagePath = string.Empty;
                _targetProcessName = string.Empty;
                TargetInfoText.Text = Localization.T("IsolationSelfTarget");
                ShowStatus(Localization.T("IsolationSelfTarget"), isError: true);
                return;
            }

            if (item.Path.Length == 0)
            {
                // 没有映像路径就生成不了规则
                _targetImagePath = string.Empty;
                _targetProcessName = item.Name;
                TargetInfoText.Text = Localization.T("IsolationNoPathHint");
                ShowStatus(Localization.T("IsolationNoPathHint"), isError: true);
                return;
            }

            SetTarget(item.Path, item.Name);
            ShowStatus(string.Empty, isError: false);
        }

        private void SetTarget(string imagePath, string processName)
        {
            _targetImagePath = imagePath;
            _targetProcessName = processName;
            TargetInfoText.Text = string.Format(
                Localization.T("IsolationTargetSelected"), processName, imagePath);
        }

        /// <summary>手动填入目标程序完整路径：校验存在且为 .exe 后等同于在列表里选中该进程。</summary>
        private void ManualPathApplyButton_Click(object sender, RoutedEventArgs e)
        {
            string raw = ManualPathBox.Text.Trim().Trim('"');
            if (raw.Length == 0)
            {
                ShowStatus(Localization.T("IsolationManualPathInvalid"), isError: true);
                return;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(raw);
            }
            catch
            {
                ShowStatus(Localization.T("IsolationManualPathInvalid"), isError: true);
                return;
            }

            if (!fullPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                || !File.Exists(fullPath))
            {
                ShowStatus(Localization.T("IsolationManualPathInvalid"), isError: true);
                return;
            }

            string? currentProcess = Environment.ProcessPath;
            if (currentProcess is not null
                && string.Equals(fullPath, currentProcess, StringComparison.OrdinalIgnoreCase))
            {
                ShowStatus(Localization.T("IsolationSelfTarget"), isError: true);
                return;
            }

            ProcessList.SelectedItem = null;
            ManualPathBox.Text = fullPath;
            SetTarget(fullPath, Path.GetFileNameWithoutExtension(fullPath));
            ShowStatus(string.Empty, isError: false);
        }

        // ------------------------------------------------------------------
        // 窗口拾取（WH_MOUSE_LL + WH_KEYBOARD_LL）
        // ------------------------------------------------------------------

        private void PickWindowButton_Click(object sender, RoutedEventArgs e)
        {
            if (_picking)
            {
                StopWindowPick();
                PickWindowButton.Content = Localization.T("IsolationPickWindow");
                ShowStatus(Localization.T("IsolationPickCanceled"), isError: false);
                return;
            }

            if (!StartPickThread())
            {
                ShowStatus(Localization.T("IsolationPickFailed"), isError: true);
                return;
            }

            _picking = true;
            PickWindowButton.Content = Localization.T("IsolationPickWindowStop");
            ShowStatus(Localization.T("IsolationPickWindowPicking"), isError: false);
        }

        /// <summary>在独立线程上安装鼠标 / 键盘低级钩子；安装失败返回 false。</summary>
        private bool StartPickThread()
        {
            StopWindowPick();

            _pickStopRequested = false;
            var ready = new ManualResetEventSlim(false);
            bool installed = false;

            _pickThread = new Thread(() =>
            {
                _pickThreadId = GetCurrentThreadId();

                // 先创建本线程的消息队列，否则钩子消息可能无处投递
                PeekMessage(out _, 0, 0, 0, 0);

                nint module = GetModuleHandle(null);
                _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, module, 0);
                _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, module, 0);
                installed = _mouseHook != 0 && _keyboardHook != 0;

                if (!installed)
                {
                    AppLog.Error(
                        $"软件隔离：安装低级钩子失败，lastError={Marshal.GetLastWin32Error()}");
                }

                ready.Set();

                if (!installed)
                {
                    return;
                }

                while (GetMessage(out Msg msg, 0, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }

                if (_mouseHook != 0)
                {
                    UnhookWindowsHookEx(_mouseHook);
                    _mouseHook = 0;
                }

                if (_keyboardHook != 0)
                {
                    UnhookWindowsHookEx(_keyboardHook);
                    _keyboardHook = 0;
                }

                // 线程 ID 可能被系统复用，退出时清掉，避免后续误投递 WM_QUIT
                _pickThreadId = 0;
            })
            {
                IsBackground = true,
                Name = "WPT.IsolationWindowPick",
            };

            _pickThread.Start();
            ready.Wait(2000);
            return installed;
        }

        /// <summary>结束拾取并卸载钩子（幂等）。</summary>
        private void StopWindowPick()
        {
            _picking = false;

            if (_pickThread is null)
            {
                return;
            }

            _pickStopRequested = true;
            if (_pickThreadId != 0)
            {
                PostThreadMessage(_pickThreadId, WmQuit, 0, 0);
                _pickThreadId = 0;
            }

            // 钩子线程退出后自行卸载钩子；最多等 500ms，避免界面卡顿
            bool exited = _pickThread.Join(500);
            _pickThread = null;

            if (exited)
            {
                _pickStopRequested = false;
            }
        }

        private nint MouseHookCallback(int nCode, nint wParam, nint lParam)
        {
            try
            {
                if (nCode >= 0 && _picking)
                {
                    if (_pickStopRequested)
                    {
                        PostThreadMessage(GetCurrentThreadId(), WmQuit, 0, 0);
                        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                    }

                    // 只有按住 Alt 时的左键单击才算捕获
                    if ((uint)wParam == WmLeftButtonDown && IsAltDown()
                        && GetCursorPos(out NativePoint point))
                    {
                        nint hwnd = GetAncestor(WindowFromPoint(point), GaRoot);
                        if (hwnd != 0)
                        {
                            _picking = false;
                            DispatcherQueue.TryEnqueue(() => OnWindowPicked(hwnd));
                            PostThreadMessage(GetCurrentThreadId(), WmQuit, 0, 0);

                            // 吞掉这次点击，避免同时把目标窗口激活到前台
                            return 1;
                        }
                    }
                }
            }
            catch
            {
                // 钩子回调里绝不能抛异常，否则会破坏系统输入链
            }

            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        private nint KeyboardHookCallback(int nCode, nint wParam, nint lParam)
        {
            try
            {
                if (nCode >= 0 && _picking)
                {
                    if (_pickStopRequested)
                    {
                        PostThreadMessage(GetCurrentThreadId(), WmQuit, 0, 0);
                        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
                    }

                    // Esc 取消拾取
                    if ((uint)wParam == WmKeyDown)
                    {
                        KbdLlHookStruct data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                        if (data.vkCode == VkEscape)
                        {
                            _picking = false;
                            DispatcherQueue.TryEnqueue(CancelPick);
                            PostThreadMessage(GetCurrentThreadId(), WmQuit, 0, 0);
                            return 1;
                        }
                    }
                }
            }
            catch
            {
                // 钩子回调里绝不能抛异常
            }

            return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        private void CancelPick()
        {
            _picking = false;
            PickWindowButton.Content = Localization.T("IsolationPickWindow");
            ShowStatus(Localization.T("IsolationPickCanceled"), isError: false);
        }

        /// <summary>点击已拾取：读取窗口标题与所属进程，写入目标映像路径。</summary>
        private void OnWindowPicked(nint hwnd)
        {
            _picking = false;
            PickWindowButton.Content = Localization.T("IsolationPickWindow");

            uint processId = WindowInfoService.GetWindowProcessId(hwnd);
            string title = WindowInfoService.GetWindowTitle(hwnd);

            // 把本程序自身隔离会让规则窗口无法读写自己的设置，直接拒绝
            if (processId == (uint)Environment.ProcessId)
            {
                ShowStatus(Localization.T("IsolationSelfTarget"), isError: true);
                return;
            }

            string name = string.Empty;
            string path = string.Empty;

            try
            {
                using Process process = Process.GetProcessById((int)processId);
                name = process.ProcessName;
                try
                {
                    path = process.MainModule?.FileName ?? string.Empty;
                }
                catch
                {
                    path = string.Empty;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error($"软件隔离：读取窗口进程失败（PID {processId}）", ex);
            }

            if (path.Length == 0)
            {
                TargetInfoText.Text = Localization.T("IsolationNoPathHint");
                ShowStatus(Localization.T("IsolationNoPathHint"), isError: true);
                return;
            }

            SetTarget(path, name);
            ShowStatus(
                string.Format(
                    Localization.T("IsolationWindowPicked"),
                    title.Length > 0 ? title : name),
                isError: false);
        }

        private static bool IsAltDown() => (GetAsyncKeyState(VkMenu) & 0x8000) != 0;

        // ------------------------------------------------------------------
        // 向导第一步：磁盘访问限制
        // ------------------------------------------------------------------

        private void DiskToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            DiskDetailsPanel.Visibility = DiskToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            if (DiskBlacklistRadio.IsChecked != true && DiskWhitelistRadio.IsChecked != true)
            {
                DiskBlacklistRadio.IsChecked = true;
            }
        }

        private void UpdateDiskList()
        {
            var views = new List<DiskEntryView>(_diskEntries.Count);
            foreach (IsolationDiskEntry entry in _diskEntries)
            {
                views.Add(new DiskEntryView(entry));
            }

            DiskList.ItemsSource = null;
            DiskList.ItemsSource = views;
            DiskEmptyText.Visibility = _diskEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RemoveDiskPath_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement element || element.DataContext is not DiskEntryView view)
            {
                return;
            }

            _diskEntries.Remove(view.Entry);
            UpdateDiskList();
        }

        /// <summary>
        /// 打开权限对话框：勾选六项（「禁止遍历」仅目录可见），确定后写回该条目；
        /// 条目此时还在向导中，等保存规则时才会随规则一起落盘并同步给驱动。
        /// </summary>
        private async void EditDiskPermission_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement element || element.DataContext is not DiskEntryView view)
            {
                return;
            }

            IsolationDiskEntry entry = view.Entry;
            uint permissions = entry.Permissions;

            CheckBox? traverseBox = entry.IsDirectory
                ? CreatePermissionCheckBox("IsolationPermTraverse", IsolationPermissions.Traverse, permissions)
                : null;
            CheckBox hideBox = CreatePermissionCheckBox(
                "IsolationPermHide", IsolationPermissions.HideFromListing, permissions);
            CheckBox readBox = CreatePermissionCheckBox("IsolationPermRead", IsolationPermissions.Read, permissions);
            CheckBox writeBox = CreatePermissionCheckBox("IsolationPermWrite", IsolationPermissions.Write, permissions);
            CheckBox renameBox = CreatePermissionCheckBox(
                "IsolationPermRename", IsolationPermissions.Rename, permissions);
            CheckBox moveBox = CreatePermissionCheckBox("IsolationPermMove", IsolationPermissions.Move, permissions);

            var panel = new StackPanel { Spacing = 6 };
            panel.Children.Add(new TextBlock { Text = entry.Path, TextWrapping = TextWrapping.Wrap });

            // 顺序与驱动权限位一致，目录相关的两项排在最前
            if (traverseBox is not null)
            {
                panel.Children.Add(traverseBox);
            }

            panel.Children.Add(hideBox);
            panel.Children.Add(readBox);
            panel.Children.Add(writeBox);
            panel.Children.Add(renameBox);
            panel.Children.Add(moveBox);

            var dialog = new ContentDialog
            {
                Title = Localization.T("IsolationPermissionTitle"),
                Content = panel,
                PrimaryButtonText = Localization.T("IsolationSave"),
                CloseButtonText = Localization.T("IsolationCancel"),
                DefaultButton = ContentDialogButton.Primary,
                // ContentDialog 是独立弹层，不会继承窗口根元素的 RequestedTheme
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            uint updated = 0;
            if (traverseBox is not null && traverseBox.IsChecked == true)
            {
                updated |= IsolationPermissions.Traverse;
            }

            if (hideBox.IsChecked == true)
            {
                updated |= IsolationPermissions.HideFromListing;
            }

            if (readBox.IsChecked == true)
            {
                updated |= IsolationPermissions.Read;
            }

            if (writeBox.IsChecked == true)
            {
                updated |= IsolationPermissions.Write;
            }

            if (renameBox.IsChecked == true)
            {
                updated |= IsolationPermissions.Rename;
            }

            if (moveBox.IsChecked == true)
            {
                updated |= IsolationPermissions.Move;
            }

            entry.Permissions = updated;
            UpdateDiskList();
        }

        /// <summary>权限对话框中的一个复选框，初始状态由当前权限位决定。</summary>
        private static CheckBox CreatePermissionCheckBox(string key, uint bit, uint permissions) => new()
        {
            Content = Localization.T(key),
            IsChecked = (permissions & bit) != 0,
        };

        private async void AddFileButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FileOpenPicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                };
                picker.FileTypeFilter.Add("*");
                AttachWindowForPicker(picker);

                StorageFile? file = await picker.PickSingleFileAsync();
                if (file is not null)
                {
                    AddDiskPath(file.Path, isDirectory: false);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("软件隔离：选择文件失败", ex);
                ShowStatus(string.Format(Localization.T("IsolationPickerFailed"), ex.Message), isError: true);
            }
        }

        private async void AddFolderButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FolderPicker
                {
                    SuggestedStartLocation = PickerLocationId.ComputerFolder,
                };
                picker.FileTypeFilter.Add("*");
                AttachWindowForPicker(picker);

                StorageFolder? folder = await picker.PickSingleFolderAsync();
                if (folder is not null)
                {
                    AddDiskPath(folder.Path, isDirectory: true);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("软件隔离：选择文件夹失败", ex);
                ShowStatus(string.Format(Localization.T("IsolationPickerFailed"), ex.Message), isError: true);
            }
        }

        /// <summary>手动输入磁盘条目路径（文件或文件夹），弹窗输入后加入列表。</summary>
        private async void AddManualPathButton_Click(object sender, RoutedEventArgs e)
        {
            var box = new TextBox
            {
                PlaceholderText = Localization.T("IsolationManualPathDiskPlaceholder"),
            };

            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock
            {
                Text = Localization.T("IsolationManualPathHint"),
                TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(box);

            var dialog = new ContentDialog
            {
                Title = Localization.T("IsolationManualPath"),
                Content = panel,
                PrimaryButtonText = Localization.T("IsolationManualPathAdd"),
                CloseButtonText = Localization.T("IsolationCancel"),
                DefaultButton = ContentDialogButton.Primary,
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            string raw = box.Text.Trim().Trim('"');
            if (raw.Length == 0)
            {
                return;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(raw);
            }
            catch
            {
                ShowStatus(Localization.T("IsolationManualPathInvalid"), isError: true);
                return;
            }

            bool exists = Directory.Exists(fullPath) || File.Exists(fullPath);
            bool isDirectory;
            if (Directory.Exists(fullPath))
            {
                isDirectory = true;
            }
            else if (File.Exists(fullPath))
            {
                isDirectory = false;
            }
            else
            {
                // 不存在时按结尾分隔符与扩展名推断类型
                isDirectory = raw.EndsWith("\\", StringComparison.Ordinal)
                    || raw.EndsWith("/", StringComparison.Ordinal)
                    || !Path.HasExtension(fullPath);
            }

            // 目录路径统一去掉结尾反斜杠，与选择器添加的条目格式一致
            if (isDirectory)
            {
                fullPath = fullPath.TrimEnd('\\', '/');
            }

            if (fullPath.Length == 0)
            {
                ShowStatus(Localization.T("IsolationManualPathInvalid"), isError: true);
                return;
            }

            AddDiskPath(fullPath, isDirectory);

            if (!exists)
            {
                ShowStatus(
                    string.Format(
                        Localization.T("IsolationManualPathNotFound"),
                        Localization.T(isDirectory ? "IsolationManualPathFolder" : "IsolationManualPathFile")),
                    isError: false);
            }
            else
            {
                ShowStatus(string.Empty, isError: false);
            }
        }

        /// <summary>未打包应用必须给文件选择器指定宿主窗口，否则弹不出对话框。</summary>
        private static void AttachWindowForPicker(object picker)
        {
            if (App.MainWindow is { } window)
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                if (hwnd != 0)
                {
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                }
            }
        }

        /// <summary>添加一个磁盘条目：文件默认 0x1B，文件夹再加上「禁止遍历」（0x3B）。</summary>
        private void AddDiskPath(string path, bool isDirectory)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            if (_diskEntries.Exists(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            _diskEntries.Add(new IsolationDiskEntry
            {
                Path = path,
                Permissions = isDirectory
                    ? IsolationDiskEntry.DefaultPermissions | IsolationPermissions.Traverse
                    : IsolationDiskEntry.DefaultPermissions,
                IsDirectory = isDirectory,
            });
            UpdateDiskList();
        }

        // ------------------------------------------------------------------
        // 向导第一步：遍历策略
        // ------------------------------------------------------------------

        private void WindowToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            WindowDetailsPanel.Visibility = WindowToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            if (WindowToggle.IsOn && WindowPolicyCombo.SelectedIndex <= (int)IsolationRule.PolicyNormal)
            {
                WindowPolicyCombo.SelectedIndex = (int)IsolationRule.PolicyEmpty;
            }
        }

        private void ProcessToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            ProcessDetailsPanel.Visibility = ProcessToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            if (ProcessToggle.IsOn && ProcessPolicyCombo.SelectedIndex <= (int)IsolationRule.PolicyNormal)
            {
                ProcessPolicyCombo.SelectedIndex = (int)IsolationRule.PolicyEmpty;
            }
        }

        private void WindowPolicyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            WindowStatusBox.Visibility = WindowPolicyCombo.SelectedIndex == (int)IsolationRule.PolicyCustom
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void ProcessPolicyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            ProcessStatusBox.Visibility = ProcessPolicyCombo.SelectedIndex == (int)IsolationRule.PolicyCustom
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        /// <summary>校验第一步：必须有目标；开启磁盘限制时至少一条路径；自定义策略的状态码要合法。</summary>
        private bool ValidateTarget()
        {
            if (_targetImagePath.Length == 0)
            {
                ShowStatus(Localization.T("IsolationTargetNotSelected"), isError: true);
                return false;
            }

            if (DiskToggle.IsOn && _diskEntries.Count == 0)
            {
                ShowStatus(Localization.T("IsolationDiskEmptyError"), isError: true);
                return false;
            }

            if (WindowToggle.IsOn
                && !TryReadPolicyStatus(WindowPolicyCombo.SelectedIndex, WindowStatusBox.Text))
            {
                ShowStatus(Localization.T("IsolationStatusInvalid"), isError: true);
                return false;
            }

            if (ProcessToggle.IsOn
                && !TryReadPolicyStatus(ProcessPolicyCombo.SelectedIndex, ProcessStatusBox.Text))
            {
                ShowStatus(Localization.T("IsolationStatusInvalid"), isError: true);
                return false;
            }

            return true;
        }

        /// <summary>自定义策略时把十六进制文本解析成 NTSTATUS；其他策略固定 0。</summary>
        private static bool TryReadPolicyStatus(int selectedIndex, string text, out int status)
        {
            status = 0;
            if (selectedIndex != (int)IsolationRule.PolicyCustom)
            {
                return true;
            }

            return TryParseStatus(text, out status);
        }

        private static bool TryReadPolicyStatus(int selectedIndex, string text) =>
            TryReadPolicyStatus(selectedIndex, text, out _);

        /// <summary>把「C0000022」这样的十六进制文本解析成 NTSTATUS（负数 int）。</summary>
        private static bool TryParseStatus(string text, out int status)
        {
            status = 0;

            string value = text.Trim();
            if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                value = value.Substring(2);
            }

            if (value.Length == 0
                || !uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint parsed))
            {
                return false;
            }

            status = unchecked((int)parsed);
            return true;
        }

        // ------------------------------------------------------------------
        // 向导第二步：保存
        // ------------------------------------------------------------------

        private void SaveRule()
        {
            string name = RuleNameBox.Text.Trim();
            if (name.Length == 0)
            {
                ShowStatus(Localization.T("IsolationNameRequired"), isError: true);
                return;
            }

            if (name.Length > 64)
            {
                name = name.Substring(0, 64);
            }

            string summary = RuleSummaryBox.Text.Trim();
            if (summary.Length > 200)
            {
                summary = summary.Substring(0, 200);
            }

            int windowStatus = 0;
            int processStatus = 0;
            if (WindowToggle.IsOn)
            {
                TryReadPolicyStatus(WindowPolicyCombo.SelectedIndex, WindowStatusBox.Text, out windowStatus);
            }

            if (ProcessToggle.IsOn)
            {
                TryReadPolicyStatus(ProcessPolicyCombo.SelectedIndex, ProcessStatusBox.Text, out processStatus);
            }

            bool editing = _editingRule is not null;
            IsolationRule rule = _editingRule ?? new IsolationRule();
            rule.Name = name;
            rule.Summary = summary;
            rule.ImagePath = _targetImagePath;
            rule.ProcessName = _targetProcessName;
            rule.Scope = SelectedScope();
            rule.DiskMode = DiskToggle.IsOn
                ? (DiskBlacklistRadio.IsChecked == true
                    ? IsolationRule.DiskBlacklist
                    : IsolationRule.DiskWhitelist)
                : IsolationRule.DiskOff;
            rule.DiskEntries = CloneDiskEntries();
            rule.WindowPolicy = WindowToggle.IsOn
                ? (uint)Math.Max(0, WindowPolicyCombo.SelectedIndex)
                : IsolationRule.PolicyNormal;
            rule.WindowStatus = windowStatus;
            rule.ProcessPolicy = ProcessToggle.IsOn
                ? (uint)Math.Max(0, ProcessPolicyCombo.SelectedIndex)
                : IsolationRule.PolicyNormal;
            rule.ProcessStatus = processStatus;

            if (!editing)
            {
                AppSettings.IsolationRules.Add(rule);
            }

            AppSettings.Save();

            bool driverRunning = DriverClient.IsDriverRunning();
            IsolationSyncService.Apply();

            AppLog.Operation(
                $"软件隔离：{(editing ? "更新" : "新增")}规则「{name}」（{rule.ImagePath}）");

            _editingRule = null;
            RebuildRules();
            SetView(View.Rules);
            ShowStatus(
                Localization.T(driverRunning ? "IsolationSaved" : "IsolationDriverNotRunning"),
                isError: false);
        }

        /// <summary>复制向导里的磁盘条目，避免保存后界面继续修改同一批对象。</summary>
        private List<IsolationDiskEntry> CloneDiskEntries()
        {
            var entries = new List<IsolationDiskEntry>(_diskEntries.Count);
            foreach (IsolationDiskEntry entry in _diskEntries)
            {
                entries.Add(new IsolationDiskEntry
                {
                    Path = entry.Path,
                    Permissions = entry.Permissions,
                    IsDirectory = entry.IsDirectory,
                });
            }

            return entries;
        }

        private uint SelectedScope()
        {
            if (ScopeParentDirRadio.IsChecked == true)
            {
                return IsolationRule.ScopeParentDir;
            }

            if (ScopeSameNameRadio.IsChecked == true)
            {
                return IsolationRule.ScopeSameName;
            }

            return IsolationRule.ScopeSameDir;
        }

        // ------------------------------------------------------------------
        // Win32 互操作（低级钩子）
        // ------------------------------------------------------------------

        private delegate nint HookProc(int nCode, nint wParam, nint lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Msg
        {
            public nint hwnd;
            public uint message;
            public nint wParam;
            public nint lParam;
            public uint time;
            public NativePoint pt;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdLlHookStruct
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public nint dwExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern nint SetWindowsHookEx(
            int idHook, HookProc callback, nint module, uint threadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(nint hook);

        [DllImport("user32.dll")]
        private static extern nint CallNextHookEx(nint hook, int nCode, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        private static extern int GetMessage(out Msg msg, nint hwnd, uint filterMin, uint filterMax);

        [DllImport("user32.dll")]
        private static extern bool PeekMessage(
            out Msg msg, nint hwnd, uint filterMin, uint filterMax, uint removeMsg);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref Msg msg);

        [DllImport("user32.dll")]
        private static extern nint DispatchMessage(ref Msg msg);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostThreadMessage(uint threadId, uint message, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint point);

        [DllImport("user32.dll")]
        private static extern nint WindowFromPoint(NativePoint point);

        [DllImport("user32.dll")]
        private static extern nint GetAncestor(nint hwnd, uint flags);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int virtualKey);

        [DllImport("kernel32.dll")]
        private static extern nint GetModuleHandle(string? moduleName);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();
    }
}
