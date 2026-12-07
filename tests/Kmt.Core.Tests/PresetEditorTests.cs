using Kmt.Core.Config;

namespace Kmt.Core.Tests;

/// <summary>
/// 编辑操作的零依赖单测。这些规则（一个 default 套、default 不参与匹配、不能删掉最后一个顶层、
/// 进程名归一化、整组启停、搜索口径）是界面的行为契约 —— 放在 Core 就是为了能这样逐条钉死，
/// 而不是靠"点一下看看会不会崩"。
/// </summary>
internal static class PresetEditorTests
{
    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("编辑：新建顶层自带一个 default 套（否则这个顶层没有宏容器）", () =>
        {
            PresetDocument document = Sample();
            PresetEntry preset = PresetEditor.AddPreset(document, "直播");

            Assert.Equal(3, document.Presets.Count, "应多出一个顶层");
            Assert.Equal(1, preset.Apps.Count, "新顶层应自带一个应用套");
            Assert.True(preset.Apps[0].IsDefault, "自带的那个必须是 default 套");
            Assert.True(preset.DefaultAppSet() is not null, "DefaultAppSet 必须能找到它");
        });

        yield return new TestCase("编辑：不能删掉最后一个顶层（那会变成没有宏，很难救回来）", () =>
        {
            PresetDocument document = Sample();
            Assert.True(PresetEditor.RemovePreset(document, "preset-b"), "有两个顶层时应能删掉一个");
            Assert.Equal(1, document.Presets.Count, "应只剩一个顶层");

            Assert.False(PresetEditor.RemovePreset(document, "preset-a"), "最后一个顶层不允许删除");
            Assert.Equal(1, document.Presets.Count, "被拒绝后数量不变");
        });

        yield return new TestCase("编辑：删掉当前生效的顶层 → 生效项自动落到剩下的第一个", () =>
        {
            PresetDocument document = Sample();
            Assert.Equal("preset-b", document.Settings.ActivePresetId ?? "", "前置：当前生效的是 preset-b");

            PresetEditor.RemovePreset(document, "preset-b");
            Assert.Equal("preset-a", document.Settings.ActivePresetId ?? "", "应自动改到剩下的顶层，不能指向已删除的 id");
        });

        yield return new TestCase("编辑：default 套不能删、改 default 归属会清掉原 default 的匹配名单", () =>
        {
            PresetDocument document = Sample();
            PresetEntry preset = document.FindPreset("preset-a")!;

            Assert.False(PresetEditor.RemoveAppSet(document, "preset-a", "appset-a-default"), "default 套不允许删除");

            // 把 CAD 套设为 default：它自己的匹配名单要清空，原 default 让位。
            Assert.True(PresetEditor.SetDefaultAppSet(document, "preset-a", "appset-a-sw"), "应能改 default 归属");
            Assert.Equal("appset-a-sw", preset.DefaultAppSet()!.Id, "default 应换到 appset-a-sw");
            Assert.Equal(0, preset.DefaultAppSet()!.Match.Count, "default 套不参与匹配，名单必须清空");
            Assert.Equal(1, preset.Apps.Count(a => a.IsDefault), "default 必须唯一");
        });

        yield return new TestCase("编辑：设置匹配名单会归一化进程名并去重（去目录、去 .exe、忽略大小写）", () =>
        {
            PresetDocument document = Sample();
            PresetEditor.SetAppSetMatch(document, "preset-a", "appset-a-sw",
                new[] { @"C:\Program Files\CAD\CADAPP.exe", "cadapp", "  eda-pro.EXE ", "" });

            AppSetEntry app = PresetEditor.FindAppSet(document.FindPreset("preset-a")!, "appset-a-sw")!;

            Assert.SequenceEqual(new[] { "CADAPP", "eda-pro" }, app.Match,
                "应去目录/去扩展名/去重/去空（保留首个的大小写）");
        });

        yield return new TestCase("编辑：default 套不允许有匹配名单（设置了也保持为空）", () =>
        {
            PresetDocument document = Sample();
            PresetEditor.SetAppSetMatch(document, "preset-a", "appset-a-default", new[] { "notepad" });

            AppSetEntry app = PresetEditor.FindAppSet(document.FindPreset("preset-a")!, "appset-a-default")!;
            Assert.Equal(0, app.Match.Count, "default 套的匹配名单必须为空");
        });

