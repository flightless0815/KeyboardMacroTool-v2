using System.Text.Json;
using Kmt.Contracts;
using Kmt.Contracts.Actions;

namespace Kmt.Core.Tests;

/// <summary>
/// 动作契约（M3a）的零依赖单测：参数包的读写容错与排序、动作描述符的 JSON 往返、目录查询规则。
///
/// 为什么这些必须钉死：参数包是**配置文件与插件之间的唯一接口** —— 它读错一个值，
/// 表现是"宏按下去没反应"或"打开程序的目标丢了"，而这两种现象都不会抛异常。
/// </summary>
internal static class ActionContractTests
{
    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("参数包：类型化写入后按原类型读回（字符串/整数/布尔/列表）", () =>
        {
            var parameters = new ActionParameters();
            parameters.Set("text", "hello");
            parameters.Set("count", 3);
            parameters.Set("enabled", true);
            parameters.Set("launches", new[] { @"C:\a.exe", @"D:\b.exe" });

            Assert.Equal("hello", parameters.GetString("text"), "字符串");
            Assert.Equal(3, parameters.GetInt("count"), "整数");
            Assert.True(parameters.GetBool("enabled"), "布尔");
            Assert.SequenceEqual(new[] { @"C:\a.exe", @"D:\b.exe" }, parameters.GetStringList("launches"), "字符串列表");
        });

        yield return new TestCase("参数包：值是真 JSON（数字不是字符串、列表不是转义文本）", () =>
        {
            var parameters = new ActionParameters();
            parameters.Set("count", 3);
            parameters.Set("enabled", true);
            parameters.Set("launches", new[] { "a", "b" });

            using var document = JsonDocument.Parse(JsonSerializer.Serialize(parameters));
            JsonElement root = document.RootElement;

            Assert.Equal(JsonValueKind.Number, root.GetProperty("count").ValueKind, "整数必须是 JSON 数字");
            Assert.Equal(JsonValueKind.True, root.GetProperty("enabled").ValueKind, "布尔必须是 JSON 布尔");
            Assert.Equal(JsonValueKind.Array, root.GetProperty("launches").ValueKind,
                "列表必须是真数组（这正是 v4 要解决的可读性问题）");
            Assert.Equal("a", root.GetProperty("launches")[0].GetString()!, "数组元素原样");
        });

        yield return new TestCase("参数包：写盘按键排序（同一份内容字节稳定，diff 才有意义）", () =>
        {
            var parameters = new ActionParameters();
            parameters.Set("zebra", "1");
            parameters.Set("alpha", "2");
            parameters.Set("middle", "3");

            Assert.SequenceEqual(new[] { "alpha", "middle", "zebra" }, parameters.SortedForWrite().Keys, "排序");

            using var document = JsonDocument.Parse(JsonSerializer.Serialize(parameters));
            Assert.SequenceEqual(new[] { "alpha", "middle", "zebra" },
                document.RootElement.EnumerateObject().Select(p => p.Name), "序列化输出也必须有序");
        });

        yield return new TestCase("参数包：读取容错 —— 老配置的字符串形态照样读得出来", () =>
        {
            // 老配置（v1/v2/v3）里这些值是字符串：数字带引号、布尔带引号、列表是被转义的 JSON。
            const string legacy = """
                {
                  "count": "3",
                  "ratio": "2.5",
                  "enabled": "true",
                  "launches": "[{\"Path\":\"C:\\\\a.exe\",\"Args\":\"--silent\"}]",
                  "single": "C:\\Tools\\x.exe",
                  "empty": ""
                }
                """;

            ActionParameters parameters = ActionParameters.FromJson(JsonDocument.Parse(legacy).RootElement);

            Assert.Equal(3, parameters.GetInt("count"), "字符串里的整数");
            Assert.Equal(2, parameters.GetInt("ratio"), "字符串里的小数取整");
            Assert.True(parameters.GetBool("enabled"), "字符串里的布尔");
            Assert.Equal(1, parameters.GetStringList("launches").Count, "转义 JSON 数组按一项读出");
            Assert.Equal(1, parameters.GetStringList("single").Count, "单个字符串视作一项（手写配置的常见形态）");
            Assert.Equal(0, parameters.GetStringList("empty").Count, "空字符串不产生项");
            Assert.Equal(0, parameters.GetInt("missing"), "缺字段给默认值");
        });

