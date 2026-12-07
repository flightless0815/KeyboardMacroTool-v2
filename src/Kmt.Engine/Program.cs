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
        using var mutex = new Mutex(initiallyOwned: true, options.MutexName, out bool createdNew);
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
