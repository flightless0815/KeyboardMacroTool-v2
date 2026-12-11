using Kmt.Core.Config;
using Kmt.Core.Diagnostics;

namespace Kmt.Core.Tests;

/// <summary>
/// 日志清理策略（0.2.1）的零依赖单测。
///
/// 这里钉的是"删哪些文件"的判定：删多了是丢证据，删少了是占着盘。两类错都只有在真机跑几天后
/// 才会显形，所以必须在纯函数层面逐条验证 —— 而不是靠"跑一阵看看"。
/// </summary>
internal static class LogPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 12, 10, 30, 0, DateTimeKind.Local);

    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("日志：文件名的日期能被解析（含非法名 / 前缀不符）", () =>
        {
            Assert.True(LogCleanupPlanner.TryParseDate("engine-20261205.log", "engine", out DateOnly ok), "正常名字应能解析");
            Assert.Equal(new DateOnly(2026, 12, 5), ok, "解析出的日期");

            Assert.False(LogCleanupPlanner.TryParseDate("app-20261205.log", "engine", out _), "前缀不符不应解析");
            Assert.False(LogCleanupPlanner.TryParseDate("engine-2026120X.log", "engine", out _), "含非数字不应解析");
            Assert.False(LogCleanupPlanner.TryParseDate("engine-20261205.txt", "engine", out _), "扩展名不符不应解析");
            Assert.False(LogCleanupPlanner.TryParseDate("engine-20261305.log", "engine", out _), "13 月不应解析");
            Assert.False(LogCleanupPlanner.TryParseDate("engine-20260132.log", "engine", out _), "1 月 32 日不应解析");
        });

        yield return new TestCase("日志：只按天数 → 删早于「今天 − N 天」的，其余不动", () =>
        {
            var files = new[]
            {
                File("engine-20261201.log", days: 11, kb: 100),
                File("engine-20261208.log", days: 4, kb: 100),
                File("engine-20261212.log", days: 0, kb: 100),
            };

            LogCleanupPlan plan = LogCleanupPlanner.Plan(files, new LogCleanupPolicy(7, 0), Now);

            Assert.Equal(1, plan.Deletions.Count, "只该删 11 天前那一个");
            Assert.Equal("engine-20261201.log", Name(plan.Deletions[0]), "删的应是 12-01");
            Assert.False(plan.StillOverBudget, "关掉了占用策略就不该判超限");
        });

        yield return new TestCase("日志：只按占用 → 从旧到新删，删到不超过上限就停", () =>
        {
            var files = new[]
            {
                File("engine-20261201.log", days: 11, kb: 600),
                File("engine-20261208.log", days: 4, kb: 600),
                File("engine-20261211.log", days: 1, kb: 600),
                File("engine-20261212.log", days: 0, kb: 100),
            };

            // 总量 1900 KB，上限 1 MB：删掉最旧的一个（600）→ 1300 仍超 → 再删一个（600）→ 700 达标
            LogCleanupPlan plan = LogCleanupPlanner.Plan(files, new LogCleanupPolicy(0, 1024L * 1024), Now);

            Assert.Equal(2, plan.Deletions.Count, "应删两个");
            Assert.SequenceEqual(new[] { "engine-20261201.log", "engine-20261208.log" },
                plan.Deletions.Select(Name), "必须从最旧的开始删");
            Assert.True(plan.KeptBytes <= 1024L * 1024, $"清理后应不超上限：{plan.KeptBytes}");
            Assert.False(plan.StillOverBudget, "达标了就不该判超限");
        });

        yield return new TestCase("日志：两条策略并存 → 天数先删，占用再从剩下的里面删", () =>
        {
            var files = new[]
            {
                File("engine-20261201.log", days: 11, kb: 900),   // 天数就会删
                File("engine-20261210.log", days: 2, kb: 900),    // 只剩它和当天时才会被占用删
                File("engine-20261212.log", days: 0, kb: 100),
            };

            LogCleanupPlan plan = LogCleanupPlanner.Plan(files, new LogCleanupPolicy(7, 900L * 1024), Now);

            // 天数删 12-01（900）→ 剩 1000 KB > 900 KB → 占用再删 12-10（900）→ 剩 100 KB
            Assert.SequenceEqual(new[] { "engine-20261201.log", "engine-20261210.log" },
                plan.Deletions.Select(Name), "两条策略的删除结果应合并在一个清单里，从旧到新");
        });

        yield return new TestCase("日志：两条都为 0 → 一个都不删（等于关掉自动清理）", () =>
        {
            var files = new[]
            {
                File("engine-20200101.log", days: 3000, kb: 100_000),
                File("engine-20261212.log", days: 0, kb: 100),
            };

            LogCleanupPlan plan = LogCleanupPlanner.Plan(files, new LogCleanupPolicy(0, 0), Now);

            Assert.Equal(0, plan.Deletions.Count, "0 = 关闭，不该删任何文件");
            Assert.False(plan.StillOverBudget, "关闭了占用策略就不该判超限");
        });

        yield return new TestCase("日志：当天那份永不删 —— 它自己超限也只报超限、不删", () =>
        {
            var files = new[] { File("engine-20261212.log", days: 0, kb: 50_000) };

            LogCleanupPlan plan = LogCleanupPlanner.Plan(files, new LogCleanupPolicy(1, 1024L * 1024), Now);

            Assert.Equal(0, plan.Deletions.Count, "当天文件正在写，绝不能删");
            Assert.True(plan.StillOverBudget, "删无可删却仍超上限 → 必须如实判超限（引擎只记 WARN）");
        });

        yield return new TestCase("日志：IsCurrentDay 标记优先于文件名日期（跨午夜仍在写的那份）", () =>
        {
            var files = new[]
            {
                new LogFileInfo("C:\\logs\\engine-20261211.log", Now.AddDays(-1), 5_000_000, IsCurrentDay: true),
                File("engine-20261210.log", days: 2, kb: 100),
            };

            LogCleanupPlan plan = LogCleanupPlanner.Plan(files, new LogCleanupPolicy(0, 1024L * 1024), Now);

            Assert.SequenceEqual(new[] { "engine-20261210.log" }, plan.Deletions.Select(Name),
                "被标记为当天的那份不能删，只能删更旧的一个");
        });

        yield return new TestCase("日志：同一天多个文件按名字稳定排序（判定可重复）", () =>
        {
            var files = new[]
            {
                File("engine-20261212.log", days: 0, kb: 400, isCurrentDay: false),
                File("engine-20261212.log", days: 0, kb: 400, isCurrentDay: false),
            };

            LogCleanupPlan first = LogCleanupPlanner.Plan(files, new LogCleanupPolicy(0, 100 * 1024), Now);
            LogCleanupPlan second = LogCleanupPlanner.Plan(files.Reverse(), new LogCleanupPolicy(0, 100 * 1024), Now);

            Assert.Equal(first.Deletions.Count, second.Deletions.Count, "输入顺序不影响结果");
        });

        yield return new TestCase("日志：策略夹紧 —— 负数落 0，超上限夹到上限", () =>
        {
            Assert.Equal(0, LogCleanupPolicy.FromSettings(-5, -5).RetainDays, "负数天数应夹成 0（等于关掉该条）");
            Assert.Equal(0, LogCleanupPolicy.FromSettings(-5, -5).MaxBytes, "负数上限应夹成 0");
            Assert.Equal(LogCleanupPolicy.MaxRetainDays, LogCleanupPolicy.FromSettings(99999, 0).RetainDays, "天数夹到上限");
            Assert.Equal(LogCleanupPolicy.MaxMaxMB * 1024L * 1024L,
                LogCleanupPolicy.FromSettings(0, 99999).MaxBytes, "占用上限夹到上限");
            Assert.Equal(20L * 1024 * 1024, LogCleanupPolicy.Default.MaxBytes, "默认占用上限 20 MB");
            Assert.Equal(7, LogCleanupPolicy.Default.RetainDays, "默认保留 7 天");
        });

        yield return new TestCase("配置：日志两项的默认值与 0 的合法性（0.2.1）", () =>
        {
            var settings = new SettingsEntry();
            Assert.Equal(7, settings.LogRetainDays, "保留天数默认应为 7（旧的 14 已收敛）");
            Assert.Equal(20, settings.LogMaxMB, "占用上限默认应为 20 MB");

            var document = new PresetDocument { Settings = new SettingsEntry { LogRetainDays = 0, LogMaxMB = 0 } };
            List<string> warnings = PresetNormalizer.Normalize(document);

            Assert.Equal(0, document.Settings.LogRetainDays, "0 是合法值（不按天数清理），归一化不能改它");
            Assert.Equal(0, document.Settings.LogMaxMB, "0 是合法值（不按占用清理），归一化不能改它");
            Assert.False(warnings.Any(w => w.Contains("日志")), "合法值不应产生日志相关警告");
        });

        yield return new TestCase("配置：非法日志值被归一化改回默认并留警告", () =>
        {
            var document = new PresetDocument
            {
                Settings = new SettingsEntry { LogRetainDays = -1, LogMaxMB = 999_999 },
            };
            var warnings = PresetNormalizer.Normalize(document);

            Assert.Equal(7, document.Settings.LogRetainDays, "负数应改回默认 7 天");
            Assert.Equal(20, document.Settings.LogMaxMB, "超上限应改回默认 20 MB");
            Assert.True(warnings.Any(w => w.Contains("日志保留天数")), "要留下天数被修正的警告");
            Assert.True(warnings.Any(w => w.Contains("日志占用上限")), "要留下占用上限被修正的警告");
        });

        yield return new TestCase("配置：界面能从 engine.json 文本里只读 settings（缺失/损坏都安全降级）", () =>
        {
            const string json = """
            {
              "version": 4,
              "presets": [ { "id": "p1", "name": "日常", "file": "presets/preset-p1.json" } ],
              "settings": { "logRetainDays": 3, "logMaxMB": 45 }
            }
            """;

            Assert.True(PresetFileLayout.TryReadSettings(json, out SettingsEntry settings), "索引文件里的 settings 应能读到");
            Assert.Equal(3, settings.LogRetainDays, "读到的保留天数");
            Assert.Equal(45, settings.LogMaxMB, "读到的占用上限");

            Assert.False(PresetFileLayout.TryReadSettings("{ \"version\": 4 }", out _), "没有 settings 段应返回 false");
            Assert.False(PresetFileLayout.TryReadSettings("not json", out _), "坏 JSON 应返回 false 而不是抛异常");
            Assert.False(PresetFileLayout.TryReadSettings("", out _), "空文本应返回 false");
        });

        yield return new TestCase("差异：改日志占用上限 → 恰好一条 settings 改动，路径可读", () =>
        {
            var before = new PresetDocument { Settings = new SettingsEntry { LogMaxMB = 20 } };
            var after = new PresetDocument { Settings = new SettingsEntry { LogMaxMB = 40 } };

            var changes = ConfigDiff.Compare(before, after);

            Assert.Equal(1, changes.Count, "只改了占用上限就该只有一条改动");
            Assert.Equal("settings", changes[0].Scope, "作用域应为全局设置");
            Assert.True(changes[0].Path.Contains("日志占用上限"), $"路径要能直接读出来：{changes[0].Path}");
            Assert.True(changes[0].Detail!.Contains("40"), $"说明里要带新值：{changes[0].Detail}");
        });

        yield return new TestCase("日志：字节数的人话格式（日志行与界面同一口径）", () =>
        {
            Assert.Equal("512 B", LogCleanupPlanner.FormatBytes(512), "小于 1 KB 用 B");
            Assert.Equal("1.5 KB", LogCleanupPlanner.FormatBytes(1536), "KB 保留一位小数");
            Assert.Equal("2.0 MB", LogCleanupPlanner.FormatBytes(2 * 1024 * 1024), "MB 保留一位小数");
        });
    }

    private static LogFileInfo File(string name, int days, int kb, bool isCurrentDay = false) =>
        new("C:\\logs\\" + name, Now.AddDays(-days), kb * 1024L, isCurrentDay || days == 0);

    private static string Name(LogFileInfo file) => Path.GetFileName(file.FullPath);
}
