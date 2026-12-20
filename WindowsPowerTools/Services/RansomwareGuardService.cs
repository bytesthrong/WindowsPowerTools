using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;
using WindowsPowerTools.Pages;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 勒索病毒防护：在常用目录创建隐藏诱饵文件并交给驱动监控。
    /// 同一进程 2 秒内改动 2 个诱饵时，驱动会暂停该进程并回传告警，
    /// 这里负责弹出 WinUI 询问窗口，用户选择放行或拦截。
    /// </summary>
    internal static class RansomwareGuardService
    {
        /// <summary>每个目录放置的诱饵数量（与驱动 64 个上限匹配）。</summary>
        private const int BaitsPerFolder = 4;

        /// <summary>诱饵文件前缀：以 '!' 开头，保证在目录中最早被遍历到。</summary>
        private const string BaitPrefix = "!";

        private static readonly object Sync = new();
        private static readonly List<string> BaitFiles = new();

        private static Timer? _timer;
        private static volatile bool _active;
        private static int _handlingAlert;
        private static long _lastBaitCheck;
        private static RansomwareAlertWindow? _alertWindow;

        /// <summary>防护是否正在运行。</summary>
        public static bool IsActive => _active;

        /// <summary>
        /// 按设置同步防护状态：仅在内核开关 + 开关打开 + 驱动运行时启动，其余情况停止。
        /// </summary>
        public static void SyncWithSettings()
        {
            // 强制删除助手 / 看门狗等辅助进程不参与防护
            if (!App.IsMainInstance)
            {
                return;
            }

            // 诱饵文件的创建 / 删除与驱动注册都有磁盘 I/O，
            // 放到后台线程执行，避免启动后首次同步时把 UI 线程卡住
            _ = Task.Run(() =>
            {
                if (!AppSettings.KernelEnabled
                    || !AppSettings.RansomwareProtectionEnabled
                    || !DriverClient.IsDriverRunning())
                {
                    Stop();
                    return;
                }

                Start(out _);
            });
        }

        /// <summary>启动诱饵监控；失败时返回 false 并给出原因。</summary>
        public static bool Start(out string message)
        {
            message = string.Empty;

            lock (Sync)
            {
                if (_active)
                {
                    return true;
                }

                if (!AppSettings.KernelEnabled)
                {
                    message = Localization.T("RansomwareAdvancedRequired");
                    return false;
                }

                if (!DriverClient.IsWindows10OrLater)
                {
                    message = Localization.T("RansomwareNeedWindows10");
                    return false;
                }

                if (!DriverClient.IsDriverRunning())
                {
                    message = Localization.T("RansomwareNeedDriver");
                    return false;
                }

                if (!CreateBaitFiles(out string createError))
                {
                    message = createError;
                    return false;
                }

                uint self = (uint)Environment.ProcessId;
                int registered = 0;
                DriverCallState lastState = DriverCallState.Success;
                int lastStatus = 0;
                foreach (string file in BaitFiles)
                {
                    if (!FileFilterService.TryToNtPath(file, out string ntPath))
                    {
                        continue;
                    }

                    lastState = DriverClient.AddRansomwareBait(ntPath, out lastStatus);
                    if (lastState == DriverCallState.Success)
                    {
                        registered++;
                    }
                }

                DriverClient.SetRansomwareEnabled(true, self, out _);
                _active = true;
                // 内核冻结后尽快弹窗（200ms 轮询一次告警）
                _timer = new Timer(PollAlerts, null, 200, 200);
                AppLog.Operation($"勒索病毒防护：已启动，诱饵文件 {BaitFiles.Count} 个");

                // 诱饵登记失败时检测形同虚设，必须暴露出来
                if (registered == 0)
                {
                    AppLog.Error(
                        $"勒索病毒防护：诱饵登记全部失败（驱动 {lastStatus:X8}），检测不会生效");
                }
                return true;
            }
        }

        /// <summary>停止监控并删除诱饵文件。</summary>
        public static void Stop()
        {
            lock (Sync)
            {
                if (!_active)
                {
                    return;
                }

                _active = false;
                _timer?.Dispose();
                _timer = null;

                DriverClient.SetRansomwareEnabled(false, 0, out _);
                DriverClient.ClearRansomwareBaits(out _);
                DeleteBaitFiles();
            }

            AppLog.Operation("勒索病毒防护：已停止");
        }

        // ------------------------------------------------------------------
        // 诱饵文件
        // ------------------------------------------------------------------

        /// <summary>列出需要放置诱饵的目录：桌面、图片、文档、除 C 盘外的固定磁盘根目录。</summary>
        private static List<string> EnumerateTargetFolders()
        {
            var folders = new List<string>();

            foreach (Environment.SpecialFolder folder in new[]
            {
                Environment.SpecialFolder.DesktopDirectory,
                Environment.SpecialFolder.MyPictures,
                Environment.SpecialFolder.MyDocuments,
            })
            {
                string path = Environment.GetFolderPath(folder);
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                {
                    folders.Add(path);
                }
            }

            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed
                        || !drive.IsReady
                        || drive.Name.StartsWith("C:", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    folders.Add(drive.RootDirectory.FullName);
                }
                catch
                {
                    // 单个磁盘不可访问时跳过
                }
            }

            return folders;
        }

        private static bool CreateBaitFiles(out string error)
        {
            error = string.Empty;
            BaitFiles.Clear();

            try
            {
                foreach (string folder in EnumerateTargetFolders())
                {
                    try
                    {
                        // 清理上次异常退出遗留的诱饵文件，避免不断累积
                        CleanStaleBaits(folder);

                        for (int index = 0; index < BaitsPerFolder; index++)
                        {
                            // 文件名：! + 随机内容 + .txt / .png
                            string extension = index % 2 == 0 ? ".txt" : ".png";
                            string randomName = Guid.NewGuid().ToString("N").Substring(0, 12);
                            string path = Path.Combine(folder, $"{BaitPrefix}{randomName}{extension}");

                            // 已存在则保留原有内容，只确保隐藏属性
                            if (!File.Exists(path))
                            {
                                WriteBaitFile(path);
                            }

                            try
                            {
                                File.SetAttributes(path, FileAttributes.Hidden);
                            }
                            catch
                            {
                                // 隐藏属性失败不影响监控
                            }

                            BaitFiles.Add(path);
                        }
                    }
                    catch (Exception ex)
                    {
                        // 单个目录只读 / 无权限时继续处理其他目录
                        AppLog.Error($"勒索病毒防护：目录不可写，已跳过 {folder}", ex);
                    }
                }

                if (BaitFiles.Count == 0)
                {
                    error = Localization.T("RansomwareNoFolder");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error("勒索病毒防护：创建诱饵文件失败", ex);
                error = string.Format(Localization.T("RansomwareCreateFailed"), ex.Message);
                return false;
            }
        }

        /// <summary>1080P 诱饵图片内容（首次使用时生成并缓存）。</summary>
        private static readonly Lazy<byte[]> BaitPngBytes = new(CreateBaitPng);

        /// <summary>写入诱饵内容：.png 为真实可打开的 1080P 图片，.txt 为随机字符串。</summary>
        private static void WriteBaitFile(string path)
        {
            if (string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
            {
                File.WriteAllBytes(path, BaitPngBytes.Value);
            }
            else
            {
                File.WriteAllText(path, CreateBaitText());
            }
        }

        /// <summary>生成 128~256 位随机字符串（字母 + 数字），每次新建都不同。</summary>
        private static string CreateBaitText()
        {
            const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
            int length = 128 + RandomNumberGenerator.GetInt32(129);
            var buffer = new char[length];
            for (int index = 0; index < length; index++)
            {
                buffer[index] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
            }

            return new string(buffer);
        }

        /// <summary>生成 1920×1080、中央写着「该图片是防勒索所用」的 PNG。</summary>
        private static byte[] CreateBaitPng()
        {
            const int width = 1920;
            const int height = 1080;
            const string text = "该图片是防勒索所用";

            using var bitmap = new SKBitmap(width, height);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(new SKColor(0x1F, 0x1F, 0x1F));

            SKTypeface typeface = SKTypeface.FromFamilyName("Microsoft YaHei", SKFontStyle.Bold)
                ?? SKTypeface.Default;
            using var paint = new SKPaint
            {
                Color = SKColors.White,
                IsAntialias = true,
                TextSize = 96,
                TextAlign = SKTextAlign.Center,
                Typeface = typeface,
            };

            SKFontMetrics metrics = paint.FontMetrics;
            float baseline = height / 2f - (metrics.Ascent + metrics.Descent) / 2f;
            canvas.DrawText(text, width / 2f, baseline, paint);
            canvas.Flush();

            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        /// <summary>判断文件名是否符合诱饵命名：! + 12 位十六进制 + .txt/.png，或旧版 !wpt_guard_N。</summary>
        private static bool IsBaitFileName(string name)
        {
            if (string.IsNullOrEmpty(name) || name[0] != '!')
            {
                return false;
            }

            if (name.StartsWith("!wpt_guard_", StringComparison.Ordinal))
            {
                return name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
            }

            if (name.Length != 17)
            {
                return false;
            }

            bool text = name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);
            bool image = name.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
            if (!text && !image)
            {
                return false;
            }

            for (int index = 1; index < 13; index++)
            {
                char c = name[index];
                bool hex = (c >= '0' && c <= '9')
                    || (c >= 'a' && c <= 'f')
                    || (c >= 'A' && c <= 'F');
                if (!hex)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>删除目录中遗留的诱饵文件（只匹配本程序生成的命名）。</summary>
        private static void CleanStaleBaits(string folder)
        {
            foreach (string pattern in new[] { "!*.txt", "!*.png" })
            {
                foreach (string file in Directory.EnumerateFiles(folder, pattern))
                {
                    if (!IsBaitFileName(Path.GetFileName(file)))
                    {
                        continue;
                    }

                    try
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                        File.Delete(file);
                    }
                    catch
                    {
                        // 文件被占用时跳过，不影响本次创建
                    }
                }
            }
        }

        /// <summary>检查诱饵文件是否仍存在，被删除或改名后自动按原路径重建。</summary>
        private static void EnsureBaitFiles()
        {
            lock (Sync)
            {
                if (!_active)
                {
                    return;
                }

                foreach (string path in BaitFiles)
                {
                    try
                    {
                        if (File.Exists(path))
                        {
                            continue;
                        }

                        WriteBaitFile(path);
                        File.SetAttributes(path, FileAttributes.Hidden);
                        AppLog.Operation($"勒索病毒防护：诱饵文件缺失，已自动重建 {path}");
                    }
                    catch
                    {
                        // 下次轮询继续尝试
                    }
                }
            }
        }

        private static void DeleteBaitFiles()
        {
            foreach (string file in BaitFiles)
            {
                try
                {
                    if (File.Exists(file))
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                        File.Delete(file);
                    }
                }
                catch
                {
                    // 诱饵文件残留不影响功能
                }
            }

            BaitFiles.Clear();
        }

        // ------------------------------------------------------------------
        // 告警轮询与询问窗口
        // ------------------------------------------------------------------

        private static void PollAlerts(object? state)
        {
            // 诱饵文件被删除（或改名后原路径消失）时每秒自动重建
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref _lastBaitCheck);
            if (now - last >= 1000
                && Interlocked.CompareExchange(ref _lastBaitCheck, now, last) == last)
            {
                EnsureBaitFiles();
            }

            if (!_active || Interlocked.CompareExchange(ref _handlingAlert, 1, 0) != 0)
            {
                return;
            }

            bool waitingForUser = false;
            try
            {
                // 逐个处理告警，同时最多弹一个询问窗口
                for (int index = 0; index < 8; index++)
                {
                    if (!DriverClient.TryPollRansomwareAlert(out RansomwareAlert alert))
                    {
                        return;
                    }

                    if (alert.ProcessId == 0
                        || alert.ProcessId == 4
                        || alert.ProcessId == (uint)Environment.ProcessId)
                    {
                        DriverClient.ReleaseRansomware(alert.ProcessId, out _);
                        continue;
                    }

                    ShowAlert(alert);
                    waitingForUser = true;
                    return;
                }
            }
            finally
            {
                // 弹出窗口后保持占用，直到用户点击按钮（Resolve 中释放）
                if (!waitingForUser)
                {
                    Interlocked.Exchange(ref _handlingAlert, 0);
                }
            }
        }

        /// <summary>
        /// 弹出询问：优先切到高隔离安全桌面（独立桌面 + 独立告警进程，其他窗口不可见、输入被隔离）；
        /// 安全桌面不可用时回退到进程内的全屏遮罩窗口。
        /// </summary>
        private static void ShowAlert(RansomwareAlert alert)
        {
            var thread = new Thread(() =>
            {
                RansomwareAction? choice = null;
                try
                {
                    choice = SecureDesktopAlertHost.TryShow(alert.ProcessId);
                }
                catch (Exception ex)
                {
                    AppLog.Error("勒索病毒防护：安全桌面告警失败", ex);
                }

                if (choice.HasValue)
                {
                    Resolve(alert.ProcessId, choice.Value);
                    return;
                }

                ShowOverlayAlert(alert);
            })
            {
                IsBackground = true,
                Name = "RansomwareAlert",
            };

            thread.Start();
        }

        /// <summary>回退方案：在界面线程弹出独立的 WinUI 全屏遮罩窗口（不显示主界面）。</summary>
        private static void ShowOverlayAlert(RansomwareAlert alert)
        {
            var dispatcher = App.MainWindow?.DispatcherQueue;
            if (dispatcher is null || !dispatcher.TryEnqueue(() =>
            {
                try
                {
                    if (_alertWindow is not null)
                    {
                        // 已有窗口时先恢复进程，避免用户一直看不到告警
                        DriverClient.SetFrozen(alert.ProcessId, false, out _);
                        DriverClient.ReleaseRansomware(alert.ProcessId, out _);
                        Interlocked.Exchange(ref _handlingAlert, 0);
                        return;
                    }

                    var window = new RansomwareAlertWindow(alert.ProcessId);
                    _alertWindow = window;
                    window.Resolved += action =>
                    {
                        _alertWindow = null;
                        Resolve(alert.ProcessId, action);
                    };
                    window.Closed += (_, _) =>
                    {
                        // 窗口被异常关闭时按「放行」处理，避免进程永久挂起
                        if (_alertWindow == window)
                        {
                            _alertWindow = null;
                            Resolve(alert.ProcessId, RansomwareAction.Allow);
                        }
                    };
                    window.Activate();
                }
                catch (Exception ex)
                {
                    AppLog.Error("勒索病毒防护：弹出询问窗口失败", ex);
                    DriverClient.SetFrozen(alert.ProcessId, false, out _);
                    DriverClient.ReleaseRansomware(alert.ProcessId, out _);
                    Interlocked.Exchange(ref _handlingAlert, 0);
                }
            }))
            {
                // 界面不可用时恢复进程
                DriverClient.SetFrozen(alert.ProcessId, false, out _);
                DriverClient.ReleaseRansomware(alert.ProcessId, out _);
                Interlocked.Exchange(ref _handlingAlert, 0);
            }
        }

        private static void Resolve(uint processId, RansomwareAction action)
        {
            AppLog.Operation(
                $"勒索病毒防护：PID {processId} 选择{action switch { RansomwareAction.Allow => "放行", RansomwareAction.Block => "拦截", _ => "阻止并隔离" }}");

            if (action == RansomwareAction.Allow)
            {
                // 每次都独立判断，不记住任何"已放行"的进程
                DriverClient.SetFrozen(processId, false, out _);
                DriverClient.ReleaseRansomware(processId, out _);
                Interlocked.Exchange(ref _handlingAlert, 0);
                return;
            }

            // 结束进程之前先拿到二进制路径，进程死后就无法再解析了
            string? imagePath = action == RansomwareAction.BlockAndQuarantine
                ? TryGetProcessPath(processId)
                : null;

            if (DriverClient.TerminateProcess(processId, ProcessKillMethod.ZwTerminateProcess, out _)
                != DriverCallState.Success)
            {
                try
                {
                    using Process process = Process.GetProcessById((int)processId);
                    process.Kill();
                }
                catch
                {
                    // 进程可能已经退出
                }
            }

            if (action == RansomwareAction.BlockAndQuarantine && !string.IsNullOrEmpty(imagePath))
            {
                MoveToRecycleBin(imagePath);
            }

            DriverClient.ReleaseRansomware(processId, out _);
            Interlocked.Exchange(ref _handlingAlert, 0);
        }

        private static string? TryGetProcessPath(uint processId)
        {
            try
            {
                using Process process = Process.GetProcessById((int)processId);
                return process.MainModule?.FileName;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 把二进制移入回收站：优先走 Shell 的回收站删除（可还原）；
        /// 文件仍被占用时退回内核强制删除，保证二进制不会留在原地。
        /// </summary>
        private static void MoveToRecycleBin(string path)
        {
            try
            {
                if (RecycleFile(path))
                {
                    AppLog.Operation($"勒索病毒防护：已移入回收站 {path}");
                    return;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("勒索病毒防护：移入回收站失败", ex);
            }

            if (!FileFilterService.TryToNtPath(path, out string ntPath))
            {
                AppLog.Error($"勒索病毒防护：无法解析二进制路径，已放弃隔离 {path}");
                return;
            }

            DriverCallState state = DriverClient.ForceDeleteFile(
                ntPath, out _, out int status, out _, out _);
            AppLog.Operation(
                state == DriverCallState.Success
                    ? $"勒索病毒防护：回收站不可用，已内核删除 {path}"
                    : $"勒索病毒防护：隔离失败 {path}（{state}，状态 {status:X8}）");
        }

        /// <summary>调用 Shell 删除接口，带 FOF_ALLOWUNDO 即移入回收站。</summary>
        private static bool RecycleFile(string path)
        {
            // pFrom 需要双 '\0' 结尾
            string from = path + "\0\0";
            SHFILEOPSTRUCT operation = new()
            {
                wFunc = FoDelete,
                pFrom = from,
                fFlags = FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi | FofNoConfirmMkDir,
            };

            return SHFileOperationW(ref operation) == 0 && operation.fAnyOperationsAborted == 0;
        }

        private const uint FoDelete = 3;
        private const ushort FofSilent = 0x0004;
        private const ushort FofNoConfirmation = 0x0010;
        private const ushort FofAllowUndo = 0x0040;
        private const ushort FofNoConfirmMkDir = 0x0200;
        private const ushort FofNoErrorUi = 0x0400;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEOPSTRUCT
        {
            public nint hwnd;
            public uint wFunc;
            public string pFrom;
            public string? pTo;
            public ushort fFlags;
            public int fAnyOperationsAborted;
            public nint hNameMappings;
            public string? lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHFileOperationW(ref SHFILEOPSTRUCT operation);
    }
}
