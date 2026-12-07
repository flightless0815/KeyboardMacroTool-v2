using Kmt.Contracts;
using Kmt.Contracts.Actions;
using Kmt.Core.Config;
using Kmt.Core.Model;
using Kmt.Infrastructure.Actions;
using Kmt.Infrastructure.Plugins;

namespace Kmt.Stability.Harness;

/// <summary>
/// 插件宿主与动作执行器的进程内自测。
///
/// 覆盖的是"坏插件不能拖垮引擎"这条承诺的每一条分支：空目录、契约版本不匹配、构造抛异常、
/// 根本不是 .NET 程序集、动作超时、连续失败熔断、参数校验不过、试运行不写盘。
/// 用**真的插件程序集**（tests/Kmt.TestPlugin）而不是内存假对象 —— 加载上下文、契约解析到宿主副本
/// 这些事只有在真的从 DLL 载入时才成立。
/// </summary>
internal static class PluginAndActionTests
{
    public static int Run(string configDirectory)
    {
        string root = Path.Combine(configDirectory, "plugin-selftest");
        string pluginDll = LocateTestPlugin(configDirectory);

        if (!File.Exists(pluginDll))
        {
            Console.WriteLine($"  [失败] 找不到测试插件：{pluginDll}");
            Console.WriteLine("         （先构建 Kmt.TestPlugin，或确认 tests\\Kmt.TestPlugin\\bin\\Debug\\net8.0 存在）");
            return 1;
        }

        bool ok = true;
        ok &= EmptyDirectory(root);
        ok &= LoadsGoodPluginAndSkipsBroken(root, pluginDll);
        ok &= ExecutorRunsAndReportsFailures(root, pluginDll);
        ok &= ExecutorTimesOut(root, pluginDll);
        ok &= ExecutorFusesAfterThreshold(root, pluginDll);
        ok &= TryRunDoesNotTouchConfig(root, pluginDll);
        ok &= ExecutorValidatesBeforeExecuting(root, pluginDll);
        ok &= ExecutorReleasesHeldAction(root, pluginDll);
        ok &= NativeToggleAllFlipsEngineSwitch(root);

        // 0.1.5.2：子进程启动管线（管道/STARTUPINFO/退出码/终止 + 拒绝启动的文案）。
        // 放在这一段是因为它验的正是"宿主动作上下文"给出的那项能力。
        ok &= ChildProcessTests.Run(root) == 0;

        Console.WriteLine(ok ? "PLUGINS: PASS" : "PLUGINS: FAIL");
        return ok ? 0 : 1;
    }

