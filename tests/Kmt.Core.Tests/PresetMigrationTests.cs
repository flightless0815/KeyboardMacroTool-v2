using System.Text.Json;
using Kmt.Core.Config;

namespace Kmt.Core.Tests;

/// <summary>
/// v3（两层：预设 → 应用套 → 宏）的结构、迁移与版本策略。
///
/// 这一组用例守的是**不可逆后果**：读错版本号 → 引擎按"没有宏"处理 → 一次保存清空用户配置。
/// 所以版本判定、迁移链、归一化都必须在零依赖测试里逐条钉住。
/// </summary>
internal static class PresetMigrationTests
{
    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("v3 迁移：扁平 macros 整体进「默认配置 → default 套」，settings 取默认值", () =>
        {
            var v2 = new MacroDocument
            {
                Macros =
                {
                    new MacroEntry { Id = "m001", Name = "mc", Trigger = new TriggerEntry { Hotkey = "win+Lshift+copilot+m+c" }, Action = new ActionEntry { Id = "text" } },
                    new MacroEntry { Id = "m002", Name = "demo", Action = new ActionEntry { Id = "open_app" } },
                },
            };

            PresetDocument v3 = ConfigMigration.ToPresetDocument(v2, "test/migration");

            Assert.Equal(1, v3.Presets.Count, "迁移后应当只有一个顶层预设");
            Assert.Equal(ConfigMigration.DefaultPresetId, v3.Presets[0].Id, "顶层预设 id 必须确定（幂等的前提）");
            Assert.Equal(1, v3.Presets[0].Apps.Count, "迁移后应当只有一个应用套");

            AppSetEntry app = v3.Presets[0].Apps[0];
            Assert.True(app.IsDefault, "迁移出的应用套必须是 default 套");
            Assert.Equal(0, app.Match.Count, "default 套不带匹配条件");
            Assert.Equal(2, app.Macros.Count, "两条宏都必须保留");
            Assert.Equal("mc", app.Macros[0].Name, "宏内容原样保留");
            Assert.Equal("open_app", app.Macros[1].Action.Id, "动作原样保留");

            Assert.Equal(ConfigMigration.DefaultPresetId, v3.Settings.ActivePresetId!, "当前顶层预设默认指向迁移出的那一个");
            Assert.Equal(300, v3.Settings.ForegroundPollMs, "前台轮询默认 300 毫秒");
            Assert.Equal(7, v3.Settings.LogRetainDays, "日志保留默认 7 天（0.2.1 从 14 收敛；0 = 不按天数清理）");
            Assert.Equal(20, v3.Settings.LogMaxMB, "日志占用上限默认 20 MB（0 = 不按占用清理）");
            Assert.True(v3.Settings.LogTriggers, "默认记录每次触发");
            Assert.Equal("test/migration", v3.Generator!, "generator 透传");
        });

        yield return new TestCase("v3 迁移：确定性 —— 同一份 v2 迁移两次，结果逐字节一致", () =>
        {
            var v2 = new MacroDocument
            {
                Macros = { new MacroEntry { Id = "m001", Name = "a" }, new MacroEntry { Id = "m002", Name = "b" } },
            };

            string first = JsonSerializer.Serialize(ConfigMigration.ToPresetDocument(v2, "gen"));
            string second = JsonSerializer.Serialize(ConfigMigration.ToPresetDocument(v2, "gen"));

            Assert.Equal(first, second, "迁移必须是确定性的（否则无法反复验证、也无法判断是否已迁移）");
        });

