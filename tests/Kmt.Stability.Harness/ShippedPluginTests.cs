using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;
using Kmt.Contracts.Actions;
using Kmt.Infrastructure.Actions;
using Kmt.Infrastructure.Plugins;
using Kmt.Infrastructure.Processes;
using Kmt.Plugins.WindowTopmost;

namespace Kmt.Stability.Harness;

/// <summary>
/// 随产品一起发货的动作插件的自测（一个 DLL 一个功能：src/Kmt.Plugins.Text、src/Kmt.Plugins.OpenApp、
/// src/Kmt.Plugins.KeyMap、src/Kmt.Plugins.Web、src/Kmt.Plugins.Shell、src/Kmt.Plugins.WindowTopmost）。
///
/// 为什么单独一个用例：这些插件是**真的从 DLL 加载进来的普通插件**，宿主不认识它们。
/// 所以"事情到底对不对"必须在这里用真实程序集验，而不是在宿主里造几个假动作自证。
///
/// 覆盖这几类容易悄悄坏掉的东西：
///  1. **目录形状**：动作 id、字段类型、必填、可否试运行 —— 界面完全靠这些渲染，错了界面就错；
///  2. **校验**：必填为空必须被拒（界面对必填字段的拦截依据同一份描述）；
///  3. **旧参数归并**：真实配置里 open_app 有 launches 数组 / path+args 三种历史写法（见 docs/CONFIG-COMPAT.md），
///     归并规则属于插件，宿主不认；
///  4. **执行**：走的是宿主给的能力（TypeText/SendKeys/Launch），不是插件自己 P/Invoke。
///     这一项用**假上下文**记录调用，绝不真的注入按键或启动程序；
///  5. **窗口置顶**（M3b 切片②）：这一个插件**就是要自己碰 Win32**，所以它的执行判据只能落在
///     "真窗口的真实状态"上 —— 自建一个离屏真窗口，验"置顶 → 再按取消"两个方向（见
///     <see cref="ToggleTopmostOnRealWindow"/>）。
/// </summary>
internal static class ShippedPluginTests
{
    public static int Run(string configDirectory)
    {
        string repo = Path.GetFullPath(Path.Combine(configDirectory, ".."));
        string root = Path.Combine(configDirectory, "plugin-selftest");

        string? pluginsDirectory = ResolvePluginsDirectory(repo, root);
        if (pluginsDirectory is null)
        {
            Console.WriteLine("  [失败] 找不到插件程序集：请先构建随产品发货的六个插件（Kmt.Plugins.Text / OpenApp / " +
                              "KeyMap / Web / Shell / WindowTopmost）");
            Console.WriteLine("         （或运行 powershell -File tools/plugins.ps1 把它们装进引擎的 plugins\\）");
            return 1;
        }

        Console.WriteLine($"  插件目录：{pluginsDirectory}");

        var logs = new List<string>();
        var host = new PluginHost(pluginsDirectory, logs.Add);
        PluginHostResult loaded = host.Load();
        var catalog = new ActionCatalog(pluginsDirectory, loaded.Actions, loaded.Plugins.Select(ToDescriptor).ToList());

        bool ok = true;
        ok &= CatalogShape(catalog);
        ok &= ValidationRules(catalog);
        ok &= LegacyParameterNormalization(catalog);
        ok &= ExecutionUsesHostCapabilities(catalog);
        ok &= HoldMappingSemantics(catalog);
        ok &= ShellPlugin(catalog, root);
        ok &= TopmostActionShape(catalog);
        ok &= ToggleTopmostOnRealWindow();
        ok &= EngineLoadsShippedPlugins(root, pluginsDirectory);
        ok &= EngineSeesHoldDeclarations(root, pluginsDirectory);
        ok &= MigratedLegacyConfigIsNormalizedOnDisk(root, pluginsDirectory);

        host.Dispose();

        Console.WriteLine(ok ? "CATALOG: PASS" : "CATALOG: FAIL");
        return ok ? 0 : 1;
    }

    // ---------------- 用例 ----------------