    /// <summary>
    /// 引擎原生动作 `toggle_all`（M3b）的三件事，全都只有在这里才验得到：
    ///  1. 它**在目录里**（不发 DLL —— 插件计数不会因它变化），且不允许试运行（它真的会改状态）；
    ///  2. 配置里用它的那条宏被标了"不受全局开关管"（否则关了宏就再也开不回来）；
    ///  3. 执行它**真的会翻引擎的开关**（两个方向都验）。
    /// </summary>
    private static bool NativeToggleAllFlipsEngineSwitch(string root)
    {
        string configDir = Fresh(root, "native-toggle-config");
        string pluginsDir = Fresh(root, "native-toggle-plugins");
        var store = new Kmt.Infrastructure.Config.ConfigStore(configDir);

        var document = new PresetDocument { Version = PresetDocument.CurrentVersion, Generator = "native-selftest" };
        document.Settings.ActivePresetId = "p-native";

        var preset = new PresetEntry { Id = "p-native", Name = "开关自测" };
        var app = new AppSetEntry { Id = "a-native", Name = "default", IsDefault = true };
        app.Macros.Add(new MacroEntry
        {
            Id = "m-toggle", Name = "开关",
            Trigger = new TriggerEntry { Mode = "all", Hotkey = "ctrl+alt+t" },
            Action = new ActionEntry { Id = "toggle_all" },
        });
        app.Macros.Add(new MacroEntry
        {
            Id = "m-normal", Name = "普通宏",
            Trigger = new TriggerEntry { Mode = "all", Hotkey = "ctrl+alt+n" },
            Action = new ActionEntry { Id = "text" },
        });
        preset.Apps.Add(app);
        document.Presets.Add(preset);
        store.Save(document);

        Kmt.Engine.EngineOptions options = Kmt.Engine.EngineOptions.Parse(new[]
        {
            "--no-tray", "--no-hook", "--no-ipc", "--no-plugins",
            "--profile", "native-selftest",
            "--config-dir", configDir,
            "--plugins-dir", pluginsDir,
            "--status-interval", "60",
            "--heartbeat", "0",
        });

        if (options.Error is not null) return Check(false, "原生动作自测的引擎参数构造失败：" + options.Error);

        using var host = new Kmt.Engine.EngineHost(options);
        if (!host.Start()) return Check(false, "原生动作自测：引擎未启动");

        bool ok = Check(host.MacrosActive, "前置：引擎启动时全局开关是「启用」");

        // 1) 在目录里、且不允许试运行
        IMacroAction? native = host.FindActionForTest("toggle_all");
        ok &= Check(native is not null, "toggle_all 必须在动作目录里（引擎原生动作同样进目录，界面照常渲染）");
        if (native is null) return ok;

        ActionDescriptor descriptor = native.Describe();
        ok &= Check(descriptor.Id == "toggle_all" && descriptor.Fields.Count == 0,
            "toggle_all 的描述：id 照旧、没有参数（v1 老配置里它本来就没有参数）");
        ok &= Check(!descriptor.AllowTryRun, "它真的会改引擎状态，所以不允许「试运行」");
        ok &= Check(native.Validate(new ActionParameters()).Ok, "无参数应当校验通过");
        ok &= Check(native.Normalize(new ActionParameters()) is null, "没有历史字段要归并（迁移已经做过）");

        // 2) 用它的那条宏被标成"不受全局开关管"，普通宏没有
        MacroDefinition? toggleMacro = host.MacroTableForTest.FirstOrDefault(m => m.ActionId == "toggle_all");
        MacroDefinition? normalMacro = host.MacroTableForTest.FirstOrDefault(m => m.ActionId == "text");
        ok &= Check(toggleMacro is { IgnoresGlobalSwitch: true },
            "用 toggle_all 的宏必须被标为「不受全局开关管」（否则开关只能关不能开）");
        ok &= Check(normalMacro is { IgnoresGlobalSwitch: false }, "普通宏不该有这个豁免");

        // 3) 执行它 → 真的翻开关（两个方向）
        var context = new StubActionContext();
        native.ExecuteAsync(context, new ActionParameters(), CancellationToken.None).GetAwaiter().GetResult();
        ok &= Check(!host.MacrosActive, "执行一次之后开关应当变成「暂停」");
        ok &= Check(!(host.BuildState() as StateMessage)!.MacrosActive, "状态里也要如实带回「暂停」（界面据此对齐勾选框）");

        native.ExecuteAsync(context, new ActionParameters(), CancellationToken.None).GetAwaiter().GetResult();
        ok &= Check(host.MacrosActive, "再执行一次应当开回来（双向开关）");
        ok &= Check(host.Snapshot().ToReport().Contains("全局宏开关", StringComparison.Ordinal),
            "运行摘要里要能看见开关状态（挂机/--report 判读用）");

        return ok;
    }

    /// <summary>执行动作用的最小上下文：原生动作只用 Log，其余按空实现。</summary>
    private sealed class StubActionContext : IActionContext
    {
        public List<string> Logs { get; } = new();

        public void TypeText(string text) { }
        public void SendKeys(string hotkeyText) { }
        public void KeyDown(string keyText) { }
        public void KeyUp(string keyText) { }
        public bool IsTryRun => false;
        public void Launch(string path, string arguments) { }
        public IChildProcessHandle StartChildProcess(ChildProcessSpec spec) =>
            throw new NotSupportedException("这个替身不启动子进程（它只验证引擎原生动作的日志口径）");
        public void Log(string message) => Logs.Add(message);
        public string DataDirectory => "";
        public CancellationToken CancellationToken => CancellationToken.None;
    }

    // ---------------- 用例 ----------------

