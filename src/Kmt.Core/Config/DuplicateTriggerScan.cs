using Kmt.Core.Keys;

namespace Kmt.Core.Config;

/// <summary>一组"触发条件完全相同"的宏（同一个应用套里）。</summary>
/// <param name="Location">人类可读定位，例如 <c>默认配置 / 应用套「Minecraft」</c>。</param>
/// <param name="MacroNames">这组宏的显示名（按配置顺序）。</param>
public sealed record TriggerConflict(string Location, IReadOnlyList<string> MacroNames);

/// <summary>
/// 扫描"触发条件完全相同"的宏。
///
/// 为什么需要它（使用者的判断）：互相**包含**的宏（`m+c` 与 `m+c+o+m+i+c`）由运行期的
/// "最长优先"解决，那是功能；而**完全相同**（同样的模式、同样的键）不是功能，是配置写重了 ——
/// 运行期只能取列表靠前的那条，使用者却以为两条都会生效，所以要在**保存时**告诉他。
///
/// 判定口径（与运行期一致）：先按 <see cref="ConfigMigration.ToDefinition"/> 编译成触发条件，再比较
///  · 顺序宏：保持键集合相同 **且** 步骤序列逐键相同；
///  · 全按宏：必需键集合相同；
/// 并忽略 `partialMatch` / `blockOriginal` —— 那两者不同也照样会在同一次按键上抢同一个名额。
/// 停用的宏不参与（它不会被执行，谈不上冲突）。
/// </summary>
public static class DuplicateTriggerScan
{
    public static IReadOnlyList<TriggerConflict> Find(PresetDocument? document)
    {
        var conflicts = new List<TriggerConflict>();
        if (document is null) return conflicts;

        foreach (PresetEntry preset in document.Presets)
        {
            foreach (AppSetEntry app in preset.Apps)
            {
                var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);

                foreach (MacroEntry entry in app.Macros)
                {
                    if (!entry.Enabled) continue;

                    var definition = ConfigMigration.ToDefinition(entry);
                    string? key = Canonical(definition);
                    if (key is null) continue;                       // 编译不了的热键不参与（另有编译告警）

                    if (!groups.TryGetValue(key, out List<string>? names))
                    {
                        groups[key] = names = new List<string>();
                    }

                    names.Add(string.IsNullOrWhiteSpace(entry.Name) ? entry.Id : entry.Name);
                }

                foreach (List<string> names in groups.Values)
                {
                    if (names.Count < 2) continue;

                    conflicts.Add(new TriggerConflict(
                        $"{preset.Name} / 应用套「{app.Name}」", names));
                }
            }
        }

        return conflicts;
    }

    /// <summary>把一个宏的触发条件规范化成可比较的字符串；编译不出来返回 null。</summary>
    private static string? Canonical(Model.MacroDefinition macro)
    {
        var trigger = macro.Trigger;
        if (trigger is null || !trigger.IsUsable) return null;

        if (trigger.Mode == Triggers.TriggerMode.Sequence)
        {
            return "seq:" + KeyList(trigger.HeldKeys) + ">" + KeyList(trigger.Steps);
        }

        return "all:" + KeyList(Sorted(trigger.RequiredKeys));
    }

    private static string KeyList(IReadOnlyList<int> keys) => string.Join(",", keys);

    /// <summary>键集合比较时与顺序无关（同一个组合按不同顺序写出来仍是同一个条件）。</summary>
    private static int[] Sorted(IReadOnlyList<int> keys)
    {
        var copy = new int[keys.Count];
        for (int i = 0; i < keys.Count; i++) copy[i] = keys[i];
        Array.Sort(copy);
        return copy;
    }
}
