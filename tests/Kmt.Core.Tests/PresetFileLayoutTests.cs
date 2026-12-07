using System.Text.Json;
using Kmt.Contracts.Actions;
using Kmt.Core.Config;

namespace Kmt.Core.Tests;

/// <summary>
/// v4 拆分存储的**纯映射**单测（真正的文件读写与原子替换在 Kmt.Infrastructure）。
///
/// 这里最要紧的一条是"拆出去再合回来必须与原来一致"：配置文件是唯一真源，
/// 一次保存悄悄丢掉一个宏，用户是没有第二份可以对照的。
/// </summary>
internal static class PresetFileLayoutTests
{
    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("拆分：聚合 → 索引 + 每个顶层一个文件（顶层内容自包含）", () =>
        {
            PresetDocument document = Sample();
            var (index, files) = PresetFileLayout.Split(document);

            Assert.Equal(2, index.Presets.Count, "索引里两个顶层");
            Assert.Equal(2, files.Count, "两个预设文件");
            Assert.Equal("presets/preset-a.json", index.Presets[0].File, "文件名按 id 生成");
            Assert.Equal("日常", index.Presets[0].Name, "索引里带名字（人看列表时不必打开文件）");
            Assert.Equal(2, files["presets/preset-a.json"].Apps.Count, "预设文件里带着它的应用套");
            Assert.Equal(1, files["presets/preset-a.json"].Apps[0].Macros.Count, "以及宏");
            Assert.Equal("p-b", index.Settings.ActivePresetId ?? files["presets/preset-b.json"].Id, "设置留在索引里");
        });

        yield return new TestCase("拆分：拆出去再合回来与原来逐字节一致（不能丢宏、不能丢参数）", () =>
        {
            PresetDocument original = Sample();
            var (index, files) = PresetFileLayout.Split(original);
            var (merged, missing) = PresetFileLayout.Merge(index, files);

            Assert.Equal(0, missing.Count, "不应有缺失文件");
            Assert.Equal(PresetDocumentJson.Serialize(original), PresetDocumentJson.Serialize(merged),
                "往返后必须完全一致 —— 这条挂了就意味着一次保存可能吃掉用户的宏");
        });

        yield return new TestCase("拆分：缺少预设文件时如实报出来，并在结果里留一个空壳（由调用方决定怎么处理）", () =>
        {
            PresetDocument original = Sample();
            var (index, files) = PresetFileLayout.Split(original);
            files.Remove("presets/preset-b.json");

            var (merged, missing) = PresetFileLayout.Merge(index, files);

            Assert.Equal(1, missing.Count, "缺一个文件");
            Assert.Equal("presets/preset-b.json", missing[0], "缺的是哪一个要说清楚");
            Assert.Equal(2, merged.Presets.Count, "索引里的顶层仍要保留（不能静默消失）");
            Assert.Equal("游戏", merged.Presets[1].Name, "空壳保留 id 与名字");
            Assert.Equal(0, merged.Presets[1].Apps.Count, "文件缺失 → 该顶层没有应用套");
        });

        yield return new TestCase("拆分：预设 id 会被收敛成安全文件名（不能跑到配置目录外面去）", () =>
        {
            Assert.Equal("presets/evil.json", PresetFileLayout.FileNameFor("../../evil"), "路径上跳必须被挡掉");
            Assert.Equal("presets/preset.json", PresetFileLayout.FileNameFor(""), "空 id 有兜底");
            Assert.Equal("presets/preset.json", PresetFileLayout.FileNameFor("   "), "空白 id 有兜底");
            Assert.Equal("presets/p-1_a_b.json", PresetFileLayout.FileNameFor("p-1_a.b"), "安全字符保留（-、_），点号一律换成下划线");
            Assert.Equal("presets/a__b.json", PresetFileLayout.FileNameFor("a..b"), "连续点号各自换成下划线（目录上跳的原料被消掉）");
            Assert.Equal("presets/中文配置.json", PresetFileLayout.FileNameFor("中文配置"), "中文 id 保留（Windows 文件名合法）");
        });