        yield return new TestCase("v3 迁移：v1 旧配置走 v1→v2→v3 链，宏与动作语义不丢", () =>
        {
            var legacy = new LegacyConfig
            {
                Macros = new List<LegacyMacro>
                {
                    new() { Name = "mc", Hotkey = "win+Lshift+copilot+m+c", Action = "text", Text = "/login ABCDE" },
                    new() { Name = "demo", Action = "open_app", Path = "D:\\Demo\\app.exe", Args = "-silent" },
                    new() { Name = "reset", Hotkey = "Ralt", Action = "key_map", MappingTarget = "ctrl+alt+r" },
                },
            };

            PresetDocument v3 = ConfigMigration.FromLegacyToPresetDocument(legacy, "test/legacy-chain");
            List<MacroEntry> macros = v3.Presets[0].Apps[0].Macros;

            Assert.Equal(3, macros.Count, "三条旧宏都应保留");
            Assert.Equal("text", macros[0].Action.Id, "text 动作保留");
            Assert.Equal("/login ABCDE", macros[0].Action.Get("text"), "text 参数保留");
            Assert.Equal("open_app", macros[1].Action.Id, "open_app 动作保留");
            Assert.Equal("D:\\Demo\\app.exe", macros[1].Action.Get("path"), "打开路径保留");
            Assert.Equal("key_map", macros[2].Action.Id, "key_map 动作保留");
            Assert.Equal("ctrl+alt+r", macros[2].Action.Get("target"), "映射目标保留");
        });

        yield return new TestCase("版本策略：当前/需迁移/过新/非法四类判定与可用性", () =>
        {
            Assert.Equal(ConfigVersionVerdict.Current, ConfigVersionPolicy.Check(3, 3), "同版本直接可用");
            Assert.Equal(ConfigVersionVerdict.NeedsMigration, ConfigVersionPolicy.Check(2, 3), "v2 需要迁移");
            Assert.Equal(ConfigVersionVerdict.NeedsMigration, ConfigVersionPolicy.Check(1, 3), "更旧版本也需要迁移");
            Assert.Equal(ConfigVersionVerdict.TooNew, ConfigVersionPolicy.Check(4, 3), "比当前新必须拒绝");
            Assert.Equal(ConfigVersionVerdict.TooNew, ConfigVersionPolicy.Check(99, 3), "任何更新的版本都必须拒绝");
            Assert.Equal(ConfigVersionVerdict.Invalid, ConfigVersionPolicy.Check(0, 3), "版本 0 非法");
            Assert.Equal(ConfigVersionVerdict.Invalid, ConfigVersionPolicy.Check(-1, 3), "缺失版本号非法");

            Assert.True(ConfigVersionPolicy.IsUsable(ConfigVersionVerdict.Current), "当前版本可用");
            Assert.True(ConfigVersionPolicy.IsUsable(ConfigVersionVerdict.NeedsMigration), "需迁移的版本可用（迁移后）");
            Assert.False(ConfigVersionPolicy.IsUsable(ConfigVersionVerdict.TooNew), "过新版本不可用");
            Assert.False(ConfigVersionPolicy.IsUsable(ConfigVersionVerdict.Invalid), "非法版本不可用");
            Assert.True(ConfigVersionPolicy.Describe(ConfigVersionVerdict.TooNew, 4, 3).Contains("只读"), "过新版本的说明必须讲清进入只读模式");
        });

        yield return new TestCase("读取器：当前版本文本 → 可用；v3 文本 → 升级到 v4；更新版本 → 拒绝且不返回文档", () =>
        {
            string currentJson = JsonSerializer.Serialize(new PresetDocument());
            ConfigReadResult current = ConfigDocumentReader.Read(currentJson, "gen");

            Assert.True(current.IsUsable, "当前版本文本应当可用");
            Assert.Equal(PresetDocument.CurrentVersion, current.Version, "版本号应读出来");
            Assert.Equal(ConfigVersionVerdict.Current, current.Verdict, "同版本判定为 Current");

            // v3 → v4：形状未变（只升版本号），参数值保持原样（类型化发生在知道 schema 的地方）。
            string v3Json = """
            { "version": 3, "generator": "old",
              "presets": [ { "id": "p1", "name": "日常", "apps": [
                { "id": "a1", "name": "default", "isDefault": true, "match": [],
                  "macros": [ { "id": "m1", "name": "文本", "enabled": true,
                                "trigger": { "mode": "all", "hotkey": "ctrl+alt+m" },
                                "action": { "id": "text", "parameters": { "text": "hi", "count": "3" } } } ] } ] } ],
              "settings": { "activePresetId": "p1" } }
            """;

            ConfigReadResult upgraded = ConfigDocumentReader.Read(v3Json, "gen");
            Assert.True(upgraded.IsUsable, "v3 文本应当可用（升级后）");
            Assert.Equal(ConfigVersionVerdict.NeedsMigration, upgraded.Verdict, "v3 判定为需要迁移");
            Assert.Equal(PresetDocument.CurrentVersion, upgraded.Document!.Version, "升级后版本号应为当前版本");
            Assert.Equal(1, upgraded.Document.Presets[0].Apps[0].Macros.Count, "宏必须原样保留");
            Assert.Equal("hi", upgraded.Document.Presets[0].Apps[0].Macros[0].Action.Get("text"), "参数值原样保留");
            Assert.True(upgraded.Warnings.Any(w => w.Contains("升级到", StringComparison.Ordinal)), "应给出升级警告");

            string tooNewJson = $"{{\"version\":{PresetDocument.CurrentVersion + 1},\"presets\":[]}}";
            ConfigReadResult tooNew = ConfigDocumentReader.Read(tooNewJson);

            Assert.False(tooNew.IsUsable, "更新的版本必须被拒绝");
            Assert.Equal(ConfigVersionVerdict.TooNew, tooNew.Verdict, "判定为过新");
            Assert.True(tooNew.Document is null, "拒绝时不得返回文档（否则调用方可能误用后覆写）");
            Assert.True(tooNew.Error is not null && tooNew.Error.Length > 0, "拒绝时必须给出原因");
        });

