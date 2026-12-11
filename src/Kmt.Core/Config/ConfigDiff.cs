using System.Text.Json;

namespace Kmt.Core.Config;

/// <summary>一处改动的种类。</summary>
public enum ConfigChangeKind
{
    Added,
    Removed,
    Changed,
}

/// <param name="Scope">preset（顶层宏配置）/ appset（应用套）/ macro（宏）/ settings（全局设置）。</param>
/// <param name="Kind">新增 / 删除 / 修改。</param>
/// <param name="Path">人类可读的定位，例如 <c>日常 / CAD / 宏「SW 宏」</c>。</param>
/// <param name="Detail">改动内容的一句话说明（可为空）。</param>
public sealed record ConfigChange(string Scope, ConfigChangeKind Kind, string Path, string? Detail = null)
{
    public override string ToString() => (Scope, Kind) switch
    {
        (_, ConfigChangeKind.Added) => $"新增 {Path}",
        (_, ConfigChangeKind.Removed) => $"删除 {Path}",
        _ => Detail is null ? $"修改 {Path}" : $"修改 {Path}（{Detail}）",
    };
}

/// <summary>
/// 两份 v3 文档之间的**纯**差异计算：M2b 的"整档替换 + 审计"需要一个能说清"到底改了什么"的东西。
///
/// 为什么不用"文件文本 diff"：界面提交的是引擎序列化过的文档，缩进、字段顺序、省略的默认值都会变，
/// 文本 diff 会把一次"什么都没改"的保存报成几十行改动，审计日志立刻失去意义。
/// 这里按**语义**比较：宏按 id 配对、应用套按 id 配对、设置逐项比较，并把宏/应用套的完整内容
/// 规范化成一个字符串来判定"是否真的变了"。
/// </summary>
public static class ConfigDiff
{
    private static readonly JsonSerializerOptions MacroJson = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
    };

    /// <summary>没有改动时返回空列表。</summary>
    public static IReadOnlyList<ConfigChange> Compare(PresetDocument? before, PresetDocument? after)
    {
        var changes = new List<ConfigChange>();
        if (after is null) return changes;

        Dictionary<string, Entry> oldMap = before is null ? new() : Flatten(before);
        Dictionary<string, Entry> newMap = Flatten(after);

        foreach (var (key, entry) in newMap)
        {
            if (!oldMap.TryGetValue(key, out Entry? old))
            {
                changes.Add(new ConfigChange(entry.Scope, ConfigChangeKind.Added, entry.Path, entry.Summary));
            }
            else if (!string.Equals(old.Value, entry.Value, StringComparison.Ordinal))
            {
                changes.Add(new ConfigChange(entry.Scope, ConfigChangeKind.Changed, entry.Path, entry.Summary));
            }
        }

        foreach (var (key, entry) in oldMap)
        {
            if (!newMap.ContainsKey(key))
            {
                changes.Add(new ConfigChange(entry.Scope, ConfigChangeKind.Removed, entry.Path));
            }
        }

        return changes;
    }

    private sealed record Entry(string Scope, string Path, string Value, string? Summary);

    /// <summary>把文档摊平成"定位 → 规范化内容"，键里带 id 才能跨改名稳定配对。</summary>
    private static Dictionary<string, Entry> Flatten(PresetDocument document)
    {
        var map = new Dictionary<string, Entry>(StringComparer.Ordinal);

        foreach (PresetEntry preset in document.Presets)
        {
            string presetKey = preset.Id;
            string presetPath = $"宏配置「{Label(preset.Name, preset.Id)}」";
            map["preset:" + presetKey] = new Entry("preset", presetPath, preset.Name, null);

            foreach (AppSetEntry app in preset.Apps)
            {
                string appPath = $"{presetPath} / 应用套「{Label(app.Name, app.Id)}」";
                map["appset:" + presetKey + "/" + app.Id] = new Entry("appset", appPath,
                    $"{app.Name}|default={app.IsDefault}|match={string.Join(",", app.Match)}",
                    DescribeAppSet(app));

                foreach (MacroEntry macro in app.Macros)
                {
                    string macroName = Label(macro.Name, macro.Id);
                    map["macro:" + presetKey + "/" + app.Id + "/" + macro.Id] = new Entry("macro",
                        $"{appPath} / 宏「{macroName}」", Canonical(macro), DescribeMacro(macro));
                }
            }
        }

        SettingsEntry s = document.Settings;
        map["settings:activePresetId"] = new Entry("settings", "全局设置 / 当前宏配置", s.ActivePresetId ?? "", null);
        map["settings:foregroundPollMs"] = new Entry("settings", "全局设置 / 前台探测间隔",
            s.ForegroundPollMs.ToString(), $"{s.ForegroundPollMs} 毫秒");
        map["settings:logVerbose"] = new Entry("settings", "全局设置 / 详细日志", s.LogVerbose.ToString(), null);
        map["settings:logRetainDays"] = new Entry("settings", "全局设置 / 日志保留天数",
            s.LogRetainDays.ToString(), s.LogRetainDays == 0 ? "不按天数清理" : $"{s.LogRetainDays} 天");
        map["settings:logMaxMB"] = new Entry("settings", "全局设置 / 日志占用上限",
            s.LogMaxMB.ToString(), s.LogMaxMB == 0 ? "不按占用清理" : $"{s.LogMaxMB} MB");
        map["settings:logTriggers"] = new Entry("settings", "全局设置 / 记录每次触发",
            s.LogTriggers.ToString(), null);
        map["settings:traceKeyCount"] = new Entry("settings", "全局设置 / 记录按键原始键码条数",
            s.TraceKeyCount.ToString(), $"{s.TraceKeyCount} 条");
        map["settings:traceRawCount"] = new Entry("settings", "全局设置 / 记录 Raw Input 条数",
            s.TraceRawCount.ToString(), $"{s.TraceRawCount} 条");

        return map;
    }

    private static string Canonical(MacroEntry macro)
    {
        // 规范化 = 整个宏（除 id 外）序列化成 JSON。字段顺序由类型定义决定，所以"语义相同的两份文档"
        // 必然得到同一个串。id 是配对用的身份，刻意抹掉；name 保留 —— 改名也必须算一次改动，
        // 否则"只改了名字"会在审计里彻底消失。
        var body = new MacroEntry
        {
            Id = "",
            Name = macro.Name,
            Enabled = macro.Enabled,
            Group = macro.Group,
            Trigger = macro.Trigger,
            Action = macro.Action,
        };

        return JsonSerializer.Serialize(body, MacroJson);
    }

    private static string DescribeAppSet(AppSetEntry app)
    {
        if (app.IsDefault) return "默认应用套（不参与匹配）";
        return app.Match.Count == 0 ? "不匹配具体软件" : "匹配 " + string.Join("、", app.Match);
    }

    private static string DescribeMacro(MacroEntry macro)
    {
        string action = macro.Action?.Id ?? "(无动作)";
        string hotkey = macro.Trigger?.Hotkey ?? "";
        return $"{macro.Trigger?.Mode ?? "all"} {hotkey} → {action}" +
               (macro.Enabled ? "" : "（已停用）");
    }

    private static string Label(string name, string id) => string.IsNullOrWhiteSpace(name) ? id : name;
}
