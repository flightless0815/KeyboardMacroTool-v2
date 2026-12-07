using System.Text;
using System.Text.Json;
using Kmt.Contracts.Actions;
using Kmt.Core.Config;
using Kmt.Infrastructure.Config;

namespace Kmt.Stability.Harness;

/// <summary>
/// 配置存储（v4 拆分 + 多文件原子写）的进程内自测。
///
/// 为什么要有它：单文件时代原子性靠一次 <c>File.Replace</c> 就成立；现在是"索引 + N 个预设文件"，
/// 任意一步失败都可能留下"索引指向不存在的文件"—— 那在下次启动时表现为"某个顶层忽然空了"，
/// 而用户没有任何别的副本可以对照。所以写入顺序、失败回滚、备份与"不删数据"都必须被真的跑一遍。
///
/// 用真文件系统（临时目录），不 mock：这类逻辑的坑恰恰在文件系统行为上（替换、临时文件、目录）。
/// </summary>
internal static class ConfigStoreTests
{
    public static int Run(string configDirectory)
    {
        string root = Path.Combine(configDirectory, "store-selftest");
        bool ok = true;

        ok &= RoundTrip(root);
        ok &= MigratesV3SingleFileToSplit(root);
        ok &= MissingPresetFileOnlyAffectsThatPreset(root);
        ok &= CorruptPresetFileOnlyAffectsThatPreset(root);
        ok &= IndexCannotEscapeConfigDirectory(root);
        ok &= AtomicFailureLeavesDiskUntouched(root);
        ok &= OrphansAreMovedNotDeleted(root);
        ok &= BackupsAreTrimmed(root);

        Console.WriteLine(ok ? "CONFIG STORE: PASS" : "CONFIG STORE: FAIL");
        return ok ? 0 : 1;
    }

    // ---------------- 用例 ----------------

    private static bool RoundTrip(string root)
    {
        string dir = Fresh(root, "roundtrip");
        var store = new ConfigStore(dir);

        PresetDocument document = Sample();
        store.Save(document);

        bool ok = Check(File.Exists(Path.Combine(dir, "engine.json")), "应写出 engine.json");
        ok &= Check(File.Exists(Path.Combine(dir, "presets", "p-a.json")), "应写出每个顶层一个预设文件");
        ok &= Check(File.Exists(Path.Combine(dir, "presets", "p-b.json")), "第二个顶层同样");
        ok &= Check(!File.ReadAllText(Path.Combine(dir, "engine.json")).Contains("\"macros\"", StringComparison.Ordinal),
            "engine.json 里不该再有宏（它只是索引）");

        ConfigLoadResult loaded = store.Load();
        ok &= Check(loaded.IsHealthy, $"读回必须健康：{loaded.Error}");
        ok &= Check(PresetDocumentJson.Serialize(document) == PresetDocumentJson.Serialize(loaded.Document),
            "写出去再读回来必须与原来完全一致");

        return ok;
    }

    private static bool MigratesV3SingleFileToSplit(string root)
    {
        string dir = Fresh(root, "migrate-v3");
        Directory.CreateDirectory(dir);

        // v3 是单文件聚合（宏内联在 engine.json 里）
        File.WriteAllText(Path.Combine(dir, "engine.json"), """
        {
          "version": 3, "generator": "v3-writer",
          "presets": [ { "id": "preset-default", "name": "默认配置", "apps": [
            { "id": "appset-default", "name": "default", "isDefault": true, "match": [],
              "macros": [ { "id": "m001", "name": "mc", "enabled": true,
                            "trigger": { "mode": "all", "hotkey": "ctrl+alt+m" },
                            "action": { "id": "text", "parameters": { "text": "hi" } } } ] } ] } ],
          "settings": { "activePresetId": "preset-default" }
        }
        """, new UTF8Encoding(false));

        var store = new ConfigStore(dir);
        ConfigLoadResult loaded = store.Load();

        bool ok = Check(loaded.IsHealthy, $"v3 应能升级读取：{loaded.Error}");
        ok &= Check(loaded.MigratedFromOlderVersion, "应标记为从旧版本迁移");
        ok &= Check(loaded.SourceVersion == 3, $"源版本应为 3（实际 {loaded.SourceVersion}）");
        ok &= Check(loaded.NeedsSave, "迁移后需要落盘（引擎据此保存）");
        ok &= Check(CountMacros(loaded.Document) == 1, "宏必须原样保留");

        store.Save(loaded.Document);

        ok &= Check(File.Exists(Path.Combine(dir, "presets", "preset-default.json")), "保存后应拆出预设文件");
        ok &= Check(!File.ReadAllText(Path.Combine(dir, "engine.json")).Contains("\"macros\"", StringComparison.Ordinal),
            "engine.json 应变成索引");
        ok &= Check(Directory.GetDirectories(Path.Combine(dir, "backups")).Length > 0, "保存前应有备份快照");

        ConfigLoadResult again = store.Load();
        ok &= Check(again.IsHealthy && CountMacros(again.Document) == 1, "拆分后仍能读回同一个宏");
        return ok;
    }