        yield return new TestCase("读取器：索引文件不能被当成完整文档读（否则会看成\"宏全没了\"）", () =>
        {
            const string indexJson = """
            { "version": 4, "presets": [ { "id": "p1", "name": "日常", "file": "presets/p1.json" } ],
              "settings": { "activePresetId": "p1" } }
            """;

            ConfigReadResult result = ConfigDocumentReader.Read(indexJson);

            Assert.False(result.IsUsable, "索引文件不是完整文档，必须拒绝");
            Assert.True(result.Document is null, "拒绝时不得返回文档");
            Assert.True(result.Error is not null && result.Error!.Contains("索引", StringComparison.Ordinal),
                "错误信息要能说清是索引文件：实际 " + result.Error);
        });

        yield return new TestCase("读取器：v2 文本自动迁移到 v3（并给出迁移警告）", () =>
        {
            string v2Json = """
            { "version": 2, "generator": "legacy",
              "macros": [ { "id": "m001", "name": "mc", "enabled": true,
                            "trigger": { "mode": "all", "hotkey": "ctrl+alt+m" },
                            "action": { "id": "text", "parameters": { "text": "hi" } } } ] }
            """;

            ConfigReadResult result = ConfigDocumentReader.Read(v2Json, "engine/test");

            Assert.True(result.IsUsable, "v2 文本应当可用（迁移后）");
            Assert.Equal(ConfigVersionVerdict.NeedsMigration, result.Verdict, "判定为需迁移");
            Assert.Equal(1, result.Document!.Presets[0].Apps[0].Macros.Count, "宏应当迁移进来");
            Assert.Equal("mc", result.Document.Presets[0].Apps[0].Macros[0].Name, "宏内容保留");
            Assert.True(result.Warnings.Any(w => w.Contains("迁移到")), "应当有迁移警告");
        });

        yield return new TestCase("读取器：缺版本号 / 版本 1 / 坏 JSON / 空内容一律拒绝", () =>
        {
            foreach (string json in new[]
                     {
                         "{\"presets\":[]}",
                         "{\"version\":1,\"macros\":[]}",
                         "not json at all",
                         "",
                         "{\"version\":\"three\"}",
                     })
            {
                ConfigReadResult result = ConfigDocumentReader.Read(json);
                Assert.False(result.IsUsable, $"必须拒绝：{json}");
                Assert.True(result.Document is null, $"拒绝时不得返回文档：{json}");
            }
        });

        yield return new TestCase("归一化：空文档被补成「默认配置 → default 套」并给出警告", () =>
        {
            var document = new PresetDocument();
            List<string> warnings = PresetNormalizer.Normalize(document);

            Assert.Equal(1, document.Presets.Count, "应当补一个顶层预设");
            Assert.Equal(1, document.Presets[0].Apps.Count, "应当补一个应用套");
            Assert.True(document.Presets[0].Apps[0].IsDefault, "补出来的必须是 default 套");
            Assert.True(warnings.Count > 0, "补做必须有警告（不能静默）");
            Assert.Equal(document.Presets[0].Id, document.Settings.ActivePresetId!, "当前顶层预设应指向补出来的那个");
        });

