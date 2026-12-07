using System.Windows.Forms;

namespace Kmt.App;

/// <summary>
/// 界面入口。
///
/// 两个刻意的决定：
///  1. **单实例**：同一个 profile 只允许开一个配置界面（两个界面同时改配置必然打架，
///     而且"保存被拒绝"的提示会让用户以为程序坏了）。第二个实例唤起第一个（这里是提示后退出）。
///  2. **界面不接管引擎生命周期**：关掉界面不改宏的任何行为；引擎没在跑时由连接层按需拉起。
/// </summary>
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        string profile = ArgValue(args, "--profile") ?? "default";
        string engineExe = ArgValue(args, "--engine") ?? Path.Combine(AppContext.BaseDirectory, "Kmt.Engine.exe");
        // 引擎配置目录（可选）：界面自己**不知道**引擎的配置在哪，只能把用户给的值转交给它。
        // 生产路径是引擎默认目录；验收/多份配置并存时用它把两边对齐。
        string? configDirectory = ArgValue(args, "--config-dir");

        using var mutex = new Mutex(initiallyOwned: true, @"Local\Kmt.App." + profile, out bool firstInstance);
        if (!firstInstance)
        {
            MessageBox.Show("宏配置界面已经打开了（同一个实例名只允许一个界面）。", "KMT",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.SetHighDpiMode(HighDpiMode.SystemAware);

        AppLog.Init(configDirectory);

        // 界面线程上的未处理异常：**记录 + 继续运行**，不让配置工具整个倒掉。
        //
        // 为什么必须这样：未保存的修改只活在内存里，一次崩溃就等于用户白改一遍；
        // 而 WinForms 内部（尤其是辅助功能/UIA 与 ListView 的交互）确实会出现与我们的逻辑
        // 无关的偶发异常 —— 实测遇到「ListViewItem 未附加到 ListView 时，无法获取 accessibility
        // 对象」，弹出的还是 .NET 默认对话框：既没有日志、也没有堆栈，只能靠猜。
        //
        // 注意范围：只兜**界面事件**里的异常。下面 try/catch 里的启动期异常照旧弹框并退出 ——
        // 那说明界面根本起不来，继续跑没有意义。
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ReportUiException(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Error("非界面线程未处理异常", e.ExceptionObject as Exception);

        try
        {
            Application.Run(new MainForm(profile, engineExe, configDirectory));
        }
        catch (Exception ex)
        {
            // 启动期异常必须落到日志里再弹框：只有一个模态框时，用户能给的只有"界面没反应"，
            // 而异常类型与堆栈才是能修的东西。
            AppLog.Error("界面启动失败", ex);
            MessageBox.Show($"界面启动失败（已写入日志 {AppLog.Path}）：\n\n{ex}", "KMT",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static int _uiErrors;

    /// <summary>
    /// 界面上的未处理异常：**先记日志（含堆栈）再继续运行**，第一次额外弹一次框告诉用户。
    ///
    /// 只弹一次是有意的：异常如果成串出现，弹窗风暴比异常本身更让人没法收拾 ——
    /// 日志里逐条都有，用户随时能给我看。
    /// </summary>
    private static void ReportUiException(Exception ex)
    {
        AppLog.Error("界面线程未处理异常（已记录，界面继续运行）", ex);

        if (Interlocked.Increment(ref _uiErrors) != 1) return;

        MessageBox.Show(
            "界面遇到一个错误，已写进日志，界面会继续运行（你未保存的修改还在）。\n\n" +
            $"日志：{AppLog.Path}\n\n{ex.GetType().Name}：{ex.Message}",
            "KMT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private static string? ArgValue(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        }

        return null;
    }
}
