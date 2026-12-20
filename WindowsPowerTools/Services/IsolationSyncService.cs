using System;
using System.Collections.Generic;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 软件隔离同步：把设置中保存的规则整体下发给内核驱动。
    /// 驱动只保留一份规则表，因此每次都先清空再逐条下发；驱动未加载时静默跳过，
    /// 等下次驱动加载成功（或重新保存规则）时再同步。
    /// </summary>
    internal static class IsolationSyncService
    {
        /// <summary>把 AppSettings 中的隔离规则同步到驱动（先清空再添加）。</summary>
        public static void Apply()
        {
            if (!DriverClient.IsWindows10OrLater)
            {
                return;
            }

            // 驱动未加载：规则留在设置里，加载成功后由 DriverLoadService 再次调用
            if (!DriverClient.IsDriverRunning())
            {
                AppLog.Debug("软件隔离：驱动未运行，跳过同步");
                return;
            }

            DriverCallState clearState = DriverClient.IsolationClear(out int clearStatus);
            if (clearState != DriverCallState.Success)
            {
                // 清空失败时不再下发，避免旧规则与新规则叠加
                AppLog.Error($"软件隔离：清空驱动规则失败（{clearState}，状态 0x{clearStatus:X8}）");
                return;
            }

            IsolationRule[] rules;
            try
            {
                // 取快照：下发过程中界面可能同时增删规则
                rules = AppSettings.IsolationRules.ToArray();
            }
            catch (Exception ex)
            {
                AppLog.Error("软件隔离：读取规则失败", ex);
                return;
            }

            int applied = 0;
            foreach (IsolationRule rule in rules)
            {
                if (rule is null || !rule.Enabled || string.IsNullOrWhiteSpace(rule.ImagePath))
                {
                    continue;
                }

                if (!FileFilterService.TryToNtPath(rule.ImagePath, out string imageNtPath))
                {
                    AppLog.Error($"软件隔离：跳过规则「{rule.Name}」，无法解析映像路径 {rule.ImagePath}");
                    continue;
                }

                var pathEntries = new List<(string NtPath, uint Permissions)>();
                if (rule.DiskEntries is not null)
                {
                    foreach (IsolationDiskEntry entry in rule.DiskEntries)
                    {
                        if (entry is null || string.IsNullOrWhiteSpace(entry.Path))
                        {
                            continue;
                        }

                        if (!FileFilterService.TryToNtPath(entry.Path, out string ntPath))
                        {
                            AppLog.Error($"软件隔离：规则「{rule.Name}」跳过无法转换的磁盘路径 {entry.Path}");
                            continue;
                        }

                        // 每个条目带着自己的权限位下发（0x1B 表示读写重命名移动全部禁止）
                        pathEntries.Add((ntPath, entry.Permissions));
                    }
                }

                DriverCallState state = DriverClient.IsolationAdd(
                    imageNtPath,
                    rule.Scope,
                    rule.DiskMode,
                    rule.WindowPolicy,
                    rule.WindowStatus,
                    rule.ProcessPolicy,
                    rule.ProcessStatus,
                    pathEntries,
                    out int status);

                if (state == DriverCallState.Success)
                {
                    applied++;
                }
                else
                {
                    AppLog.Error($"软件隔离：下发规则「{rule.Name}」失败（{state}，状态 0x{status:X8}）");
                }
            }

            AppLog.Operation($"软件隔离：已同步 {applied}/{rules.Length} 条规则");
            LogHookStatus();
        }

        /// <summary>读取驱动上报的挂钩状态并写日志：安装成功、失败都要留痕。</summary>
        private static void LogHookStatus()
        {
            DriverCallState state = DriverClient.IsolationStatus(
                out uint processHook, out uint windowHook, out uint ruleCount, out int writeStatus, out int status);
            if (state != DriverCallState.Success)
            {
                AppLog.Error($"软件隔离：查询内核挂钩状态失败（{state}，状态 0x{status:X8}）");
                return;
            }

            string writeNote = writeStatus < 0 ? $"，最近写入错误 0x{writeStatus:X8}" : string.Empty;
            AppLog.Operation(
                $"软件隔离：内核状态 规则 {ruleCount} 条，进程枚举挂钩={HookStateText(processHook)}，窗口枚举挂钩={HookStateText(windowHook)}{writeNote}");
        }

        private static string HookStateText(uint value) => value switch
        {
            0 => "无需安装",
            1 => "已安装",
            2 => "安装失败：读取函数入口失败",
            3 => "安装失败：入口指令无法安全搬移",
            4 => "安装失败：分配可执行内存失败",
            5 => "安装失败：写入补丁失败",
            6 => "安装失败：找不到目标函数",
            7 => "安装失败：参数无效或 IRQL 过高",
            _ => $"安装失败（未知原因 {value}）",
        };
    }
}