    private static bool CatalogShape(ActionCatalog catalog)
    {
        bool ok = Check(!catalog.IsEmpty, "插件目录非空（界面因此不该弹「未找到动作插件」）");

        string[] expected = { "text", "open_app", "key_map", "open_url", "powershell", "toggle_topmost" };
        string[] actual = catalog.Actions.Select(action => action.Descriptor.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray();
        ok &= Check(actual.SequenceEqual(expected.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal),
            $"动作集合应为 {string.Join("/", expected)}（实际 {string.Join("/", actual)}）");

        ok &= Check(catalog.Plugins.Count(plugin => plugin.Loaded) == 6,
            $"六个随产品发货的插件都应加载成功（文本 / 打开程序 / 按键映射 / 网址 / 外壳 / 置顶，" +
            $"实际 {catalog.Plugins.Count(plugin => plugin.Loaded)} 个）");
        ok &= Check(catalog.FailedPluginCount == 0, "不应有加载失败的插件");

        // 一个 DLL 一个功能：每个插件只提供 1 个动作（扩展粒度 = 功能粒度）。
        // 插件 id 与动作 id 不强制同名：text / open_app / key_map 同名，web / shell / window_topmost 用功能名。
        foreach (PluginDescriptor plugin in catalog.Plugins.Where(plugin => plugin.Loaded))
        {
            ok &= Check(plugin.ActionIds.Count == 1,
                $"一个 DLL 一个功能：插件 {plugin.ModuleId} 应当只提供 1 个动作（实际 {plugin.ActionIds.Count} 个：" +
                $"{string.Join("、", plugin.ActionIds)}）");
        }

        ActionDescriptor? text = catalog.Find("text");
        ok &= Check(text is { AllowTryRun: true }, "text 允许试运行（输文本是可见即所得的动作）");
        ok &= Check(text?.Fields.Count == 1 && text.Fields[0].Key == "text" &&
                    text.Fields[0].Type == ActionFieldType.MultilineText && text.Fields[0].Required,
            "text 的字段：text / 多行文本 / 必填");

        ActionDescriptor? openApp = catalog.Find("open_app");
        ok &= Check(openApp is { AllowTryRun: false }, "open_app 不允许试运行（试运行会真的启动程序）");
        ok &= Check(openApp?.Fields.Count == 3 && openApp.Fields[0].Key == "launches" &&
                    openApp.Fields[0].Type == ActionFieldType.MultilineText && openApp.Fields[0].Required,
            "open_app 的字段：launches / 多行文本 / 必填（外加 timeoutMs 与 elevate）");
        ok &= Check(openApp?.Fields[0].Hint?.Contains('|') == true, "open_app 要在提示里写清「路径|参数」的写法");

        // 等待上限（0.1.5）：启动慢的程序被 2 秒全局超时误判成"插件失败"、连续 5 次就熔断 ——
        // 所以这个动作必须自己声明预算，且声明值要真的被宿主用上。
        ActionFieldDescriptor? openAppTimeout = openApp?.Fields.FirstOrDefault(field => field.Key == "timeoutMs");
        ok &= Check(openAppTimeout is { Type: ActionFieldType.Integer, Required: false } &&
                    openAppTimeout.Min == 1000 && openAppTimeout.Max == 60000,
            "open_app 的 timeoutMs：整数 / 非必填 / 范围 1000–60000（默认 10000）");
        ok &= Check(openAppTimeout?.DefaultValue?.GetInt32() == 10000,
            $"timeoutMs 的默认值应是 10000（实际 {openAppTimeout?.DefaultValue?.GetInt32()}）");

        // 以管理员身份启动（0.1.5.1）：真机日志里 4 次「操作已被用户取消」都是「需提权的程序 + 非提权引擎」，
        // 所以这个开关必须有、默认关、提示要写清该怎么办。
        ActionFieldDescriptor? openAppElevate = openApp?.Fields.FirstOrDefault(field => field.Key == "elevate");
        ok &= Check(openAppElevate is { Type: ActionFieldType.Boolean, Required: false },
            "open_app 的 elevate：布尔 / 非必填（默认不勾 = 与 0.1.5 行为一致）");
        ok &= Check(openAppElevate?.DefaultValue?.GetBoolean() == false, "elevate 的默认值必须是 false");
        ok &= Check(openAppElevate?.Hint?.Contains("管理员") == true,
            "elevate 的提示要说明它是以管理员身份启动（会弹 UAC）");

        IMacroAction? openAppAction = catalog.FindAction("open_app");
        ok &= Check(openAppAction is IActionTimeoutBudget,
            "open_app 应当声明「动作自带超时」能力（否则慢启动会被记成插件失败）");
        if (openAppAction is IActionTimeoutBudget budget)
        {
            ok &= Check(budget.TimeoutMs(new ActionParameters()) == 10000, "不填 timeoutMs 时预算是 10 秒");
            var tiny = new ActionParameters();
            tiny.Set("timeoutMs", 10);
            ok &= Check(budget.TimeoutMs(tiny) == 1000, "过小的预算被夹到下限 1000");
            var huge = new ActionParameters();
            huge.Set("timeoutMs", 999_999);
            ok &= Check(budget.TimeoutMs(huge) == 60000, "过大的预算被夹到上限 60000");
        }

        ActionDescriptor? keyMap = catalog.Find("key_map");
        ok &= Check(keyMap?.Fields.Count == 2 && keyMap.Fields[0].Key == "target" &&
                    keyMap.Fields[0].Type == ActionFieldType.Hotkey && keyMap.Fields[0].Required,
            "key_map 的字段：target / 热键 / 必填");
        ok &= Check(keyMap?.Fields[1].Key == "hold" && keyMap.Fields[1].Type == ActionFieldType.Boolean &&
                    !keyMap.Fields[1].Required,
            "key_map 的第二个字段：hold / 复选框 / 非必填（默认就是「单击」，老配置不受影响）");
        ok &= Check(keyMap?.Fields[1].Hint?.Contains("Ralt") == true,
            "hold 的提示里要给出改键的例子（使用者就是靠这行字知道该勾它）");

        ActionDescriptor? openUrl = catalog.Find("open_url");
        ok &= Check(openUrl?.Fields.Count == 1 && openUrl.Fields[0].Type == ActionFieldType.Text &&
                    !string.IsNullOrEmpty(openUrl.Fields[0].Pattern),
            "网址插件的字段描述也要完整（它就是仓库里最小的完整插件）");

        return ok;
    }

    private static bool ValidationRules(ActionCatalog catalog)
    {
        bool ok = true;

        var empty = new ActionParameters();
        ok &= Check(!Validate(catalog, "text", empty).Ok, "text：内容为空时必须被拒");
        ok &= Check(!Validate(catalog, "open_app", empty).Ok, "open_app：一个目标都没有时必须被拒");
        ok &= Check(!Validate(catalog, "key_map", empty).Ok, "key_map：映射目标为空时必须被拒");

        var text = new ActionParameters();
        text.Set("text", "你好");
        ok &= Check(Validate(catalog, "text", text).Ok, "text：有内容就通过");

        var launches = new ActionParameters();
        launches.Set("launches", "notepad.exe");
        ok &= Check(Validate(catalog, "open_app", launches).Ok, "open_app：有一行目标就通过");

        var keyMap = new ActionParameters();
        keyMap.Set("target", "ctrl+c");
        ok &= Check(Validate(catalog, "key_map", keyMap).Ok, "key_map：有映射目标就通过");

        // 「按住穿透」只对单个按键成立：组合键该走"单击"，这里必须拦在保存之前
        var holdChord = new ActionParameters();
        holdChord.Set("target", "ctrl+c");
        holdChord.Set("hold", true);
        ActionValidation holdBad = Validate(catalog, "key_map", holdChord);
        ok &= Check(!holdBad.Ok && holdBad.Message is { Length: > 0 },
            "key_map：按住语义 + 组合键目标必须被拒，并说明该改回「单击」");

        var holdSingle = new ActionParameters();
        holdSingle.Set("target", "Rctrl");
        holdSingle.Set("hold", true);
        ok &= Check(Validate(catalog, "key_map", holdSingle).Ok,
            "key_map：按住语义 + 单键目标（裸修饰键）应当通过 —— 这是 Ralt→Rctrl 这类改键的写法");

        var badUrl = new ActionParameters();
        badUrl.Set("url", "ftp://example.com");
        ActionValidation bad = Validate(catalog, "open_url", badUrl);
        ok &= Check(!bad.Ok && bad.Message is { Length: > 0 }, "open_url：协议不对必须被拒，并给出人能看懂的原因");

        return ok;
    }

    private static bool LegacyParameterNormalization(ActionCatalog catalog)
    {
        bool ok = true;

        // 写法 1（v1/v2/v3 的主写法）：launches 是对象数组，字段名 PascalCase
        var legacy = new ActionParameters();
        legacy.SetRaw("launches", JsonSerializer.SerializeToElement(new[]
        {
            new Dictionary<string, string> { ["Path"] = @"C:\tools\a.exe", ["Args"] = "--x" },
            new Dictionary<string, string> { ["Path"] = @"C:\Program Files\b b\b.exe", ["Args"] = "" },
        }));
        legacy.Set("path", @"C:\legacy\ignored.exe");
        legacy.Set("args", "--ignored");

        ActionParameters? merged = Normalize(catalog, "text", legacy);
        ActionParameters? mergedOpen = Normalize(catalog, "open_app", legacy);
        ok &= Check(merged is null, "text 没有旧参数要归并（Normalize 返回 null 即「无需改动」）");
        ok &= Check(mergedOpen is not null, "open_app 应归并旧参数");
        ok &= Check(mergedOpen?.GetString("launches") == "C:\\tools\\a.exe|--x\nC:\\Program Files\\b b\\b.exe",
            $"数组写法应变成「每行一个目标」（实际 {Show(mergedOpen?.GetString("launches"))}）");
        ok &= Check(mergedOpen is { } m1 && !m1.Has("path") && !m1.Has("args"), "归并后不再保留 path/args");

        // 写法 1b（**真实 v2 配置里就是这一种**）：launches 是"字符串里装着 JSON 数组"
        var escaped = new ActionParameters();
        escaped.Set("launches",
            """[{"Path":"D:\\Tools\\a.exe","Args":"--silent"},{"Path":"D:\\Demo\\app.exe","Args":""}]""");
        escaped.Set("path", @"D:\Tools\a.exe");
        escaped.Set("args", "--silent");
        ActionParameters? mergedEscaped = Normalize(catalog, "open_app", escaped);
        ok &= Check(mergedEscaped?.GetString("launches") == "D:\\Tools\\a.exe|--silent\nD:\\Demo\\app.exe",
            $"转义 JSON 文本写法也要归并（实际 {Show(mergedEscaped?.GetString("launches"))}）");

        // 以 [ 开头但并不是 JSON 的普通文本：必须原样留着（那是路径，不是数组）
        var bracketed = new ActionParameters();
        bracketed.Set("launches", "[备份] notepad.exe");
        ok &= Check(Normalize(catalog, "open_app", bracketed) is null, "以 [ 开头但不是 JSON 的文本不得被当成数组");

        // 写法 2：只有 path/args（更老的单条写法）
        var onlyPath = new ActionParameters();
        onlyPath.Set("path", @"C:\legacy\c.exe");
        onlyPath.Set("args", "--y");
        ActionParameters? mergedPath = Normalize(catalog, "open_app", onlyPath);
        ok &= Check(mergedPath?.GetString("launches") == "C:\\legacy\\c.exe|--y",
            $"path+args 应变成一行目标（实际 {Show(mergedPath?.GetString("launches"))}）");

        // 写法 3：已经是新写法 —— 必须幂等，不能每次加载都"改一次"
        var current = new ActionParameters();
        current.Set("launches", "notepad.exe");
        ok &= Check(Normalize(catalog, "open_app", current) is null, "已是新写法时不得再改（幂等）");

        // 写法 4：迁移后残留的 path/args（launches 已有内容）—— 清掉残留，但不动 launches
        var leftovers = new ActionParameters();
        leftovers.Set("launches", "notepad.exe");
        leftovers.Set("path", "other.exe");
        ActionParameters? cleaned = Normalize(catalog, "open_app", leftovers);
        ok &= Check(cleaned is not null && cleaned.GetString("launches") == "notepad.exe" &&
                    !cleaned.Has("path"), "有残留旧字段时应清掉残留，并保留已有内容");

        return ok;
    }

    private static bool ExecutionUsesHostCapabilities(ActionCatalog catalog)
    {
        bool ok = true;

        var context = new RecordingContext();

        var text = new ActionParameters();
        text.Set("text", "你好，世界");
        Execute(catalog, "text", text, context);
        ok &= Check(context.Calls.Contains("type:你好，世界"), "text 通过宿主能力输入文本（插件自己不碰 SendInput）");

        var keyMap = new ActionParameters();
        keyMap.Set("target", "ctrl+shift+f10");
        Execute(catalog, "key_map", keyMap, context);
        ok &= Check(context.Calls.Contains("keys:ctrl+shift+f10"), "key_map 把目标热键交给宿主解析并注入");

        var launches = new ActionParameters();
        launches.Set("launches", "\"C:\\Program Files\\a b.exe\"|--x \"y|z\"\nnotepad.exe\n\n");
        Execute(catalog, "open_app", launches, context);
        ok &= Check(context.Calls.Contains(@"launch:C:\Program Files\a b.exe|--x ""y|z"""),
            "open_app 解析「路径|参数」：路径去引号、参数里的竖线保留");
        ok &= Check(context.Calls.Contains("launch:notepad.exe|"), "open_app：没有参数的那一行也要启动");
        ok &= Check(context.Calls.Count(call => call.StartsWith("launch:", StringComparison.Ordinal)) == 2,
            "空行不得变成一次启动（避免启动一个空路径）");

        var url = new ActionParameters();
        url.Set("url", "https://example.com/a?b=1");
        Execute(catalog, "open_url", url, context);
        ok &= Check(context.Calls.Contains("launch:https://example.com/a?b=1|"), "网址插件用宿主的 Launch 打开网址");

        return ok;
    }

    /// <summary>
    /// **按住穿透**（改键）：勾了 hold 的动作要"按下目标键并等收尾"，而不是"敲一下"。
    ///
    /// 三条判据对应三种会真的伤到用户的方式：
    ///  · 勾了却还在敲一下 → Ralt→Rctrl 这类改键看起来毫无效果（用户报的就是这个）；
    ///  · 真触发时不按下、只在松开时抬起 → 目标键从来没被按下去，同样没效果；
    ///  · **试运行时按下不放** → 留下一个抬不起来的键（只能用再按一次或重启引擎解开）。
    /// </summary>
    private static bool HoldMappingSemantics(ActionCatalog catalog)
    {
        bool ok = true;

        // 单击（默认）：敲一下，语义与 M3a 完全一致
        var tap = new ActionParameters();
        tap.Set("target", "Rctrl");
        var tapContext = new RecordingContext();
        Execute(catalog, "key_map", tap, tapContext);
        ok &= Check(tapContext.Calls.Contains("keys:Rctrl"), "没勾「按住」时仍然是把目标敲一下");
        ok &= Check(!tapContext.Calls.Any(call => call.StartsWith("down:", StringComparison.Ordinal)),
            "没勾「按住」时不该出现「按下不放」");

        // 按住：真触发 → 按下；触发键松开 → 抬起（这两步必须成对）
        var hold = new ActionParameters();
        hold.Set("target", "Rctrl");
        hold.Set("hold", true);
        var holdContext = new RecordingContext();
        Execute(catalog, "key_map", hold, holdContext);
        ok &= Check(holdContext.Calls.Contains("down:Rctrl") && !holdContext.Calls.Contains("keys:Rctrl"),
            "勾了「按住」时应当按下目标键（不是敲一下）");

        IMacroAction? action = catalog.FindAction("key_map");
        ok &= Check(action is ITriggerReleaseAction, "key_map 应当声明「触发键松开」能力（宿主据此登记与收尾）");
        if (action is ITriggerReleaseAction aware)
        {
            ok &= Check(aware.WantsTriggerRelease(hold), "勾了「按住」→ 声明需要收尾回调");
            ok &= Check(!aware.WantsTriggerRelease(tap), "没勾 → 不需要收尾回调（别让宿主白登记）");

            aware.OnTriggerReleasedAsync(holdContext, hold, CancellationToken.None).GetAwaiter().GetResult();
            ok &= Check(holdContext.Calls.Contains("up:Rctrl"), "收尾回调应当把目标键抬起来");
        }

        // 试运行：绝不能留下按住的键
        var tryRunContext = new RecordingContext { IsTryRun = true };
        Execute(catalog, "key_map", hold, tryRunContext);
        ok &= Check(tryRunContext.Calls.Contains("keys:Rctrl") &&
                    !tryRunContext.Calls.Any(call => call.StartsWith("down:", StringComparison.Ordinal)),
            "试运行里的「按住」必须退化成敲一下 —— 试运行没有「触发键松开」这一环，按下不放就是卡键");

        return ok;
    }

    /// <summary>
    /// **窗口置顶动作的形状**（M3b 切片②）。CATALOG 段拿的是**真的构建出来的插件 DLL**，
    /// 所以这里断言的就是界面与引擎真正会看到的那份描述。
    ///
    /// 三条判据都会真的坏在使用者身上：
    ///   · 字段 key 必须是 <c>topmostColor</c> —— 配置迁移写进去的就是这个键名
    ///     （src/Kmt.Core/Config/ConfigMigration.cs 的 case ActionToggleTopmost），改了它老配置里的颜色就再也读不出来；
    ///   · 类型必须是 <see cref="ActionFieldType.Color"/> —— 界面靠它画「取色…」；
    ///   · **不许试运行** —— 试运行按约定不能留下持久副作用，而这个动作按一下就会真的改窗口状态。
    /// </summary>
    private static bool TopmostActionShape(ActionCatalog catalog)
    {
        bool ok = true;

        ActionDescriptor? topmost = catalog.Find("toggle_topmost");
        ok &= Check(topmost is not null, "目录里必须有 toggle_topmost（窗口置顶插件）");
        if (topmost is null) return false;

        ok &= Check(!topmost.AllowTryRun, "toggle_topmost 不允许试运行（按一下就会真的改窗口状态）");
        ok &= Check(topmost.Fields.Count == 1, $"toggle_topmost 只有一个字段（实际 {topmost.Fields.Count} 个）");

        ActionFieldDescriptor? field = topmost.Fields.FirstOrDefault();
        ok &= Check(field?.Key == "topmostColor", $"字段 key 必须是 topmostColor（实际 {field?.Key}）");
        ok &= Check(field?.Type == ActionFieldType.Color, $"字段类型必须是 Color（实际 {field?.Type}）");
        ok &= Check(field is { Required: false }, "颜色不是必填（不给就用默认色）");

        string? defaultValue = field?.DefaultValue is { ValueKind: JsonValueKind.String } raw ? raw.GetString() : null;
        ok &= Check(defaultValue == "#00ff66", $"默认色必须是 #00ff66（实际 {defaultValue ?? "(没有默认值)"}）");
        ok &= Check(defaultValue is not null && TopmostColor.TryParse(defaultValue, out Color parsed) &&
                    parsed == Color.FromArgb(255, 0, 255, 102),
            "默认值必须是插件自己认得的颜色（不是只写给界面看的字符串）");
        ok &= Check(TopmostColor.Resolve("写坏的颜色") == Color.FromArgb(255, 0, 255, 102),
            "颜色写坏时退回默认色（颜色打错不该让「置顶」这个主功能失败）");

        ok &= Check(catalog.PluginIdOf("toggle_topmost") == "window_topmost",
            "动作要归属到 window_topmost 插件（熔断与失败计数按插件算）");
        ok &= Check(Validate(catalog, "toggle_topmost", new ActionParameters()).Ok,
            "没有任何参数也要通过校验（颜色不是必填）");
        ok &= Check(Normalize(catalog, "toggle_topmost", new ActionParameters()) is null,
            "Normalize 必须返回 null（v1→v4 迁移已把 topmostColor 写进同一个键，没有历史字段要归并）");

        // 边界：插件只许引用契约，不许引用宿主的任何程序集（这一条就是"宿主与契约不认识这个动作"）
        string[] hostAssemblies = { "Kmt.Core", "Kmt.Infrastructure", "Kmt.Engine", "Kmt.App" };
        string[] references = catalog.FindAction("toggle_topmost")!.GetType().Assembly
            .GetReferencedAssemblies().Select(name => name.Name ?? "").ToArray();
        ok &= Check(references.Contains("Kmt.Contracts"), "窗口置顶插件应当只通过契约与宿主打交道");
        ok &= Check(!references.Any(name => hostAssemblies.Contains(name)),
            $"窗口置顶插件不得引用宿主程序集（实际引用：{string.Join("、", references)}）");

        return ok;
    }

    /// <summary>
    /// **真的按两次**：自建一个离屏真窗口 → 用插件内部的"前台窗口"缝隙把它当成前台窗口 →
    /// 第一次执行必须让窗口带上 <c>WS_EX_TOPMOST</c>，第二次必须去掉它。
    ///
    /// 为什么不用真的前台窗口：那取决于这台机器上此刻开着什么窗口（测试会随机变红，
    /// 而随机变红的自测比没有自测更糟）。缝隙是插件内部的 internal 静态钩子
    /// （<see cref="ForegroundWindowProbe"/>），**不是配置参数**，使用者碰不到它。
    ///
    /// 置顶状态用**自测自己的 GetWindowLong** 读回来，而不是问插件"你觉得置顶了吗" ——
    /// 否则插件判断错了，测试也跟着一起错。
    ///
    /// 顺带覆盖边框（"彩色边框"这条需求唯一的自动化判据）与两条失败路径。
    /// </summary>
    private static bool ToggleTopmostOnRealWindow()
    {
        bool ok = true;

        IMacroAction? action = new WindowTopmostModule().CreateActions()
            .FirstOrDefault(candidate => candidate.Describe().Id == "toggle_topmost");
        ok &= Check(action is not null, "插件应当提供 toggle_topmost 动作");
        if (action is null) return false;

        // 离屏、不抢焦点的小窗口：它是个**真的窗口**（有句柄、有 Z 序），但不会出现在使用者眼前。
        //
        // 为什么要给它一个**明确显示着的 owner**：WinForms 在 ShowInTaskbar=false 时会偷偷拿一个
        // 隐藏的"停车窗口"当 owner，而那种窗体上 SetWindowPos(HWND_TOPMOST) 会被无声地无视
        // （实测：返回 TRUE，GWL_EXSTYLE 里就是没有 WS_EX_TOPMOST；换成真的 owner 之后每次都成功）。
        // 自测要断言的是"真窗口的真实状态"，不能建在那种假体上。
        var owner = new ProbeForm();
        var target = new ProbeForm { Owner = owner };
        try
        {
            owner.Show();
            target.Show();
            Application.DoEvents();

            nint handle = target.Handle;
            ok &= Check(handle != nint.Zero && !IsTopmost(handle),
                "自建窗口一开始不该是置顶的（否则这个用例什么也证明不了）");

            ForegroundWindowProbe.SetOverride(() => handle);

            int createdBefore = TopmostHighlight.CreatedCount;
            int closedBefore = TopmostHighlight.ClosedCount;

            // 方向一：置顶 —— 颜色刻意用非默认值，验证 topmostColor 真的传到了绘制那一步
            List<string> logs = RunTopmost(action, "#ff00ff");
            ok &= Check(IsTopmost(handle), "第一次执行后窗口应当真的带上了 WS_EX_TOPMOST");
            ok &= Check(WaitUntil(() => TopmostHighlight.CreatedCount > createdBefore, TimeSpan.FromSeconds(3)),
                "置顶时要画上高亮边框（由插件自己的 UI 线程创建）");
            ok &= Check(WaitUntil(() => TopmostHighlight.LastColorArgb == Color.FromArgb(255, 255, 0, 255).ToArgb(),
                    TimeSpan.FromSeconds(3)),
                $"边框颜色必须来自 topmostColor 字段（实际 ARGB {TopmostHighlight.LastColorArgb}）");
            ok &= Check(logs.Count == 1 && logs[0].Contains("已置顶", StringComparison.Ordinal),
                $"正常置顶只该记一行日志（实际 {logs.Count} 行：{string.Join(" / ", logs)}）");
            ok &= CheckBorderWindow(handle);

            // 方向二：再按一次 = 取消。判据是**窗口真实状态**，插件不靠"记得上次做过什么"
            logs = RunTopmost(action, "#ff00ff");
            ok &= Check(!IsTopmost(handle), "第二次执行应当取消置顶（读回来的 WS_EX_TOPMOST 必须已经清掉）");
            ok &= Check(WaitUntil(() => TopmostHighlight.ClosedCount > closedBefore, TimeSpan.FromSeconds(3)),
                "取消置顶时边框必须关掉（屏幕上不许留下多余的窗口）");
            ok &= Check(logs.Count == 1 && logs[0].Contains("已取消置顶", StringComparison.Ordinal),
                $"正常取消只该记一行日志（实际 {logs.Count} 行：{string.Join(" / ", logs)}）");
            ok &= Check(TopmostHighlight.LiveCount == 0, "两次之后不该还留着边框窗口");

            // 失败路径一：句柄无效（提权窗口被系统拒绝时走的就是这条路 —— SetWindowPos 失败）：
            // **只记一行日志**，不抛异常、不画边框、不重试。
            int createdBeforeFailure = TopmostHighlight.CreatedCount;
            ForegroundWindowProbe.SetOverride(() => (nint)0x0000BEEF);
            logs = RunTopmost(action, "#00ff66");
            ok &= Check(logs.Count == 1 && logs[0].Contains("失败", StringComparison.Ordinal),
                $"改不动窗口时只记一行日志（实际 {logs.Count} 行：{string.Join(" / ", logs)}）");
            ok &= Check(logs.Count == 1 && !logs[0].Contains('\n'), "那一行日志里不能有换行（一行就是一条事件）");
            ok &= Check(TopmostHighlight.CreatedCount == createdBeforeFailure, "置顶失败时不该画边框");

            // 失败路径二：取不到前台窗口（桌面上什么都没开）
            ForegroundWindowProbe.SetOverride(() => nint.Zero);
            logs = RunTopmost(action, "#00ff66");
            ok &= Check(logs.Count == 1 && logs[0].Contains("没有前台窗口", StringComparison.Ordinal),
                $"取不到前台窗口时也只记一行日志（实际 {logs.Count} 行：{string.Join(" / ", logs)}）");
        }
        catch (Exception ex)
        {
            Console.WriteLine("  [失败] 窗口置顶的真窗口用例异常：" + ex.GetType().Name + " " + ex.Message);
            ok = false;
        }
        finally
        {
            ForegroundWindowProbe.SetOverride(null);   // 缝隙一定要拆掉，免得污染后面的用例
            try
            {
                target.Close();
                target.Dispose();
                owner.Close();
                owner.Dispose();
            }
            catch
            {
                // 关不掉也不该让自测红在"清理"上
            }
        }

        return ok;
    }

    /// <summary>
    /// 边框窗口本身：置顶、可见、不抢焦点、鼠标点得穿，并且**围着目标窗口的可见边界**
    /// （DWM 扩展边界）画在**外面**一圈。
    ///
    /// 为什么值得单独断言：直接用 GetWindowRect 会带上不可见的缩放边框与投影，画出来的边框会偏出去
    /// 一圈（v1 就是这个毛病）；而不抢焦点/点得穿这两条，是"绝不打扰使用者"这个承诺的机械判据
    /// （比"看看有没有抢焦点"稳：不依赖桌面上此刻发生什么）。
    /// </summary>
    private static bool CheckBorderWindow(nint targetHandle)
    {
        // 边框是在插件 UI 线程上建的，而这里是另一个线程：先等"画好了"（计数涨）再读句柄。
        // 计数是 Interlocked 加的，句柄在加计数**之前**写 —— 看到计数就一定能看到句柄。
        nint borderHandle = TopmostHighlight.LastBorderWindow;
        bool ok = Check(borderHandle != nint.Zero, "边框窗口应当真的建出来了（能读到它的句柄）");
        if (borderHandle == nint.Zero) return false;

        ok &= Check(IsTopmost(borderHandle), "边框自己必须是置顶窗口，否则它会被目标窗口盖住（画了等于没画）");
        ok &= Check(IsWindowVisible(borderHandle), "边框窗口必须是可见的");

        const int exNoActivate = 0x08000000;
        const int exTransparent = 0x00000020;
        int borderStyle = GetWindowLongW(borderHandle, GwlExStyle);
        ok &= Check((borderStyle & exNoActivate) != 0, "边框必须带 WS_EX_NOACTIVATE（显示时不抢焦点）");
        ok &= Check((borderStyle & exTransparent) != 0, "边框必须带 WS_EX_TRANSPARENT（鼠标点得穿，不挡住窗口）");

        // **度量口径必须和插件摆放边框时用的是同一个坐标空间**，否则量出来的差是"物理像素 vs 虚化坐标"
        // 的差，而不是真实偏差 —— 这条自己踩过：200% 缩放的机器上，DWM 报的是物理像素，
        // 而 DPI 不感知的进程里 GetWindowRect 只有它的一半（实测差正好是一半）。
        // 插件内部按"进程是否 per-monitor 感知"选空间，这里照它的选择来量。
        bool physical = WindowNativeApi.UsesPhysicalPixels;

        ok &= Check(GetWindowRectIn(targetHandle, out Rect target), "目标窗口应当能取到它的位置");
        ok &= Check(GetWindowRectIn(borderHandle, out Rect border), "边框窗口应当能取到它的位置");
        if (!ok) return false;

        const int thickness = HighlightBorderForm.BorderThickness;
        ok &= Check(border.Left == target.Left - thickness && border.Top == target.Top - thickness &&
                    border.Right == target.Right + thickness && border.Bottom == target.Bottom + thickness,
            $"边框应当正好围在窗口外 {thickness}px（目标 {Show(target)} / 边框 {Show(border)}）");

        // per-monitor 感知的进程里（＝引擎真实运行的形态）坐标就是物理像素，这时再要求它贴住
        // **可见边界**（DWM 扩展边界，不含不可见的缩放边框与投影）—— 自适应测跑在 SystemAware 下，
        // 这一条留给真机验收。
        if (physical && TryGetDwmBounds(targetHandle, out Rect visible))
        {
            ok &= Check(border.Left == visible.Left - thickness && border.Top == visible.Top - thickness &&
                        border.Right == visible.Right + thickness && border.Bottom == visible.Bottom + thickness,
                $"per-monitor 感知下应当贴住可见边界外 {thickness}px（可见 {Show(visible)} / 边框 {Show(border)}）");
        }

        // 跟随之二：**目标窗口缩放后，边框要跟着变**（使用者实测反馈过"不随缩放"）。
        // 只挪位置是不够的：位置与大小每一拍都要重设 —— 这条断言专钉这件事。
        ok &= Check(FollowsResize(targetHandle, borderHandle), "目标窗口缩放后边框应当跟着变（位置和大小都要跟）");
        return ok;
    }

    /// <summary>
    /// 把目标窗口放大一圈，等两拍（跟随定时器 100ms 一次），再看边框是否跟上了。
    /// 用"改目标大小 → 等 → 量边框"这条链，而不是去读插件的内部状态：量的就是屏幕上那圈东西。
    /// </summary>
    private static bool FollowsResize(nint targetHandle, nint borderHandle)
    {
        if (!GetWindowRectIn(targetHandle, out Rect before)) return false;

        int newWidth = (before.Right - before.Left) + 120;
        int newHeight = (before.Bottom - before.Top) + 80;
        if (!MoveWindow(targetHandle, before.Left, before.Top, newWidth, newHeight, repaint: true)) return false;

        Thread.Sleep(TopmostHighlight.FollowIntervalMs * 2 + 80);

        if (!GetWindowRectIn(targetHandle, out Rect after) || !GetWindowRectIn(borderHandle, out Rect border))
        {
            return false;
        }

        const int thickness = HighlightBorderForm.BorderThickness;
        bool tracked = border.Right - border.Left == (after.Right - after.Left) + thickness * 2 &&
                       border.Bottom - border.Top == (after.Bottom - after.Top) + thickness * 2 &&
                       border.Left == after.Left - thickness && border.Top == after.Top - thickness;

        if (!tracked)
        {
            Console.WriteLine($"        目标 {Show(after)}（原 {Show(before)}）/ 边框 {Show(border)}");
        }

        return tracked;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveWindow(nint hWnd, int x, int y, int width, int height, bool repaint);

    private static string Show(Rect rect) => $"({rect.Left},{rect.Top})-({rect.Right},{rect.Bottom})";

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private static bool TryGetDwmBounds(nint window, out Rect bounds) =>
        DwmGetWindowAttribute(window, 9, out bounds, Marshal.SizeOf<Rect>()) == 0;

    private static bool GetWindowRectIn(nint window, out Rect bounds) => GetWindowRect(window, out bounds);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out Rect value, int size);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out Rect rect);

