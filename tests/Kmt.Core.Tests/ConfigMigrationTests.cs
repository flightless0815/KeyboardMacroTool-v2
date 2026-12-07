using Kmt.Core.Config;
using Kmt.Core.Triggers;

namespace Kmt.Core.Tests;

internal static class ConfigMigrationTests
{
    private static LegacyConfig SampleConfig() => new()
    {
        Version = "1.1.2",
        Macros = new List<LegacyMacro>
        {
            new()
            {
                Name = "", Hotkey = "ctrl+m+a", HotkeyMode = "sequence", Action = "text",
                Text = "hello", Enabled = true, PartialMatch = false, BlockOriginal = true,
            },
            new()
            {
                Name = "打开程序", Hotkey = "ctrl+1", Action = "open_app",
                Path = @"C:\tools\app.exe", Args = "--fast",
            },
            new()
            {
                Name = "按键映射", Hotkey = "ctrl+2", Action = "key_map",
                MappingTarget = "ctrl+c", TargetHotkey = "should-be-ignored",
            },
            new()
            {
                Name = "鼠标回放", Hotkey = "ctrl+3", Action = "mouse_playback",
                MouseMode = "window", RecordKeyboard = true,
                MouseEvents = new List<LegacyMouseStep>
                {
                    new() { Type = "move", X = 10, Y = 20, T = 5 },
                    new() { Type = "click", Button = "left", Down = true, X = 10, Y = 20, T = 8 },
                },
            },
            new() { Name = "已废弃动作", Hotkey = "ctrl+4", Action = "send_hotkey" },
            new() { Name = "未知动作", Hotkey = "ctrl+5", Action = "frobnicate" },
            new() { Name = "脚本", Hotkey = "ctrl+6", Action = "powershell", Powershell = "Get-Date" },
            new() { Name = "置顶", Hotkey = "ctrl+7", Action = "toggle_topmost" },
            new() { Name = "坏热键", Hotkey = "bogus+key", Action = "text", Text = "x" },
        },
    };

    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("迁移：旧配置转换为 v2 文档，条目数与 id 稳定", () =>
        {
            var doc = ConfigMigration.FromLegacy(SampleConfig(), "test");

            Assert.Equal(MacroDocument.CurrentVersion, doc.Version, "版本号");
            Assert.Equal("test", doc.Generator, "写入者标识");
            Assert.Equal(9, doc.Macros.Count, "宏数量");
            Assert.Equal("m001", doc.Macros[0].Id, "首个 id");
            Assert.Equal("m009", doc.Macros[8].Id, "末个 id");
            Assert.Equal("宏 1", doc.Macros[0].Name, "空名称补默认值");
        });

        yield return new TestCase("迁移：触发条件与开关原样保留", () =>
        {
            var doc = ConfigMigration.FromLegacy(SampleConfig());
            var first = doc.Macros[0];

            Assert.Equal("sequence", first.Trigger.Mode, "顺序模式");
            Assert.Equal("ctrl+m+a", first.Trigger.Hotkey, "热键文本");
            Assert.False(first.Trigger.PartialMatch, "非完全匹配");
            Assert.True(first.Trigger.BlockOriginal, "屏蔽原键");
            Assert.Equal(TriggerSpec.DefaultSequenceTimeoutMs, first.Trigger.SequenceTimeoutMs, "顺序超时默认值");
        });

        yield return new TestCase("迁移：文本动作", () =>
        {
            var doc = ConfigMigration.FromLegacy(SampleConfig());
            Assert.Equal(ConfigMigration.ActionText, doc.Macros[0].Action.Id, "动作 id");
            Assert.Equal("hello", doc.Macros[0].Action.Get("text"), "文本内容");
        });

        yield return new TestCase("迁移：打开项在缺少 launches 时由 path/args 合成", () =>
        {
            var entry = ConfigMigration.FromLegacy(SampleConfig()).Macros[1];

            Assert.Equal(ConfigMigration.ActionOpenApp, entry.Action.Id, "动作 id");
            var launches = entry.Action.GetList<LaunchItemData>("launches");
            Assert.True(launches is { Count: 1 }, "合成出一条打开项");
            Assert.Equal(@"C:\tools\app.exe", launches![0].Path, "路径");
            Assert.Equal("--fast", launches[0].Args, "参数");
        });

