using Kmt.Core.Config;

namespace Kmt.Core.Tests;

/// <summary>
/// 「当前用哪个应用套」的判定：匹配优先级、default 兜底、手动锁定、切换顶层后锁定失效。
/// 这些是纯逻辑，按 M2b 验收判据③必须完全脱离界面与 Win32 被验证。
/// </summary>
internal static class PresetResolverTests
{
    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("匹配：按声明顺序取首个命中，default 套不参与匹配", () =>
        {
            PresetEntry preset = BuildPreset(
                ("a0", "default", true, Array.Empty<string>()),
                ("a1", "chrome", false, new[] { "chrome" }),
                ("a2", "浏览器", false, new[] { "chrome", "msedge" }));

            AppSetSelection? hit = PresetResolver.Resolve(preset, "chrome");
            Assert.Equal("a1", hit!.Value.AppSetId, "先声明的应用套优先（次序即优先级）");
            Assert.Equal("chrome", hit.Value.MatchedProcess!, "应记录命中的进程名");
            Assert.False(hit.Value.Locked, "自动命中不算锁定");
            Assert.False(hit.Value.IsDefaultAppSet, "命中的不是 default 套");
        });

        yield return new TestCase("匹配：进程名忽略大小写、忽略目录与 .exe 后缀", () =>
        {
            PresetEntry preset = BuildPreset(
                ("a0", "default", true, Array.Empty<string>()),
                ("a1", "浏览器", false, new[] { "Chrome" }));

            foreach (string foreground in new[]
                     {
                         "chrome.exe",
                         "CHROME",
                         @"C:\Program Files\Google\Chrome\chrome.exe",
                         "  chrome  ",
                     })
            {
                AppSetSelection? hit = PresetResolver.Resolve(preset, foreground);
                Assert.Equal("a1", hit!.Value.AppSetId, $"应当命中：{foreground}");
            }
        });

        yield return new TestCase("匹配：都没命中 → 落在该顶层的 default 套", () =>
        {
            PresetEntry preset = BuildPreset(
                ("a0", "default", true, Array.Empty<string>()),
                ("a1", "chrome", false, new[] { "chrome" }));

            AppSetSelection? miss = PresetResolver.Resolve(preset, "notepad");
            Assert.Equal("a0", miss!.Value.AppSetId, "未命中应走 default 套");
            Assert.True(miss.Value.IsDefaultAppSet, "应标记为 default 套");
            Assert.True(miss.Value.MatchedProcess is null, "未命中时不应报告命中进程");

            // 前台进程未知（尚未探测出来）也应当走 default，而不是随便挑一个。
            AppSetSelection? unknown = PresetResolver.Resolve(preset, null);
            Assert.Equal("a0", unknown!.Value.AppSetId, "前台未知时走 default");
        });

        yield return new TestCase("匹配：没有 default 标记时退回第一个应用套（手改配置的兜底）", () =>
        {
            PresetEntry preset = BuildPreset(
                ("a1", "chrome", false, new[] { "chrome" }),
                ("a2", "editor", false, new[] { "code" }));

            AppSetSelection? miss = PresetResolver.Resolve(preset, "notepad");
            Assert.Equal("a1", miss!.Value.AppSetId, "没有 default 时退回第一个应用套");
        });

