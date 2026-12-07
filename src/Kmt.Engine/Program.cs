using System.Windows.Forms;

namespace Kmt.Engine;

/// <summary>
/// 引擎入口。
///
/// M1 形态（见 docs/ARCHITECTURE.md 第二节）：
///   - 常驻、无主窗口、单实例（按实例名隔离，便于并行跑压测而不干扰正式实例）；
///   - 持钩子、判定触发、写日志与计数、周期写运行状态；
///   - 带托盘用于确认存活与查看状态，<c>--no-tray</c> 供无人值守挂机。
/// </summary>
internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitReportUnavailable = 1;
    private const int ExitAlreadyRunning = 2;
    private const int ExitInputHostFailed = 4;
    private const int ExitUsage = 64;

    [STAThread]
    private static int Main(string[] args)
    {
        var options = EngineOptions.Parse(args);

        if (options.Error is not null)
        {
            ConsoleBridge.Attach();
            ConsoleBridge.WriteLine("Argument error: " + options.Error);
            ConsoleBridge.WriteLine();
            ConsoleBridge.WriteLine(EngineOptions.Usage);
            return ExitUsage;
        }

        if (options.ReportOnly)
        {
            ConsoleBridge.Attach();
            ConsoleBridge.WriteLine(EngineHost.BuildReportFor(options));
            return File.Exists(Path.Combine(options.ConfigDirectory, options.StatusFileName))
                ? ExitOk
                : ExitReportUnavailable;
        }

        // 单实例：句柄持有到 Main 结束，保证同一实例名下只有一个引擎。
        // S10：托盘「重启引擎」拉起的新实例会带一个"旧进程号"，此时要等旧进程退完再接管，
        // 而不是像普通第二次启动那样直接报"已有实例在运行"然后退出。
        int restartFromPid = RestartIntent.TakeParentPid();

        using var mutex = new Mutex(initiallyOwned: true, options.MutexName, out bool createdNew);
        if (!createdNew && restartFromPid > 0)
        {
            createdNew = WaitForOldInstanceToExit(mutex, restartFromPid, options.Profile);
        }

        if (!createdNew)
        {
            ConsoleBridge.Attach();
            ConsoleBridge.WriteLine($"已有同名引擎实例在运行（{options.Profile}），本次不重复启动。");
            return ExitAlreadyRunning;
        }

        // DPI 感知必须在**任何窗口创建之前**声明（托盘、右下角提示窗、插件画的置顶边框都吃这个设置）。
        //
        // 为什么必须有这一句（实测缺陷）：csproj 里的 <ApplicationHighDpiMode> 只在调用
        // ApplicationConfiguration.Initialize() 时生效，而引擎走的是自己写的启动路径（没调它），
        // manifest 里也刻意没写 dpiAware（避免 WFAC010）—— 于是进程是 **DPI 不感知**的：
        // 在 200% 缩放的机器上窗口坐标被系统虚化，而 DWM 报的可见边界是物理像素，
        // 两者混用就把插件的置顶边框画偏了、目标窗口一缩放偏差还按比例放大（使用者实测）。
        try { Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); } catch { /* 老系统不支持就维持现状 */ }

        using var host = new EngineHost(options);
        if (!host.Start())
        {
            ConsoleBridge.Attach();
            ConsoleBridge.WriteLine("引擎启动失败：" + (host.Snapshot().LastError ?? "未知原因"));
            return ExitInputHostFailed;
        }

        // S8：进程级兜底。0.1.5 只挂了 Console.CancelKeyPress（而且只在 --no-tray 路径里），
        // 于是"关掉控制台窗口""未处理异常"这些结束方式全都走不到 Stop()，那一场就变成
        // "未正常结束"（实测 150 场里 76 场）。这里补上三条，且只做记账这一件轻活。
        RegisterEmergencyHooks(host);

        string exitReason = "界面退出";

        if (options.NoTray)
        {
            ConsoleBridge.Attach();
            // Console text stays ASCII on purpose: the engine attaches to whatever console started it,
            // and a codepage mismatch there turns Chinese into mojibake. Chinese detail lives in the log.
            ConsoleBridge.WriteLine($"KMT engine started (no-tray). profile={options.Profile} config={options.ConfigDirectory}");
            if (options.RunSeconds > 0) ConsoleBridge.WriteLine($"will exit automatically after {options.RunSeconds} seconds.");
            ConsoleBridge.WriteLine("note: this console is attached to the engine - closing it also stops the engine.");
            exitReason = WaitForStop(options, host);
        }
        else
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using var context = new TrayApplicationContext(host, options.RunSeconds);
            Application.Run(context);
            exitReason = context.ExitReason;
        }

        host.Stop(exitReason);
        return ExitOk;
    }

    /// <summary>
    /// 等旧实例退出并接管互斥体（0.2.0 S10）。
    ///
    /// 为什么给 5 秒：旧实例的 Stop() 要把会话落账、把 leader 扣住的键还给系统、停 IPC、
    /// join 输入线程 —— 正常都在一瞬内完成。5 秒还不退就说明它已经卡死，此时强杀是唯一出路。
    /// **已知局限**（如实登记）：强杀那条路径没机会把扣住的键还给系统，可能留下一个卡住的键，
    /// 再按一次那个键即可恢复；托盘卡死时也一样救不了（托盘与引擎同进程）。
    /// </summary>
    private static bool WaitForOldInstanceToExit(Mutex mutex, int oldProcessId, string profile)
    {
        ConsoleBridge.Attach();
        ConsoleBridge.WriteLine($"restart requested (profile={profile}): waiting for engine pid {oldProcessId} to exit");

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (TryAcquire(mutex)) return true;
        }

        ConsoleBridge.WriteLine($"engine pid {oldProcessId} did not exit within 5 s - terminating it");

        try
        {
            using var old = System.Diagnostics.Process.GetProcessById(oldProcessId);
            old.Kill(entireProcessTree: false);
            old.WaitForExit(3000);
        }
        catch
        {
            // 进程已经不在了（或没有权限）都无所谓，接着拿互斥体
        }

        var afterKill = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < afterKill)
        {
            if (TryAcquire(mutex)) return true;
        }

        return false;
    }

    /// <summary>
    /// 拿一次互斥体（最多等 200 ms）。**必须接住 <see cref="AbandonedMutexException"/>**：
    /// 旧进程被强杀时它不会正常释放互斥体，.NET 会抛这个异常表示"你拿到了，但上一个持有者是
    /// 异常死掉的" —— 这正是重启要的结果，当成成功即可（实测不接住它，重启会直接崩在 Main 里）。
    /// </summary>
    private static bool TryAcquire(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(TimeSpan.FromMilliseconds(200));
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    /// <summary>
    /// 进程级兜底（0.2.0 S8）。三条入口共享同一个"只记账"的快速停止路径：
    /// <list type="bullet">
    ///   <item><c>ProcessExit</c>：正常返回 Main 之外的退出路径；</item>
    ///   <item><c>UnhandledException</c>：后台线程炸掉、进程即将终止；</item>
    ///   <item><c>SetConsoleCtrlHandler</c>：关掉控制台窗口（这个方法拿得到 CTRL_CLOSE_EVENT）。</item>
    /// </list>
    /// 都返回"交回默认处理"，不阻止系统继续关闭进程。
    /// </summary>
    private static void RegisterEmergencyHooks(EngineHost host)
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => TryEmergencyStop(host, "进程退出");

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            TryEmergencyStop(host, "未处理异常：" + (e.ExceptionObject as Exception)?.Message);

        _ = Kmt.Infrastructure.Interop.ConsoleEvents.Register(reason => TryEmergencyStop(host, reason));
    }

    private static void TryEmergencyStop(EngineHost host, string reason)
    {
        try
        {
            host.TryEmergencyStop(reason);
        }
        catch
        {
            // 兜底路径里再出异常就只能放弃：此时进程无论如何都要结束了
        }
    }

    private static string WaitForStop(EngineOptions options, EngineHost host)
    {
        using var stop = new ManualResetEventSlim(false);
        string reason = "正常停止";

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            reason = "控制台中断";
            stop.Set();
        };

        // 系统关机/注销时也要优雅收尾：否则每次重启都会留下一场"未正常结束"的会话，累计时长随之丢失。
        host.SystemShutdownRequested += shutdownReason =>
        {
            reason = shutdownReason;
            stop.Set();
        };

        // IPC 的 Shutdown：引擎已经在请求线程上把会话落账（Stop 幂等），这里只需要结束等待、让进程退出。
        host.StopRequested += stopReason =>
        {
            reason = stopReason;
            stop.Set();
        };

        if (options.RunSeconds > 0)
        {
            if (!stop.Wait(TimeSpan.FromSeconds(options.RunSeconds))) reason = "达到指定运行时长";
        }
        else
        {
            stop.Wait();
        }

        return reason;
    }}