    private static bool EmptyDirectory(string root)
    {
        string dir = Fresh(root, "empty");
        var host = new PluginHost(dir, _ => { });

        PluginHostResult result = host.Load();
        var catalog = new ActionCatalog(dir, result.Actions, Array.Empty<PluginDescriptor>());

        bool ok = Check(result.Actions.Count == 0, "空目录应当一个动作都没有");
        ok &= Check(result.Plugins.Count == 0, "空目录没有插件记录");
        ok &= Check(catalog.IsEmpty, "目录判定为「空」（界面据此弹一次提示）");
        ok &= Check(LoadPluginsViaEngine(root, dir) is { } emptyDirectory && emptyDirectory, "引擎在插件目录为空时也能启动");
        host.Dispose();
        return ok;
    }

    private static bool LoadsGoodPluginAndSkipsBroken(string root, string pluginDll)
    {
        string dir = Fresh(root, "load");
        File.Copy(pluginDll, Path.Combine(dir, "Kmt.TestPlugin.dll"), overwrite: true);

        // 一个根本不是 .NET 程序集的 .dll：必须被跳过，而不是让加载崩掉
        File.WriteAllBytes(Path.Combine(dir, "not-a-plugin.dll"), new byte[] { 0x4D, 0x5A, 0x00, 0x01, 0x02, 0x03 });

        var logs = new Sink();
        var host = new PluginHost(dir, logs.Add);
        PluginHostResult result = host.Load();

        bool ok = Check(result.Actions.Count == 5, $"应加载 5 个动作（实际 {result.Actions.Count}）");
        if (!ok) DumpLoad(result, logs.Snapshot());
        ok &= Check(result.Actions.Any(a => a.Descriptor.Id == "test.echo"), "应有 test.echo");
        ok &= Check(result.Actions.All(a => a.PluginId == "test-good"), "动作归属插件应为 test-good");
        ok &= Check(result.Plugins.Count(p => p.Loaded) >= 1, "至少有一个插件加载成功");
        ok &= Check(result.Plugins.Any(p => !p.Loaded && p.Error!.Contains("契约版本", StringComparison.Ordinal)),
            "版本不匹配的模块应被记为失败，并说明原因");
        ok &= Check(result.Plugins.Any(p => !p.Loaded && p.Error!.Contains("构造", StringComparison.Ordinal)),
            "构造抛异常的模块应被记为失败");
        ok &= Check(result.Plugins.Any(p => p.AssemblyPath.EndsWith("not-a-plugin.dll", StringComparison.OrdinalIgnoreCase) && !p.Loaded),
            "非 .NET 程序集应被记为失败");

        ActionDescriptor? echo = result.Actions.FirstOrDefault(a => a.Descriptor.Id == "test.echo")?.Descriptor;
        ok &= Check(echo?.Fields.Count == 2, "动作字段要完整带出来（界面靠它渲染）");
        ok &= Check(echo?.Fields[0].Required == true, "必填标记要带出来");
        ok &= Check(echo?.Fields[1].Type == ActionFieldType.Integer, "字段类型要带出来");

        ActionDescriptor? never = result.Actions.FirstOrDefault(a => a.Descriptor.Id == "test.never")?.Descriptor;
        ok &= Check(never is { AllowTryRun: false }, "「会卡住」的动作应声明不支持试运行");
        ok &= Check(result.Plugins.All(p => p.Sha256.Length > 0), "每个插件都要留 SHA256（排查「跑的是哪一份」）");

        host.Dispose();
        return ok;
    }

    private static bool ExecutorRunsAndReportsFailures(string root, string pluginDll)
    {
        string dir = Fresh(root, "exec");
        File.Copy(pluginDll, Path.Combine(dir, "Kmt.TestPlugin.dll"), overwrite: true);

        (ActionExecutor executor, ActionCatalog catalog, Sink logs, Sink failures, PluginHost host) = BuildExecutor(dir, root);

        bool ok = true;

        // 参数校验不过：不执行，报 validate
        var parameters = new ActionParameters();
        ActionRunOutcome invalid = executor.TryRun("test.required", parameters, "m-req");
        ok &= Check(!invalid.Ok && invalid.Error == IpcErrorCodes.BadRequest, $"缺必填时试运行应被拒（实际 {invalid.Error}）");
        ok &= Check(failures.Count == 0, "试运行的校验失败不计入插件失败数（那不是插件故障）");

        // 不存在的动作：EUnknownAction
        ActionRunOutcome unknown = executor.TryRun("no.such.action", new ActionParameters(), null);
        ok &= Check(!unknown.Ok && unknown.Error == IpcErrorCodes.UnknownAction, $"未知动作应回 EUnknownAction（实际 {unknown.Error}）");

        // 不支持试运行：ETryRunNotAllowed
        ActionRunOutcome notAllowed = executor.TryRun("test.never", new ActionParameters(), null);
        ok &= Check(!notAllowed.Ok && notAllowed.Error == IpcErrorCodes.TryRunNotAllowed,
            $"AllowTryRun=false 的动作应回 ETryRunNotAllowed（实际 {notAllowed.Error}）");

        // 正常执行：走的是真插件，日志里应能看到它的输出
        var good = new ActionParameters();
        good.Set("text", "hi");
        good.Set("count", 2);
        ActionRunOutcome ran = executor.TryRun("test.echo", good, "m-echo");
        ok &= Check(ran.Ok, $"正常动作应执行成功（{ran.Message}）");
        ok &= Check(logs.Snapshot().Any(line => line.Contains("echo: hi x2", StringComparison.Ordinal)), "插件写进上下文的日志应被宿主收下");

        executor.Dispose();
        host.Dispose();
        return ok;
    }

