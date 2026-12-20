using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 「文件右键菜单」：在 HKCU 下维护资源管理器右键菜单（文件、文件夹通用），
    /// 提供 <c>--force-delete</c>（内核级强制删除）与 <c>--open-in-file-view</c>（在「文件」视图查看）两项命令。
    /// </summary>
    internal static class FileContextMenuService
    {
        /// <summary>启动参数：强制删除指定文件 / 文件夹。</summary>
        public const string ForceDeleteSwitch = "--force-delete";

        /// <summary>启动参数：在「文件」视图查看指定文件 / 文件夹。</summary>
        public const string OpenInFileViewSwitch = "--open-in-file-view";

        // AllFilesystemObjects 同时覆盖文件与文件夹，多选混选也能正确命中
        private const string ShellRoot = @"Software\Classes\AllFilesystemObjects\shell\";
        private const string ForceDeleteKeyPath = ShellRoot + "WindowsPowerToolsForceDelete";
        private const string OpenInFileViewKeyPath = ShellRoot + "WindowsPowerToolsOpenInFileView";

        // 旧版只注册在 * 下的单项「强制删除」，需要清理
        private const string LegacyForceDeleteKeyPath = @"Software\Classes\*\shell\WindowsPowerToolsForceDelete";

        private static readonly string[] MenuKeyPaths =
        {
            ForceDeleteKeyPath,
            OpenInFileViewKeyPath,
            LegacyForceDeleteKeyPath,
        };

        private static bool _applied;
        private static bool _lastEnabled;
        private static string? _lastForceText;
        private static string? _lastViewText;

        // 多选时资源管理器会同时拉起多个进程，用互斥量选出协调者并把路径汇总到一个窗口
        private static Mutex? _forceDeleteCollectMutex;
        private static string CollectFolder =>
            Path.Combine(Path.GetTempPath(), "WindowsPowerTools.ForceDelete");

        private static string ViewRequestFile =>
            Path.Combine(Path.GetTempPath(), "WindowsPowerTools.FileView", "request.txt");

        /// <summary>按当前设置与语言同步右键菜单（幂等，可重复调用）。</summary>
        public static void Apply()
        {
            // 强制删除依赖内核驱动：只有内核开关 + 开关同时打开才注册右键菜单
            bool enabled = AppSettings.KernelEnabled && AppSettings.ForceDeleteContextMenuEnabled;
            string forceText = Localization.T("ForceDeleteMenuText");
            string viewText = Localization.T("OpenInFileViewMenuText");

            if (_applied
                && _lastEnabled == enabled
                && _lastForceText == forceText
                && _lastViewText == viewText)
            {
                return;
            }

            try
            {
                // 旧版的单项菜单始终清理掉
                Registry.CurrentUser.DeleteSubKeyTree(LegacyForceDeleteKeyPath, throwOnMissingSubKey: false);

                if (!enabled)
                {
                    foreach (string keyPath in MenuKeyPaths)
                    {
                        Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
                    }
                }
                else
                {
                    string exePath = Environment.ProcessPath
                        ?? Path.Combine(AppContext.BaseDirectory, "WindowsPowerTools.exe");

                    WriteVerb(ForceDeleteKeyPath, forceText, exePath, $"{ForceDeleteSwitch} \"%1\"");
                    WriteVerb(OpenInFileViewKeyPath, viewText, exePath, $"{OpenInFileViewSwitch} \"%1\"");
                }

                _applied = true;
                _lastEnabled = enabled;
                _lastForceText = forceText;
                _lastViewText = viewText;
            }
            catch (Exception exception)
            {
                AppLog.Error("更新文件右键菜单失败", exception);
            }
        }

        /// <summary>写入一项右键命令：名称、图标与命令行参数。</summary>
        private static void WriteVerb(string keyPath, string text, string exePath, string arguments)
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(keyPath);
            key.SetValue(null, text);
            key.SetValue("MUIVerb", text);
            key.SetValue("Icon", $"\"{exePath}\",0");
            // Player：多选时把全部选中项放进同一条命令行，便于一次确认批量处理
            key.SetValue("MultiSelectModel", "Player");

            using RegistryKey command = key.CreateSubKey("command");
            command.SetValue(null, $"\"{exePath}\" {arguments}");
        }

        /// <summary>从命令行参数中取出指定开关后面的全部目标路径。</summary>
        public static bool TryGetTargets(string[] args, string @switch, out List<string> paths)
        {
            paths = new List<string>();

            for (int index = 0; index < args.Length; index++)
            {
                if (!string.Equals(args[index], @switch, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                for (int next = index + 1; next < args.Length; next++)
                {
                    if (string.IsNullOrWhiteSpace(args[next]))
                    {
                        continue;
                    }

                    paths.Add(args[next]);
                }

                break;
            }

            return paths.Count > 0;
        }

        /// <summary>从命令行参数中取出 <c>--force-delete</c> 后面的全部目标路径。</summary>
        public static bool TryGetForceDeleteTargets(string[] args, out List<string> paths) =>
            TryGetTargets(args, ForceDeleteSwitch, out paths);

        /// <summary>从命令行参数中取出 <c>--open-in-file-view</c> 后面的全部目标路径。</summary>
        public static bool TryGetOpenInFileViewTargets(string[] args, out List<string> paths) =>
            TryGetTargets(args, OpenInFileViewSwitch, out paths);

        /// <summary>
        /// 记下「在文件视图查看」请求：本次进程可能只是被资源管理器拉起的转发进程，
        /// 真正处理它的是已运行的实例（或本次启动的主实例）。
        /// </summary>
        public static void WriteFileViewRequest(IEnumerable<string> paths)
        {
            try
            {
                string file = ViewRequestFile;
                string? folder = Path.GetDirectoryName(file);
                if (string.IsNullOrEmpty(folder))
                {
                    return;
                }

                Directory.CreateDirectory(folder);
                File.WriteAllLines(file, new List<string>(paths));
            }
            catch (Exception exception)
            {
                AppLog.Error("写入「在文件视图查看」请求失败", exception);
            }
        }

        /// <summary>取出并清除待处理的「在文件视图查看」目标；没有请求时返回 null。</summary>
        public static string? TakePendingFileViewPath()
        {
            string file = ViewRequestFile;
            try
            {
                if (!File.Exists(file))
                {
                    return null;
                }

                // 请求文件超过 5 分钟视为上次异常退出的残留
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromMinutes(5))
                {
                    File.Delete(file);
                    return null;
                }

                string[] lines = File.ReadAllLines(file);
                File.Delete(file);

                foreach (string line in lines)
                {
                    string target = line.Trim();
                    if (target.Length > 0)
                    {
                        return target;
                    }
                }

                return null;
            }
            catch (Exception exception)
            {
                AppLog.Error("读取「在文件视图查看」请求失败", exception);
                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // 忽略清理失败
                }

                return null;
            }
        }

        /// <summary>
        /// 汇总本次多选强制删除的全部路径：同时启动的多个助手进程只保留一个协调者，
        /// 其余进程把路径写入临时目录后直接退出，协调者等待片刻后一次性读取。
        /// 返回 null 表示当前进程不是协调者，应立即退出。
        /// </summary>
        public static List<string>? CollectForceDeletePaths(IEnumerable<string> ownPaths)
        {
            var own = new List<string>(ownPaths);
            string folder = CollectFolder;

            try
            {
                Directory.CreateDirectory(folder);
                CleanupStaleCollectFiles(folder);
                string ownFile = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".txt");
                string tempFile = ownFile + ".tmp";
                File.WriteAllLines(tempFile, own);
                // 原子落盘，避免协调者读到写了一半的文件
                File.Move(tempFile, ownFile);
            }
            catch
            {
                // 临时目录不可用时退化为单独处理本进程的路径
                return own;
            }

            bool isCoordinator;
            try
            {
                _forceDeleteCollectMutex = new Mutex(
                    true, @"Local\WindowsPowerTools.ForceDelete", out isCoordinator);
            }
            catch
            {
                return own;
            }

            if (!isCoordinator)
            {
                return null;
            }

            // 收集窗口：持续收取其他进程写入的路径，连续 300ms 没有新文件即认为收集完成（最多 2 秒）
            var collected = new List<string>();
            long deadline = Environment.TickCount64 + 2000;
            long lastSeen = Environment.TickCount64;

            while (Environment.TickCount64 < deadline)
            {
                bool found = false;
                try
                {
                    foreach (string file in Directory.EnumerateFiles(folder, "*.txt"))
                    {
                        found = true;
                        try
                        {
                            collected.AddRange(File.ReadAllLines(file));
                        }
                        catch
                        {
                            // 忽略读取失败的文件
                        }

                        try
                        {
                            File.Delete(file);
                        }
                        catch
                        {
                            // 下次启动时清理
                        }
                    }
                }
                catch
                {
                    break;
                }

                long now = Environment.TickCount64;
                if (found)
                {
                    lastSeen = now;
                }
                else if (now - lastSeen >= 300)
                {
                    break;
                }

                Thread.Sleep(50);
            }

            var result = new List<string>();
            foreach (string path in collected)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                if (!result.Exists(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add(path);
                }
            }

            if (result.Count == 0)
            {
                result.AddRange(own);
            }

            return result;
        }

        /// <summary>清理两分钟前的汇总临时文件，避免上次异常退出遗留的路径混入。</summary>
        private static void CleanupStaleCollectFiles(string folder)
        {
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddMinutes(-2);
                foreach (string file in Directory.EnumerateFiles(folder, "*.txt"))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                        {
                            File.Delete(file);
                        }
                    }
                    catch
                    {
                        // 忽略单个文件清理失败
                    }
                }
            }
            catch
            {
                // 目录不可访问时忽略
            }
        }

        /// <summary>把 DOS 路径（C:\...）转换成文件对象里保存的 NT 路径（\Device\HarddiskVolumeX\...）。</summary>
        internal static string? TryGetNtPath(string fullPath)
        {
            string root = Path.GetPathRoot(fullPath) ?? string.Empty;
            if (root.Length < 2 || root[1] != ':')
            {
                // 网络路径 / 设备路径暂不转换
                return null;
            }

            var device = new StringBuilder(1024);
            if (QueryDosDeviceW(root.Substring(0, 2), device, (uint)device.Capacity) == 0)
            {
                return null;
            }

            return device + fullPath.Substring(2);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint QueryDosDeviceW(string deviceName, StringBuilder targetPath, uint maxChars);
    }
}