        yield return new TestCase("参数包：结构化列表兼容老形态（GetList 读真数组与转义字符串）", () =>
        {
            var typed = new ActionParameters();
            typed.Set("launches", new[] { new LaunchItem("C:\\a.exe", "--silent") });
            Assert.Equal(1, typed.GetList<LaunchItem>("launches")!.Count, "真数组读结构化列表");

            ActionParameters legacy = ActionParameters.FromJson(
                JsonDocument.Parse("{\"launches\":\"[{\\\"Path\\\":\\\"C:\\\\\\\\a.exe\\\",\\\"Args\\\":\\\"--silent\\\"}]\"}").RootElement);

            LaunchItem? item = legacy.GetList<LaunchItem>("launches")?.FirstOrDefault();
            Assert.True(item is not null, "转义字符串也要能读成结构化列表");
            Assert.Equal("C:\\a.exe", item!.Path, "路径字段");
            Assert.Equal("--silent", item.Args, "参数字段");
        });

        yield return new TestCase("参数包：JSON 往返等价且未知字段保留（界面不认识的键不能被吃掉）", () =>
        {
            const string json = """
                { "text": "hi", "future": { "nested": [1, 2, 3] }, "flag": false }
                """;

            ActionParameters original = ActionParameters.FromJson(JsonDocument.Parse(json).RootElement);
            ActionParameters roundTrip = ActionParameters.FromJson(
                JsonDocument.Parse(JsonSerializer.Serialize(original)).RootElement);

            Assert.Equal(original.Count, roundTrip.Count, "键数量一致（未知字段必须保留）");
            Assert.True(roundTrip.Has("future"), "未知字段 future 必须还在");
            Assert.Equal(JsonValueKind.Array, roundTrip.Raw("future")!.Value.GetProperty("nested").ValueKind, "嵌套结构原样保留");
            Assert.False(roundTrip.GetBool("flag"), "布尔 false 不被当成缺失");
        });

        yield return new TestCase("参数包：Clone 是独立副本（改副本不影响原件）", () =>
        {
            var original = new ActionParameters();
            original.Set("text", "before");

            ActionParameters copy = original.Clone();
            copy.Set("text", "after");

            Assert.Equal("before", original.GetString("text"), "原件不受影响");
            Assert.Equal("after", copy.GetString("text"), "副本独立");
        });

        yield return new TestCase("动作目录：查找忽略大小写、空目录可判定、失败插件可计数", () =>
        {
            var action = new ActionDescriptor("open_app", "打开程序", "启动一个程序", false,
                new[] { new ActionFieldDescriptor("launches", "要打开的程序", ActionFieldType.Text) });

            var catalog = new ActionCatalogSnapshot(ActionContract.Version, @"C:\app\plugins",
                new[] { action },
                new[]
                {
                    new PluginDescriptor("builtin", @"C:\app\plugins\a.dll", "HASH1", ActionContract.Version, null, new[] { "open_app" }),
                    new PluginDescriptor("broken", @"C:\app\plugins\b.dll", "HASH2", 99, "契约版本不匹配", Array.Empty<string>()),
                });

            Assert.True(catalog.Find("OPEN_APP") is not null, "目录查找忽略大小写");
            Assert.True(catalog.Find("nope") is null, "找不到返回 null");
            Assert.False(catalog.IsEmpty, "有动作时不为空");
            Assert.Equal(1, catalog.FailedPluginCount, "失败插件计数");

            ActionCatalogSnapshot empty = ActionCatalogSnapshot.Empty(@"C:\app\plugins");
            Assert.True(empty.IsEmpty, "空目录判定（界面据此弹一次提示）");
            Assert.Equal(0, empty.FailedPluginCount, "空目录没有失败插件");
        });