        yield return new TestCase("编辑：复制宏给新 id、插在原宏之后、名字带副本、参数是深拷贝", () =>
        {
            PresetDocument document = Sample();
            AppSetEntry app = PresetEditor.FindAppSet(document.FindPreset("preset-a")!, "appset-a-default")!;
            MacroEntry original = app.Macros[0];
            original.Action.Set("text", "原文");

            MacroEntry copy = PresetEditor.DuplicateMacro(document, "preset-a", "appset-a-default", original.Id)!;

            Assert.Equal(2, app.Macros.Count, "应多出一个宏");
            Assert.Equal(1, app.Macros.IndexOf(copy), "副本应紧跟原宏");
            Assert.NotEqual(original.Id, copy.Id, "副本必须有新 id（id 相同会被当成同一个宏）");
            Assert.True(copy.Name.Contains("副本"), $"名字应带副本：{copy.Name}");

            copy.Action.Set("text", "改过的");
            Assert.Equal("原文", original.Action.Get("text"), "改副本不能影响原宏（参数必须是深拷贝）");
        });

        yield return new TestCase("编辑：整组启用/停用只动该组，返回改动条数", () =>
        {
            PresetDocument document = Sample();
            AppSetEntry app = PresetEditor.FindAppSet(document.FindPreset("preset-a")!, "appset-a-default")!;

            PresetEditor.AddMacro(document, "preset-a", "appset-a-default", "组里的第二个");
            app.Macros[0].Group = "截图";
            app.Macros[1].Group = "截图";
            app.Macros[0].Enabled = true;
            app.Macros[1].Enabled = true;

            int disabled = PresetEditor.SetGroupEnabled(document, "preset-a", "appset-a-default", "截图", false);
            Assert.Equal(2, disabled, "应停用该组的两条宏");
            Assert.True(app.Macros.All(m => !m.Enabled), "该组应全部停用");

            int again = PresetEditor.SetGroupEnabled(document, "preset-a", "appset-a-default", "截图", false);
            Assert.Equal(0, again, "已经是停用状态时应报告 0 处改动");

            Assert.Equal(0, PresetEditor.SetGroupEnabled(document, "preset-a", "appset-a-default", "不存在的组", false),
                "不存在的分组应报告 0");
        });

        yield return new TestCase("编辑：搜索命中名称/热键/动作/分组/动作参数，且能限定只看当前应用套", () =>
        {
            PresetDocument document = Sample();
            PresetEntry preset = document.FindPreset("preset-a")!;

            PresetEditor.AddMacro(document, "preset-a", "appset-a-default", "截图到文件");
            MacroEntry shot = preset.Apps[0].Macros[^1];
            shot.Group = "截图";
            shot.Trigger!.Hotkey = "ctrl+alt+s";

            PresetEditor.AddMacro(document, "preset-a", "appset-a-sw", "SW 专属");
            MacroEntry sw = preset.Apps[1].Macros[^1];
            sw.Action!.Set("text", "cad-专用");

            Assert.Equal(1, PresetEditor.Search(preset, "appset-a-default", "截图").Count, "按分组名应只命中一条");
            Assert.Equal(1, PresetEditor.Search(preset, "appset-a-default", "ctrl+alt+s").Count, "按热键应命中");
            Assert.Equal(1, PresetEditor.Search(preset, null, "cad-专用").Count,
                "按动作参数正文应命中（appSetId = null 表示跨应用套搜索）");
            Assert.Equal(0, PresetEditor.Search(preset, "appset-a-default", "cad-专用").Count,
                "限定当前应用套时不该命中别的套的宏");
            Assert.Equal(1, PresetEditor.Search(preset, "appset-a-sw", "cad-专用").Count,
                "限定到 SW 套时应当命中");
            Assert.Equal(0, PresetEditor.Search(preset, "appset-a-default", "完全不存在的词").Count, "搜不到就是 0");
        });

        yield return new TestCase("编辑：新条目 id 互不相同（id 撞车等于改到别人的东西）", () =>
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < 200; i++) ids.Add(ConfigIds.New("macro"));

