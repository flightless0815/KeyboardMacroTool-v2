namespace Kmt.Engine;

/// <summary>命令行参数。M1 需要的全部开关都在这里，解析失败不抛异常而是给出错误信息。</summary>
public sealed class EngineOptions
{
    /// <summary>配置目录（默认 %ProgramData%\KeyboardMacroTool）。</summary>
    public string ConfigDirectory { get; private set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "KeyboardMacroTool");

    /// <summary>实例名。用于单实例互斥体与状态文件名，便于并行跑压测实例而不干扰正式实例。</summary>
    public string Profile { get; private set; } = "default";

    /// <summary>只打印运行摘要后退出。</summary>
    public bool ReportOnly { get; private set; }

    /// <summary>不创建托盘图标（无人值守 / 压测）。</summary>
    public bool NoTray { get; private set; }

    /// <summary>接受注入按键（压测需要；正常运行时关闭以防自触发）。</summary>
    public bool AcceptInjectedInput { get; private set; }

    /// <summary>允许吞键。M1 默认关闭：不执行动作时吞键只会白白吃掉用户的按键。</summary>
    public bool AllowSwallow { get; private set; }

    /// <summary>运行指定秒数后自动退出（冒烟与压测用）。</summary>
    public int RunSeconds { get; private set; }

    /// <summary>状态文件写入间隔（秒）。</summary>
    public int StatusIntervalSeconds { get; private set; } = 5;

    /// <summary>
    /// 心跳日志间隔（秒）。长跑时日志只在事件发生时才写行，空闲几小时后就无法区分
    /// "没事发生"与"进程已死"；心跳行提供固定的存活证据。0 表示关闭。
    /// </summary>
    public int HeartbeatSeconds { get; private set; } = 300;

    /// <summary>记录前 N 个按键事件的原始键码，用于排查"热键按不出来"。0 表示关闭。</summary>
    public int TraceKeyCount { get; private set; }

    /// <summary>
    /// 记录前 N 个 Raw Input 事件的原始信息。用于回答"看门狗说钩子静默的那几个 Raw 事件到底是什么键"。
    /// 0 表示关闭。
    /// </summary>
    public int LogRawEvents { get; private set; }

    /// <summary>是否把日志同步输出到控制台。</summary>
    public bool Verbose { get; private set; }

    /// <summary>
    /// 不安装键盘钩子，只做配置与 IPC（IPC 端到端测试专用）。
    ///
    /// 为什么需要它：引擎每次启动都会装钩子，而第二个键盘钩子会污染正在跑的挂机会话的证据
    /// （实测两个钩子同时在链上会让后装的漏看事件）。有了这个开关，IPC 验证就能在挂机照常运行时做。
    /// </summary>
    public bool NoHook { get; private set; }

    /// <summary>不启动 IPC 管道服务端（压测/挂机可以关掉，少一个线程与一个命名对象）。</summary>
    public bool NoIpc { get; private set; }

    /// <summary>
    /// 不加载动作插件（挂机/压测用）。此时动作目录为空：宏照常触发与记录，但不执行任何动作 ——
    /// 与 M1 的行为一致（"只判定，不执行"）。
    /// </summary>
    public bool NoPlugins { get; private set; }

    /// <summary>
    /// 插件目录。默认是**程序目录下 plugins\**（M3a 决策：只从程序目录加载）。
    /// 这个开关只服务验收与排查 —— 生产路径不依赖它。
    /// </summary>
    public string? PluginsDirectory { get; private set; }

    /// <summary>
    /// 验收测试用：假装前台进程按这个序列变化（不再询问 Windows），每次轮询取下一个，最后一个重复。
    /// 空串或 "none" 表示"这一拍没有前台窗口"。null = 正常探测。
    ///
    /// 为什么要序列：真实场景里"前台读不到（约 200ms）"会导致应用套抖动，而抢前台窗口会被系统的
    /// 前台锁拒绝（实测 SetForegroundWindow 返回 False），所以只有注入序列才能确定性地验证这条规则。
    /// </summary>
    public string[]? SimulatedForegroundProcesses { get; private set; }

    /// <summary>序列的第一个名字（用于启动时在日志里说明"本次验收在假装前台是谁"）。</summary>
    public string? SimulatedForegroundProcess =>
        SimulatedForegroundProcesses is { Length: > 0 } names ? names[0] : null;

