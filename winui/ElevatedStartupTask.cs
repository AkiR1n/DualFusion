using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Xml;
using Microsoft.Win32;

namespace DualFusion;

internal enum TaskQueryOutcome
{
    Absent = 0,
    Present = 1,
    AccessDenied = 2,
    Error = 3,
    Disabled = 4,
    StalePath = 5
}

// Official Windows Task Scheduler helper for GitHub desktop builds only.
// Uses structured Schedule.Service COM (language-independent Win32 HRESULTs, <2 ms, no schtasks exit-code ambiguity),
// SID-scoped per-user task names (\DualFusion\AutoStart-<SID>), and centralized serialized HKCU\Run ownership checks.
// Strictly disabled in Store / MSIX builds.
internal static class ElevatedStartupTask
{
    internal const string FolderPath = @"\DualFusion";
    internal const string LegacyLeafName = "AutoStart";
    internal const string LegacyTaskName = @"\DualFusion\AutoStart";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string LoginName = "DualFusion";
    const int TaskCreateOrUpdate = 6;
    const int TaskLogonInteractiveToken = 3;
    const int TaskEnumHidden = 1;
    const int HrFileNotFound = unchecked((int)0x80070002);
    const int HrPathNotFound = unchecked((int)0x80070003);
    const int HrAccessDenied = unchecked((int)0x80070005);

    static readonly object Gate = new();
    // 0 = unknown, 1 = confirmed absent or disabled (inactive), 2 = confirmed present and enabled
    static volatile int cachedState;
    // Monotonic generation bumped inside Gate on every explicit startup/permission mutation so
    // delayed background startup maintenance never overwrites a newer user toggle.
    static long mutationGeneration;

    internal static long CurrentMutationGeneration => System.Threading.Volatile.Read(ref mutationGeneration);
    internal static long BumpMutationGeneration() { lock (Gate) return System.Threading.Interlocked.Increment(ref mutationGeneration); }

    static bool Allowed => !StoreEnv.IsStoreBuild && !StoreEnv.IsPackaged && CoreRuntime.IsInstalled;

    internal static bool CachedExists => Allowed && cachedState == 2;

    internal static string LeafNameForSid(string userSid)
    {
        var sb = new StringBuilder(userSid.Length);
        foreach (char c in userSid)
            if (char.IsLetterOrDigit(c) || c == '-') sb.Append(c);
        return sb.Length > 0 ? $"AutoStart-{sb}" : LegacyLeafName;
    }

    internal static string TaskNameForSid(string userSid) =>
        $@"{FolderPath}\{LeafNameForSid(userSid)}";