        yield return new TestCase("索引识别：只有 file 没有 apps 的 presets 才是索引（完整文档不能被误判）", () =>
        {
            Assert.True(PresetFileLayout.LooksLikeIndexDocument(
                JsonDocument.Parse("{\"version\":4,\"presets\":[{\"id\":\"p\",\"name\":\"n\",\"file\":\"presets/p.json\"}]}").RootElement),
                "索引形态应被识别");

            Assert.False(PresetFileLayout.LooksLikeIndexDocument(
                JsonDocument.Parse("{\"version\":4,\"presets\":[{\"id\":\"p\",\"name\":\"n\",\"apps\":[]}]}").RootElement),
                "含 apps 的完整文档不是索引");

            Assert.False(PresetFileLayout.LooksLikeIndexDocument(
                JsonDocument.Parse("{\"version\":4,\"presets\":[]}").RootElement),
                "空 presets 不算索引（没有信息可判）");

            Assert.False(PresetFileLayout.LooksLikeIndexDocument(
                JsonDocument.Parse("{\"version\":4,\"presets\":[{\"id\":\"p\",\"file\":\"presets/p.json\",\"apps\":[]}]}").RootElement),
                "既有 file 又有 apps → 按完整文档处理（不能把用户的宏当成索引丢掉）");
        });

        yield return new TestCase("v4 聚合文档：类型化参数经 JSON 往返仍是真类型（数字/布尔/数组）", () =>
        {
            var document = new PresetDocument { Version = PresetDocument.CurrentVersion };
            var preset = new PresetEntry { Id = "p", Name = "日常" };
            var app = new AppSetEntry { Id = "a", Name = "default", IsDefault = true };

            var parameters = new ActionParameters();
            parameters.Set("count", 3);
            parameters.Set("enabled", true);
            parameters.Set("launches", new[] { "a", "b" });
            app.Macros.Add(new MacroEntry
            {
                Id = "m", Name = "宏",
                Trigger = new TriggerEntry { Hotkey = "ctrl+alt+m" },
                Action = new ActionEntry { Id = "open_app", Parameters = parameters },
            });
            preset.Apps.Add(app);
            document.Presets.Add(preset);

            string json = PresetDocumentJson.Serialize(document);
            using var parsed = JsonDocument.Parse(json);
            JsonElement sent = parsed.RootElement.GetProperty("presets")[0].GetProperty("apps")[0]
                .GetProperty("macros")[0].GetProperty("action").GetProperty("parameters");

            Assert.Equal(JsonValueKind.Number, sent.GetProperty("count").ValueKind, "整数是真数字");
            Assert.Equal(JsonValueKind.True, sent.GetProperty("enabled").ValueKind, "布尔是真布尔");
            Assert.Equal(JsonValueKind.Array, sent.GetProperty("launches").ValueKind, "列表是真数组");

            ConfigReadResult back = ConfigDocumentReader.Read(json);
            Assert.True(back.IsUsable, "自己写出来的文档必须能读回：" + back.Error);
            ActionEntry action = back.Document!.Presets[0].Apps[0].Macros[0].Action;
            Assert.Equal(3, action.Parameters.GetInt("count"), "读回后仍是整数");
            Assert.True(action.Parameters.GetBool("enabled"), "读回后仍是布尔");
            Assert.SequenceEqual(new[] { "a", "b" }, action.Parameters.GetStringList("launches"), "读回后仍是列表");
        });
    }

    private static PresetDocument Sample()
    {
        var document = new PresetDocument
        {
            Version = PresetDocument.CurrentVersion,
            Generator = "test",
        };
        document.Settings.ActivePresetId = "p-b";

        var daily = new PresetEntry { Id = "preset-a", Name = "日常" };
        daily.Apps.Add(new AppSetEntry
        {
            Id = "appset-a-default", Name = "默认", IsDefault = true,
            Macros =
            {
                new MacroEntry
                {
                    Id = "m-a1", Name = "A 默认宏", Group = "typing",
                    Trigger = new TriggerEntry { Mode = "all", Hotkey = "ctrl+alt+f11" },
                    Action = new ActionEntry { Id = "text", Parameters = { ["text"] = JsonSerializer.SerializeToElement("hello") } },
                },
            },
        });
        daily.Apps.Add(new AppSetEntry { Id = "appset-a-sw", Name = "CAD", Match = { "CADAPP" } });
        document.Presets.Add(daily);

        var game = new PresetEntry { Id = "preset-b", Name = "游戏" };
        game.Apps.Add(new AppSetEntry { Id = "appset-b-default", Name = "默认", IsDefault = true });
        document.Presets.Add(game);

        return document;
    }
}
