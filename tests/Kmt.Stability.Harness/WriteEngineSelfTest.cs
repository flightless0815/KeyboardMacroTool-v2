using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kmt.Contracts;
using Kmt.Core.Config;
using Kmt.Engine;

namespace Kmt.Stability.Harness;

/// <summary>
/// M2b 写路径的**进程内**自测：直接把 <see cref="EngineHost"/> 跑起来（不装钩子、不开管道），
/// 然后按 IPC 的调用方式走一遍写入与切换，逐条核对磁盘与修订号。
///
/// 为什么需要它：真命名管道的端到端验收（<c>ipc / write</c>，由 tools/verify-ipc.ps1 驱动）在受限
/// 环境里跑不起来，而写路径最怕的恰恰是"拒绝的时候其实动了磁盘"。这里把同一段逻辑放在进程内跑，
/// 于是 revision 校验、原子落盘、审计留痕这几条判据在任何环境里都能回归。
/// </summary>
internal static class WriteEngineSelfTest
{
    public static int Run(string configDirectory)
    {
        string directory = Path.Combine(configDirectory, "selftest");
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "engine.json"), Fixture(), new UTF8Encoding(false));

        var options = EngineOptions.Parse(new[]
        {
            "--no-tray", "--no-hook", "--no-ipc",
            "--profile", "selftest",
            "--config-dir", directory,
            "--status-interval", "5",
            "--heartbeat", "0",
        });

        if (options.Error is not null)
        {
            Console.WriteLine("  [失败] 参数解析失败：" + options.Error);
            return 1;
        }

        bool ok = true;
        var host = new EngineHost(options);
        try
        {
            if (!host.Start())
            {
                Console.WriteLine("  [失败] 引擎未能启动（进程内自测需要能读配置并起计时器）");
                return 1;
            }

            string configPath = Path.Combine(directory, "engine.json");
            ok &= Check(host.Revision == 1, $"刚启动时修订号应为 1（实际 {host.Revision}）");
            ok &= Check(host.ActivePreset?.Id == "preset-a", $"当前顶层应为 preset-a（实际 {host.ActivePreset?.Id}）");

            // ---- 1) 正常写入：整档替换 + 落盘 + 审计 ----
            JsonElement document = CurrentDocument(host);
            int macrosBefore = CountMacros(document);
            string diskBefore = ReadConfigTree(directory);

            IpcMessage applied = host.ApplyChanges(new ApplyChangesMessage(host.Revision, AddMacro(document), "selftest 写入"));
            var appliedMessage = applied as ChangeAppliedMessage;
            ok &= Check(appliedMessage?.Applied == true, $"写入应成功（error={appliedMessage?.Error}）");
            ok &= Check(host.Revision == 2, $"写入成功后修订号应为 2（实际 {host.Revision}）");
            ok &= Check(appliedMessage?.Changes.Any(c => c.Scope == "macro" && c.Kind == "added") == true,
                "改动清单里应有「新增宏」");
            ok &= Check(CountMacros(CurrentDocument(host)) == macrosBefore + 1,
                $"引擎内存里的宏数应 +1（{macrosBefore} -> {CountMacros(CurrentDocument(host))}）");

            string diskAfter = ReadConfigTree(directory);
            ok &= Check(diskAfter != diskBefore, "配置必须被改动");
            ok &= Check(diskAfter.Contains("selftest-added", StringComparison.Ordinal), "新宏必须出现在配置里");
            ok &= Check(ReadIndexText(directory).Contains("\"file\"", StringComparison.Ordinal),
                "engine.json 必须是索引（presets[].file），而不是把宏塞回单文件");
            ok &= Check(LogContains(directory, "CONFIG_APPLIED"), "审计日志里应有 CONFIG_APPLIED 行");

            // ---- 2) 过期 revision：必须拒绝，磁盘一个字节都不能动 ----
            string diskBeforeStale = ReadConfigTree(directory);
            var stale = host.ApplyChanges(new ApplyChangesMessage(1, AddMacro(document, "selftest-stale"), "selftest 过期")) as ChangeAppliedMessage;
            ok &= Check(stale?.Applied == false, "过期 revision 的写入必须被拒绝");
            ok &= Check(stale?.Error?.StartsWith(IpcErrorCodes.StaleRevision, StringComparison.Ordinal) == true,
                $"过期 revision 应回 {IpcErrorCodes.StaleRevision}（实际 {stale?.Error}）");
            ok &= Check(host.Revision == 2, "被拒绝的写入不得改变修订号");
            ok &= Check(ReadConfigTree(directory) == diskBeforeStale, "被拒绝的写入不得改动配置目录里的任何一个文件");

            // ---- 3) 版本号过新：同样拒绝（"版本号是唯一的拒绝依据"在写路径上也要成立）----
            var tooNew = host.ApplyChanges(new ApplyChangesMessage(host.Revision, TooNewDocument(), "selftest 过新")) as ChangeAppliedMessage;
            ok &= Check(tooNew?.Applied == false, "版本号过新的文档必须被拒绝");
            ok &= Check(tooNew?.Error?.StartsWith(IpcErrorCodes.InvalidConfig, StringComparison.Ordinal) == true,
                $"过新版本应回 {IpcErrorCodes.InvalidConfig}（实际 {tooNew?.Error}）");
            ok &= Check(ReadConfigTree(directory) == diskBeforeStale, "被拒绝的过新文档不得改动配置目录里的任何一个文件");

            // ---- 4) 无实际改动的保存：不写盘（否则每次点保存都刷一个备份）----
            string diskBeforeNoop = ReadConfigTree(directory);
            var noop = host.ApplyChanges(new ApplyChangesMessage(host.Revision, CurrentDocument(host), "selftest 空保存")) as ChangeAppliedMessage;
            ok &= Check(noop?.Applied == true, $"内容相同的保存应视为成功（error={noop?.Error}）");
            ok &= Check(noop?.Changes.Count == 0, "内容相同时改动清单应为空");
            ok &= Check(host.Revision == 2, "内容相同时修订号不应变化");
            ok &= Check(ReadConfigTree(directory) == diskBeforeNoop, "内容相同时不应写盘");

            // ---- 5) 切换顶层：写 settings.activePresetId 并落盘，同时解除应用套锁定 ----
            ok &= Check((host.BuildState() as StateMessage)?.AppSetCount == 2,
                "切换前 preset-a 应有 2 个应用套");

            IpcMessage locked0 = host.SelectAppSet(new SelectAppSetMessage("appset-a2"));
            ok &= Check((locked0 as SwitchResultMessage)?.AppSetLocked == true, "手动选择应用套应进入锁定状态");

            var switched = host.SelectPreset(new SelectPresetMessage("preset-b")) as SwitchResultMessage;
            ok &= Check(switched?.Applied == true, $"切换顶层应成功（error={switched?.Error}）");
            ok &= Check(switched?.ActivePresetId == "preset-b", $"当前顶层应变为 preset-b（实际 {switched?.ActivePresetId}）");
            ok &= Check(switched?.AppSetLocked == false, "切换顶层应解除应用套手动锁定");
            ok &= Check(host.Revision == 3, $"切换顶层会落盘，修订号应 +1（实际 {host.Revision}）");
            ok &= Check(ReadIndexText(directory).Contains("\"preset-b\"", StringComparison.Ordinal),
                "settings.activePresetId 应写进 engine.json（索引里放设置）");

            // ---- 6) 不存在的顶层 / 应用套：ENotFound，且不写盘 ----
            string diskBeforeBad = ReadConfigTree(directory);
            var missing = host.SelectPreset(new SelectPresetMessage("preset-nope")) as SwitchResultMessage;
            ok &= Check(missing?.Applied == false &&
                        missing.Error?.StartsWith(IpcErrorCodes.NotFound, StringComparison.Ordinal) == true,
                $"不存在的顶层应回 {IpcErrorCodes.NotFound}（实际 {missing?.Error}）");

            var missingAppSet = host.SelectAppSet(new SelectAppSetMessage("appset-nope")) as SwitchResultMessage;
            ok &= Check(missingAppSet?.Applied == false &&
                        missingAppSet.Error?.StartsWith(IpcErrorCodes.NotFound, StringComparison.Ordinal) == true,
                $"不存在的应用套应回 {IpcErrorCodes.NotFound}（实际 {missingAppSet?.Error}）");
            ok &= Check(ReadConfigTree(directory) == diskBeforeBad, "失败的切换不得改动配置目录");

            // ---- 7) 应用套切换只改运行期状态，绝不写盘 ----
            string diskBeforeSwitch = ReadConfigTree(directory);
            host.SelectAppSet(new SelectAppSetMessage("appset-b1"));
            host.SelectAppSet(new SelectAppSetMessage(null));
            ok &= Check(ReadConfigTree(directory) == diskBeforeSwitch, "应用套切换（含恢复自动）不应写盘");

            // ---- 8) 状态快照：界面状态条要的字段都在 ----
            var state = host.BuildState() as StateMessage;
            ok &= Check(state?.ActivePresetId == "preset-b", $"State 应带当前顶层（实际 {state?.ActivePresetId}）");
            ok &= Check(state?.AppSetCount == 1,
                $"应用套数量应跟着当前顶层走：preset-b 只有 1 个套（实际 {state?.AppSetCount}）");
            ok &= Check(state?.AppSetLocked == false, "恢复自动之后 State.appSetLocked 应为 false");

            // ---- 9) 前台轮询：前台窗口没变时**零分配**；pid→名字缓存有条数上限（0.1.5 内存改造） ----
            // 判据来自真机排查：这条轮询默认 300 毫秒一拍（每秒 3 次多），改造前每一拍都要
            // OpenProcess + new StringBuilder(1024) + 字符串规范化 —— 实测约 0.5 MB/分钟的分配 churn，
            // 正是"内存慢慢涨"的主体（见 docs/ROADMAP.md 第十一节）。
            var watcher = new Kmt.Infrastructure.Input.ForegroundWatcher();
            for (int i = 0; i < 3 && string.IsNullOrEmpty(watcher.LastProcessName); i++) watcher.Poll();

            if (string.IsNullOrEmpty(watcher.LastProcessName))
            {
                Console.WriteLine("  [注意] 本环境读不到前台进程名（无交互桌面？）：跳过『前台未变零分配』这条断言");
            }
            else
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                watcher.Poll();                                    // 前台没变 → 应当一次系统调用都不做
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

                ok &= Check(allocated <= 256,
                    $"前台窗口未变时这一拍不应分配内存（实际分配 {allocated} 字节）");
            }

            for (uint pid = 1; pid <= 200; pid++) watcher.CacheForTest(pid, "p" + pid);
            ok &= Check(watcher.CachedCountForTest == 64,
                $"pid→名字缓存应维持 64 条上限（实际 {watcher.CachedCountForTest} 条）");
            ok &= Check(!watcher.HasCachedForTest(1) && watcher.HasCachedForTest(200),
                "超上限时应淘汰最旧的、保留最新的（pid 1 应被淘汰，pid 200 应还在）");

            // ---- 10) 钩子重装口径：只有"被系统摘除后的自愈"算重装，计划内的单独计数（0.1.5） ----
            // 起因：0.1.4 起"输入桌面回来"会主动重装钩子，它混进了 hookReinstalls，于是真机 2.6 小时
            // 显示"重装 4 次"（实际只有 1 次是钩子被摘），M1 的"重装应为 0"这条判读口径就失效了。
            var hookCounters = new Kmt.Infrastructure.Diagnostics.RuntimeCounters();
            hookCounters.OnHookInstalled(Kmt.Infrastructure.Diagnostics.HookInstallReason.Startup);
            hookCounters.OnHookInstalled(Kmt.Infrastructure.Diagnostics.HookInstallReason.Planned);
            hookCounters.OnHookInstalled(Kmt.Infrastructure.Diagnostics.HookInstallReason.Planned);
            hookCounters.OnHookInstalled(Kmt.Infrastructure.Diagnostics.HookInstallReason.WatchedDrop);

            ok &= Check(hookCounters.HookInstalls == 4,
                $"安装次数应把三种原因都算上（实际 {hookCounters.HookInstalls}）");
            ok &= Check(hookCounters.HookReinstalls == 1,
                $"『钩子重装』只应数被摘除后的自愈（实际 {hookCounters.HookReinstalls}）");
            ok &= Check(hookCounters.HookPlannedReinstalls == 2,
                $"计划内重装应单独计数（实际 {hookCounters.HookPlannedReinstalls}）");

            // ---- 11) 日志队列的内存硬上限（0.1.5）：灌爆它也不能超过 5 MB，且必须丢行并计数 ----
            // 改造前这里只 `if (_queue.Count > 20_000) _dropped++`：只计数、照样入队，等于没有上界。
            string budgetDirectory = Path.Combine(directory, "logbudget");
            using (var floodLog = new Kmt.Infrastructure.Diagnostics.EngineLog(budgetDirectory, "budget"))
            {
                string payload = new string('x', 200);
                for (int i = 0; i < 60_000; i++) floodLog.Info(payload);

                long queuedBytes = floodLog.QueuedBytes;
                ok &= Check(queuedBytes <= 5L * 1024 * 1024,
                    $"日志队列估算占用必须 ≤ 5 MB（实际 {queuedBytes / 1024.0 / 1024.0:F2} MB）");
                ok &= Check(floodLog.DroppedMessages > 0,
                    $"超出预算时应丢弃并计数（实际丢弃 {floodLog.DroppedMessages} 行）");
            }

            // ---- 12) 提权入口的纯函数（0.1.5.1）：计划任务参数、XML 解析、重启参数引号 ----
            // 注册计划任务本身需要提权，测试里**不真注册**；这里钉住的是"命令怎么拼、结果怎么读"。
            string createArguments = Kmt.App.ElevatedAutostart.BuildCreateArguments("\"C:\\t\\Kmt.Engine.exe\" --allow-swallow");
            ok &= Check(createArguments.Contains("/SC ONLOGON") && createArguments.Contains("/RL HIGHEST") &&
                        createArguments.Contains("/F"),
                "计划任务创建参数必须写明「登录触发」与「最高权限」（这才是跳过 UAC 的关键）");
            ok &= Check(createArguments.Contains(Kmt.App.ElevatedAutostart.TaskName), "创建参数里要带任务名");

            const string sampleTaskXml =
                "<Task version=\"1.2\"><Principals><Principal id=\"Author\"><RunLevel>Highest</RunLevel></Principal></Principals>" +
                "<Actions><Exec><Command>C:\\t\\Kmt.Engine.exe</Command><Arguments>--allow-swallow</Arguments></Exec></Actions></Task>";
            Kmt.App.ElevatedAutostart.Status task = Kmt.App.ElevatedAutostart.ParseTaskXml(sampleTaskXml);
            ok &= Check(task.Exists && task.Highest && task.Command.EndsWith("Kmt.Engine.exe", StringComparison.OrdinalIgnoreCase),
                "计划任务 XML 要能解析出命令与「最高权限」");
            ok &= Check(task.PointsAt("C:\\t\\Kmt.Engine.exe"), "任务指向同一个 exe 时要认得出来");
            ok &= Check(!task.PointsAt("D:\\other\\Kmt.Engine.exe"), "任务指向别的副本时不能认成同一个");
            ok &= Check(!Kmt.App.ElevatedAutostart.ParseTaskXml("not xml").Exists,
                "任务定义坏掉时应判为『未安装』并给出原因，而不是抛异常");

            ok &= Check(Kmt.Engine.ElevatedRestart.Quote("plain") == "plain", "无空白/引号的参数不加引号");
            ok &= Check(Kmt.Engine.ElevatedRestart.Quote("C:\\my dir\\x") == "\"C:\\my dir\\x\"",
                "含空格的参数要加引号（否则重启后 config-dir 会被拆成两个参数）");

            string restartCommand = Kmt.Engine.ElevatedRestart.BuildHelperCommand("C:\\t\\Kmt.Engine.exe",
                new[] { "--allow-swallow", "--profile", "my profile" }, 4321);
            ok &= Check(restartCommand.Contains("Wait-Process -Id 4321"),
                "重启助手必须先等旧进程退出（否则新实例会撞单实例互斥量直接退出）");
            ok &= Check(restartCommand.Contains("-Verb RunAs"), "重启助手要以管理员身份启动");
            ok &= Check(restartCommand.Contains("--allow-swallow") && restartCommand.Contains("my profile"),
                "原参数（含吞键与实例名）要原样带过去");

            // 0.1.5.2 的普通「重启」：与提权重启只差一个 -Verb RunAs（其余必须完全一致，
            // 否则"重启后变成另一个实例"或"吞键设置丢了"这种问题只会在某一条路上出现）。
            // 托盘菜单项本身要靠人工看一眼（它需要一个真的消息循环），这里钉住的是它执行的命令。
            string plainRestart = Kmt.Engine.ElevatedRestart.BuildRestartCommand("C:\\t\\Kmt.Engine.exe",
                new[] { "--allow-swallow", "--profile", "my profile" }, 4321);
            ok &= Check(plainRestart.Contains("Wait-Process -Id 4321"),
                "普通重启也要先等旧进程退出（单实例互斥量）");
            ok &= Check(!plainRestart.Contains("-Verb RunAs"), "普通重启**不能**带 -Verb RunAs（那会弹 UAC）");
            ok &= Check(plainRestart.Contains("--allow-swallow") && plainRestart.Contains("my profile"),
                "普通重启也要原样带回原参数（吞键/实例名/配置目录）");
            ok &= Check(plainRestart == restartCommand.Replace(" -Verb RunAs", ""),
                "两条重启命令必须只差 -Verb RunAs（否则其中一条会悄悄少带东西）");
        }
        finally
        {
            try { host.Dispose(); } catch { /* 自测收尾失败不影响判据 */ }
        }

        Console.WriteLine(ok ? "WRITE SELF-TEST: PASS" : "WRITE SELF-TEST: FAIL");
        return ok ? 0 : 1;
    }

    private static JsonElement CurrentDocument(EngineHost host) =>
        ((StateMessage)host.BuildState()).Macros;

    /// <summary>
    /// 整份配置的文本快照（索引 + 所有预设文件）。
    /// v4 的宏在 `presets/&lt;id&gt;.json` 里，只盯着 engine.json 会漏掉真正的改动（也漏掉"不该改却改了"）。
    /// </summary>
    private static string ReadConfigTree(string directory)
    {
        var builder = new StringBuilder();
        foreach (string path in ConfigFiles(directory))
        {
            builder.Append(path.Replace(directory, "")).Append('\n')
                   .Append(File.ReadAllText(path)).Append("\n---\n");
        }

        return builder.ToString();
    }

    private static string ReadIndexText(string directory)
    {
        string path = Path.Combine(directory, "engine.json");
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private static IEnumerable<string> ConfigFiles(string directory)
    {
        string index = Path.Combine(directory, "engine.json");
        if (File.Exists(index)) yield return index;

        string presets = Path.Combine(directory, "presets");
        if (!Directory.Exists(presets)) yield break;

        foreach (string path in Directory.GetFiles(presets, "*.json").OrderBy(p => p, StringComparer.Ordinal))
        {
            yield return path;
        }
    }

    private static int CountMacros(JsonElement document)
    {
        if (!document.TryGetProperty("presets", out JsonElement presets) || presets.ValueKind != JsonValueKind.Array)
            return -1;

        string? activeId = document.TryGetProperty("settings", out JsonElement settings) &&
                           settings.TryGetProperty("activePresetId", out JsonElement active)
            ? active.GetString()
            : null;

        JsonElement preset = presets[0];
        foreach (JsonElement candidate in presets.EnumerateArray())
        {
            if (activeId is not null &&
                candidate.TryGetProperty("id", out JsonElement id) &&
                string.Equals(id.GetString(), activeId, StringComparison.OrdinalIgnoreCase))
            {
                preset = candidate;
                break;
            }
        }

        int count = 0;
        if (preset.TryGetProperty("apps", out JsonElement apps) && apps.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement app in apps.EnumerateArray())
            {
                if (app.TryGetProperty("macros", out JsonElement macros) && macros.ValueKind == JsonValueKind.Array)
                    count += macros.GetArrayLength();
            }
        }

        return count;
    }

    private static JsonElement AddMacro(JsonElement document, string id = "selftest-added")
    {
        JsonNode root = JsonNode.Parse(document.GetRawText())!.AsObject();
        var presets = root["presets"]!.AsArray();

        string? activeId = root["settings"]?["activePresetId"]?.GetValue<string>();
        JsonNode preset = presets.FirstOrDefault(p =>
            string.Equals(p?["id"]?.GetValue<string>(), activeId, StringComparison.OrdinalIgnoreCase)) ?? presets[0]!;

        var app = preset["apps"]!.AsArray()[0]!.AsObject();
        if (app["macros"] is not JsonArray macros)
        {
            macros = new JsonArray();
            app["macros"] = macros;
        }

        macros.Add(new JsonObject
        {
            ["id"] = id,
            ["name"] = id,
            ["enabled"] = true,
            ["trigger"] = new JsonObject { ["mode"] = "all", ["hotkey"] = "ctrl+alt+f12" },
            ["action"] = new JsonObject { ["id"] = "text" },
        });

        return JsonSerializer.SerializeToElement(root);
    }

    private static JsonElement TooNewDocument() => JsonSerializer.SerializeToElement(new
    {
        version = PresetDocument.CurrentVersion + 1,
        presets = Array.Empty<object>(),
        settings = new { },
    });

    private static bool LogContains(string configDirectory, string token)
    {
        string logDirectory = Path.Combine(configDirectory, "logs");
        if (!Directory.Exists(logDirectory)) return false;

        return Directory.GetFiles(logDirectory, "engine-*.log")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .SelectMany(path =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var lines = new List<string>();
                while (reader.ReadLine() is { } line) lines.Add(line);
                return lines;
            })
            .Any(line => line.Contains(token, StringComparison.Ordinal));
    }

    private static bool Check(bool condition, string what)
    {
        Console.WriteLine((condition ? "  [OK]   " : "  [FAIL] ") + what);
        return condition;
    }

    /// <summary>两份顶层配置，各自一个默认套 + 一个专属套：够覆盖"切顶层 / 锁定套 / 写盘"。</summary>
    private static string Fixture() => """
        {
          "version": 3,
          "generator": "selftest",
          "presets": [
            {
              "id": "preset-a",
              "name": "日常",
              "apps": [
                { "id": "appset-a1", "name": "默认", "isDefault": true, "match": [], "macros": [
                  { "id": "m-a1", "name": "A 默认宏", "enabled": true,
                    "trigger": { "mode": "all", "hotkey": "ctrl+alt+f11", "partialMatch": true },
                    "action": { "id": "text", "parameters": { "text": "a1" } } }
                ] },
                { "id": "appset-a2", "name": "CAD", "isDefault": false, "match": ["CADAPP"], "macros": [
                  { "id": "m-a2", "name": "A SW 宏", "enabled": true,
                    "trigger": { "mode": "all", "hotkey": "ctrl+alt+f10", "partialMatch": true },
                    "action": { "id": "text", "parameters": { "text": "a2" } } }
                ] }
              ]
            },
            {
              "id": "preset-b",
              "name": "游戏",
              "apps": [
                { "id": "appset-b1", "name": "默认", "isDefault": true, "match": [], "macros": [
                  { "id": "m-b1", "name": "B 默认宏", "enabled": true,
                    "trigger": { "mode": "all", "hotkey": "ctrl+alt+f9", "partialMatch": true },
                    "action": { "id": "text", "parameters": { "text": "b1" } } }
                ] }
              ]
            }
          ],
          "settings": { "activePresetId": "preset-a", "foregroundPollMs": 500 }
        }
        """;
}