    /// <summary>是否为每次触发写日志（压测时可关闭以测量纯净回调开销）。</summary>
    public bool LogTriggers { get; private set; } = true;

    /// <summary>
    /// 验收测试用：运行指定秒数后主动卸载钩子且不重装，复现"钩子被系统静默摘除"，
    /// 用来验证看门狗能否发现并自愈。0 表示关闭。
    /// </summary>
    public int SimulateHookDropAfterSeconds { get; private set; }

    /// <summary>
    /// 验收测试用：运行指定秒数后模拟一次系统关机请求（走与真实关机完全相同的收尾链路），
    /// 用来验证"关机也会把本次会话落账"。0 表示关闭。
    /// </summary>
    public int SimulateShutdownAfterSeconds { get; private set; }

    public string? Error { get; private set; }

    public string MutexName => @"Local\Kmt.Engine." + Profile;

    public string StatusFileName => Profile == "default" ? "status.json" : $"status.{Profile}.json";

    public static EngineOptions Parse(string[] args)
    {
        var options = new EngineOptions();
        bool profileExplicit = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--report":
                    options.ReportOnly = true;
                    break;
                case "--no-tray":
                    options.NoTray = true;
                    break;
                case "--allow-injected":
                    options.AcceptInjectedInput = true;
                    break;
                case "--allow-swallow":
                    options.AllowSwallow = true;
                    break;
                case "--verbose":
                    options.Verbose = true;
                    break;
                case "--no-hook":
                    // IPC 测试用：不装钩子（第二个钩子会污染挂机证据），只做 IPC 与配置。
                    options.NoHook = true;
                    break;
                case "--no-ipc":
                    options.NoIpc = true;
                    break;
                case "--no-plugins":
                    // 挂机/压测：不加载插件，动作目录为空（宏照常触发与计数，但不执行动作）。
                    options.NoPlugins = true;
                    break;
                case "--plugins-dir":
                    if (!TryTakeValue(args, ref i, out string pluginsDir)) return Fail(options, "--plugins-dir 需要一个路径参数");
                    options.PluginsDirectory = pluginsDir;
                    break;
                case "--simulate-foreground":
                    if (!TryTakeValue(args, ref i, out string foreground)) return Fail(options, "--simulate-foreground 需要进程名（可用逗号给出序列）");
                    options.SimulatedForegroundProcesses = foreground
                        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        .Select(name => string.Equals(name, "none", StringComparison.OrdinalIgnoreCase) ? "" : name)
                        .ToArray();
                    break;
                case "--no-trigger-log":
                    options.LogTriggers = false;
                    break;
                case "--heartbeat":
                    if (!TryTakeValue(args, ref i, out string heartbeat) || !int.TryParse(heartbeat, out int heartbeatSeconds) || heartbeatSeconds < 0)
                        return Fail(options, "--heartbeat 需要一个非负整数（秒）；0 表示关闭");
                    options.HeartbeatSeconds = heartbeatSeconds;
                    break;
                case "--log-keys":
                    if (!TryTakeValue(args, ref i, out string traceCount) || !int.TryParse(traceCount, out int traceKeys) || traceKeys < 0)
                        return Fail(options, "--log-keys 需要一个非负整数（记录的事件条数）");
                    options.TraceKeyCount = traceKeys;
                    break;
                case "--log-raw":
                    if (!TryTakeValue(args, ref i, out string rawCount) || !int.TryParse(rawCount, out int rawEvents) || rawEvents < 0)
                        return Fail(options, "--log-raw 需要一个非负整数（记录的 Raw 事件条数）");
                    options.LogRawEvents = rawEvents;
                    break;
                case "--simulate-hook-drop":
                    if (!TryTakeValue(args, ref i, out string dropAfter) || !int.TryParse(dropAfter, out int dropSeconds) || dropSeconds <= 0)
                        return Fail(options, "--simulate-hook-drop 需要一个正整数（秒）");
                    options.SimulateHookDropAfterSeconds = dropSeconds;
                    break;
                case "--simulate-shutdown":
                    if (!TryTakeValue(args, ref i, out string shutdownAfter) || !int.TryParse(shutdownAfter, out int shutdownSeconds) || shutdownSeconds <= 0)
                        return Fail(options, "--simulate-shutdown 需要一个正整数（秒）");
                    options.SimulateShutdownAfterSeconds = shutdownSeconds;
                    break;
                case "--config-dir":
                    if (!TryTakeValue(args, ref i, out string configDir)) return Fail(options, "--config-dir 需要一个路径参数");
                    options.ConfigDirectory = configDir;
                    break;
                case "--profile":
                    if (!TryTakeValue(args, ref i, out string profile)) return Fail(options, "--profile 需要一个名称参数");
                    options.Profile = profile;
                    profileExplicit = true;
                    break;
                case "--duration":
                    if (!TryTakeValue(args, ref i, out string duration) || !int.TryParse(duration, out int seconds) || seconds <= 0)
                        return Fail(options, "--duration 需要一个正整数（秒）");
                    options.RunSeconds = seconds;
                    break;
                case "--status-interval":
                    if (!TryTakeValue(args, ref i, out string interval) || !int.TryParse(interval, out int statusSeconds) || statusSeconds < 1)
                        return Fail(options, "--status-interval 需要一个不小于 1 的整数（秒）");
                    options.StatusIntervalSeconds = statusSeconds;
                    break;
                default:
                    return Fail(options, "无法识别的参数：" + arg);
            }
        }

        // --no-hook 是"IPC 测试实例"，必须与生产实例分开记账：没显式给 profile 时默认走 ipc-test
        // （docs/M2-IPC.md 第八节的账目口径）。否则它会以 default 实例的身份写状态与会话记录，
        // 让"这份记录是谁的"变得含糊。
        if (options.NoHook && !profileExplicit) options.Profile = "ipc-test";

        return options;
    }

    private static bool TryTakeValue(string[] args, ref int index, out string value)
    {
        if (index + 1 >= args.Length)
        {
            value = "";
            return false;
        }

        value = args[++index];
        return true;
    }

    private static EngineOptions Fail(EngineOptions options, string message)
    {
        options.Error = message;
        return options;
    }

    public static string Usage =>
        """
        Kmt.Engine —— 键盘宏引擎（M1：只做钩子与判定，不执行动作）

        用法：Kmt.Engine.exe [选项]

          --report                打印运行摘要后退出（读取状态文件，不启动引擎）
          --no-tray               不创建托盘图标
          --duration <秒>         运行指定时长后自动退出
          --profile <名称>        实例名，用于单实例与状态文件（默认 default）
          --config-dir <路径>     配置目录（默认 %ProgramData%\KeyboardMacroTool）
          --status-interval <秒>  状态文件写入间隔（默认 5）
          --heartbeat <秒>        心跳日志间隔（默认 300；0 关闭）
          --log-keys <条数>       记录前 N 个按键事件的原始键码（排查热键按不出来）
          --log-raw <条数>        记录前 N 个 Raw Input 事件（排查"看门狗说钩子静默"时那几个事件是什么）
          --allow-injected        接受注入按键（压测模式）
          --allow-swallow         允许吞键（默认关闭；M1 无动作，吞键只会吃掉用户按键）
          --no-trigger-log        不记录每次触发（压测时测量纯净回调开销）
          --simulate-hook-drop <秒>  验收测试用：届时卸载钩子且不重装，验证看门狗自愈
          --simulate-shutdown <秒>   验收测试用：届时模拟一次系统关机请求，验证关机也会把会话落账
          --verbose               日志同时输出到控制台
          --no-hook               不装键盘钩子，只做配置与 IPC（IPC 端到端测试专用：第二个钩子会污染挂机证据；
                                  未显式给 --profile 时默认用 ipc-test，避免与生产实例混在一起记账）
          --no-ipc                不启动 IPC 管道服务端（挂机/压测可关掉，少一个线程）
          --no-plugins            不加载动作插件：动作目录为空，宏照常触发与计数但不执行动作
          --plugins-dir <路径>    插件目录（默认：程序目录下 plugins\；此开关供验收与排查使用）
          --simulate-foreground <名字[,名字...]>
                                  验收测试用：假装前台按这个序列变化（每次轮询取下一个），
                                  none 表示这一拍没有前台窗口（验证"读不到就保持当前应用套"）
        """;
}
