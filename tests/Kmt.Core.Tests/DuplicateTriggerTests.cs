using Kmt.Contracts.Actions;
using Kmt.Core.Config;

namespace Kmt.Core.Tests;

/// <summary>
/// "触发条件完全相同"的扫描（保存时提示用）。
///
/// 口径必须与运行期一致：完全相同的键集合/步骤序列才算冲突（运行期只能取列表靠前者）；
/// 而**互相包含**（前缀/子集）不算冲突 —— 那是运行期"最长优先"负责的事，是功能不是配置错误。
/// </summary>
internal static class DuplicateTriggerTests
{
    private static MacroEntry Macro(string id, string hotkey, string mode = "all", bool enabled = true) => new()
    {
        Id = id,
        Name = id,
        Enabled = enabled,
        Trigger = new TriggerEntry { Mode = mode, Hotkey = hotkey },
        Action = new ActionEntry { Id = "text", Parameters = new ActionParameters() },
    };

    private static PresetDocument Document(params MacroEntry[] macros)
    {
        var app = new AppSetEntry { Id = "appset-default", Name = "default", IsDefault = true };
        app.Macros.AddRange(macros);

        var preset = new PresetEntry { Id = "preset-default", Name = "默认配置" };
        preset.Apps.Add(app);

        var document = new PresetDocument();
        document.Presets.Add(preset);
        document.Settings.ActivePresetId = "preset-default";
        return document;
    }

    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("重复触发：全按模式下键集合完全相同 → 报冲突", () =>
        {
            var conflicts = DuplicateTriggerScan.Find(Document(
                Macro("m1", "ctrl+alt+m"),
                Macro("m2", "alt+ctrl+m")));      // 同一个组合、写法顺序不同

            Assert.True(conflicts.Count == 1, $"应当报 1 组冲突（实际 {conflicts.Count}）");
            Assert.True(conflicts[0].MacroNames.Count == 2, "这组里应当有两条宏");
        });

        yield return new TestCase("重复触发：顺序宏的步骤序列完全相同 → 报冲突", () =>
        {
            var conflicts = DuplicateTriggerScan.Find(Document(
                Macro("m1", "win+Lshift+copilot+m+c", "sequence"),
                Macro("m2", "win+Lshift+copilot+m+c", "sequence")));

            Assert.True(conflicts.Count == 1, $"应当报 1 组冲突（实际 {conflicts.Count}）");
        });

        yield return new TestCase("重复触发：**互相包含**不算冲突（那是运行期最长优先管的）", () =>
        {
            var conflicts = DuplicateTriggerScan.Find(Document(
                Macro("MC", "win+Lshift+copilot+m+c", "sequence"),
                Macro("comic", "win+Lshift+copilot+m+c+o+m+i+c", "sequence")));

            Assert.True(conflicts.Count == 0, $"前缀关系不该报冲突（实际 {conflicts.Count} 组）");
        });

        yield return new TestCase("重复触发：模式不同不算冲突（全按与顺序不是同一个条件）", () =>
        {
            var conflicts = DuplicateTriggerScan.Find(Document(
                Macro("m1", "ctrl+alt+m"),
                Macro("m2", "ctrl+alt+m", "sequence")));

            Assert.True(conflicts.Count == 0, $"模式不同不该报冲突（实际 {conflicts.Count} 组）");
        });

        yield return new TestCase("重复触发：停用的宏不参与（它不会被执行）", () =>
        {
            var conflicts = DuplicateTriggerScan.Find(Document(
                Macro("m1", "ctrl+alt+m"),
                Macro("m2", "ctrl+alt+m", enabled: false)));

            Assert.True(conflicts.Count == 0, $"只有一条启用时不该报冲突（实际 {conflicts.Count} 组）");
        });

        yield return new TestCase("重复触发：三条一样的宏报成一组，不同应用套分开报", () =>
        {
            var document = Document(
                Macro("m1", "ctrl+alt+m"),
                Macro("m2", "ctrl+alt+m"),
                Macro("m3", "ctrl+alt+m"));

            var second = new AppSetEntry { Id = "appset-two", Name = "另一个套" };
            second.Macros.Add(Macro("m4", "ctrl+alt+m"));
            second.Macros.Add(Macro("m5", "ctrl+alt+m"));
            document.Presets[0].Apps.Add(second);

            var conflicts = DuplicateTriggerScan.Find(document);

            Assert.True(conflicts.Count == 2, $"应当按应用套分开报 2 组（实际 {conflicts.Count}）");
            Assert.True(conflicts[0].MacroNames.Count == 3, "第一组应当有 3 条");
            Assert.True(conflicts[1].MacroNames.Count == 2, "第二组应当有 2 条");
        });
    }
}