            Assert.Equal(200, ids.Count, "200 次生成不应重复");
            Assert.True(ids.All(id => id.StartsWith("macro-", StringComparison.Ordinal)), "应带前缀便于读日志");
        });

        yield return new TestCase("编辑：序列化只有一处口径（落盘/GetState/界面提交用同一份 JSON）", () =>
        {
            PresetDocument document = Sample();
            string json = PresetDocumentJson.Serialize(document);

            ConfigReadResult read = ConfigDocumentReader.Read(json);
            Assert.True(read.IsUsable, "自己序列化出来的文档必须能被自己读回：" + read.Error);
            Assert.Equal(PresetDocument.CurrentVersion, read.Document!.Version, "版本号应保持当前版本");
            Assert.Equal(document.Presets.Count, read.Document.Presets.Count, "往返后顶层数量应一致");
            Assert.Equal(document.Presets[0].Apps.Count, read.Document.Presets[0].Apps.Count, "往返后应用套数量应一致");
        });

        yield return new TestCase("编辑：首次把热键设成多步顺序宏 → 默认严格（非完全匹配=关）", () =>
        {
            MacroEntry macro = NewMacro(mode: "sequence");

            PresetEditor.SetHotkey(macro, "shift+win+copilot+m+c");

            Assert.Equal("shift+win+copilot+m+c", macro.Trigger.Hotkey, "热键文本要写进去");
            Assert.False(macro.Trigger.PartialMatch,
                "多步顺序宏默认严格 —— 使用者每次手动取消那个勾，就是这个默认值该干的事");
        });

        yield return new TestCase("编辑：单步顺序宏与全按宏维持宽松（只有多步顺序宏才改成严格）", () =>
        {
            MacroEntry single = NewMacro(mode: "sequence");
            PresetEditor.SetHotkey(single, "ctrl+m");
            Assert.True(single.Trigger.PartialMatch, "单步顺序宏按宽松处理（与全按宏一致）");

            MacroEntry chord = NewMacro(mode: "all");
            PresetEditor.SetHotkey(chord, "ctrl+alt+m");
            Assert.True(chord.Trigger.PartialMatch, "全按宏的默认值不变");

            MacroEntry bad = NewMacro(mode: "sequence");
            PresetEditor.SetHotkey(bad, "ctrl+没有这个键");
            Assert.True(bad.Trigger.PartialMatch, "解析不了的热键不乱改开关");
        });

        yield return new TestCase("编辑：已经有热键的宏再改热键，不许替他改那个开关", () =>
        {
            MacroEntry macro = NewMacro(mode: "sequence");
            PresetEditor.SetHotkey(macro, "shift+win+copilot+m+c");
            Assert.False(macro.Trigger.PartialMatch, "前置：首次设置后是严格");

            macro.Trigger.PartialMatch = true;                     // 使用者自己改成宽松
            PresetEditor.SetHotkey(macro, "shift+win+copilot+m+c+o");

            Assert.True(macro.Trigger.PartialMatch, "后续改热键必须保留使用者的显式选择");
        });

        yield return new TestCase("编辑：批量设置分组只改传进来的那几条，并如实回报改动条数", () =>
        {
            PresetDocument document = GroupSample();

            int changed = PresetEditor.SetMacroGroup(document, "preset-g", "appset-g1", new[] { "g1", "g3" }, "新组");
            Assert.Equal(2, changed, "两条选中都该被改到");
            Assert.Equal("新组", Find(document, "g1").Group, "g1 要改成新组");
            Assert.Equal("新组", Find(document, "g3").Group, "g3 要改成新组");
            Assert.Equal("open_app", Find(document, "g2").Group, "没传进来的 g2 不许动");

            Assert.Equal(0, PresetEditor.SetMacroGroup(document, "preset-g", "appset-g1", new[] { "g1" }, "新组"),
                "已经就是这个分组 → 回报 0（界面据此不报数）");
            Assert.Equal(1, PresetEditor.SetMacroGroup(document, "preset-g", "appset-g1", new[] { "g2" }, ""),
                "空串＝不分组");
            Assert.Equal("", Find(document, "g2").Group, "g2 的分组应被清空");

            Assert.Equal(0, PresetEditor.SetMacroGroup(document, "preset-g", "appset-g1", Array.Empty<string>(), "x"),
                "没给任何 id → 0");
            Assert.Equal(0, PresetEditor.SetMacroGroup(document, "preset-g", "appset-不存在", new[] { "g1" }, "x"),
                "应用套不存在 → 0（不抛异常）");
            Assert.Equal(1, PresetEditor.SetMacroGroup(document, "preset-g", "appset-g1", new[] { "G1" }, "大小写"),
                "id 比较忽略大小写：界面传进来的 id 不该因为大小写不匹配就被漏掉");
        });

        yield return new TestCase("编辑：AllGroups 给出整份配置用过的分组名（跨应用套、去空、去重、排序）", () =>
        {
            IReadOnlyList<string> groups = PresetEditor.AllGroups(GroupSample());

            Assert.Equal("aaa,open_app,zzz", string.Join(",", groups),
                "右栏那个下拉要的是整份配置的分组名（跨应用套、去掉空串、去重、按名排序）");
        });
    }

    private static MacroEntry Find(PresetDocument document, string id) =>
        document.Presets.SelectMany(p => p.Apps).SelectMany(a => a.Macros)
            .First(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>带分组的夹具：两个应用套、五个宏，分组名故意跨应用套重复。</summary>
    private static PresetDocument GroupSample()
    {
        const string json = """
            {
              "version": 3,
              "generator": "test",
              "presets": [
                {
                  "id": "preset-g",
                  "name": "分组夹具",
                  "apps": [
                    { "id": "appset-g1", "name": "默认", "isDefault": true, "match": [], "macros": [
                      { "id": "g1", "name": "一", "group": "open_app", "trigger": { "mode": "all", "hotkey": "ctrl+f1" },
                        "action": { "id": "text", "parameters": { "text": "1" } } },
                      { "id": "g2", "name": "二", "group": "open_app", "trigger": { "mode": "all", "hotkey": "ctrl+f2" },
                        "action": { "id": "text", "parameters": { "text": "2" } } },
                      { "id": "g3", "name": "三", "group": "zzz", "trigger": { "mode": "all", "hotkey": "ctrl+f3" },
                        "action": { "id": "text", "parameters": { "text": "3" } } }
                    ] },
                    { "id": "appset-g2", "name": "别的套", "isDefault": false, "match": ["APP"], "macros": [
                      { "id": "g4", "name": "四", "group": "aaa", "trigger": { "mode": "all", "hotkey": "ctrl+f4" },
                        "action": { "id": "text", "parameters": { "text": "4" } } },
                      { "id": "g5", "name": "五", "trigger": { "mode": "all", "hotkey": "ctrl+f5" },
                        "action": { "id": "text", "parameters": { "text": "5" } } }
                    ] }
                  ]
                }
              ],
              "settings": { "activePresetId": "preset-g", "foregroundPollMs": 300 }
            }
            """;

        ConfigReadResult result = ConfigDocumentReader.Read(json, "test");
        Assert.True(result.IsUsable, "分组夹具必须可读：" + result.Error);
        return result.Document!;
    }

    /// <summary>一条新建的宏（热键还是空的，跟界面上点「新建」得到的一样）。</summary>
    private static MacroEntry NewMacro(string mode) => new()
    {
        Id = "macro-new",
        Name = "新建宏",
        Trigger = new TriggerEntry { Mode = mode, Hotkey = "", PartialMatch = true },
        Action = new ActionEntry { Id = "text" },
    };

    private static PresetDocument Sample()
    {
        const string json = """
            {
              "version": 3,
              "generator": "test",
              "presets": [
                {
                  "id": "preset-a",
                  "name": "日常",
                  "apps": [
                    { "id": "appset-a-default", "name": "默认", "isDefault": true, "match": [], "macros": [
                      { "id": "m-a1", "name": "A 默认宏", "enabled": true,
                        "trigger": { "mode": "all", "hotkey": "ctrl+alt+f11", "partialMatch": true },
                        "action": { "id": "text", "parameters": { "text": "a1" } } }
                    ] },
                    { "id": "appset-a-sw", "name": "CAD", "isDefault": false, "match": ["CADAPP"], "macros": [] }
                  ]
                },
                {
                  "id": "preset-b",
                  "name": "游戏",
                  "apps": [
                    { "id": "appset-b-default", "name": "默认", "isDefault": true, "match": [], "macros": [] }
                  ]
                }
              ],
              "settings": { "activePresetId": "preset-b", "foregroundPollMs": 300 }
            }
            """;

        ConfigReadResult result = ConfigDocumentReader.Read(json, "test");
        Assert.True(result.IsUsable, "测试文档必须可读：" + result.Error);
        return result.Document!;
    }
}
