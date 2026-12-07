using Kmt.Contracts.Actions;
using Kmt.Core.Config;

namespace Kmt.Core.Tests;

/// <summary>
/// 宏列表的重排（拖动用）。顺序在运行期是有意义的：触发条件完全相同时取列表靠前者，
/// 所以这里要钉住"移动之后数组到底长什么样"，而不是"有没有调用过某个方法"。
/// </summary>
internal static class MacroReorderTests
{
    private static MacroEntry Macro(string id) => new()
    {
        Id = id,
        Name = id,
        Trigger = new TriggerEntry { Mode = "all", Hotkey = "ctrl+alt+" + id },
        Action = new ActionEntry { Id = "text", Parameters = new ActionParameters() },
    };

    private static (PresetDocument Document, AppSetEntry App) Started(params string[] ids)
    {
        var app = new AppSetEntry { Id = "appset-default", Name = "default", IsDefault = true };
        foreach (string id in ids) app.Macros.Add(Macro(id));

        var preset = new PresetEntry { Id = "preset-default", Name = "默认配置" };
        preset.Apps.Add(app);

        var document = new PresetDocument();
        document.Presets.Add(preset);
        document.Settings.ActivePresetId = "preset-default";
        return (document, app);
    }

    private static string Order(AppSetEntry app) => string.Join(",", app.Macros.Select(m => m.Id));

    private static int Move(PresetDocument document, string id, int targetIndex) =>
        PresetEditor.MoveMacros(document, "preset-default", "appset-default", new[] { id }, targetIndex);

    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("重排：把第一条拖到最后 → 顺序正确", () =>
        {
            var (document, app) = Started("a", "b", "c");

            Assert.True(Move(document, "a", 3) == 1, "应当移动 1 条");
            Assert.True(Order(app) == "b,c,a", $"实际 {Order(app)}");
        });

        yield return new TestCase("重排：把最后一条拖到最前 → 顺序正确", () =>
        {
            var (document, app) = Started("a", "b", "c");

            Assert.True(Move(document, "c", 0) == 1, "应当移动 1 条");
            Assert.True(Order(app) == "c,a,b", $"实际 {Order(app)}");
        });

        yield return new TestCase("重排：往前拖时目标下标要补偿（拖到中间不挪位）", () =>
        {
            var (document, app) = Started("a", "b", "c", "d");

            // 把 a 拖到 c 之前：目标是"下标 2 之前"，a 自己原本在下标 0 → 补偿后插到 1
            Assert.True(Move(document, "a", 2) == 1, "应当移动 1 条");
            Assert.True(Order(app) == "b,a,c,d", $"实际 {Order(app)}");
        });

        yield return new TestCase("重排：多选整体移动（保持它们之间的相对顺序）", () =>
        {
            var (document, app) = Started("a", "b", "c", "d", "e");

            int moved = PresetEditor.MoveMacros(document, "preset-default", "appset-default",
                new[] { "b", "d" }, 5);

            Assert.True(moved == 2, $"应当移动 2 条（实际 {moved}）");
            Assert.True(Order(app) == "a,c,e,b,d", $"实际 {Order(app)}");
        });

        yield return new TestCase("重排：越界的目标下标会被夹到合法范围（拖到列表外不丢宏）", () =>
        {
            var (document, app) = Started("a", "b");

            Assert.True(Move(document, "a", 999) == 1, "应当移动 1 条");
            Assert.True(Order(app) == "b,a", $"实际 {Order(app)}");

            Assert.True(Move(document, "b", -5) == 1, "负数目标也应当被夹住");
            Assert.True(Order(app) == "b,a", $"实际 {Order(app)}");
        });

        yield return new TestCase("重排：不存在的 id 不动任何东西", () =>
        {
            var (document, app) = Started("a", "b");

            Assert.True(Move(document, "nope", 0) == 0, "不存在的宏应当移动 0 条");
            Assert.True(Order(app) == "a,b", $"顺序不该变（实际 {Order(app)}）");
        });
    }
}