    private static bool MissingPresetFileOnlyAffectsThatPreset(string root)
    {
        string dir = Fresh(root, "missing-file");
        var store = new ConfigStore(dir);
        store.Save(Sample());

        File.Delete(Path.Combine(dir, "presets", "p-b.json"));

        ConfigLoadResult loaded = store.Load();
        bool ok = Check(loaded.IsHealthy, "缺一个预设文件不应让整份配置不可用");
        ok &= Check(loaded.Document.Presets.Count == 2, "两个顶层都还在（缺的那个是空壳）");
        ok &= Check(CountMacros(loaded.Document) == 1, "另一个顶层的宏照常加载");
        ok &= Check(loaded.Warnings.Any(w => w.Contains("不存在", StringComparison.Ordinal)), "要给出「文件不存在」的警告");
        return ok;
    }

    private static bool CorruptPresetFileOnlyAffectsThatPreset(string root)
    {
        string dir = Fresh(root, "corrupt-file");
        var store = new ConfigStore(dir);
        store.Save(Sample());

        File.WriteAllText(Path.Combine(dir, "presets", "p-b.json"), "{ 这不是合法 JSON ", new UTF8Encoding(false));

        ConfigLoadResult loaded = store.Load();
        bool ok = Check(loaded.IsHealthy, "坏一个预设文件不应让整份配置不可用");
        ok &= Check(CountMacros(loaded.Document) == 1, "好顶层的宏照常加载");
        ok &= Check(loaded.Warnings.Any(w => w.Contains("无法解析", StringComparison.Ordinal)), "要给出「无法解析」的警告");
        return ok;
    }

    private static bool IndexCannotEscapeConfigDirectory(string root)
    {
        string dir = Fresh(root, "escape");
        Directory.CreateDirectory(dir);

        string outside = Path.Combine(root, "escape-outside.json");
        File.WriteAllText(outside, """{ "version": 4, "id": "x", "name": "外面的", "apps": [] }""", new UTF8Encoding(false));

        File.WriteAllText(Path.Combine(dir, "engine.json"), """
        { "version": 4, "presets": [ { "id": "p", "name": "越界", "file": "../escape-outside.json" } ],
          "settings": { "activePresetId": "p" } }
        """, new UTF8Encoding(false));

        ConfigLoadResult loaded = new ConfigStore(dir).Load();
        bool ok = Check(loaded.IsHealthy, "越界索引不应让引擎崩（正常加载，只是跳过该顶层）");
        ok &= Check(loaded.Warnings.Any(w => w.Contains("越出", StringComparison.Ordinal)), "要给出「路径越界」的警告");
        ok &= Check(CountMacros(loaded.Document) == 0, "越界文件的内容不得被读进来");
        return ok;
    }

