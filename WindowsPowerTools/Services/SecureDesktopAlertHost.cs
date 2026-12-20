using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace WindowsPowerTools.Services
{
    /// <summary>勒索病毒告警中用户的选择。</summary>
    public enum RansomwareAction
    {
        /// <summary>放行，只解冻进程。</summary>
        Allow = 0,

        /// <summary>拦截，结束进程。</summary>
        Block = 1,

        /// <summary>阻止并隔离：结束进程后把其二进制移入回收站。</summary>
        BlockAndQuarantine = 2,
    }

    /// <summary>
    /// 勒索病毒告警的「高隔离安全桌面」宿主：创建独立的桌面并切换过去，
    /// 再在桌面上启动一个只显示告警窗口的助手进程，等用户做出选择后切回原桌面。
    /// 与 UAC 的安全桌面同思路：其他程序的窗口不可见、输入被隔离。
    /// </summary>
    internal static class SecureDesktopAlertHost
    {
        /// <summary>启动参数：在安全桌面上显示勒索病毒告警，退出码即用户选择。</summary>
        public const string AlertSwitch = "--ransomware-alert";

        /// <summary>用户选择的退出码：0 = 放行，1 = 拦截，2 = 阻止并隔离。</summary>
        public const int BlockExitCode = 1;

        /// <summary>阻止并隔离的退出码。</summary>
        public const int QuarantineExitCode = 2;

        /// <summary>用户一直不选择时的兜底时限。</summary>
        private const int WaitMilliseconds = 120_000;

        /// <summary>等助手窗口建好的时限；超时则回退到遮罩告警。</summary>
        private const int ReadyTimeoutMilliseconds = 15_000;

        /// <summary>助手就绪事件的名称前缀。</summary>
        private const string ReadyEventPrefix = "Local\\WindowsPowerTools.AlertReady.";

        /// <summary>桌面切换完成事件的名称前缀。</summary>
        private const string SwitchedEventPrefix = "Local\\WindowsPowerTools.AlertSwitched.";

        /// <summary>助手侧：需要通知就绪的事件名（由命令行传入）。</summary>
        private static string? ReadyEventName;

        /// <summary>助手侧：宿主切换完桌面后置位的事件名。</summary>
        private static string? SwitchedEventName;

        private const uint DesktopAllAccess = 0x000F01FF;
        private const uint DesktopSwitchDesktop = 0x0100;
        private const uint WaitTimeout = 0x00000102;

        // 进程对象收紧：只允许 SYSTEM 持有句柄，其他进程连查询都打不开
        private const uint CreateSuspended = 0x00000004;
        private const uint ProcessAllAccess = 0x001FFFFF;
        private const int SeKernelObject = 6;
        private const uint OwnerSecurityInformation = 0x00000001;
        private const uint DaclSecurityInformation = 0x00000004;
        private const uint ProtectedDaclSecurityInformation = 0x80000000;
        private const uint TokenAdjustPrivileges = 0x0020;
        private const uint TokenQuery = 0x0008;
        private const uint SePrivilegeEnabled = 0x00000002;

        /// <summary>安全桌面在本会话内是否可用（远程会话同样支持）。</summary>
        public static bool IsAvailable => DriverClient.IsWindows10OrLater;

        /// <summary>
        /// 在安全桌面上询问用户。返回 true 表示拦截，false 表示放行；
        /// 返回 null 表示安全桌面不可用，调用方应回退到进程内的全屏遮罩窗口。
        /// </summary>
        public static RansomwareAction? TryShow(uint processId)
        {
            if (!IsAvailable)
            {
                return null;
            }

            // 必须先记住"切换之前"的桌面。切换过去之后 OpenInputDesktop 返回的就是安全桌面
            // 自己，用它切回等于原地不动，用户会被永久困在安全桌面上。
            nint origin = OpenInputDesktop(0, false, DesktopSwitchDesktop);
            if (origin == 0)
            {
                origin = OpenDesktopW("Default", 0, false, DesktopSwitchDesktop);
            }

            if (origin == 0)
            {
                AppLog.Error(
                    $"勒索病毒防护：无法获取当前桌面（Win32 {Marshal.GetLastWin32Error()}），回退到遮罩告警");
                return null;
            }

            string desktopName = "WindowsPowerTools.Secure." + Guid.NewGuid().ToString("N");
            nint desktop = CreateDesktopW(desktopName, null, nint.Zero, 0, DesktopAllAccess, nint.Zero);
            if (desktop == 0)
            {
                AppLog.Error($"勒索病毒防护：创建安全桌面失败（Win32 {Marshal.GetLastWin32Error()}）");
                CloseDesktop(origin);
                return null;
            }

            string readyEventName = ReadyEventPrefix + Guid.NewGuid().ToString("N");
            string switchedEventName = SwitchedEventPrefix + Guid.NewGuid().ToString("N");
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyEventName);
            using var switched = new EventWaitHandle(false, EventResetMode.ManualReset, switchedEventName);

            bool switchedDesktop = false;
            try
            {
                if (!StartAlertProcess(
                        desktopName, readyEventName, switchedEventName, processId, out PROCESS_INFORMATION process))
                {
                    return null;
                }

                try
                {
                    // 先等助手把窗口建好再切桌面，否则用户要盯着空桌面等整个 WinUI 进程冷启动
                    if (!ready.WaitOne(ReadyTimeoutMilliseconds))
                    {
                        AppLog.Error("勒索病毒防护：告警窗口未就绪，改为遮罩告警");
                        TerminateProcess(process.hProcess, 0);
                        return null;
                    }

                    // 窗口已经完全建好，再收紧句柄，避免影响 WinUI 自身的启动与合成
                    LockdownProcess(process.hProcess, process.hThread);

                    if (!SwitchDesktop(desktop))
                    {
                        AppLog.Error($"勒索病毒防护：切换安全桌面失败（Win32 {Marshal.GetLastWin32Error()}）");
                        TerminateProcess(process.hProcess, 0);
                        return null;
                    }

                    switchedDesktop = true;
                    // 窗口是在非活动桌面上建好的，WinUI 不会出第一帧；
                    // 通知助手在桌面变成活动桌面后重新激活并强制布局一次
                    switched.Set();

                    return WaitForChoice(process);
                }
                finally
                {
                    CloseHandle(process.hThread);
                    CloseHandle(process.hProcess);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("勒索病毒防护：安全桌面告警异常", ex);
                return null;
            }
            finally
            {
                if (switchedDesktop)
                {
                    SwitchToDesktop(origin);
                }

                CloseDesktop(desktop);
                CloseDesktop(origin);
            }
        }

        /// <summary>在目标桌面上启动告警助手进程（此时还不切桌面）。</summary>
        private static bool StartAlertProcess(
            string desktopName,
            string readyEventName,
            string switchedEventName,
            uint processId,
            out PROCESS_INFORMATION process)
        {
            string exePath = Environment.ProcessPath
                ?? System.IO.Path.Combine(AppContext.BaseDirectory, "WindowsPowerTools.exe");
            string commandLine =
                $"\"{exePath}\" {AlertSwitch} {processId} {readyEventName} {switchedEventName}";

            var startup = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = desktopName,
            };

            if (!CreateProcessW(
                    null,
                    commandLine,
                    nint.Zero,
                    nint.Zero,
                    false,
                    CreateSuspended,
                    nint.Zero,
                    System.IO.Path.GetDirectoryName(exePath),
                    ref startup,
                    out process))
            {
                AppLog.Error($"勒索病毒防护：启动安全桌面告警失败（Win32 {Marshal.GetLastWin32Error()}）");
                return false;
            }

            // 先以挂起状态创建，第一时间恢复运行；句柄收紧放到窗口就绪之后，
            // 否则会干扰 WinUI 自身的初始化与合成（表现为窗口内容空白）
            ResumeThread(process.hThread);
            return true;
        }

        /// <summary>
        /// 把告警进程与主线程对象的拥有者改为 SYSTEM、DACL 只授予 SYSTEM，
        /// 并设为受保护（不继承），让本进程以外的任何进程都拿不到句柄。
        /// </summary>
        private static void LockdownProcess(nint process, nint thread)
        {
            EnablePrivilege("SeRestorePrivilege");

            if (!ConvertStringSidToSidW("S-1-5-18", out nint systemSid))
            {
                AppLog.Error($"勒索病毒防护：收紧告警进程失败（SID 解析 {Marshal.GetLastWin32Error()}）");
                return;
            }

            int sidLength = GetLengthSid(systemSid);
            uint aclSize = (uint)(8 + 4 + 4 + sidLength);
            nint acl = Marshal.AllocHGlobal((int)aclSize);
            try
            {
                if (!InitializeAcl(acl, aclSize, 2) || !AddAccessAllowedAce(acl, 2, ProcessAllAccess, systemSid))
                {
                    AppLog.Error($"勒索病毒防护：收紧告警进程失败（构造 DACL {Marshal.GetLastWin32Error()}）");
                    return;
                }

                RestrictKernelObject(process, systemSid, acl);
                RestrictKernelObject(thread, systemSid, acl);
            }
            finally
            {
                Marshal.FreeHGlobal(acl);
                LocalFree(systemSid);
            }
        }

        /// <summary>对单个内核对象收紧安全描述符：SYSTEM 拥有 + 仅 SYSTEM 可访问 + 不继承。</summary>
        private static void RestrictKernelObject(nint handle, nint systemSid, nint acl)
        {
            if (handle == 0)
            {
                return;
            }

            uint result = SetSecurityInfo(
                handle,
                SeKernelObject,
                OwnerSecurityInformation | DaclSecurityInformation | ProtectedDaclSecurityInformation,
                systemSid,
                nint.Zero,
                acl,
                nint.Zero);

            if (result != 0)
            {
                // 没有 SeRestorePrivilege 时改不了拥有者，退一步只收紧 DACL
                result = SetSecurityInfo(
                    handle,
                    SeKernelObject,
                    DaclSecurityInformation | ProtectedDaclSecurityInformation,
                    nint.Zero,
                    nint.Zero,
                    acl,
                    nint.Zero);
                if (result != 0)
                {
                    AppLog.Error($"勒索病毒防护：收紧告警句柄失败（Win32 {result}）");
                }
            }
        }

        /// <summary>启用本进程令牌里的指定特权（失败只记录，不影响主流程）。</summary>
        private static void EnablePrivilege(string name)
        {
            if (!OpenProcessToken(
                    GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out nint token))
            {
                return;
            }

            try
            {
                if (!LookupPrivilegeValueW(null, name, out LUID luid))
                {
                    return;
                }

                var privileges = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = SePrivilegeEnabled,
                };

                AdjustTokenPrivileges(token, false, ref privileges, 0, nint.Zero, nint.Zero);
            }
            finally
            {
                CloseHandle(token);
            }
        }

        /// <summary>等待用户在告警窗口上做出选择。</summary>
        private static RansomwareAction WaitForChoice(PROCESS_INFORMATION process)
        {
            if (WaitForSingleObject(process.hProcess, WaitMilliseconds) == WaitTimeout)
            {
                AppLog.Error("勒索病毒防护：安全桌面告警超时，按放行处理");
                TerminateProcess(process.hProcess, 0);
                return RansomwareAction.Allow;
            }

            if (!GetExitCodeProcess(process.hProcess, out uint exitCode))
            {
                return RansomwareAction.Allow;
            }

            return exitCode switch
            {
                (uint)BlockExitCode => RansomwareAction.Block,
                (uint)QuarantineExitCode => RansomwareAction.BlockAndQuarantine,
                _ => RansomwareAction.Allow,
            };
        }

        /// <summary>切回切换前的桌面。</summary>
        private static void SwitchToDesktop(nint desktop)
        {
            if (!SwitchDesktop(desktop))
            {
                AppLog.Error($"勒索病毒防护：切回原桌面失败（Win32 {Marshal.GetLastWin32Error()}）");
            }
        }

        /// <summary>
        /// 告警助手退出前的兜底：把自己所在的桌面切回 Default，
        /// 防止宿主进程异常消失后用户被困在安全桌面上。
        /// </summary>
        public static void EnsureDefaultDesktop()
        {
            nint desktop = OpenDesktopW("Default", 0, false, DesktopSwitchDesktop);
            if (desktop == 0)
            {
                return;
            }

            try
            {
                SwitchDesktop(desktop);
            }
            finally
            {
                CloseDesktop(desktop);
            }
        }

        /// <summary>命令行是否要求以安全桌面告警模式运行，并取出目标进程。</summary>
        public static bool TryGetAlertTarget(string[] args, out uint processId)
        {
            processId = 0;

            for (int index = 0; index < args.Length - 1; index++)
            {
                if (string.Equals(args[index], AlertSwitch, StringComparison.OrdinalIgnoreCase)
                    && uint.TryParse(args[index + 1], out uint parsed))
                {
                    processId = parsed;
                    // 第三、四参数是宿主创建的就绪 / 已切换事件名
                    if (index + 2 < args.Length)
                    {
                        ReadyEventName = args[index + 2];
                    }

                    if (index + 3 < args.Length)
                    {
                        SwitchedEventName = args[index + 3];
                    }

                    return processId != 0;
                }
            }

            return false;
        }

        /// <summary>
        /// 助手侧诊断日志：独立文件，避免与主进程共用 app.log 时被占用而丢日志。
        /// </summary>
        public static void HelperLog(string message)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wpt-alert-helper.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch
            {
                // 诊断日志失败不影响主流程
            }
        }

        /// <summary>助手侧：告警窗口已建好，通知宿主可以切换桌面了。</summary>
        public static void SignalReady()
        {
            SetEvent(ReadyEventName, "通知安全桌面告警就绪失败");
        }

        /// <summary>助手侧：等待宿主完成桌面切换。</summary>
        public static bool WaitSwitched(int milliseconds)
        {
            if (string.IsNullOrEmpty(SwitchedEventName))
            {
                return false;
            }

            try
            {
                using EventWaitHandle handle = EventWaitHandle.OpenExisting(SwitchedEventName);
                return handle.WaitOne(milliseconds);
            }
            catch (Exception ex)
            {
                AppLog.Error("勒索病毒防护：等待桌面切换事件失败", ex);
                return false;
            }
        }

        private static void SetEvent(string? name, string errorText)
        {
            if (string.IsNullOrEmpty(name))
            {
                return;
            }

            try
            {
                using EventWaitHandle handle = EventWaitHandle.OpenExisting(name);
                handle.Set();
            }
            catch (Exception ex)
            {
                AppLog.Error(errorText, ex);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string? lpReserved;
            public string? lpDesktop;
            public string? lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public nint lpReserved2;
            public nint hStdInput;
            public nint hStdOutput;
            public nint hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public nint hProcess;
            public nint hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateDesktopW(
            string desktopName, string? device, nint deviceMode, uint flags, uint desiredAccess, nint securityAttributes);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint OpenDesktopW(
            string desktopName, uint flags, bool inherit, uint desiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SwitchDesktop(nint desktop);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern nint OpenInputDesktop(uint flags, bool inherit, uint desiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(nint desktop);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessW(
            string? applicationName,
            string commandLine,
            nint processAttributes,
            nint threadAttributes,
            bool inheritHandles,
            uint creationFlags,
            nint environment,
            string? currentDirectory,
            ref STARTUPINFO startupInfo,
            out PROCESS_INFORMATION processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(nint handle, int milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(nint process, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(nint process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(nint handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(nint thread);

        [DllImport("kernel32.dll")]
        private static extern nint GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool ConvertStringSidToSidW(string stringSid, out nint sid);

        [DllImport("advapi32.dll")]
        private static extern int GetLengthSid(nint sid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool InitializeAcl(nint acl, uint aclSize, uint aclRevision);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AddAccessAllowedAce(
            nint acl, uint aceRevision, uint accessMask, nint sid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern uint SetSecurityInfo(
            nint handle,
            int objectType,
            uint securityInfo,
            nint owner,
            nint group,
            nint dacl,
            nint sacl);

        [DllImport("kernel32.dll")]
        private static extern nint LocalFree(nint memory);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(nint process, uint desiredAccess, out nint token);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LookupPrivilegeValueW(string? system, string name, out LUID luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(
            nint token,
            bool disableAll,
            ref TOKEN_PRIVILEGES newState,
            int bufferLength,
            nint previousState,
            nint returnLength);

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }
    }
}