        yield return new TestCase("归一化：default 套唯一化 —— 没有标记则把第一个提为 default，多个标记只留第一个", () =>
        {
            var noDefault = new PresetDocument
            {
                Presets = { new PresetEntry { Id = "p1", Name = "A", Apps = { new AppSetEntry { Id = "a1", Name = "chrome", Match = { "chrome" } } } } },
            };
            List<string> warnings = PresetNormalizer.Normalize(noDefault);
            Assert.True(noDefault.Presets[0].Apps[0].IsDefault, "没有 default 时第一个应用套应被提为 default");
            Assert.True(warnings.Any(w => w.Contains("default")), "提升 default 必须有警告");

            var twoDefaults = new PresetDocument
            {
                Presets =
                {
                    new PresetEntry
                    {
                        Id = "p1", Name = "A",
                        Apps =
                        {
                            new AppSetEntry { Id = "a1", Name = "one", IsDefault = true },
                            new AppSetEntry { Id = "a2", Name = "two", IsDefault = true, Match = { "chrome" } },
                        },
                    },
                },
            };
            PresetNormalizer.Normalize(twoDefaults);
            Assert.Equal(1, twoDefaults.Presets[0].Apps.Count(a => a.IsDefault), "default 套必须唯一");
            Assert.True(twoDefaults.Presets[0].Apps[0].IsDefault, "保留第一个 default 标记");
            Assert.False(twoDefaults.Presets[0].Apps[1].IsDefault, "其余取消标记");
        });

        yield return new TestCase("归一化：default 套的匹配条件被清空（default 只用于兜底）", () =>
        {
            var document = new PresetDocument
            {
                Presets =
                {
                    new PresetEntry
                    {
                        Id = "p1", Name = "A",
                        Apps = { new AppSetEntry { Id = "a1", Name = "default", IsDefault = true, Match = { "chrome" } } },
                    },
                },
            };

            List<string> warnings = PresetNormalizer.Normalize(document);

            Assert.Equal(0, document.Presets[0].Apps[0].Match.Count, "default 套不该带匹配条件");
            Assert.True(warnings.Any(w => w.Contains("兜底")), "清空必须有警告");
        });

        yield return new TestCase("归一化：匹配项统一成「不含目录与扩展名、去重」的进程名", () =>
        {
            var document = new PresetDocument
            {
                Presets =
                {
                    new PresetEntry
                    {
                        Id = "p1", Name = "A",
                        Apps =
                        {
                            new AppSetEntry { Id = "a0", Name = "default", IsDefault = true },
                            new AppSetEntry
                            {
                                Id = "a1", Name = "浏览器",
                                Match = { @"C:\Program Files\Google\Chrome\chrome.exe", "  Chrome  ", "chrome", "", "msedge.EXE" },
                            },
                        },
                    },
                },
            };

            PresetNormalizer.Normalize(document);

            List<string> match = document.Presets[0].Apps[1].Match;
            Assert.SequenceEqual(new[] { "chrome", "msedge" }, match,
                "应去掉目录与 .exe、去空白、忽略大小写去重、丢弃空项");
        });

        yield return new TestCase("归一化：settings 越界值被修正、activePresetId 不存在时回落到第一个预设", () =>
        {
            var document = new PresetDocument
            {
                Presets = { new PresetEntry { Id = "pA", Name = "A", Apps = { new AppSetEntry { Id = "a1", IsDefault = true } } } },
                Settings = new SettingsEntry { ActivePresetId = "不存在的 id", ForegroundPollMs = 10, LogRetainDays = -3, TraceKeyCount = -5 },
            };

            List<string> warnings = PresetNormalizer.Normalize(document);

            Assert.Equal("pA", document.Settings.ActivePresetId!, "不存在的当前预设应回落到第一个");
            Assert.Equal(PresetNormalizer.MinForegroundPollMs, document.Settings.ForegroundPollMs, "轮询间隔过小应被抬到下限");
            Assert.Equal(7, document.Settings.LogRetainDays, "保留天数非法（负数）应回到默认 7 天");
            Assert.Equal(0, document.Settings.TraceKeyCount, "负数记录条数应归零");
            Assert.True(warnings.Count >= 3, "每一处修正都要有警告");
        });

