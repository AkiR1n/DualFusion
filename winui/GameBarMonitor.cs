using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace DualFusion;

// WinRT activation can block in the Windows loader, stalling even unrelated
// thread starts (e.g. HID enumeration). A background thread alone is not isolation.
internal sealed class GameBarMonitor : IDisposable
{
    internal const string Switch = "--gamebar-monitor";
    readonly CancellationTokenSource stop = new();
    internal Task Completion { get; }

    internal GameBarMonitor(Action<bool> changed, Action<string> log, string arguments = Switch, int timeoutMs = 3000)
    {
        Completion = Task.Run(() => ListenAsync(changed, log, arguments, TimeSpan.FromMilliseconds(timeoutMs), stop.Token));
    }

    public void Dispose() => stop.Cancel();

    static async Task ListenAsync(Action<bool> changed, Action<string> log, string arguments,
        TimeSpan timeout, CancellationToken stop)
    {
        bool redirected = false;
        try
        {
            stop.ThrowIfCancellationRequested();
            using var job = CreateJob();
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true
            }) ?? throw new IOException("无法启动 Game Bar 监听");
            using var input = process.StandardInput;
            using var output = process.StandardOutput;
            // Before assignment, parent exit closes stdin. Afterwards the job owns cleanup,
            // including when activation never returns and the child cannot process EOF.
            if (!AssignProcessToJobObject(job, process.SafeHandle)) throw new Win32Exception();
            try
            {
                input.WriteLine("start");
                input.Close();
                while (true)
                {
                    stop.ThrowIfCancellationRequested();
                    string? line = await output.ReadLineAsync().WaitAsync(timeout, stop);
                    if (line is not ("0" or "1")) throw new IOException("监听进程退出或响应无效");
                    bool next = line == "1";
                    if (redirected == next) continue;
                    redirected = next;
                    changed(redirected);
                }
            }
            finally
            {
                // Unblock any pending pipe read before disposing the reader.
                job.Dispose();
                process.WaitForExit(1500);
            }
        }
        catch (Exception ex)
        {
            if (stop.IsCancellationRequested) return;
            string reason = ex is TimeoutException ? "超时" : "失败：" + ex.Message;
            log($"Game Bar 监听{reason}，本次改用前台窗口检测");
        }
        finally
        {
            if (redirected && !stop.IsCancellationRequested) changed(false);
        }
    }

    // Called before WinUI, single-instance handling and controller initialization.
    internal static int Run()
    {
        try
        {
            if (!Console.IsInputRedirected || !Console.IsOutputRedirected || Console.ReadLine() != "start") return 87;
            return Task.Run(Watch).GetAwaiter().GetResult();
        }
        catch (Exception) { return 1; }
    }

    static int Watch()
    {
        using var wake = new AutoResetEvent(false);
        void OnChanged(object? sender, object? args) => wake.Set();
        Windows.Gaming.UI.GameBar.IsInputRedirectedChanged += OnChanged;
        try
        {
            while (true)
            {
                // Each sample doubles as a heartbeat, including when the state is unchanged.
                bool active = Windows.Gaming.UI.GameBar.IsInputRedirected;
                Console.WriteLine(active ? "1" : "0");
                wake.WaitOne(active ? 100 : 750);
            }
        }
        finally { Windows.Gaming.UI.GameBar.IsInputRedirectedChanged -= OnChanged; }
    }

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION (win-x64).
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    struct ExtendedLimits { [FieldOffset(16)] internal uint LimitFlags; }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits limits, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    static SafeFileHandle CreateJob()
    {
        var job = CreateJobObjectW(0, 0);
        var limits = new ExtendedLimits { LimitFlags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (!job.IsInvalid && SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>())) return job;
        var error = new Win32Exception();
        job.Dispose();
        throw error;
    }
}