        yield return new TestCase("动作描述符：经 JSON 往返后字段与约束完整（界面就是靠这一份渲染）", () =>
        {
            var descriptor = new ActionDescriptor("text", "输入文本", "把一段文本打进去", true, new[]
            {
                new ActionFieldDescriptor("text", "文本内容", ActionFieldType.MultilineText, Required: true,
                    DefaultValue: ActionJson.Of(""), Group: "内容", Hint: "支持中文"),
                new ActionFieldDescriptor("repeat", "重复次数", ActionFieldType.Integer,
                    DefaultValue: ActionJson.Of(1), Min: 1, Max: 100),
                new ActionFieldDescriptor("mode", "模式", ActionFieldType.Enum, DefaultValue: ActionJson.Of("paste"),
                    Choices: new[] { "paste", "type" }),
                new ActionFieldDescriptor("hotkey", "热键", ActionFieldType.Hotkey, MaxLength: 32),
            });

            string json = JsonSerializer.Serialize(descriptor);
            ActionDescriptor? back = JsonSerializer.Deserialize<ActionDescriptor>(json);

            Assert.True(back is not null, "反序列化应成功");
            Assert.Equal("text", back!.Id, "标识");
            Assert.True(back.AllowTryRun, "可试运行标记");
            Assert.Equal(4, back.Fields.Count, "字段数量");
            Assert.Equal(ActionFieldType.MultilineText, back.Fields[0].Type, "字段类型");
            Assert.True(back.Fields[0].Required, "必填标记");
            Assert.Equal("内容", back.Fields[0].Group!, "分组");
            Assert.Equal(1, back.Fields[1].Min!.Value, "最小值约束");
            Assert.SequenceEqual(new[] { "paste", "type" }, back.Fields[2].Choices!, "枚举取值");
            Assert.Equal(32, back.Fields[3].MaxLength!.Value, "最大长度");
        });

        yield return new TestCase("契约：目录应答经 IPC 编解码往返（界面拿到的就是引擎那一份）", () =>
        {
            var catalog = new ActionCatalogSnapshot(ActionContract.Version, @"C:\app\plugins",
                new[] { new ActionDescriptor("key_map", "按键映射", null, true, new[] { new ActionFieldDescriptor("target", "映射到", ActionFieldType.Hotkey) }) },
                new[] { new PluginDescriptor("builtin", @"C:\app\plugins\builtin.dll", "HASH", ActionContract.Version, null, new[] { "key_map" }) });

            var message = new ActionsMessage(catalog.ContractVersion, catalog.PluginsDirectory, catalog.Actions, catalog.Plugins);
            string line = IpcCodec.Encode(message);

            var decoded = IpcCodec.Decode(line);
            Assert.True(decoded.Ok, "应能解码：" + decoded.ErrorMessage);
            Assert.True(decoded.Message is ActionsMessage, "类型应为 Actions");
            Assert.Equal(line, IpcCodec.Encode(decoded.Message!), "往返后逐字节等价");
        });

        yield return new TestCase("契约：试运行请求的参数按类型化 JSON 传输（不是字符串）", () =>
        {
            var parameters = new ActionParameters();
            parameters.Set("count", 2);
            parameters.Set("launches", new[] { "a", "b" });

            string line = IpcCodec.Encode(new TryRunActionMessage("open_app", parameters, "m001"));
            using var document = JsonDocument.Parse(line);
            JsonElement sent = document.RootElement.GetProperty("parameters");

            Assert.Equal(JsonValueKind.Number, sent.GetProperty("count").ValueKind, "整数保持数字类型");
            Assert.Equal(JsonValueKind.Array, sent.GetProperty("launches").ValueKind, "列表保持数组类型");

            var decoded = IpcCodec.Decode(line);
            Assert.True(decoded.Message is TryRunActionMessage, "应能解码为 TryRunAction");
            var request = (TryRunActionMessage)decoded.Message!;
            Assert.Equal("open_app", request.ActionId, "动作 id");
            Assert.Equal(2, request.Parameters.GetInt("count"), "参数可读回");
        });
    }

    /// <summary>与 v2 契约里的 LaunchItemData 同形（用于验证结构化列表的兼容读取）。</summary>
    private sealed record LaunchItem(string Path, string Args);
}
