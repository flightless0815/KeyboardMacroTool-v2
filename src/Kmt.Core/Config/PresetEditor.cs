using Kmt.Contracts.Actions;
using Kmt.Core.Triggers;

namespace Kmt.Core.Config;

/// <summary>
/// 对 v3 文档的**编辑操作**（纯函数式：就地改传进来的文档，返回被改动的对象或是否成功）。
///
/// 为什么这些操作放在 Core 而不是界面里：
///  1. 它们是**规则**，不是画界面：`每个顶层恰好一个 default 套`、`default 套不参与匹配`、
///     `进程名去目录与 .exe`、`删掉最后一个顶层是不允许的` —— 这些约束必须能被单测钉死，
///     而不是靠"点一下看看会不会崩"；
///  2. 引擎侧同样需要它们（托盘新建、日后 M3 的导入），放在 Core 两边都能用；
///  3. 界面于是只剩下"取输入 → 调这里 → 刷新"的胶水，不会长成 894 行的巨类。
///
/// 所有方法都**不做归一化之外的修补**：调用方改完文档后由引擎（或界面保存前）走
/// <see cref="PresetNormalizer.Normalize"/> 收口，避免两处各修一半。
/// </summary>
public static class PresetEditor
{
    // ---------------- 顶层宏配置 ----------------

    /// <summary>新建顶层：自动带一个 default 套（否则这个顶层没有任何可用的宏容器）。</summary>
    public static PresetEntry AddPreset(PresetDocument document, string name, string? id = null)
    {
        var preset = new PresetEntry
        {
            Id = id ?? ConfigIds.New("preset"),
            Name = string.IsNullOrWhiteSpace(name) ? "新建配置" : name.Trim(),
        };

        preset.Apps.Add(new AppSetEntry
        {
            Id = ConfigIds.New("appset"),
            Name = "默认",
            IsDefault = true,
        });

        document.Presets.Add(preset);
        return preset;
    }

    /// <summary>删除顶层。**不允许删掉最后一个**：那会让配置变成"没有宏"，用户很难再救回来。</summary>
    public static bool RemovePreset(PresetDocument document, string presetId)
    {
        if (document.Presets.Count <= 1) return false;

        PresetEntry? preset = document.FindPreset(presetId);
        if (preset is null) return false;

        document.Presets.Remove(preset);

        if (string.Equals(document.Settings.ActivePresetId, presetId, StringComparison.OrdinalIgnoreCase))
        {
            document.Settings.ActivePresetId = document.Presets[0].Id;
        }

        return true;
    }

    public static PresetEntry? RenamePreset(PresetDocument document, string presetId, string name)
    {
        PresetEntry? preset = document.FindPreset(presetId);
        if (preset is null) return null;

        preset.Name = string.IsNullOrWhiteSpace(name) ? preset.Name : name.Trim();
        return preset;
    }

    // ---------------- 应用套 ----------------

    public static AppSetEntry? AddAppSet(PresetDocument document, string presetId, string name, string? id = null)
    {
        PresetEntry? preset = document.FindPreset(presetId);
        if (preset is null) return null;

        var app = new AppSetEntry
        {
            Id = id ?? ConfigIds.New("appset"),
            Name = string.IsNullOrWhiteSpace(name) ? "新建应用套" : name.Trim(),
            IsDefault = false,
        };

        preset.Apps.Add(app);
        return app;
    }

    /// <summary>删除应用套。default 套不能删（那是"没有专属套时用什么"的答案），也不能删到 0 个。</summary>
    public static bool RemoveAppSet(PresetDocument document, string presetId, string appSetId)
    {
        PresetEntry? preset = document.FindPreset(presetId);
        if (preset is null || preset.Apps.Count <= 1) return false;

        AppSetEntry? app = FindAppSet(preset, appSetId);
        if (app is null || app.IsDefault) return false;

        preset.Apps.Remove(app);
        return true;
    }

    /// <summary>把某个应用套设为 default：它身上的匹配名单会被清空（default 套不参与匹配）。</summary>
    public static bool SetDefaultAppSet(PresetDocument document, string presetId, string appSetId)
    {
        PresetEntry? preset = document.FindPreset(presetId);
        if (preset is null) return false;

        AppSetEntry? target = FindAppSet(preset, appSetId);
        if (target is null) return false;

        foreach (AppSetEntry app in preset.Apps)
        {
            app.IsDefault = ReferenceEquals(app, target);
        }

        target.Match.Clear();
        return true;
    }