    private static bool AtomicFailureLeavesDiskUntouched(string root)
    {
        string dir = Fresh(root, "atomic-fail");
        var store = new ConfigStore(dir);
        store.Save(Sample());
        string before = ReadTree(dir);

        // 故障注入：把"要写的临时文件"位置先占成一个目录 → File.WriteAllText 必然失败。
        // 这一阶段失败的含义是"磁盘完全没动过"，所以断言必须精确到每一个字节。
        Directory.CreateDirectory(Path.Combine(dir, "engine.json.tmp"));

        PresetDocument changed = Sample();
        changed.Presets[0].Apps[0].Macros.Add(new MacroEntry
        {
            Id = "m-new", Name = "新宏",
            Trigger = new TriggerEntry { Hotkey = "ctrl+alt+n" },
            Action = new ActionEntry { Id = "text" },
        });

        bool threw = false;
        try
        {
            store.Save(changed);
        }
        catch (IOException)
        {
            threw = true;
        }

        bool ok = Check(threw, "写临时文件失败时必须抛错（调用方据此回 EWriteFailed）");
        ok &= Check(ReadTree(dir) == before, "失败后磁盘必须一个字节都没变");
        return ok;
    }

    private static bool OrphansAreMovedNotDeleted(string root)
    {
        string dir = Fresh(root, "orphans");
        var store = new ConfigStore(dir);
        store.Save(Sample());

        // 删掉一个顶层后保存：它的预设文件不该被硬删，应当被移进备份目录
        PresetDocument smaller = Sample();
        smaller.Presets.RemoveAt(1);
        store.Save(smaller);

        bool ok = Check(!File.Exists(Path.Combine(dir, "presets", "p-b.json")), "不再被引用的预设文件应从 presets/ 消失");
        ok &= Check(Directory.GetFiles(Path.Combine(dir, "backups"), "p-b.json", SearchOption.AllDirectories).Length > 0,
            "但它必须能在 backups/ 里找回 —— 删用户数据是不可逆的");
        return ok;
    }

    private static bool BackupsAreTrimmed(string root)
    {
        string dir = Fresh(root, "trim");
        var store = new ConfigStore(dir);

        for (int i = 0; i < 25; i++)
        {
            PresetDocument document = Sample();
            document.Generator = "trim-" + i;
            store.Save(document);
            Thread.Sleep(5);
        }

        int snapshots = Directory.GetDirectories(Path.Combine(dir, "backups")).Length;
        return Check(snapshots <= 20, $"备份目录应被裁剪到 20 份以内（实际 {snapshots}）");
    }

    // ---------------- 工具 ----------------

    private static string Fresh(string root, string name)
    {
        string dir = Path.Combine(root, name);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string ReadTree(string directory)
    {
        var builder = new StringBuilder();
        foreach (string path in Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
                     .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}backups{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            builder.Append(path.Replace(directory, "")).Append('\n').Append(File.ReadAllText(path)).Append("\n---\n");
        }

        return builder.ToString();
    }

    private static int CountMacros(PresetDocument document)
    {
        int count = 0;
        foreach (PresetEntry preset in document.Presets)
        {
            foreach (AppSetEntry app in preset.Apps) count += app.Macros.Count;
        }

        return count;
    }

    private static PresetDocument Sample()
    {
        var document = new PresetDocument { Version = PresetDocument.CurrentVersion, Generator = "store-selftest" };
        document.Settings.ActivePresetId = "p-a";

        var a = new PresetEntry { Id = "p-a", Name = "日常" };
        var app = new AppSetEntry { Id = "a-default", Name = "default", IsDefault = true };
        var parameters = new ActionParameters();
        parameters.Set("text", "hello");
        parameters.Set("count", 2);
        app.Macros.Add(new MacroEntry
        {
            Id = "m1", Name = "问候",
            Trigger = new TriggerEntry { Mode = "all", Hotkey = "ctrl+alt+m" },
            Action = new ActionEntry { Id = "text", Parameters = parameters },
        });
        a.Apps.Add(app);
        document.Presets.Add(a);

        var b = new PresetEntry { Id = "p-b", Name = "游戏" };
        b.Apps.Add(new AppSetEntry { Id = "b-default", Name = "default", IsDefault = true });
        document.Presets.Add(b);

        return document;
    }

    private static bool Check(bool condition, string what)
    {
        Console.WriteLine((condition ? "  [OK]   " : "  [FAIL] ") + what);
        return condition;
    }
}