        yield return new TestCase("迁移：按键映射优先使用 mappingTarget", () =>
        {
            var entry = ConfigMigration.FromLegacy(SampleConfig()).Macros[2];
            Assert.Equal(ConfigMigration.ActionKeyMap, entry.Action.Id, "动作 id");
            Assert.Equal("ctrl+c", entry.Action.Get("target"), "映射目标取 mappingTarget");
        });

        yield return new TestCase("迁移：鼠标回放保留坐标模式、键盘录制开关与事件序列", () =>
        {
            var entry = ConfigMigration.FromLegacy(SampleConfig()).Macros[3];
            Assert.Equal(ConfigMigration.ActionMousePlayback, entry.Action.Id, "动作 id");
            Assert.Equal("window", entry.Action.Get("mouseMode"), "窗口相对坐标");
            Assert.True(entry.Action.GetBool("recordKeyboard"), "同时录制键盘");

            var steps = entry.Action.GetList<LegacyMouseStep>("mouseEvents");
            Assert.True(steps is { Count: 2 }, "事件数量");
            Assert.Equal("move", steps![0].Type, "首事件类型");
            Assert.Equal("left", steps[1].Button, "次事件按键");
        });

        yield return new TestCase("迁移：置顶颜色缺省时补默认色", () =>
        {
            var entry = ConfigMigration.FromLegacy(SampleConfig()).Macros[7];
            Assert.Equal(ConfigMigration.ActionToggleTopmost, entry.Action.Id, "动作 id");
            Assert.Equal("#00ff66", entry.Action.Get("topmostColor"), "默认高亮色");
        });

        yield return new TestCase("迁移：PowerShell 脚本保留", () =>
        {
            var entry = ConfigMigration.FromLegacy(SampleConfig()).Macros[6];
            Assert.Equal(ConfigMigration.ActionPowershell, entry.Action.Id, "动作 id");
            Assert.Equal("Get-Date", entry.Action.Get("script"), "脚本内容");
        });

        yield return new TestCase("迁移：废弃动作 send_hotkey 归为 text 且保留原始动作名", () =>
        {
            var entry = ConfigMigration.FromLegacy(SampleConfig()).Macros[4];
            Assert.Equal(ConfigMigration.ActionText, entry.Action.Id, "动作 id");
            Assert.Equal("send_hotkey", entry.Action.Get("legacyAction"), "原始动作名被保留");
        });

        yield return new TestCase("迁移：未知动作不丢信息", () =>
        {
            var entry = ConfigMigration.FromLegacy(SampleConfig()).Macros[5];
            Assert.Equal(ConfigMigration.ActionText, entry.Action.Id, "未知动作回落为 text");
            Assert.Equal("frobnicate", entry.Action.Get("legacyAction"), "原始动作名被保留");
        });

        yield return new TestCase("迁移：确定性 —— 同一份旧配置重复迁移结果一致", () =>
        {
            var first = ConfigMigration.FromLegacy(SampleConfig());
            var second = ConfigMigration.FromLegacy(SampleConfig());

            Assert.SequenceEqual(first.Macros.Select(m => m.Id), second.Macros.Select(m => m.Id), "id 序列一致");
            Assert.SequenceEqual(first.Macros.Select(m => m.Name), second.Macros.Select(m => m.Name), "名称序列一致");
        });

        yield return new TestCase("迁移：空配置与 null 都不抛异常", () =>
        {
            Assert.Equal(0, ConfigMigration.FromLegacy(null).Macros.Count, "null 输入");
            Assert.Equal(0, ConfigMigration.FromLegacy(new LegacyConfig()).Macros.Count, "空文档");
            Assert.Equal(0, ConfigMigration.FromLegacy(new LegacyConfig { Macros = null }).Macros.Count, "缺 macros 字段");
        });

        yield return new TestCase("迁移：转成领域模型时坏热键不会中断整体加载", () =>
        {
            var definitions = ConfigMigration.ToDefinitions(ConfigMigration.FromLegacy(SampleConfig()));

            Assert.Equal(9, definitions.Count, "全部条目都产出了领域模型");
            Assert.True(definitions[0].Trigger is not null, "好热键编译成功");
            Assert.Equal(TriggerMode.Sequence, definitions[0].Trigger!.Mode, "顺序模式被保留");
            Assert.True(definitions[8].Trigger is null, "坏热键的触发条件为空");

            var engine = new TriggerEngine();
            engine.Reload(definitions);
            Assert.Equal(8, engine.Set.Count, "坏宏被排除在编译集合之外");
            Assert.Equal(1, engine.LastWarnings.Count, "坏宏产生告警");
        });
    }
}