        yield return new TestCase("锁定：手动选中的应用套优先于自动匹配，并在切换顶层后失效", () =>
        {
            PresetDocument document = BuildDocument("pA", "日常", ("a0", "default", true, Array.Empty<string>()), ("a1", "chrome", false, new[] { "chrome" }), ("a2", "调试", false, Array.Empty<string>()));

            var lockToDebug = new AppSetLock("pA", "a2");
            AppSetSelection? locked = PresetResolver.Resolve(document, "chrome", lockToDebug);
            Assert.Equal("a2", locked!.Value.AppSetId, "锁定时即使前台是 chrome 也不切走");
            Assert.True(locked.Value.Locked, "应标记为锁定");

            // 切到另一个顶层预设后，旧锁定自动失效
            document.Presets.Add(new PresetEntry { Id = "pB", Name = "游戏", Apps = { new AppSetEntry { Id = "b0", Name = "default", IsDefault = true } } });
            document.Settings.ActivePresetId = "pB";
            AppSetSelection? afterSwitch = PresetResolver.Resolve(document, "chrome", lockToDebug);
            Assert.Equal("b0", afterSwitch!.Value.AppSetId, "切换顶层后应回到新顶层的判定");
            Assert.False(afterSwitch.Value.Locked, "旧锁定不应跨顶层生效");

            // 锁定的应用套被删掉后也应回到自动
            document.Settings.ActivePresetId = "pA";
            AppSetSelection? afterDelete = PresetResolver.Resolve(document, "notepad", new AppSetLock("pA", "已删除的套"));
            Assert.Equal("a0", afterDelete!.Value.AppSetId, "锁定目标不存在时回到自动判定");
            Assert.False(afterDelete.Value.Locked, "无效锁定不算锁定");
        });

        yield return new TestCase("锁定有效性：IsLockStillValid 只认「当前预设内真实存在」的锁定", () =>
        {
            PresetEntry preset = BuildPreset(("a0", "default", true, Array.Empty<string>()), ("a1", "chrome", false, new[] { "chrome" }));

            Assert.True(PresetResolver.IsLockStillValid(new AppSetLock("pA", "a1"), preset), "同一预设内的锁定有效");
            Assert.False(PresetResolver.IsLockStillValid(new AppSetLock("pB", "a1"), preset), "别的预设的锁定无效");
            Assert.False(PresetResolver.IsLockStillValid(new AppSetLock("pA", "不存在"), preset), "指向不存在应用套的锁定无效");
            Assert.False(PresetResolver.IsLockStillValid(null, preset), "没有锁定当然无效");
        });

        yield return new TestCase("顶层预设：activePresetId 决定用哪个预设，缺失时回落到第一个", () =>
        {
            PresetDocument document = BuildDocument("pB", "游戏", ("b0", "default", true, Array.Empty<string>()));
            document.Presets.Insert(0, new PresetEntry { Id = "pA", Name = "日常", Apps = { new AppSetEntry { Id = "a0", Name = "default", IsDefault = true } } });

            Assert.Equal("pB", document.ActivePreset()!.Id, "按 activePresetId 找当前预设");

            document.Settings.ActivePresetId = null;
            Assert.Equal("pA", document.ActivePreset()!.Id, "没有指定时回落到第一个预设");

            var empty = new PresetDocument();
            Assert.True(empty.ActivePreset() is null, "没有任何预设时返回 null（不抛异常）");
            Assert.True(PresetResolver.Resolve(empty, "chrome") is null, "没有预设时判定结果为空");
        });

        yield return new TestCase("空应用套列表：判定结果为空而不是抛异常", () =>
        {
            var preset = new PresetEntry { Id = "pA", Name = "A" };
            Assert.True(PresetResolver.Resolve(preset, "chrome") is null, "没有应用套时返回 null");
        });
    }

    private static PresetEntry BuildPreset(params (string Id, string Name, bool IsDefault, string[] Match)[] apps)
    {
        var preset = new PresetEntry { Id = "pA", Name = "日常" };
        foreach (var (id, name, isDefault, match) in apps)
        {
            preset.Apps.Add(new AppSetEntry { Id = id, Name = name, IsDefault = isDefault, Match = match.ToList() });
        }

        return preset;
    }

    private static PresetDocument BuildDocument(string presetId, string presetName, params (string Id, string Name, bool IsDefault, string[] Match)[] apps)
    {
        var document = new PresetDocument { Settings = new SettingsEntry { ActivePresetId = presetId } };
        PresetEntry preset = BuildPreset(apps);
        preset.Id = presetId;
        preset.Name = presetName;
        document.Presets.Add(preset);
        return document;
    }
}