        yield return new TestCase("归一化：幂等 —— 第二次不再产生任何警告", () =>
        {
            var document = new PresetDocument();
            List<string> first = PresetNormalizer.Normalize(document);
            List<string> second = PresetNormalizer.Normalize(document);

            Assert.True(first.Count > 0, "第一次应当有修正");
            Assert.Equal(0, second.Count, "第二次不应再需要修正（幂等）");
        });

        yield return new TestCase("v3 文档 JSON 往返：presets/apps/settings/group 全部保真", () =>
        {
            var document = new PresetDocument
            {
                Generator = "test",
                Presets =
                {
                    new PresetEntry
                    {
                        Id = "pA", Name = "日常",
                        Apps =
                        {
                            new AppSetEntry { Id = "a0", Name = "default", IsDefault = true },
                            new AppSetEntry
                            {
                                Id = "a1", Name = "浏览器", Match = { "chrome", "msedge" },
                                Macros =
                                {
                                    new MacroEntry
                                    {
                                        Id = "m1", Name = "截图", Enabled = false, Group = "截图",
                                        Trigger = new TriggerEntry { Mode = "sequence", Hotkey = "ctrl+alt+s", PartialMatch = false, BlockOriginal = true, SequenceTimeoutMs = 1500 },
                                        Action = new ActionEntry { Id = "text", Parameters = { ["text"] = System.Text.Json.JsonSerializer.SerializeToElement("hello") } },
                                    },
                                },
                            },
                        },
                    },
                },
                Settings = new SettingsEntry { ActivePresetId = "pA", ForegroundPollMs = 500, TraceKeyCount = 25, TraceRawCount = 40, LogVerbose = true },
            };

            string json = JsonSerializer.Serialize(document);
            ConfigReadResult result = ConfigDocumentReader.Read(json, "test");

            Assert.True(result.IsUsable, "自己写出的文档必须能读回来");
            PresetDocument back = result.Document!;
            Assert.Equal("pA", back.Settings.ActivePresetId!, "activePresetId 保真");
            Assert.Equal(500, back.Settings.ForegroundPollMs, "轮询间隔保真");
            Assert.Equal(25, back.Settings.TraceKeyCount, "traceKeyCount 保真");
            Assert.Equal(2, back.Presets[0].Apps.Count, "两个应用套都保真");
            Assert.SequenceEqual(new[] { "chrome", "msedge" }, back.Presets[0].Apps[1].Match, "匹配项保真");
            Assert.Equal("截图", back.Presets[0].Apps[1].Macros[0].Group!, "分组字段保真");
            Assert.False(back.Presets[0].Apps[1].Macros[0].Enabled, "启用状态保真");
            Assert.Equal(1500, back.Presets[0].Apps[1].Macros[0].Trigger.SequenceTimeoutMs, "序列超时保真");
            Assert.Equal("hello", back.Presets[0].Apps[1].Macros[0].Action.Get("text"), "动作参数保真");
            Assert.Equal("pA", back.ActivePreset()!.Id, "ActivePreset() 应找到当前预设");
        });

        yield return new TestCase("v2 文档仍然能按老结构解析（迁移输入不能因为加了 v3 而失效）", () =>
        {
            string v2Json = """
            { "version": 2,
              "macros": [ { "id": "m1", "name": "x", "enabled": true,
                            "trigger": { "mode": "all", "hotkey": "ctrl+1", "partialMatch": true },
                            "action": { "id": "key_map", "parameters": { "target": "ctrl+2" } } } ] }
            """;

            ConfigReadResult result = ConfigDocumentReader.Read(v2Json);

            Assert.True(result.IsUsable, "v2 必须仍可解析");
            Assert.Equal(2, result.Version, "版本号应读为 2");
            Assert.Equal("ctrl+2", result.Document!.Presets[0].Apps[0].Macros[0].Action.Get("target"), "v2 参数应完整迁移");
        });
    }
}