    /// <summary>跑一次动作并把日志取回来。字段名写死成 topmostColor —— 它就是配置里的键名。</summary>
    private static List<string> RunTopmost(IMacroAction action, string colorHex)
    {
        var parameters = new ActionParameters();
        if (colorHex.Length > 0) parameters.Set("topmostColor", colorHex);

        var context = new RecordingContext();
        action.ExecuteAsync(context, parameters, CancellationToken.None).GetAwaiter().GetResult();
        return context.Logs;
    }

    /// <summary>
    /// 自测用的"真窗口"：离屏、不抢焦点、不在任务栏留按钮。
    /// 它只需要"是个真的窗口"（有句柄、能被 GetWindowLong/SetWindowPos 查改），用完立刻关掉。
    /// </summary>
    private sealed class ProbeForm : Form
    {
        internal ProbeForm()
        {
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-4000, -4000);   // 离屏：与布局检查用的是同一个做法
            Size = new Size(240, 120);
            TopMost = false;
        }

        /// <summary>显示时不激活：自测不该把焦点从使用者手上抢走。</summary>
        protected override bool ShowWithoutActivation => true;
    }

    /// <summary>
    /// 自测**自己**读窗口的置顶位（不复用插件里的那个封装）：判据要独立，
    /// 否则插件读错了，测试会跟着一起错。
    /// </summary>
    private static bool IsTopmost(nint window) => (GetWindowLongW(window, GwlExStyle) & WsExTopmost) != 0;

    private const int GwlExStyle = -20;
    private const int WsExTopmost = 0x00000008;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLongW(nint hWnd, int nIndex);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    /// <summary>
    /// 引擎用**默认加载路径**跑一遍：真插件目录 + 真配置目录，只看状态里的目录计数。
    /// 这是"插件装进 plugins\ 之后引擎确实认它"的最短证据链（端到端另有 ipc 用例）。
    /// </summary>
    /// <summary>
    /// **引擎侧的读**：配置加载时引擎必须问过插件"这条宏的动作要不要触发键松开回调"，
    /// 并把结论记下来（按住的登记与收尾都建立在它上面）。
    ///
    /// 为什么单列一条：按住/收尾的自动化只能测到插件与执行器，而"引擎到底认没认这个声明"
    /// 恰恰是链条最容易断的一环（它会安静地不生效：宏照常触发，只是永远不按下目标键）。
    /// 判据落在引擎日志的 <c>HOLD_ACTIONS</c> 上。
    /// </summary>
    private static bool EngineSeesHoldDeclarations(string root, string pluginsDirectory)
    {
        string configDir = Path.Combine(root, "hold-config");
        try
        {
            if (Directory.Exists(configDir)) Directory.Delete(configDir, recursive: true);
            Directory.CreateDirectory(configDir);

            var holdParameters = new ActionParameters();
            holdParameters.Set("target", "Rctrl");
            holdParameters.Set("hold", true);

            var tapParameters = new ActionParameters();
            tapParameters.Set("target", "vk35");
            tapParameters.Set("hold", false);

            var preset = new Kmt.Core.Config.PresetEntry { Id = "preset-default", Name = "默认配置" };
            var app = new Kmt.Core.Config.AppSetEntry { Id = "appset-default", Name = "default", IsDefault = true };
            app.Macros.Add(HoldMacro("m005", "reset", "Ralt", holdParameters));
            app.Macros.Add(HoldMacro("m006", "未命名宏", "vk12", tapParameters));
            preset.Apps.Add(app);

            var document = new Kmt.Core.Config.PresetDocument();
            document.Presets.Add(preset);
            document.Settings.ActivePresetId = "preset-default";

            new Kmt.Infrastructure.Config.ConfigStore(configDir).Save(document);

            var options = Kmt.Engine.EngineOptions.Parse(new[]
            {
                "--no-tray", "--no-hook", "--no-ipc",
                "--profile", "plugin-selftest",
                "--config-dir", configDir,
                "--plugins-dir", pluginsDirectory,
                "--status-interval", "60",
                "--heartbeat", "0",
            });

            if (options.Error is not null) return Check(false, "引擎参数构造失败：" + options.Error);

            using (var engine = new Kmt.Engine.EngineHost(options))
            {
                if (!engine.Start()) return Check(false, "引擎未启动");
            }

            bool ok = Check(LogContains(configDir, "HOLD_ACTIONS"),
                "引擎应当在加载配置时算出「哪些动作要收尾回调」（日志 HOLD_ACTIONS）");
            ok &= Check(LogContains(configDir, "1 条宏的动作声明了"),
                "两条宏里只有勾了「按住」的那一条要收尾回调（实际条数见日志）");
            return ok;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  [失败] 引擎识别按住声明的检查异常：" + ex.Message);
            return false;
        }
    }

    private static Kmt.Core.Config.MacroEntry HoldMacro(string id, string name, string hotkey,
        ActionParameters parameters) => new()
    {
        Id = id,
        Name = name,
        Trigger = new Kmt.Core.Config.TriggerEntry { Mode = "all", Hotkey = hotkey, BlockOriginal = true },
        Action = new Kmt.Core.Config.ActionEntry { Id = "key_map", Parameters = parameters },
    };

    private static bool EngineLoadsShippedPlugins(string root, string pluginsDirectory)
    {
        try
        {
            string configDir = Path.Combine(root, "catalog-engine-config");
            if (Directory.Exists(configDir)) Directory.Delete(configDir, recursive: true);
            Directory.CreateDirectory(configDir);

            var options = Kmt.Engine.EngineOptions.Parse(new[]
            {
                "--no-tray", "--no-hook", "--no-ipc",
                "--profile", "plugin-selftest",
                "--config-dir", configDir,
                "--plugins-dir", pluginsDirectory,
                "--status-interval", "60",
                "--heartbeat", "0",
            });

            if (options.Error is not null) return Check(false, "引擎参数构造失败：" + options.Error);

            using var engine = new Kmt.Engine.EngineHost(options);
            if (!engine.Start()) return Check(false, "引擎未启动");

            var state = engine.BuildState() as Kmt.Contracts.StateMessage;

            // 7 个动作 = 引擎原生 1 个（toggle_all，M3b：不发 DLL 也进目录）+ 六个插件各 1 个。
            // 插件计数只数 DLL（6 个）—— 原生动作没有程序集。
            bool ok = Check(state is { ActionCount: 7, PluginCount: 6, PluginFailureCount: 0 },
                $"引擎状态里的目录计数应为 7 个动作（含引擎原生 toggle_all）/ 6 个插件 / 0 个失败" +
                $"（实际 {state?.ActionCount}/{state?.PluginCount}/{state?.PluginFailureCount}）");
            ok &= Check(state?.PluginsDirectory == pluginsDirectory, "状态里要带插件目录（界面据此提供「打开插件目录」）");

            // 状态**文件**里也要有这几个数：挂机判读只看文件（report / soak），看不到 IPC 的 State。
            // 没有它们，"触发 N 次"就没法判断那些触发到底有没有插件可执行。
            string statusFile = Path.Combine(configDir, "status.plugin-selftest.json");
            ok &= Check(File.Exists(statusFile), "引擎应写出状态文件");
            if (File.Exists(statusFile))
            {
                using JsonDocument status = JsonDocument.Parse(File.ReadAllText(statusFile));
                JsonElement statusRoot = status.RootElement;
                ok &= Check(ReadInt(statusRoot, "actionCount") == 7,
                    $"状态文件要带动作个数（含引擎原生 toggle_all，实际 {ReadInt(statusRoot, "actionCount")}）");
                ok &= Check(ReadInt(statusRoot, "pluginCount") == 6,
                    $"状态文件要带插件个数（实际 {ReadInt(statusRoot, "pluginCount")}）");
                ok &= Check(ReadInt(statusRoot, "pluginFailureCount") == 0, "状态文件要带插件失败数");
                ok &= Check(ReadString(statusRoot, "pluginsDirectory") == pluginsDirectory, "状态文件要带插件目录");

                // 内存/GC 指标（0.1.5）：这是判读"内存慢慢涨"的唯一依据 —— 缺了就等于把尺子丢了。
                // 判据：九个键都必须存在，且工作集 / GC 堆 / Gen0 次数要真的是正数（防"键在但没读到值"）。
                foreach (string key in new[]
                         {
                             "workingSetBytes", "privateBytes", "gcHeapCommittedBytes", "gcHeapLiveBytes",
                             "lohBytes", "gen0Collections", "gen1Collections", "gen2Collections", "threadCount",
                         })
                {
                    ok &= Check(statusRoot.TryGetProperty(key, out _), $"状态文件要带内存/GC 指标：{key}");
                }

                ok &= Check(statusRoot.TryGetProperty("hookPlannedReinstalls", out _),
                    "状态文件要带『计划内重装』计数（0.1.5：它不再计入 hookReinstalls，判读口径靠它区分）");
                ok &= Check(statusRoot.TryGetProperty("logQueueBytes", out _) &&
                            statusRoot.TryGetProperty("logDroppedMessages", out _),
                    "状态文件要带日志队列占用与丢弃数（0.1.5：队列有 4 MB 预算的硬上限）");
                ok &= Check(ReadInt(statusRoot, "workingSetBytes") > 0,
                    $"工作集应大于 0（实际 {ReadInt(statusRoot, "workingSetBytes")}）");
                ok &= Check(ReadInt(statusRoot, "privateBytes") > 0,
                    $"私有提交应大于 0（实际 {ReadInt(statusRoot, "privateBytes")}）");
                ok &= Check(ReadInt(statusRoot, "gcHeapLiveBytes") > 0,
                    $"GC 活动堆应大于 0（实际 {ReadInt(statusRoot, "gcHeapLiveBytes")}）");
                ok &= Check(ReadInt(statusRoot, "threadCount") > 0,
                    $"线程数应大于 0（实际 {ReadInt(statusRoot, "threadCount")}）");

                // 注意：『GC 堆已提交』与各代回收次数**不要求大于 0** —— 状态文件在引擎启动后
                // 约 0.1 秒就会写第一份，那时 GC 还没报告已提交量、也还没发生过任何一次回收。
                // 它们是否真的会填上，由真机采样（改前/改后对比）与 --report 验证，而不是在这里
                // 拿"启动瞬间的环境"当规律。
            }

            return ok;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  [失败] 引擎加载真插件时异常：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// **首次启动就把老配置既迁移又归并**（回归测试，两条真实缺陷都在这条链上）：
    ///
    ///   · 顺序：插件目录必须早于配置加载。反了的话，v2/v3 → v4 那次落盘时目录还是空的，
    ///     归并没有发生，于是用户配置"迁移了但没有归一化"，老字段被原样写进新文件；
    ///   · 形状：v2 配置里 open_app 的 launches 是转义 JSON **文本**（不是数组），
    ///     只按数组处理会把那段 JSON 当成一行路径塞回去，宏从此启动不起来。
    ///
    /// 判据落在**两处**：磁盘上的预设文件（"每行一个目标"、path/args 消失）**以及**引擎编译后
    /// 那份定义 —— 参数在编译时被克隆，所以"文件对了"并不等于"执行器对了"（第三条链路）。
    private static bool MigratedLegacyConfigIsNormalizedOnDisk(string root, string pluginsDirectory)
    {
        string configDir = Path.Combine(root, "legacy-config");
        try
        {
            if (Directory.Exists(configDir)) Directory.Delete(configDir, recursive: true);
            Directory.CreateDirectory(configDir);

            // v3 文档（形状与用户真实配置一致）：open_app 用旧的转义 JSON 文本 + path/args
            const string v3 = """
            {
              "version": 3,
              "generator": "kmt-app/0.1.0",
              "presets": [
                {
                  "id": "preset-default",
                  "name": "默认配置",
                  "apps": [
                    {
                      "id": "appset-default",
                      "name": "default",
                      "match": [],
                      "isDefault": true,
                      "macros": [
                        {
                          "id": "m001",
                          "name": "demo",
                          "enabled": true,
                          "trigger": { "mode": "sequence", "hotkey": "win+lshift+copilot+s+t", "partialMatch": false },
                          "action": {
                            "id": "open_app",
                            "parameters": {
                              "launches": "[{\"Path\":\"D:\\\\Tools\\\\a.exe\",\"Args\":\"--silent\"},{\"Path\":\"D:\\\\Demo\\\\app.exe\",\"Args\":\"\"}]",
                              "path": "D:\\Tools\\a.exe",
                              "args": "--silent"
                            }
                          }
                        },
                        {
                          "id": "m002",
                          "name": "mc",
                          "enabled": true,
                          "trigger": { "mode": "all", "hotkey": "ctrl+alt+m" },
                          "action": { "id": "text", "parameters": { "text": "/login test" } }
                        }
                      ]
                    }
                  ]
                }
              ],
              "settings": { "activePresetId": "preset-default" }
            }
            """;

            File.WriteAllText(Path.Combine(configDir, "engine.json"), v3, new System.Text.UTF8Encoding(false));

            var options = Kmt.Engine.EngineOptions.Parse(new[]
            {
                "--no-tray", "--no-hook", "--no-ipc",
                "--profile", "plugin-selftest",
                "--config-dir", configDir,
                "--plugins-dir", pluginsDirectory,
                "--status-interval", "60",
                "--heartbeat", "0",
            });

            if (options.Error is not null) return Check(false, "引擎参数构造失败：" + options.Error);

            Kmt.Core.Model.MacroDefinition? compiled = null;
            using (var engine = new Kmt.Engine.EngineHost(options))
            {
                if (!engine.Start()) return Check(false, "引擎未启动");

                // 引擎"编译后"的宏 = 执行器手里那份定义（触发引擎与执行器都读它）。
                compiled = CompiledMacro(engine, "m001");
            }

            string presetPath = Path.Combine(configDir, "presets", "preset-default.json");
            bool ok = Check(File.Exists(presetPath), "v3 配置应被迁移成「索引 + 预设文件」");
            if (!File.Exists(presetPath)) return false;

            string index = File.ReadAllText(Path.Combine(configDir, "engine.json"));
            ok &= Check(index.Contains("\"file\"", StringComparison.Ordinal), "engine.json 应变成索引（presets[].file）");
            ok &= Check(!index.Contains("\"macros\"", StringComparison.Ordinal), "宏不应再留在 engine.json 里");

            using JsonDocument preset = JsonDocument.Parse(File.ReadAllText(presetPath));
            JsonElement parameters = preset.RootElement
                .GetProperty("apps")[0].GetProperty("macros")[0].GetProperty("action").GetProperty("parameters");

            string actualLaunches =
                parameters.TryGetProperty("launches", out JsonElement launches) && launches.ValueKind == JsonValueKind.String
                    ? launches.GetString() ?? ""
                    : "";

            ok &= Check(actualLaunches == "D:\\Tools\\a.exe|--silent\nD:\\Demo\\app.exe",
                $"迁移后的 launches 应是「每行一个目标」的文本（实际 {Show(actualLaunches)}）");
            ok &= Check(!parameters.TryGetProperty("path", out _) && !parameters.TryGetProperty("args", out _),
                "归并后 path/args 不应再落盘");

            JsonElement textParameters = preset.RootElement
                .GetProperty("apps")[0].GetProperty("macros")[1].GetProperty("action").GetProperty("parameters");
            ok &= Check(textParameters.GetProperty("text").GetString() == "/login test",
                "别的动作的参数不得被顺手改动");

            ok &= Check(LogContains(configDir, "PARAMS_NORMALIZED"), "日志里应留下「归并了多少条宏」的记录");

            // 判据三：**执行器手里那份参数**。宏是"编译"进触发引擎的，参数在编译那一刻被克隆
            // （ConfigMigration.ToDefinition 用的是 Clone），所以归并必须发生在编译**之前**。
            // 顺序反了的症状极具迷惑性：磁盘文件正确、界面显示正确、日志也写着"已归并"，
            // 但触发之后动作仍然用老参数执行 —— open_app 会把整段旧 JSON 当成一个文件路径去启动，
            // 报「系统找不到指定的文件」，看起来就像"按键有反应、但没有真实动作"。
            ok &= Check(compiled is not null, "能取到引擎编译后的 m001（执行器手里那份定义）");
            string compiledLaunches = compiled?.Parameters.GetString("launches") ?? "";
            ok &= Check(compiledLaunches == "D:\\Tools\\a.exe|--silent\nD:\\Demo\\app.exe",
                $"执行器手里的 launches 也必须是归并后的「每行一个目标」（实际 {Show(compiledLaunches)}）");
            ok &= Check(compiled is null || !compiled.Parameters.Has("path"),
                "执行器手里的参数不该再带 path（带了说明归并没走到编译后的那份）");
            return ok;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  [失败] 迁移 + 归并的端到端检查异常：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 取引擎**编译后**的宏定义 —— 也就是执行器真正会用的那份参数。
    ///
    /// 为什么自测要摸私有字段：同一份参数在系统里有三份投影 —— 磁盘上的文件、IPC/界面看到的文档、
    /// 执行器手里的克隆。"触发了但动作没生效"恰好只发生在第三份上，而它是唯一没有公开出口的一份。
    /// 宁可在这里反射一次，也不要让这条链再断一次（第一条断链就是这个用例建起来的起因）。
    /// </summary>
    private static Kmt.Core.Model.MacroDefinition? CompiledMacro(object engine, string macroId)
    {
        var field = engine.GetType().GetField("_macroTable", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (field?.GetValue(engine) is not System.Collections.IEnumerable macros)
        {
            Console.WriteLine("  [失败] 取不到引擎编译后的宏表（_macroTable 改名了？自测需要同步更新）");
            return null;
        }

        return macros.OfType<Kmt.Core.Model.MacroDefinition>().FirstOrDefault(macro => macro.Id == macroId);
    }

    // ---------------- 工具 ----------------

    /// <summary>
    /// `powershell` 插件（M3b 第三片）：动作形状、真的跑一次、以及「动作自带超时」的两条口径。
    ///
    /// 这里会**真的启动 powershell.exe**（跑自测的机器上本来就有），但脚本只用
    /// `Write-Output` / `exit` / `Start-Sleep`，不碰任何用户数据；日志写在临时目录里。
    /// 形状与执行都要自动验：这条链（描述符 → 参数 → 宿主超时预算 → 日志落点）全靠人眼看就会漏。
    /// </summary>
    private static bool ShellPlugin(ActionCatalog catalog, string root)
    {
        IMacroAction? action = catalog.FindAction("powershell");
        bool ok = Check(action is not null, "目录里应有 powershell 动作（来自 Kmt.Plugins.Shell）");
        if (action is null) return false;

        ActionDescriptor descriptor = action.Describe();
        ok &= Check(descriptor.Id == "powershell" && !descriptor.AllowTryRun,
            "powershell 会真的执行任意脚本，绝不能允许「试运行」");

        ActionFieldDescriptor? scriptField = descriptor.Fields.FirstOrDefault(f => f.Key == "script");
        ok &= Check(scriptField is { Type: ActionFieldType.MultilineText, Required: true },
            "script 字段必须是多行且必填（键必须叫 script —— v1→v4 迁移已经把脚本正文落成它）");

        ActionFieldDescriptor? timeoutField = descriptor.Fields.FirstOrDefault(f => f.Key == "timeoutMs");
        ok &= Check(timeoutField is { Type: ActionFieldType.Integer },
            "timeoutMs 字段：整数（插件用它声明本次执行的超时预算）");
        ok &= Check(timeoutField is { Min: 1000, Max: 600000 },
            $"timeoutMs 必须有范围限制（实际 {timeoutField?.Min}–{timeoutField?.Max}）");

        // 0.1.5.2：提权引擎下脚本默认降权，要管理员必须显式勾 —— 字段是布尔且默认 false
        ActionFieldDescriptor? elevateField = descriptor.Fields.FirstOrDefault(f => f.Key == "elevate");
        ok &= Check(elevateField is { Type: ActionFieldType.Boolean }, "powershell 要有「以管理员身份执行」字段");
        ok &= Check(elevateField?.DefaultValue?.ToString()?.Contains("false", StringComparison.OrdinalIgnoreCase) == true,
            $"elevate 必须默认 false（宁可普通，不可悄悄提权），实际 {elevateField?.DefaultValue}");
        ok &= Check(!new ActionParameters().GetBool("elevate"),
            "参数里没有 elevate 时读出来必须是 false（老配置升级上来也不会突然要求管理员）");

        var empty = new ActionParameters();
        empty.Set("script", "");
        ok &= Check(!Validate(catalog, "powershell", empty).Ok, "脚本为空必须校验不通过");

        var valid = new ActionParameters();
        valid.Set("script", "Write-Output 'hi'");
        ok &= Check(Validate(catalog, "powershell", valid).Ok, "有脚本内容就通过");
        ok &= Check(Normalize(catalog, "powershell", valid) is null, "没有历史字段要归并（迁移已经做过）");

        // 「声明预算」本身：默认 30 秒、越界被夹住
        var provider = (IActionTimeoutBudget)action;
        ok &= Check(provider.TimeoutMs(new ActionParameters()) == 30_000, "不填 timeoutMs 时预算是默认 30 秒");
        var tiny = new ActionParameters(); tiny.Set("timeoutMs", 10);
        ok &= Check(provider.TimeoutMs(tiny) == 1000, $"过小的预算被夹到下限（实际 {provider.TimeoutMs(tiny)}）");

        ok &= ShellPluginRunsAndWritesLog(catalog, root);
        ok &= ShellPluginDeclaredBudget(catalog, root);
        ok &= ShellPluginPassesElevateThrough(catalog, root);

        return ok;
    }

    /// <summary>
    /// 0.1.5.2：elevate 要**原样**传给宿主的子进程请求（真正的权限由宿主决定），
    /// 而执行记录里必须写明"这次是什么权限" —— 那是排查"为什么行为和以前不一样"的第一条线索。
    /// 这一段用替身，不真的起进程（所以也不会弹 UAC）。
    /// </summary>
    private static bool ShellPluginPassesElevateThrough(ActionCatalog catalog, string root)
    {
        string dataDir = FreshDirectory(root, "shell-elevate");
        var context = new RecordingContext { DataDirectory = dataDir, FakeChildProcesses = true };

        var plain = new ActionParameters();
        plain.Set("script", "Write-Output 'x'");
        Execute(catalog, "powershell", plain, context);

        bool ok = Check(context.ChildProcesses.Count == 1,
            $"应当向宿主请求一次子进程（实际 {context.ChildProcesses.Count}）");

        if (context.ChildProcesses.Count > 0)
        {
            ChildProcessSpec spec = context.ChildProcesses[0];
            ok &= Check(!spec.Elevate, "没勾选时交给宿主的请求必须是「不要求管理员」（提权引擎下会被降权）");
            ok &= Check(spec.RedirectStandardOutput && spec.RedirectStandardError, "仍然要抓 stdout/stderr");
            ok &= Check(spec.FileName.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase),
                "启动的仍然是 powershell.exe");
            ok &= Check(spec.Arguments.Contains("-File", StringComparison.Ordinal),
                "用 -File 而不是 -EncodedCommand（降权启动的命令行上限是 1024 字符）");
        }

        var elevated = new ActionParameters();
        elevated.Set("script", "Write-Output 'x'");
        elevated.Set("elevate", true);
        Execute(catalog, "powershell", elevated, context);

        ok &= Check(context.ChildProcesses.Count == 2 && context.ChildProcesses[1].Elevate,
            "勾选「以管理员身份执行」后，请求里的 Elevate 必须是 true");

        string logPath = Path.Combine(dataDir, "powershell_last.log");
        ok &= Check(File.Exists(logPath) && File.ReadAllText(logPath).Contains("Privilege:", StringComparison.Ordinal),
            "执行记录里要有 Privilege 一行（这次到底以什么身份跑的）");

        return ok;
    }

    /// <summary>真的跑一次：脚本、stdout、退出码都要落到 &lt;配置目录&gt;\powershell_last.log。</summary>
    private static bool ShellPluginRunsAndWritesLog(ActionCatalog catalog, string root)
    {
        string dataDir = FreshDirectory(root, "shell-log");
        var context = new RecordingContext { DataDirectory = dataDir };

        var parameters = new ActionParameters();
        parameters.Set("script", "Write-Output 'hello-from-shell'");
        parameters.Set("timeoutMs", 30_000);

        Execute(catalog, "powershell", parameters, context);

        string logPath = Path.Combine(dataDir, "powershell_last.log");
        bool ok = Check(File.Exists(logPath), $"执行记录必须写到配置目录下的 powershell_last.log（{logPath}）");
        if (!File.Exists(logPath)) return ok;

        string log = File.ReadAllText(logPath);
        ok &= Check(log.Contains("hello-from-shell", StringComparison.Ordinal), "日志里要有 stdout（脚本真的跑了）");
        ok &= Check(log.Contains("Result  : 已结束", StringComparison.Ordinal), "日志里要写明这次正常结束");
        ok &= Check(log.Contains("ExitCode: 0", StringComparison.Ordinal), "日志里要有退出码");
        ok &= Check(log.Contains("powershell.exe", StringComparison.Ordinal),
            "日志里要写清用的是哪个可执行文件（实测踩过「按名字找不到 powershell.exe」）");
        ok &= Check(log.Contains("Write-Output", StringComparison.Ordinal), "日志里要有脚本原文（对照「这次跑的是什么」）");
        ok &= Check(context.Logs.Any(line => line.Contains("退出码 0", StringComparison.Ordinal)),
            "引擎日志里要有一行结果（挂机判读时不必去翻文件）");

        // 非零退出码同样如实记录
        var failing = new ActionParameters();
        failing.Set("script", "Write-Output 'boom'; exit 3");
        failing.Set("timeoutMs", 30_000);
        Execute(catalog, "powershell", failing, new RecordingContext { DataDirectory = dataDir });
        ok &= Check(File.ReadAllText(logPath).Contains("ExitCode: 3", StringComparison.Ordinal),
            "非零退出码要如实写进日志（这是「脚本失败了」的唯一线索）");

        return ok;
    }

    /// <summary>
    /// 「动作自带超时」的两条口径（宿主侧）：
    ///  · 声明了预算 → 宿主按 max(全局, 声明) 执行：全局 200ms 也杀不掉一个声明 3 秒的脚本；
    ///  · 用完了自己声明的预算 → 如实报 timeout（日志 + 事件），但**不计入插件失败数**（脚本慢不是插件故障）。
    ///
    /// 每一段都等"日志文件出现/更新"再断言 —— 那是动作自己写的完成信号，不必赌时序。
    /// </summary>
    private static bool ShellPluginDeclaredBudget(ActionCatalog catalog, string root)
    {
        var logs = new List<string>();
        var failures = new List<string>();
        string dataDir = FreshDirectory(root, "shell-budget");
        string logPath = Path.Combine(dataDir, "powershell_last.log");

        var macro = new Kmt.Core.Model.MacroDefinition
        {
            Id = "m-shell-slow",
            Name = "慢脚本",
            ActionId = "powershell",
            Parameters = new ActionParameters(),
        };

        var executor = new ActionExecutor(catalog.Actions, _ => macro, new ListSink(failures), logs.Add,
            timeoutMs: 200, failureThreshold: 5, dataDirectory: dataDir);
        executor.Start();

        // 第一段：声明 15 秒预算、脚本只睡 400ms —— 远小于声明值，但远大于全局的 200ms。
        // （预算要留足 powershell.exe 的冷启动：这台机器上实测 1–3 秒，写 3 秒会偶发超时。）
        macro.Parameters.Set("script", "Start-Sleep -Milliseconds 400");
        macro.Parameters.Set("timeoutMs", 15_000);
        executor.Enqueue(0);

        bool ok = Check(WaitFor(() => File.Exists(logPath), TimeSpan.FromSeconds(30)),
            "声明了预算的脚本应当跑完并写出日志");
        ok &= Check(executor.TimedOut == 0,
            $"声明了 15 秒预算的脚本不该被全局 200ms 超时杀掉（实际超时 {executor.TimedOut} 次）");
        ok &= Check(executor.Failed == 0, "正常结束不该记失败");
        if (File.Exists(logPath))
        {
            ok &= Check(File.ReadAllText(logPath).Contains("Result  : 已结束", StringComparison.Ordinal),
                "日志里应当写明这次正常结束");
        }

        // 第二段：声明 1 秒预算、脚本睡 30 秒 → 用完了自己的预算
        File.Delete(logPath);
        macro.Parameters = new ActionParameters();
        macro.Parameters.Set("script", "Start-Sleep -Seconds 30");
        macro.Parameters.Set("timeoutMs", 1000);
        executor.Enqueue(0);

        ok &= Check(WaitFor(() => executor.TimedOut >= 1 && File.Exists(logPath), TimeSpan.FromSeconds(30)),
            "用完声明预算的脚本必须被判超时，并留下日志");

        // 事件照发（界面上要看得见"这次超时了"），但不计入失败数 ——
        // 两者的区别正是这条口径的价值：脚本慢要让使用者知道，但不能把插件判死。
        ok &= Check(failures.Count == 1 && failures[0].Contains(":timeout:", StringComparison.Ordinal),
            $"应当广播一次 action_failed（reason=timeout），实际 {failures.Count} 条" +
            (failures.Count > 0 ? $"，第一条：{failures[0]}" : ""));
        ok &= Check(failures.Count > 0 && failures[0].Contains("按动作声明的预算", StringComparison.Ordinal),
            "报告里要写明这次用的是「动作自己声明的预算」（否则与全局超时混为一谈）");
        ok &= Check(executor.Failed == 0,
            $"「动作自己声明的预算」用完了不计入插件失败数（实际失败 {executor.Failed} 次）—— 脚本慢不是插件故障");
        ok &= Check(executor.FusedPlugins.Count == 0, "更不该因此熔断");
        if (File.Exists(logPath))
        {
            string log = File.ReadAllText(logPath);
            ok &= Check(log.Contains("Result  : 超时，进程已终止", StringComparison.Ordinal) &&
                        log.Contains("ExitCode: timeout", StringComparison.Ordinal),
                "超时的日志要写明进程已被终止、退出码记成 timeout");
        }

        executor.Dispose();
        return ok;
    }

    /// <summary>一个空的临时目录（每次调用都不重名，避免用例之间互相看到对方的日志）。</summary>
    private static string FreshDirectory(string root, string name)
    {
        string directory = Path.Combine(root, $"{name}-{Guid.NewGuid():N}"[..(name.Length + 9)]);
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>等到条件成立（返回 true）或超时（返回 false）。自测里绝不用固定 Sleep 赌时序。</summary>
    private static bool WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(50);
        }

        return false;
    }

    /// <summary>只记事件的最小 sink（本文件里的用例只关心失败与熔断计数）。</summary>
    private sealed class ListSink : Kmt.Infrastructure.Actions.IActionEventSink
    {
        private readonly List<string> _events;

        public ListSink(List<string> events) => _events = events;

        public void ActionFailed(string macroId, string actionId, string pluginId, string reason, string message) =>
            _events.Add($"{pluginId}:{actionId}:{reason}:{message}");

        public void ActionsChanged(string reason) => _events.Add("changed:" + reason);
    }

    private static ActionValidation Validate(ActionCatalog catalog, string actionId, ActionParameters parameters) =>
        catalog.FindAction(actionId)?.Validate(parameters) ?? ActionValidation.Valid;

    private static ActionParameters? Normalize(ActionCatalog catalog, string actionId, ActionParameters parameters) =>
        catalog.FindAction(actionId)?.Normalize(parameters);

    private static void Execute(ActionCatalog catalog, string actionId, ActionParameters parameters, RecordingContext context)
    {
        IMacroAction? action = catalog.FindAction(actionId);
        if (action is null)
        {
            Console.WriteLine($"  [失败] 目录里没有动作 {actionId}");
            return;
        }

        action.ExecuteAsync(context, parameters, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// 等一个条件成立。边框是在**插件自己的 UI 线程**上创建的（跨线程投递，天生异步），
    /// 所以"置顶之后立刻断言边框已经画好"会随机变红 —— 必须等，且有上限。
    /// </summary>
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

    private static string Show(string? text) => text is null ? "(null)" : "\"" + text.Replace("\n", "\\n") + "\"";

    private static int ReadInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.TryGetInt32(out int number) ? number : -1;

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    /// <summary>日志文件在引擎运行期间是打开着的：必须用 FileShare.ReadWrite 才能读到（否则报占用）。</summary>
    private static bool LogContains(string configDirectory, string token)
    {
        string logDirectory = Path.Combine(configDirectory, "logs");
        if (!Directory.Exists(logDirectory)) return false;

        return Directory.GetFiles(logDirectory, "engine-*.log")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .SelectMany(path =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
                var lines = new List<string>();
                while (reader.ReadLine() is { } line) lines.Add(line);
                return lines;
            })
            .Any(line => line.Contains(token, StringComparison.Ordinal));
    }

    private static PluginDescriptor ToDescriptor(LoadedPlugin plugin) =>
        new(plugin.ModuleId, plugin.AssemblyPath, plugin.Sha256, plugin.ContractVersion, plugin.Error,
            plugin.Actions.Select(action => action.Descriptor.Id).ToList());

    /// <summary>
    /// 优先用**装好的**插件目录（src\Kmt.Engine\bin\...\plugins，即引擎默认会看的那一个）：
    /// 这样测的就是真正会被加载的那份 DLL。没装过则退回构建输出，临时拼一个目录。
    /// </summary>
    private static string? ResolvePluginsDirectory(string repo, string root)
    {
        string installed = Path.Combine(repo, "src", "Kmt.Engine", "bin", "Debug", "net8.0-windows", "plugins");
        if (HasAllPlugins(installed)) return installed;

        string staged = Path.Combine(root, "catalog-plugins");
        if (Directory.Exists(staged)) Directory.Delete(staged, recursive: true);
        Directory.CreateDirectory(staged);

        foreach ((string name, string tfm) in ShippedPlugins)
        {
            string built = Path.Combine(repo, "src", name, "bin", "Debug", tfm, name + ".dll");
            if (!File.Exists(built)) return null;
            File.Copy(built, Path.Combine(staged, name + ".dll"), overwrite: true);
        }

        Console.WriteLine("  [注意] 未找到已安装的插件目录，改用构建输出（先跑 tools/plugins.ps1 可测真实安装结果）");
        return staged;
    }

    /// <summary>随产品发货的六个插件：工程名 + 目标框架（置顶插件要 WinForms，所以是 -windows）。</summary>
    private static readonly (string Name, string Tfm)[] ShippedPlugins =
    {
        ("Kmt.Plugins.KeyMap", "net8.0"),
        ("Kmt.Plugins.OpenApp", "net8.0"),
        ("Kmt.Plugins.Shell", "net8.0"),
        ("Kmt.Plugins.Text", "net8.0"),
        ("Kmt.Plugins.Web", "net8.0"),
        ("Kmt.Plugins.WindowTopmost", "net8.0-windows"),
    };

    private static bool HasAllPlugins(string directory) =>
        ShippedPlugins.All(plugin => File.Exists(Path.Combine(directory, plugin.Name + ".dll")));

    /// <summary>
    /// 记录式假上下文：**只有记录，没有任何输入注入** —— 自测绝不真的打字、发按键或启动程序。
    /// </summary>
    private sealed class RecordingContext : IActionContext
    {
        public List<string> Calls { get; } = new();

        public List<string> Logs { get; } = new();

        /// <summary>装作"正在试运行"，用于验证插件在试运行里不留持久副作用。</summary>
        public bool IsTryRun { get; set; }

        public void TypeText(string text) => Calls.Add("type:" + text);

        public void SendKeys(string hotkeyText) => Calls.Add("keys:" + hotkeyText);

        public void KeyDown(string keyText) => Calls.Add("down:" + keyText);

        public void KeyUp(string keyText) => Calls.Add("up:" + keyText);

        public void Launch(string path, string arguments) => Calls.Add($"launch:{path}|{arguments}");

        /// <summary>
        /// 子进程：默认**真的启动**（powershell 的用例要靠它真跑一次脚本、真抓到 stdout）。
        /// 只验证参数透传、不想真的起进程的用例把 <see cref="FakeChildProcesses"/> 打开即可。
        /// </summary>
        public IChildProcessHandle StartChildProcess(ChildProcessSpec spec)
        {
            ChildProcesses.Add(spec);
            return FakeChildProcesses ? new FakeChildProcessHandle(spec) : ChildProcessLauncher.Start(spec);
        }

        public List<ChildProcessSpec> ChildProcesses { get; } = new();

        public bool FakeChildProcesses { get; set; }

        /// <summary>不启动任何东西的替身：只为断言"传给宿主的参数是什么"。</summary>
        private sealed class FakeChildProcessHandle : IChildProcessHandle
        {
            private readonly bool _redirectOut;
            private readonly bool _redirectError;

            public FakeChildProcessHandle(ChildProcessSpec spec)
            {
                _redirectOut = spec.RedirectStandardOutput;
                _redirectError = spec.RedirectStandardError;
            }

            public int ProcessId => 0;
            public TextReader? StandardOutput => _redirectOut ? new StringReader("") : null;
            public TextReader? StandardError => _redirectError ? new StringReader("") : null;
            public bool HasExited => true;
            public int ExitCode => 0;
            public bool WaitForExit() => true;
            public bool WaitForExit(int milliseconds) => true;
            public void Kill() { }
            public string Privilege => "替身（未启动）";
            public void Dispose() { }
        }

        public void Log(string message) => Logs.Add(message);

        /// <summary>假的配置目录：自测里不写任何真实路径（要验落点的用例自己指定一个临时目录）。</summary>
        public string DataDirectory { get; set; } = "";

        public CancellationToken CancellationToken => CancellationToken.None;
    }

    private static bool Check(bool condition, string what)
    {
        Console.WriteLine((condition ? "  [OK]   " : "  [FAIL] ") + what);
        return condition;
    }
}