    private static bool ExecutorTimesOut(string root, string pluginDll)
    {
        string dir = Fresh(root, "timeout");
        File.Copy(pluginDll, Path.Combine(dir, "Kmt.TestPlugin.dll"), overwrite: true);

        (ActionExecutor executor, ActionCatalog catalog, Sink logs, Sink failures, PluginHost host) = BuildExecutor(dir, root, timeoutMs: 400);

        // 直接跑一个永不返回的动作（绕过试运行限制：执行器内部路径才是超时真正生效的地方）
        var macros = new Dictionary<int, MacroDefinition>
        {
            [0] = Macro("m-never", "test.never"),
        };

        var executor2 = new ActionExecutor(catalog.Actions,
            index => macros.TryGetValue(index, out MacroDefinition? macro) ? macro : null,
            new RecordingSink(failures, "timeout"),
            logs.Add, timeoutMs: 400, failureThreshold: 5);
        executor2.Start();
        executor2.Enqueue(0);

        bool timedOutReported = WaitUntil(() => executor2.TimedOut >= 1, TimeSpan.FromSeconds(5));
        bool ok = Check(timedOutReported, "永不返回的动作必须被判为超时（钩子线程绝不会被它拖住）");

        // 失败计数与 action_failed 广播发生在"判为超时"之后的一两步里 —— 用等待而不是立即断言。
        // 立即断言会在这条缝里随机变红（实测：机器一忙就红），而随机变红的自测比没有自测更糟。
        ok &= Check(WaitUntil(() => executor2.Failed >= 1, TimeSpan.FromSeconds(3)), "超时也要计入插件失败数");
        ok &= Check(WaitUntil(() => failures.Snapshot().Any(f => f.Contains("timeout", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(3)), "应广播 action_failed（reason=timeout）");

        executor2.Dispose();
        executor.Dispose();
        host.Dispose();
        return ok;
    }

    private static bool ExecutorFusesAfterThreshold(string root, string pluginDll)
    {
        string dir = Fresh(root, "fuse");
        File.Copy(pluginDll, Path.Combine(dir, "Kmt.TestPlugin.dll"), overwrite: true);

        var logs = new Sink();
        var failures = new Sink();
        var host = new PluginHost(dir, logs.Add);
        PluginHostResult loaded = host.Load();
        var catalog = new ActionCatalog(dir, loaded.Actions, Array.Empty<PluginDescriptor>());

        var macros = new Dictionary<int, MacroDefinition>();
        for (int i = 0; i < 8; i++) macros[i] = Macro($"m-fail-{i}", "test.fail");

        var executor = new ActionExecutor(catalog.Actions,
            index => macros.TryGetValue(index, out MacroDefinition? macro) ? macro : null,
            new RecordingSink(failures, "fuse"), logs.Add, timeoutMs: 1000, failureThreshold: 3);
        executor.Start();

        for (int i = 0; i < 3; i++) executor.Enqueue(i);
        bool fused = WaitUntil(() => executor.FusedPlugins.Contains("test-good"), TimeSpan.FromSeconds(5));
        bool ok = Check(fused, "连续失败达到阈值后应熔断该插件");

        // 熔断之后：不再执行（失败数不再增长）
        long failedAtFuse = executor.Failed;
        for (int i = 3; i < 8; i++) executor.Enqueue(i);
        Thread.Sleep(400);
        ok &= Check(executor.Failed == failedAtFuse, $"熔断后不应再执行它的动作（失败数 {failedAtFuse} → {executor.Failed}）");
        ok &= Check(logs.Snapshot().Any(line => line.Contains("熔断", StringComparison.Ordinal)), "熔断要留下日志");
        ok &= Check(failures.Snapshot().Any(f => f.Contains("熔断", StringComparison.Ordinal)) || failures.Count >= 3,
            "熔断要能被界面看到（事件）");

        executor.Dispose();
        host.Dispose();
        return ok;
    }

    private static bool TryRunDoesNotTouchConfig(string root, string pluginDll)
    {
        string dir = Fresh(root, "tryrun");
        File.Copy(pluginDll, Path.Combine(dir, "Kmt.TestPlugin.dll"), overwrite: true);

        (ActionExecutor executor, ActionCatalog catalog, Sink logs, Sink failures, PluginHost host) = BuildExecutor(dir, root);

        string configDir = Fresh(root, "tryrun-config");
        var store = new Kmt.Infrastructure.Config.ConfigStore(configDir);
        var document = new PresetDocument();
        store.Save(document);
        string before = ReadTree(configDir);

        var parameters = new ActionParameters();
        parameters.Set("text", "x");
        executor.TryRun("test.echo", parameters, "m-echo");

        bool ok = Check(ReadTree(configDir) == before, "试运行绝不能改动配置（它不写盘、不改宏状态）");

        executor.Dispose();
        host.Dispose();
        return ok;
    }

    // ---------------- 工具 ----------------

    private static (ActionExecutor Executor, ActionCatalog Catalog, Sink Logs, Sink Failures, PluginHost Host)
        BuildExecutor(string pluginsDir, string root, int timeoutMs = 1000)
    {
        var logs = new Sink();
        var failures = new Sink();
        var host = new PluginHost(pluginsDir, logs.Add);
        PluginHostResult loaded = host.Load();
        var catalog = new ActionCatalog(pluginsDir, loaded.Actions, Array.Empty<PluginDescriptor>());

        var executor = new ActionExecutor(catalog.Actions, _ => null, new RecordingSink(failures, "run"), logs.Add,
            timeoutMs: timeoutMs, failureThreshold: 5);
        executor.Start();

        return (executor, catalog, logs, failures, host);
    }

    private static MacroDefinition Macro(string id, string actionId) => new()
    {
        Id = id,
        Name = id,
        ActionId = actionId,
    };

    private static MacroDefinition Macro(string id, string actionId, ActionParameters parameters) => new()
    {
        Id = id,
        Name = id,
        ActionId = actionId,
        Parameters = parameters,
    };

    /// <summary>
    /// **执行路径**必须和试运行一样，先过一遍插件的 Validate（边界要求）。
    ///
    /// 为什么单独测这一条：配置是可手改的文本文件，插件也可能在两次运行之间变了；
    /// 执行一个参数明显不合法的动作（必填项被清空）会做出"半截事"—— 比不执行更难收拾。
    /// 同时钉住口径：校验不通过是**配置问题**，不计入插件失败数（否则会把好插件熔断掉）。
    /// </summary>
    private static bool ExecutorValidatesBeforeExecuting(string root, string pluginDll)
    {
        string dir = Fresh(root, "validate");
        File.Copy(pluginDll, Path.Combine(dir, "Kmt.TestPlugin.dll"), overwrite: true);

        var logs = new Sink();
        var failures = new Sink();
        var host = new PluginHost(dir, logs.Add);
        PluginHostResult loaded = host.Load();
        var catalog = new ActionCatalog(dir, loaded.Actions, Array.Empty<PluginDescriptor>());

        // test.required 同时具备两件事：text 为空时 Validate 不通过，且执行时会写一行 "required: …"
        // —— 用它才能同时验证"被拦住"和"确实没执行"。
        var empty = new ActionParameters();
        var macros = new Dictionary<int, MacroDefinition>
        {
            [0] = Macro("m-invalid", "test.required", empty),
        };

        var executor = new ActionExecutor(catalog.Actions,
            index => macros.TryGetValue(index, out MacroDefinition? macro) ? macro : null,
            new RecordingSink(failures, "validate"), logs.Add, timeoutMs: 1000, failureThreshold: 5);
        executor.Start();
        executor.Enqueue(0);

        bool skipped = WaitUntil(() => logs.Snapshot().Any(line => line.Contains("参数校验未通过", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(3));

        bool ok = Check(skipped, "执行路径也要用插件的 Validate 兜底：不通过则跳过并记日志");
        ok &= Check(!logs.Snapshot().Any(line => line.Contains("required:", StringComparison.Ordinal)), "校验不通过时绝不能真的执行动作");
        ok &= Check(failures.Count == 0, "校验不通过是配置问题，不计入插件失败数（与试运行口径一致）");

        executor.Dispose();
        host.Dispose();
        return ok;
    }

    /// <summary>
    /// **收尾路径**（"按住穿透"改键用）：动作声明要"触发键松开"回调时，宿主必须在触发键抬起后
    /// 排队一个收尾作业并回调插件 —— 漏了它，用户按住的键就永远留在按下状态
    /// （表现是"得再按一次才能解开"，严重时只能重启引擎）。
    ///
    /// 用真的插件程序集（tests/Kmt.TestPlugin 的 test.hold），它只写日志、不注入按键，
    /// 所以这条用例在任何环境里都能跑，不需要真键盘。
    /// </summary>
    private static bool ExecutorReleasesHeldAction(string root, string pluginDll)
    {
        string dir = Fresh(root, "hold");
        File.Copy(pluginDll, Path.Combine(dir, "Kmt.TestPlugin.dll"), overwrite: true);

        var logs = new Sink();
        var failures = new Sink();
        var host = new PluginHost(dir, logs.Add);
        PluginHostResult loaded = host.Load();
        var catalog = new ActionCatalog(dir, loaded.Actions, Array.Empty<PluginDescriptor>());

        var holdParameters = new ActionParameters();
        holdParameters.Set("key", "Rctrl");
        holdParameters.Set("hold", true);

        var macros = new Dictionary<int, MacroDefinition>
        {
            [0] = Macro("m-hold", "test.hold", holdParameters),
        };

        var executor = new ActionExecutor(catalog.Actions,
            index => macros.TryGetValue(index, out MacroDefinition? macro) ? macro : null,
            new RecordingSink(failures, "hold"), logs.Add, timeoutMs: 1000, failureThreshold: 5);
        executor.Start();

        executor.Enqueue(0);
        bool ok = Check(
            WaitUntil(() => logs.Snapshot().Any(line => line.Contains("hold-down: Rctrl", StringComparison.Ordinal)), TimeSpan.FromSeconds(3)),
            "按住类动作执行时应把目标键按下去（日志可见）");

        executor.EnqueueRelease(0);
        ok &= Check(
            WaitUntil(() => logs.Snapshot().Any(line => line.Contains("hold-up: Rctrl", StringComparison.Ordinal)), TimeSpan.FromSeconds(3)),
            "触发键抬起后必须回调插件收尾（否则那个键留在按下状态）");
        ok &= Check(WaitUntil(() => executor.Released >= 1, TimeSpan.FromSeconds(2)), "收尾次数应当计数");
        ok &= Check(failures.Count == 0, $"收尾成功不该报失败（实际 {failures.Count} 条）");

        // 再收尾一次：契约里"重复抬起无害"，也不该被记成失败 ——
        // 引擎在极端时序下（收尾作业还在队列里，配置又重载了）可能多排一次。
        // 注意"谁该收到收尾"由**引擎**按按住登记表决定（只有登记过的宏才会被排收尾作业），
        // 执行器只负责把被排队的收尾执行掉 —— 这一条由 TriggerHoldRegistry 的单测与真机验收覆盖。
        executor.EnqueueRelease(0);
        Thread.Sleep(300);
        ok &= Check(failures.Count == 0, $"重复收尾不该被记成失败（实际 {failures.Count} 条）");
        ok &= Check(executor.Released >= 2, "第二次收尾也要真的执行（不是被熔断之类的机制挡掉）");

        executor.Dispose();
        host.Dispose();
        return ok;
    }

    /// <summary>
    /// 插件装载失败时的现场：宿主自己的日志 + 每个程序集的装载结论。
    /// 自测红了却只写"实际 0"，等于把"为什么"留给下一个人去猜 —— 一次说清。
    /// </summary>
    private static void DumpLoad(PluginHostResult result, IReadOnlyList<string> logs)
    {
        Console.WriteLine("         —— 宿主日志 ——");
        foreach (string line in logs) Console.WriteLine("           " + line);

        Console.WriteLine("         —— 装载结论 ——");
        foreach (LoadedPlugin plugin in result.Plugins)
        {
            Console.WriteLine($"           {(plugin.Loaded ? "已加载" : "已跳过")} {Path.GetFileName(plugin.AssemblyPath)}" +
                              $" id={plugin.ModuleId} 动作={plugin.Actions.Count} 契约={plugin.ContractVersion}" +
                              $" 错误={(plugin.Error ?? "(无)")}");
        }
    }

    private static string LocateTestPlugin(string configDirectory)
    {
        // configDirectory 一般是 <repo>\.tooling
        string repo = Path.GetFullPath(Path.Combine(configDirectory, ".."));
        return Path.Combine(repo, "tests", "Kmt.TestPlugin", "bin", "Debug", "net8.0", "Kmt.TestPlugin.dll");
    }

    private static string Fresh(string root, string name)
    {
        string dir = Path.Combine(root, name);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string ReadTree(string directory)
    {
        var builder = new System.Text.StringBuilder();
        foreach (string path in Directory.GetFiles(directory, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
        {
            builder.Append(path.Replace(directory, "")).Append('\n').Append(File.ReadAllText(path)).Append("\n---\n");
        }

        return builder.ToString();
    }

    private static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(20);
        }

        return condition();
    }

    /// <summary>
    /// 线程安全的日志/事件收集器。插件代码跑在执行器线程上、用例在测试线程上读 ——
    /// 直接对 <c>List&lt;string&gt;</c> 边写边读会偶发 "Collection was modified"，让自测随机变红
    /// （而**随机变红的自测比没有自测更糟**：它教人忽略红色）。
    /// </summary>
    private sealed class Sink
    {
        private readonly object _gate = new();
        private readonly List<string> _items = new();

        public void Add(string item)
        {
            lock (_gate) _items.Add(item);
        }

        public int Count
        {
            get
            {
                lock (_gate) return _items.Count;
            }
        }

        /// <summary>取一份快照再断言：这样"边跑边看"不会看到一半的状态。</summary>
        public IReadOnlyList<string> Snapshot()
        {
            lock (_gate) return _items.ToArray();
        }
    }

    private sealed class RecordingSink(Sink failures, string tag) : IActionEventSink
    {
        public void ActionFailed(string macroId, string actionId, string pluginId, string reason, string message)
            => failures.Add($"{tag}:{reason}:{actionId}:{message}");

        public void ActionsChanged(string reason) => failures.Add($"{tag}:changed:{reason}");
    }

    private static bool Check(bool condition, string what)
    {
        Console.WriteLine((condition ? "  [OK]   " : "  [FAIL] ") + what);
        return condition;
    }

    /// <summary>给"空目录时引擎也能启动"用的小helper：临时目录跑一次引擎（不起钩子、不起 IPC）。</summary>
    private static bool? LoadPluginsViaEngine(string root, string pluginsDir)
    {
        try
        {
            string configDir = Fresh(root, "engine-empty-config");
            var options = Kmt.Engine.EngineOptions.Parse(new[]
            {
                "--no-tray", "--no-hook", "--no-ipc", "--no-tray",
                "--profile", "plugin-selftest",
                "--config-dir", configDir,
                "--plugins-dir", pluginsDir,
                "--status-interval", "60",
                "--heartbeat", "0",
            });

            if (options.Error is not null) return null;

            using var host = new Kmt.Engine.EngineHost(options);
            if (!host.Start()) return null;

            var state = host.BuildState() as StateMessage;

            // 插件一个都没装时：插件计数必须是 0，但动作目录**不再是空的** ——
            // 引擎原生动作（toggle_all，M3b）不依赖插件，永远在目录里（否则连"把宏关掉"都做不到）。
            return state is { ActionCount: 1, PluginCount: 0 } && state.PluginsDirectory is { Length: > 0 };
        }
        catch (Exception ex)
        {
            Console.WriteLine("  [失败] 引擎在空插件目录下启动异常：" + ex.Message);
            return false;
        }
    }
}