    static string? CurrentUserSid()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.User?.Value;
        }
        catch { return null; }
    }

    static string CurrentLeafName() =>
        CurrentUserSid() is { Length: > 0 } sid ? LeafNameForSid(sid) : LegacyLeafName;

    internal static string BuildXml(string userSid, string exePath)
    {
        string sid = SecurityElement.Escape(userSid) ?? "";
        string cmd = SecurityElement.Escape(exePath) ?? "";
        string dir = SecurityElement.Escape(Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory) ?? "";
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Author>DualFusion</Author>
                <Description>Start DualFusion silently at user logon.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{sid}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{sid}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>false</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{cmd}</Command>
                  <Arguments>--login</Arguments>
                  <WorkingDirectory>{dir}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    static Exception Unwrap(Exception ex) => ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;

    internal static TaskQueryOutcome ClassifyException(Exception ex)
    {
        var inner = Unwrap(ex);
        if (inner is FileNotFoundException or DirectoryNotFoundException) return TaskQueryOutcome.Absent;
        if (inner is UnauthorizedAccessException) return TaskQueryOutcome.AccessDenied;
        return inner.HResult switch
        {
            HrFileNotFound or HrPathNotFound => TaskQueryOutcome.Absent,
            HrAccessDenied => TaskQueryOutcome.AccessDenied,
            _ => TaskQueryOutcome.Error
        };
    }

    internal static string? TryExtractTaskCommand(string? taskXml)
    {
        if (string.IsNullOrWhiteSpace(taskXml)) return null;
        try
        {
            var doc = new XmlDocument { XmlResolver = null };
            doc.LoadXml(taskXml);
            var commands = doc.GetElementsByTagName("Command");
            for (int i = 0; i < commands.Count; i++)
            {
                var node = commands[i];
                if (node?.ParentNode == null ||
                    !string.Equals(node.ParentNode.LocalName, "Exec", StringComparison.OrdinalIgnoreCase))
                    continue;
                string? raw = node.InnerText?.Trim().Trim('"').Trim();
                if (!string.IsNullOrWhiteSpace(raw)) return raw;
            }
            return null;
        }
        catch { return null; }
    }

    internal static bool TaskCommandMatchesExe(string? taskCommand, string? expectedExePath)
    {
        if (string.IsNullOrWhiteSpace(taskCommand) || string.IsNullOrWhiteSpace(expectedExePath))
            return false;
        try
        {
            string a = taskCommand.Trim().Trim('"').Trim();
            string b = expectedExePath.Trim().Trim('"').Trim();
            if (!Path.IsPathFullyQualified(a) || !Path.IsPathFullyQualified(b)) return false;
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    internal static TaskQueryOutcome ClassifyRegisteredTask(bool taskExists, object? enabledValue)
    {
        if (!taskExists) return TaskQueryOutcome.Absent;
        return enabledValue switch
        {
            bool b => b ? TaskQueryOutcome.Present : TaskQueryOutcome.Disabled,
            short s => s != 0 ? TaskQueryOutcome.Present : TaskQueryOutcome.Disabled,
            int i => i != 0 ? TaskQueryOutcome.Present : TaskQueryOutcome.Disabled,
            _ => TaskQueryOutcome.Error
        };
    }

    internal static TaskQueryOutcome ClassifyRegisteredTask(bool taskExists, object? enabledValue, string? taskXml, string? expectedExePath)
    {
        var baseOutcome = ClassifyRegisteredTask(taskExists, enabledValue);
        if (baseOutcome == TaskQueryOutcome.Present && !string.IsNullOrWhiteSpace(expectedExePath))
        {
            string? cmd = TryExtractTaskCommand(taskXml);
            if (string.IsNullOrWhiteSpace(cmd))
                return TaskQueryOutcome.Error;
            if (!TaskCommandMatchesExe(cmd, expectedExePath))
                return TaskQueryOutcome.StalePath;
        }
        return baseOutcome;
    }

    internal static TaskQueryOutcome CombineOutcomes(TaskQueryOutcome primary, TaskQueryOutcome legacy)
    {
        if (primary == TaskQueryOutcome.Present || legacy == TaskQueryOutcome.Present)
            return TaskQueryOutcome.Present;
        if (primary == TaskQueryOutcome.AccessDenied || legacy == TaskQueryOutcome.AccessDenied)
            return TaskQueryOutcome.AccessDenied;
        if (primary == TaskQueryOutcome.Error || legacy == TaskQueryOutcome.Error)
            return TaskQueryOutcome.Error;
        if (primary == TaskQueryOutcome.StalePath || legacy == TaskQueryOutcome.StalePath)
            return TaskQueryOutcome.StalePath;
        if (primary == TaskQueryOutcome.Disabled || legacy == TaskQueryOutcome.Disabled)
            return TaskQueryOutcome.Disabled;
        return TaskQueryOutcome.Absent;
    }

    internal static bool? ToActiveState(TaskQueryOutcome outcome) => outcome switch
    {
        TaskQueryOutcome.Present => true,
        TaskQueryOutcome.Absent or TaskQueryOutcome.Disabled or TaskQueryOutcome.StalePath => false,
        _ => null
    };

    internal static bool ShouldDeleteFolder(int taskCount, int folderCount) =>
        taskCount == 0 && folderCount == 0;

    static void ReleaseCom(object? obj)
    {
        if (obj != null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }

    static object? ConnectService(out Type? serviceType)
    {
        serviceType = Type.GetTypeFromProgID("Schedule.Service");
        if (serviceType == null) return null;
        object? svc = Activator.CreateInstance(serviceType);
        if (svc == null) return null;
        serviceType.InvokeMember("Connect", BindingFlags.InvokeMethod, null, svc, null);
        return svc;
    }

    static TaskQueryOutcome QuerySingleTask(object folder, string leafName, string? expectedExePath = null)
    {
        object? task = null;
        try
        {
            task = folder.GetType().InvokeMember("GetTask", BindingFlags.InvokeMethod, null, folder, [leafName]);
            if (task == null) return TaskQueryOutcome.Absent;
            object? enabled = task.GetType().InvokeMember("Enabled", BindingFlags.GetProperty, null, task, null);
            string? xml = null;
            if (!string.IsNullOrWhiteSpace(expectedExePath))
                xml = task.GetType().InvokeMember("Xml", BindingFlags.GetProperty, null, task, null) as string;
            return ClassifyRegisteredTask(taskExists: true, enabled, xml, expectedExePath);
        }
        catch (Exception ex)
        {
            return ClassifyException(ex);
        }
        finally { ReleaseCom(task); }
    }

    static void TryDeleteEmptyFolder(object svc, Type svcType, ref object? folder)
    {
        object? tasks = null;
        object? subFolders = null;
        object? root = null;
        try
        {
            if (folder == null) return;
            tasks = folder.GetType().InvokeMember("GetTasks", BindingFlags.InvokeMethod, null, folder, [TaskEnumHidden]);
            subFolders = folder.GetType().InvokeMember("GetFolders", BindingFlags.InvokeMethod, null, folder, [0]);
            if (tasks == null || subFolders == null) return;
            int taskCount = Convert.ToInt32(tasks.GetType().InvokeMember("Count", BindingFlags.GetProperty, null, tasks, null));
            int folderCount = Convert.ToInt32(subFolders.GetType().InvokeMember("Count", BindingFlags.GetProperty, null, subFolders, null));
            if (!ShouldDeleteFolder(taskCount, folderCount)) return;

            ReleaseCom(subFolders); subFolders = null;
            ReleaseCom(tasks); tasks = null;
            ReleaseCom(folder); folder = null;

            root = svcType.InvokeMember("GetFolder", BindingFlags.InvokeMethod, null, svc, [@"\"]);
            if (root == null) return;
            root.GetType().InvokeMember("DeleteFolder", BindingFlags.InvokeMethod, null, root, ["DualFusion", 0]);
        }
        catch { }
        finally
        {
            ReleaseCom(root);
            ReleaseCom(subFolders);
            ReleaseCom(tasks);
        }
    }

    static TaskQueryOutcome DeleteSingleTask(object folder, string leafName)
    {
        try
        {
            folder.GetType().InvokeMember("DeleteTask", BindingFlags.InvokeMethod, null, folder, [leafName, 0]);
            return TaskQueryOutcome.Absent;
        }
        catch (Exception ex)
        {
            return ClassifyException(ex);
        }
    }

    internal static TaskQueryOutcome QueryDetailed(string? expectedExePath = null)
    {
        if (!Allowed) return TaskQueryOutcome.Absent;
        string? targetExe = string.IsNullOrWhiteSpace(expectedExePath) ? Environment.ProcessPath : expectedExePath;
        lock (Gate)
        {
            object? svc = null;
            object? folder = null;
            try
            {
                svc = ConnectService(out var svcType);
                if (svc == null || svcType == null) return TaskQueryOutcome.Error;
                try
                {
                    folder = svcType.InvokeMember("GetFolder", BindingFlags.InvokeMethod, null, svc, [FolderPath]);
                }
                catch (Exception ex)
                {
                    var folderState = ClassifyException(ex);
                    if (folderState == TaskQueryOutcome.Absent) cachedState = 1;
                    return folderState;
                }
                if (folder == null) { cachedState = 1; return TaskQueryOutcome.Absent; }

                string leaf = CurrentLeafName();
                var primary = QuerySingleTask(folder, leaf, targetExe);
                if (primary == TaskQueryOutcome.Present) { cachedState = 2; return TaskQueryOutcome.Present; }

                var legacy = leaf != LegacyLeafName ? QuerySingleTask(folder, LegacyLeafName, targetExe) : TaskQueryOutcome.Absent;
                var combined = CombineOutcomes(primary, legacy);
                if (combined == TaskQueryOutcome.Present) cachedState = 2;
                else if (combined is TaskQueryOutcome.Absent or TaskQueryOutcome.Disabled or TaskQueryOutcome.StalePath) cachedState = 1;
                return combined;
            }
            catch (Exception ex)
            {
                return ClassifyException(ex);
            }
            finally
            {
                ReleaseCom(folder);
                ReleaseCom(svc);
            }
        }
    }

    // Distinguishes confirmed enabled presence (true), confirmed absent/disabled/stale state (false), and access-denied/query failure (null).
    internal static bool? QueryState() => ToActiveState(QueryDetailed());

    internal static bool Exists() => QueryDetailed() == TaskQueryOutcome.Present;

    internal static bool Install(string exePath)
    {
        if (!Allowed || !VirtualSense.Elevated || !CoreRuntime.IsInstalled || string.IsNullOrWhiteSpace(exePath)) return false;
        string? userSid = CurrentUserSid();
        if (string.IsNullOrWhiteSpace(userSid)) return false;

        lock (Gate)
        {
            object? svc = null;
            object? root = null;
            object? folder = null;
            object? registered = null;
            try
            {
                svc = ConnectService(out var svcType);
                if (svc == null || svcType == null) return false;
                try
                {
                    folder = svcType.InvokeMember("GetFolder", BindingFlags.InvokeMethod, null, svc, [FolderPath]);
                }
                catch (Exception ex) when (ClassifyException(ex) == TaskQueryOutcome.Absent)
                {
                    root = svcType.InvokeMember("GetFolder", BindingFlags.InvokeMethod, null, svc, [@"\"]);
                    if (root == null) return false;
                    folder = root.GetType().InvokeMember("CreateFolder", BindingFlags.InvokeMethod, null, root, ["DualFusion", Type.Missing]);
                }
                if (folder == null) return false;

                string leaf = LeafNameForSid(userSid);
                string xml = BuildXml(userSid, exePath);
                registered = folder.GetType().InvokeMember("RegisterTask", BindingFlags.InvokeMethod, null, folder,
                    [leaf, xml, TaskCreateOrUpdate, null, null, TaskLogonInteractiveToken, null]);
                if (registered == null) return false;

                if (leaf != LegacyLeafName) DeleteSingleTask(folder, LegacyLeafName);
                cachedState = 2;
                Log.Write("已配置免 UAC 管理员开机启动任务");
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("创建计划任务异常：" + Unwrap(ex).Message);
                return false;
            }
            finally
            {
                ReleaseCom(registered);
                ReleaseCom(folder);
                ReleaseCom(root);
                ReleaseCom(svc);
            }
        }
    }

    internal static bool Delete()
    {
        if (!Allowed) return true;
        lock (Gate)
        {
            object? svc = null;
            object? folder = null;
            try
            {
                svc = ConnectService(out var svcType);
                if (svc == null || svcType == null) return false;
                try
                {
                    folder = svcType.InvokeMember("GetFolder", BindingFlags.InvokeMethod, null, svc, [FolderPath]);
                }
                catch (Exception ex)
                {
                    if (ClassifyException(ex) == TaskQueryOutcome.Absent) { cachedState = 1; return true; }
                    return false;
                }
                if (folder == null) { cachedState = 1; return true; }

                string leaf = CurrentLeafName();
                var r1 = DeleteSingleTask(folder, leaf);
                var r2 = leaf != LegacyLeafName ? DeleteSingleTask(folder, LegacyLeafName) : TaskQueryOutcome.Absent;
                if (r1 != TaskQueryOutcome.Absent || r2 != TaskQueryOutcome.Absent) return false;

                bool verified = QueryDetailed() == TaskQueryOutcome.Absent;
                if (verified)
                    TryDeleteEmptyFolder(svc, svcType, ref folder);
                return verified;
            }
            catch
            {
                return false;
            }
            finally
            {
                ReleaseCom(folder);
                ReleaseCom(svc);
            }
        }
    }

    static string LoginCommand(string exePath) => "\"" + exePath + "\" --login";

    static void VerifyRunOwnership(RegistryKey run, string expectedCommand)
    {
        if (run.GetValue(LoginName) is object existing &&
            !string.Equals(existing as string, expectedCommand, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(L.T("同名启动项指向其他程序，未更改。", "An existing login entry with the same name points to another app; unchanged."));
        }
    }

    // Centralized, serialized startup state transition (HKCU\Run + SID-scoped Task Scheduler)
    // enforcing registry ownership before every mutation and refusing silent partial states.
    internal static void SyncStartup(bool enable, bool alwaysAdmin, string exePath)
    {
        if (StoreEnv.IsStoreBuild || StoreEnv.IsPackaged || !CoreRuntime.CanConfigureStartup)
            throw new InvalidOperationException(L.T("请先安装 DualFusion 或使用便携版。", "Please install DualFusion or use the Portable edition."));
        string command = LoginCommand(exePath);

        lock (Gate)
        {
            System.Threading.Interlocked.Increment(ref mutationGeneration);
            using var run = Registry.CurrentUser.CreateSubKey(RunKey);
            VerifyRunOwnership(run, command);

            if (enable)
            {
                if (Allowed && alwaysAdmin && VirtualSense.Elevated && Install(exePath))
                {
                    run.DeleteValue(LoginName, false);
                    return;
                }
                if (Allowed)
                {
                    var taskState = QueryDetailed(exePath);
                    if (alwaysAdmin && taskState == TaskQueryOutcome.Present)
                    {
                        run.DeleteValue(LoginName, false);
                        return;
                    }
                    if (alwaysAdmin && taskState == TaskQueryOutcome.StalePath)
                        throw new IOException(L.T("现有管理员开机任务指向旧安装路径，更新需要管理员权限，请先提权重启。", "The existing elevated startup task points to a previous install path. Relaunch as Administrator to update it."));
                    if (taskState != TaskQueryOutcome.Absent && !Delete())
                    {
                        if (!alwaysAdmin)
                            throw new IOException(L.T("切换到普通开机启动需要管理员权限以移除原管理员任务，请先提权重启。", "Switching to standard login startup requires Administrator privileges to remove the existing elevated task. Relaunch as admin first."));
                        if (taskState == TaskQueryOutcome.AccessDenied)
                            throw new IOException(L.T("无法访问现有管理员开机任务，请先提权重启。", "Cannot access the existing elevated startup task. Relaunch as Administrator first."));
                        if (taskState == TaskQueryOutcome.Disabled)
                            throw new IOException(L.T("现有管理员开机任务已被禁用，重新开启或清理需要管理员权限，请先提权重启。", "The existing elevated startup task is disabled. Relaunch as Administrator to re-enable or remove it."));
                    }
                }
                run.SetValue(LoginName, command, RegistryValueKind.String);
            }
            else
            {
                if (Allowed)
                {
                    var taskState = QueryDetailed();
                    if (taskState != TaskQueryOutcome.Absent && !Delete())
                        throw new IOException(L.T("关闭管理员开机自启需要管理员权限，请先提权重启后再关闭。", "Disabling elevated login startup requires Administrator privileges. Relaunch as admin first."));
                }
                run.DeleteValue(LoginName, false);
            }
        }
    }

    // Serialized permission transition: prevents disabling AlwaysAdmin while an elevated logon task
    // cannot be removed, and preserves HKCU\Run ownership verification.
    internal static void SyncPermissionChange(bool alwaysAdmin, bool startAtLogin, string exePath)
    {
        if (!Allowed || !CoreRuntime.IsInstalled) return;
        lock (Gate)
        {
            System.Threading.Interlocked.Increment(ref mutationGeneration);
            var taskState = QueryDetailed();
            if (!alwaysAdmin)
            {
                if (taskState != TaskQueryOutcome.Absent)
                {
                    string command = LoginCommand(exePath);
                    using var run = startAtLogin ? Registry.CurrentUser.CreateSubKey(RunKey) : null;
                    if (run != null) VerifyRunOwnership(run, command);
                    if (!Delete())
                        throw new IOException(L.T("当前存在免 UAC 管理员开机任务，关闭管理员模式前请先提权重启。", "An elevated login startup task is active. Relaunch as Administrator before disabling Always Admin."));
                    run?.SetValue(LoginName, command, RegistryValueKind.String);
                }
                return;
            }

            if (startAtLogin && VirtualSense.Elevated)
            {
                using var run = Registry.CurrentUser.CreateSubKey(RunKey);
                string command = LoginCommand(exePath);
                VerifyRunOwnership(run, command);
                if (Install(exePath))
                    run.DeleteValue(LoginName, false);
            }
        }
    }

    // Pure guard predicate for delayed startup maintenance (unit-testable without live Task Scheduler).
    internal static bool ShouldRunDelayedStartupMaintenance(long expectedMutationGen, long currentMutationGen, bool alwaysAdminNow) =>
        expectedMutationGen == currentMutationGen && alwaysAdminNow;

    // Serialized startup maintenance on elevated launch (strictly gated on matching mutationGeneration
    // AND live alwaysAdmin preference revalidated INSIDE Gate so a delayed worker can never override
    // a concurrent Disable-AlwaysAdmin or Toggle-Login transition):
    // 1) Migrates HKCU\Run -> SID-scoped elevated task;
    // 2) Repairs an enabled elevated task whose <Command> points to a relocated previous install path.
    // Returns true if an elevated startup task was created or updated.
    internal static bool SyncStartupOnElevatedLaunch(string exePath, long expectedMutationGen, Func<bool> isAlwaysAdminStillEnabled)
    {
        if (!Allowed || !VirtualSense.Elevated || !CoreRuntime.IsInstalled ||
            string.IsNullOrWhiteSpace(exePath) || isAlwaysAdminStillEnabled == null)
            return false;
        lock (Gate)
        {
            if (!ShouldRunDelayedStartupMaintenance(expectedMutationGen, System.Threading.Volatile.Read(ref mutationGeneration), isAlwaysAdminStillEnabled()))
                return false;

            bool updated = false;
            try
            {
                using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
                string expected = LoginCommand(exePath);
                if (string.Equals(run?.GetValue(LoginName) as string, expected, StringComparison.OrdinalIgnoreCase) &&
                    Install(exePath))
                {
                    run?.DeleteValue(LoginName, false);
                    updated = true;
                }
            }
            catch (Exception ex) { Log.Write("迁移开机启动任务：" + ex.Message); }

            try
            {
                if (!updated &&
                    ShouldRunDelayedStartupMaintenance(expectedMutationGen, System.Threading.Volatile.Read(ref mutationGeneration), isAlwaysAdminStillEnabled()) &&
                    QueryDetailed(exePath) == TaskQueryOutcome.StalePath &&
                    Install(exePath))
                {
                    Log.Write("已同步管理员开机启动任务路径");
                    updated = true;
                }
            }
            catch (Exception ex) { Log.Write("同步开机启动任务路径：" + ex.Message); }
            return updated;
        }
    }

    internal static bool SyncStartupOnElevatedLaunch(string exePath, bool alwaysAdmin) =>
        alwaysAdmin && SyncStartupOnElevatedLaunch(exePath, CurrentMutationGeneration, () => true);

    // Serialized one-time migration from HKCU\Run -> SID-scoped elevated task when already elevated & installed.
    internal static bool TryMigrateRegistryRunToTask(string exePath) =>
        SyncStartupOnElevatedLaunch(exePath, CurrentMutationGeneration, () => true);
}
