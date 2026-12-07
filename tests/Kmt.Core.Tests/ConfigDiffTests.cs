using Kmt.Core.Config;

namespace Kmt.Core.Tests;

/// <summary>
/// 配置差异的零依赖单测。M2b 的"整档替换 + 审计"完全靠它说清"这一保存到底改了什么"，
/// 所以它的口径必须钉死：只比语义（id 配对 + 规范化内容），不比文本。
/// </summary>
internal static class ConfigDiffTests
{
    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("差异：同一份文档（不同缩进/字段顺序）必须判为无改动", () =>
        {
            string a = Document();
            string b = Document().Replace("  ", "    ").Replace("\"isDefault\": true", "\"isDefault\":true");

            Assert.Equal(0, ConfigDiff.Compare(Doc(a), Doc(b)).Count, "格式差异不是改动（否则一次空保存会刷出几十行审计）");
        });

        yield return new TestCase("差异：新增宏 → 恰好一条 Added，路径带顶层/应用套/宏名", () =>
        {
            var changes = ConfigDiff.Compare(Doc(Document()), Doc(AddMacro(Document(), "appset-sw", Macro("m-new", "新宏", "ctrl+alt+f8"))));

            Assert.Equal(1, changes.Count, "只应报告一处改动");
            Assert.Equal(ConfigChangeKind.Added, changes[0].Kind, "应为新增");
            Assert.Equal("macro", changes[0].Scope, "作用域应为宏");
            Assert.True(changes[0].Path.Contains("CAD") && changes[0].Path.Contains("新宏"),
                $"路径要能直接读出来：{changes[0].Path}");
        });

        yield return new TestCase("差异：删除宏 → Removed；改热键 → Changed（不是增删）", () =>
        {
            var removed = ConfigDiff.Compare(Doc(AddMacro(Document(), "appset-sw", Macro("m-new", "新宏", "ctrl+alt+f8"))), Doc(Document()));
            Assert.Equal(1, removed.Count, "应报告一处改动");
            Assert.Equal(ConfigChangeKind.Removed, removed[0].Kind, "应为删除");

            var changed = ConfigDiff.Compare(Doc(Document()), Doc(Replace(Document(), "\"hotkey\": \"ctrl+alt+f10\"", "\"hotkey\": \"ctrl+alt+f9\"")));
            Assert.Equal(1, changed.Count, "只改热键应报告一处改动");
            Assert.Equal(ConfigChangeKind.Changed, changed[0].Kind, "应为修改");
            Assert.True(changed[0].Detail!.Contains("ctrl+alt+f9"), $"说明里要带新热键：{changed[0].Detail}");
        });

        yield return new TestCase("差异：只改宏显示名也算改动（路径用的是新名字，不能因此漏报）", () =>
        {
            var changes = ConfigDiff.Compare(Doc(Document()),
                Doc(Replace(Document(), "\"name\": \"SW 宏\"", "\"name\": \"CAD 宏\"")));

            Assert.Equal(1, changes.Count, "改名必须被记下来");
            Assert.Equal(ConfigChangeKind.Changed, changes[0].Kind, "应为修改");
            Assert.True(changes[0].Path.Contains("CAD 宏"), $"路径应指向新名字：{changes[0].Path}");
        });

        yield return new TestCase("差异：应用套的匹配名单与 default 归属变化都能被识别", () =>
        {
            var match = ConfigDiff.Compare(Doc(Document()),
                Doc(Replace(Document(), "\"match\": [\"CADAPP\"]", "\"match\": [\"CADAPP\", \"notepad\"]")));
            Assert.Equal(1, match.Count, "改匹配名单应报告一处改动");
            Assert.Equal("appset", match[0].Scope, "作用域应为应用套");

            // 把 default 从"默认"套挪到 CAD 套：两个应用套都应各记一笔修改。
            string swappedDefault = Replace(Replace(Document(),
                    "\"isDefault\": true, \"match\": []", "\"isDefault\": false, \"match\": []"),
                "\"isDefault\": false, \"match\": [\"CADAPP\"]", "\"isDefault\": true, \"match\": []");

            var changes = ConfigDiff.Compare(Doc(Document()), Doc(swappedDefault));
            Assert.Equal(2, changes.Count(c => c.Scope == "appset" && c.Kind == ConfigChangeKind.Changed),
                "default 归属换了，两个应用套都必须被记下来");
        });

        yield return new TestCase("差异：新增整个顶层宏配置 → 顶层与其下应用套/宏都各自记账", () =>
        {
            string withPreset = Replace(Document(), "  ],\n  \"settings\"", """
              ,
              {
                "id": "preset-game",
                "name": "游戏",
                "apps": [
                  { "id": "appset-game-default", "name": "默认", "isDefault": true, "match": [], "macros": [] },
                  { "id": "appset-game-wow", "name": "魔兽", "isDefault": false, "match": ["Wow"], "macros": [
                    { "id": "m-wow", "name": "爆发", "enabled": true,
                      "trigger": { "mode": "all", "hotkey": "ctrl+alt+f7", "partialMatch": true },
                      "action": { "id": "text", "parameters": { "text": "burst" } } }
                  ] }
                ]
              }
              ],
              "settings"
            """);

            var changes = ConfigDiff.Compare(Doc(Document()), Doc(withPreset));

            Assert.True(changes.Any(c => c.Scope == "preset" && c.Kind == ConfigChangeKind.Added), "应报告新增顶层宏配置");
            Assert.Equal(2, changes.Count(c => c.Scope == "appset" && c.Kind == ConfigChangeKind.Added), "两个新应用套都要记账");
            Assert.Equal(1, changes.Count(c => c.Scope == "macro" && c.Kind == ConfigChangeKind.Added), "新宏要记账");
        });