    /// <summary>设置匹配的进程名（自动去目录、去 .exe、去重、去空）。default 套不允许有匹配名单。</summary>
    public static bool SetAppSetMatch(PresetDocument document, string presetId, string appSetId, IEnumerable<string> processNames)
    {
        PresetEntry? preset = document.FindPreset(presetId);
        AppSetEntry? app = preset is null ? null : FindAppSet(preset, appSetId);
        if (app is null) return false;

        app.Match.Clear();
        if (app.IsDefault) return true;

        foreach (string raw in processNames)
        {
            string normalized = PresetNormalizer.NormalizeProcessName(raw);
            if (normalized.Length == 0) continue;
            if (app.Match.Any(existing => string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase))) continue;

            app.Match.Add(normalized);
        }

        return true;
    }

    public static AppSetEntry? RenameAppSet(PresetDocument document, string presetId, string appSetId, string name)
    {
        PresetEntry? preset = document.FindPreset(presetId);
        AppSetEntry? app = preset is null ? null : FindAppSet(preset, appSetId);
        if (app is null) return null;

        app.Name = string.IsNullOrWhiteSpace(name) ? app.Name : name.Trim();
        return app;
    }

    public static AppSetEntry? FindAppSet(PresetEntry preset, string? appSetId) =>
        string.IsNullOrWhiteSpace(appSetId)
            ? null
            : preset.Apps.FirstOrDefault(a => string.Equals(a.Id, appSetId, StringComparison.OrdinalIgnoreCase));

    // ---------------- 宏 ----------------

    public static MacroEntry? AddMacro(PresetDocument document, string presetId, string appSetId, string? name = null, string? id = null)
    {
        AppSetEntry? app = FindAppSetIn(document, presetId, appSetId);
        if (app is null) return null;

        var macro = new MacroEntry
        {
            Id = id ?? ConfigIds.New("macro"),
            Name = string.IsNullOrWhiteSpace(name) ? "新建宏" : name.Trim(),
            Enabled = true,
            Group = "",
            Trigger = new TriggerEntry { Mode = "all", Hotkey = "", PartialMatch = true },
            Action = new ActionEntry { Id = "text" },
        };

        app.Macros.Add(macro);
        return macro;
    }

    /// <summary>
    /// 设置一条宏的热键文本，并处理"**多步顺序宏默认严格**"这条默认值。
    ///
    /// 为什么要有这条默认值：`partialMatch` 现在对顺序宏真正生效了（严格＝从保持键按下起，
    /// 按到任何不是"当前期待步骤"的普通键就把这条宏本次作废）。使用者反馈他"一般都是取消
    /// 允许非完全匹配"——每建一条宏手动取消一次太蠢，所以**首次**把热键设成多步顺序宏时直接默认严格。
    ///
    /// 只在"原来没有热键"时套用默认值：已经有热键的宏再改热键，那个勾是用户自己选的，不许替他改。
    /// 单键与全按宏维持宽松（组合键没有"输入流"，宽松才是它一直以来的语义）。
    /// </summary>
    public static void SetHotkey(MacroEntry macro, string hotkey)
    {
        TriggerEntry trigger = macro.Trigger;
        bool firstTime = string.IsNullOrWhiteSpace(trigger.Hotkey);
        trigger.Hotkey = hotkey ?? "";

        if (!firstTime) return;
        if (!string.Equals(trigger.Mode, "sequence", StringComparison.OrdinalIgnoreCase)) return;
        if (!HotkeyParser.TryParse(trigger.Hotkey, TriggerMode.Sequence, partialMatch: false, swallowTriggerKey: false,
                sequenceTimeoutMs: trigger.SequenceTimeoutMs, out TriggerSpec? spec, out _)) return;
        if (spec is null || spec.Steps.Length <= 1) return;

        trigger.PartialMatch = false;
    }

    /// <summary>复制一个宏：新 id、名字加"副本"后缀，其余原样（含分组与动作参数）。</summary>
    public static MacroEntry? DuplicateMacro(PresetDocument document, string presetId, string appSetId, string macroId)
    {
        AppSetEntry? app = FindAppSetIn(document, presetId, appSetId);
        MacroEntry? source = app?.Macros.FirstOrDefault(m => string.Equals(m.Id, macroId, StringComparison.OrdinalIgnoreCase));
        if (app is null || source is null) return null;

        int index = app.Macros.IndexOf(source);
        MacroEntry copy = CloneMacro(source);
        copy.Id = ConfigIds.New("macro");
        copy.Name = source.Name + " 副本";

        app.Macros.Insert(index + 1, copy);
        return copy;
    }

    public static bool RemoveMacro(PresetDocument document, string presetId, string appSetId, string macroId)
    {
        AppSetEntry? app = FindAppSetIn(document, presetId, appSetId);
        MacroEntry? macro = app?.Macros.FirstOrDefault(m => string.Equals(m.Id, macroId, StringComparison.OrdinalIgnoreCase));
        if (app is null || macro is null) return false;

        app.Macros.Remove(macro);
        return true;
    }

    /// <summary>
    /// 把若干条宏移动到 <paramref name="targetIndex"/> 之前（列表拖动重排用）。
    ///
    /// 顺序在运行期**是有意义的**：触发条件完全相同时取列表靠前者（见 ConfigDiff 的审计与
    /// DuplicateTriggerScan 的提示）。所以这里只调整数组顺序，不做任何归一化。
    ///
    /// <paramref name="targetIndex"/> 是**移动前**数组里的位置（0..Count，Count 表示移到末尾）；
    /// 被移动的那几条会整体按它们在原数组里的相对顺序插入。返回实际移动的条数。
    /// </summary>
    public static int MoveMacros(PresetDocument document, string presetId, string appSetId,
        IReadOnlyList<string> macroIds, int targetIndex)
    {
        AppSetEntry? app = FindAppSetIn(document, presetId, appSetId);
        if (app is null || macroIds.Count == 0) return 0;

        if (targetIndex < 0) targetIndex = 0;
        if (targetIndex > app.Macros.Count) targetIndex = app.Macros.Count;

        var moving = new List<MacroEntry>();
        foreach (string id in macroIds)
        {
            MacroEntry? macro = app.Macros.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
            if (macro is not null && !moving.Contains(macro)) moving.Add(macro);
        }

        if (moving.Count == 0) return 0;

        // 目标位置在"移除之后"要往前挪：被移走的条目里，有多少条原本排在目标之前。
        int insertAt = targetIndex;
        foreach (MacroEntry macro in moving)
        {
            if (app.Macros.IndexOf(macro) < targetIndex) insertAt--;
        }

        foreach (MacroEntry macro in moving) app.Macros.Remove(macro);

        if (insertAt < 0) insertAt = 0;
        if (insertAt > app.Macros.Count) insertAt = app.Macros.Count;

        app.Macros.InsertRange(insertAt, moving);
        return moving.Count;
    }

    /// <summary>整组启用/停用：返回被改动的宏数（0 表示没有这个分组）。</summary>
    public static int SetGroupEnabled(PresetDocument document, string presetId, string appSetId, string group, bool enabled)
    {
        AppSetEntry? app = FindAppSetIn(document, presetId, appSetId);
        if (app is null) return 0;

        int changed = 0;
        foreach (MacroEntry macro in app.Macros)
        {
            if (!string.Equals(macro.Group ?? "", group ?? "", StringComparison.Ordinal)) continue;
            if (macro.Enabled == enabled) continue;

            macro.Enabled = enabled;
            changed++;
        }

        return changed;
    }

    /// <summary>
    /// 给一批宏设置分组（空串＝不分组）：返回真正被改动的条数。
    ///
    /// 为什么要按 id 批量而不是"对焦点那一条"：右键菜单里的「设置分组…」在多选之后属于**批量操作**
    /// （和 启用/停用/删除/移动 同一类）—— 只改焦点那一条会让使用者以为其余几条也改了。
    /// </summary>
    public static int SetMacroGroup(PresetDocument document, string presetId, string appSetId,
        IEnumerable<string> macroIds, string? group)
    {
        AppSetEntry? app = FindAppSetIn(document, presetId, appSetId);
        if (app is null) return 0;

        var wanted = new HashSet<string>(macroIds ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return 0;

        string target = group ?? "";
        int changed = 0;

        foreach (MacroEntry macro in app.Macros)
        {
            if (!wanted.Contains(macro.Id)) continue;
            if (string.Equals(macro.Group ?? "", target, StringComparison.Ordinal)) continue;

            macro.Group = target;
            changed++;
        }

        return changed;
    }

    /// <summary>
    /// 当前应用套里的分组（按出现顺序，未分组的用空串表示）。
    /// </summary>
    public static IReadOnlyList<string> Groups(AppSetEntry app) =>
        app.Macros.Select(m => m.Group ?? "").Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// **整个配置文档**里出现过的分组名（去空、去重、按名排序）。
    ///
    /// 界面右侧那个"分组"下拉要的是这一份，而不是当前应用套那一份：分组只是一个字符串，
    /// 跨应用套复用同一个名字（例如 open_app）是常态，下拉里看不到已有名字就只能靠手打 —— 打错一个
    /// 字符就多出一个"看起来一样"的分组，而按分组的过滤/整组启停全都按字符串精确比较。
    /// </summary>
    public static IReadOnlyList<string> AllGroups(PresetDocument document) =>
        document.Presets
            .SelectMany(p => p.Apps)
            .SelectMany(a => a.Macros)
            .Select(m => m.Group ?? "")
            .Where(g => g.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(g => g, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// 搜索：命中名称、热键、动作、分组、动作参数里的文本（动作参数按 JSON 文本匹配，
    /// 这样 `text` 动作里的正文也能被搜到，而不必为每种动作写一遍）。
    /// </summary>
    public static IReadOnlyList<MacroEntry> Search(PresetEntry preset, string? appSetId, string? query)
    {
        string needle = (query ?? "").Trim();
        if (needle.Length == 0)
        {
            return appSetId is null
                ? preset.Apps.SelectMany(a => a.Macros).ToList()
                : FindAppSet(preset, appSetId)?.Macros.ToList() ?? new List<MacroEntry>();
        }

        IEnumerable<MacroEntry> source = appSetId is null
            ? preset.Apps.SelectMany(a => a.Macros)
            : FindAppSet(preset, appSetId)?.Macros ?? Enumerable.Empty<MacroEntry>();

        return source.Where(macro => Matches(macro, needle)).ToList();
    }

    private static bool Matches(MacroEntry macro, string needle)
    {
        if (Contains(macro.Name, needle)) return true;
        if (Contains(macro.Group, needle)) return true;
        if (Contains(macro.Trigger?.Hotkey, needle)) return true;
        if (Contains(macro.Trigger?.Mode, needle)) return true;
        if (Contains(macro.Action?.Id, needle)) return true;

        // 动作参数是"键 → 类型化 JSON 值"：逐个值按字符串形态匹配，正文（例如文本动作的内容）也能被搜到。
        if (macro.Action?.Parameters is { } parameters)
        {
            foreach (string key in parameters.Keys)
            {
                if (Contains(key, needle)) return true;
                if (Contains(parameters.GetString(key), needle)) return true;
            }
        }

        return false;
    }

    private static bool Contains(string? text, string needle) =>
        !string.IsNullOrEmpty(text) && text.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static AppSetEntry? FindAppSetIn(PresetDocument document, string presetId, string appSetId)
    {
        PresetEntry? preset = document.FindPreset(presetId);
        return preset is null ? null : FindAppSet(preset, appSetId);
    }

    /// <summary>深拷贝一个宏（含动作参数字典，改副本不会影响原宏）。</summary>
    public static MacroEntry CloneMacro(MacroEntry source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        Enabled = source.Enabled,
        Group = source.Group,
        Trigger = new TriggerEntry
        {
            Mode = source.Trigger?.Mode ?? "all",
            Hotkey = source.Trigger?.Hotkey ?? "",
            PartialMatch = source.Trigger?.PartialMatch ?? true,
            BlockOriginal = source.Trigger?.BlockOriginal ?? false,
            SequenceTimeoutMs = source.Trigger?.SequenceTimeoutMs ?? 3000,
        },
        Action = new ActionEntry
        {
            Id = source.Action?.Id ?? "text",
            Parameters = source.Action?.Parameters.Clone() ?? new ActionParameters(),
        },
    };
}