        yield return new TestCase("差异：全局设置逐项比较（改前台探测间隔只报这一项）", () =>
        {
            var changes = ConfigDiff.Compare(Doc(Document()),
                Doc(Replace(Document(), "\"foregroundPollMs\": 200", "\"foregroundPollMs\": 500")));

            Assert.Equal(1, changes.Count, "只应报告一处改动");
            Assert.Equal("settings", changes[0].Scope, "作用域应为全局设置");
            Assert.True(changes[0].Path.Contains("前台探测间隔"), $"路径要能读：{changes[0].Path}");
            Assert.True(changes[0].Detail!.Contains("500"), $"说明里要带新值：{changes[0].Detail}");
        });

        yield return new TestCase("差异：没有旧文档（首次写入）时全部按新增记账", () =>
        {
            var changes = ConfigDiff.Compare(null, Doc(Document()));

            Assert.True(changes.Count > 0, "首次写入必须留下改动痕迹");
            Assert.True(changes.All(c => c.Kind == ConfigChangeKind.Added), "旧文档不存在时不该出现修改/删除");
        });

        yield return new TestCase("差异：应用套顺序调换仍是同一份配置（按 id 配对，不受列表顺序影响）", () =>
        {
            var changes = ConfigDiff.Compare(Doc(Document()), Doc(ReversedDocument()));

            Assert.Equal(0, changes.Count, "按 id 配对的比较不应受列表顺序影响");
        });
    }

    private static PresetDocument Doc(string json)
    {
        ConfigReadResult result = ConfigDocumentReader.Read(json, "test");
        Assert.True(result.IsUsable, $"测试文档必须可读：{result.Error}");
        return result.Document!;
    }

    /// <summary>
    /// 测试文档。**行尾统一成 LF**：原始字符串字面量里的换行跟随检出时的行尾
    /// （core.autocrlf=true 的工作树里是 CRLF），而下面的用例是按 <c>"  ],\n  \"settings\""</c>
    /// 这种片段去找锚点的 —— 不统一的话，同一个仓库换个行尾设置就会出现"夹具里找不到锚点"这种
    /// 与代码毫无关系的红灯（实测：CRLF 工作树上这条用例必红，LF 工作树上正常）。
    /// </summary>
    private static string Document() => """
        {
          "version": 3,
          "generator": "test",
          "presets": [
            {
              "id": "preset-default",
              "name": "日常",
              "apps": [
                { "id": "appset-default", "name": "默认", "isDefault": true, "match": [], "macros": [
                  { "id": "m-default", "name": "默认宏", "enabled": true,
                    "trigger": { "mode": "all", "hotkey": "ctrl+alt+f11", "partialMatch": true },
                    "action": { "id": "text", "parameters": { "text": "default" } } }
                ] },
                { "id": "appset-sw", "name": "CAD", "isDefault": false, "match": ["CADAPP"], "macros": [
                  { "id": "m-sw", "name": "SW 宏", "enabled": true,
                    "trigger": { "mode": "all", "hotkey": "ctrl+alt+f10", "partialMatch": true },
                    "action": { "id": "text", "parameters": { "text": "cad" } } }
                ] }
              ]
            }
          ],
          "settings": { "activePresetId": "preset-default", "foregroundPollMs": 200 }
        }
        """.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>与 <see cref="Document"/> 语义相同，只是两个应用套的顺序对调。</summary>
    private static string ReversedDocument() => """
        {
          "version": 3,
          "generator": "test",
          "presets": [
            {
              "id": "preset-default",
              "name": "日常",
              "apps": [
                { "id": "appset-sw", "name": "CAD", "isDefault": false, "match": ["CADAPP"], "macros": [
                  { "id": "m-sw", "name": "SW 宏", "enabled": true,
                    "trigger": { "mode": "all", "hotkey": "ctrl+alt+f10", "partialMatch": true },
                    "action": { "id": "text", "parameters": { "text": "cad" } } }
                ] },
                { "id": "appset-default", "name": "默认", "isDefault": true, "match": [], "macros": [
                  { "id": "m-default", "name": "默认宏", "enabled": true,
                    "trigger": { "mode": "all", "hotkey": "ctrl+alt+f11", "partialMatch": true },
                    "action": { "id": "text", "parameters": { "text": "default" } } }
                ] }
              ]
            }
          ],
          "settings": { "activePresetId": "preset-default", "foregroundPollMs": 200 }
        }
        """;

    private static string Macro(string id, string name, string hotkey) => $$"""
        { "id": "{{id}}", "name": "{{name}}", "enabled": true,
          "trigger": { "mode": "all", "hotkey": "{{hotkey}}", "partialMatch": true },
          "action": { "id": "text", "parameters": { "text": "new" } } }
        """;

    private static string AddMacro(string document, string appSetId, string macro)
    {
        string anchor = $"\"id\": \"{appSetId}\"";
        int index = document.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(index >= 0, $"测试文档里应存在应用套 {appSetId}");

        int macrosStart = document.IndexOf("\"macros\": [", index, StringComparison.Ordinal) + "\"macros\": [".Length;
        return document[..macrosStart] + "\n                  " + macro + "," + document[macrosStart..];
    }

    private static string Replace(string document, string oldValue, string newValue)
    {
        Assert.True(document.Contains(oldValue, StringComparison.Ordinal), $"测试文档应包含：{oldValue}");
        return document.Replace(oldValue, newValue, StringComparison.Ordinal);
    }
}
