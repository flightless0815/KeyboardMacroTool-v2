using Kmt.Core.Model;
using Kmt.Core.Triggers;

namespace Kmt.Core.Config;

/// <summary>
/// v1（旧 macros.json）→ v2（新 engine.json）的迁移。
///
/// 原则：
///   1. 只读旧格式、只写新格式，旧文件永不改写（由存储层保证）；
///   2. 迁移必须**无损**：无法识别的内容也要保留下来（放进 parameters 或 legacyAction），
///      绝不静默丢弃用户配置 —— 这正是旧实现"解析失败就清空"的反面；
///   3. 同一份旧配置迁移多次必须得到相同结果（确定性 id），便于反复验证。
/// </summary>
public static class ConfigMigration
{
    public const string ActionText = "text";
    public const string ActionOpenApp = "open_app";
    public const string ActionToggleTopmost = "toggle_topmost";
    public const string ActionToggleAll = "toggle_all";
    public const string ActionMousePlayback = "mouse_playback";
    public const string ActionKeyMap = "key_map";
    public const string ActionPowershell = "powershell";

    private static readonly HashSet<string> KnownActions = new(StringComparer.OrdinalIgnoreCase)
    {
        ActionText, ActionOpenApp, ActionToggleTopmost, ActionToggleAll,
        ActionMousePlayback, ActionKeyMap, ActionPowershell,
    };

    public static MacroDocument FromLegacy(LegacyConfig? legacy, string? generator = null)
    {
        var document = new MacroDocument { Version = MacroDocument.CurrentVersion, Generator = generator };
        if (legacy?.Macros is null) return document;

        for (int i = 0; i < legacy.Macros.Count; i++)
        {
            document.Macros.Add(FromLegacyMacro(legacy.Macros[i], i));
        }

        return document;
    }

    public static MacroEntry FromLegacyMacro(LegacyMacro source, int index)
    {
        string rawAction = (source.Action ?? "").Trim();
        // 旧版把已废弃的 send_hotkey 迁移为 text，这里沿用同样的语义。
        string actionId = KnownActions.Contains(rawAction) ? rawAction.ToLowerInvariant() : ActionText;

        var entry = new MacroEntry
        {
            Id = $"m{index + 1:D3}",
            Name = string.IsNullOrWhiteSpace(source.Name) ? $"宏 {index + 1}" : source.Name!.Trim(),
            Enabled = source.Enabled,
            Trigger = new TriggerEntry
            {
                Mode = string.Equals(source.HotkeyMode, "sequence", StringComparison.OrdinalIgnoreCase) ? "sequence" : "all",
                Hotkey = source.Hotkey ?? "",
                PartialMatch = source.PartialMatch,
                BlockOriginal = source.BlockOriginal,
                SequenceTimeoutMs = TriggerSpec.DefaultSequenceTimeoutMs,
            },
        };

        if (rawAction.Length > 0 && !string.Equals(rawAction, actionId, StringComparison.OrdinalIgnoreCase))
        {
            entry.Action.Set("legacyAction", rawAction);
        }

        var action = entry.Action;
        action.Id = actionId;

        switch (actionId)
        {
            case ActionText:
                action.Set("text", source.Text);
                break;

            case ActionOpenApp:
                var launches = new List<LaunchItemData>();
                if (source.Launches is { Count: > 0 })
                {
                    foreach (var item in source.Launches)
                    {
                        launches.Add(new LaunchItemData(item.Path ?? "", item.Args ?? ""));
                    }
                }
                else if (!string.IsNullOrWhiteSpace(source.Path))
                {
                    // 旧版会在规范化时把单条 path/args 升级成 launches，这里保持同样的兼容。
                    launches.Add(new LaunchItemData(source.Path!, source.Args ?? ""));
                }

                action.SetList("launches", launches);
                action.Set("path", source.Path);
                action.Set("args", source.Args);
                break;

            case ActionToggleTopmost:
                action.Set("topmostColor", string.IsNullOrWhiteSpace(source.TopmostColor) ? "#00ff66" : source.TopmostColor);
                break;

            case ActionToggleAll:
                break;

            case ActionMousePlayback:
                action.Set("mouseMode", string.Equals(source.MouseMode, "window", StringComparison.OrdinalIgnoreCase) ? "window" : "screen");
                action.Set("recordKeyboard", source.RecordKeyboard ? "true" : "false");
                action.SetList("mouseEvents", source.MouseEvents);
                break;

            case ActionKeyMap:
                // 旧模型里 mappingTarget 才是实际使用的字段，targetHotkey 是遗留字段。
                string target = !string.IsNullOrWhiteSpace(source.MappingTarget) ? source.MappingTarget! : (source.TargetHotkey ?? "");
                action.Set("target", target);
                break;

            case ActionPowershell:
                action.Set("script", source.Powershell);
                break;
        }

        return entry;
    }

    /// <summary>v2 条目 → 领域模型（含触发条件编译）。</summary>
    public static MacroDefinition ToDefinition(MacroEntry entry)
    {
        var definition = new MacroDefinition
        {
            Id = entry.Id,
            Name = entry.Name,
            Enabled = entry.Enabled,
            Group = entry.Group ?? "",
            TriggerText = entry.Trigger.Hotkey,
            TriggerMode = string.Equals(entry.Trigger.Mode, "sequence", StringComparison.OrdinalIgnoreCase)
                ? TriggerMode.Sequence
                : TriggerMode.All,
            PartialMatch = entry.Trigger.PartialMatch,
            BlockOriginal = entry.Trigger.BlockOriginal,
            SequenceTimeoutMs = entry.Trigger.SequenceTimeoutMs > 0
                ? entry.Trigger.SequenceTimeoutMs
                : TriggerSpec.DefaultSequenceTimeoutMs,
            ActionId = entry.Action.Id,
            Parameters = entry.Action.Parameters.Clone(),
        };

        definition.Compile();
        return definition;
    }

    public static List<MacroDefinition> ToDefinitions(MacroDocument document) =>
        document.Macros.Select(ToDefinition).ToList();

    /// <summary>一组 v2 条目 → 领域模型（v3 里"当前应用套的宏"用这个）。</summary>
    public static List<MacroDefinition> ToDefinitions(IEnumerable<MacroEntry> entries) =>
        entries.Select(ToDefinition).ToList();

    // ---------------- v2 → v3 ----------------

    /// <summary>迁移生成的顶层预设 id（确定性：同一份 v2 配置迁移多次结果一致）。</summary>
    public const string DefaultPresetId = "preset-default";

    /// <summary>迁移生成的 default 应用套 id。</summary>
    public const string DefaultAppSetId = "appset-default";

    /// <summary>
    /// v2（一层扁平 macros）→ v3（两层：预设 → 应用套 → 宏）。
    ///
    /// 迁移口径（M2b 边界第二节）：现有扁平宏**整体**放进「默认配置 → default 套」，
    /// 用户随后在界面上按应用拆分；迁移前由存储层另存 backups/ 快照。
    /// 确定性 id + 不改任何宏字段 ⇒ 迁移是幂等的（同一份输入永远得到同一份输出）。
    ///
    /// 名字不含版本号：它产出的是"当前版本的聚合文档"，v4 之后依旧成立（形状没变，只是版本号与落盘方式变了）。
    /// </summary>
    public static PresetDocument ToPresetDocument(MacroDocument? v2, string? generator = null)
    {
        var document = new PresetDocument
        {
            Version = PresetDocument.CurrentVersion,
            Generator = generator ?? v2?.Generator,
        };

        var preset = new PresetEntry
        {
            Id = DefaultPresetId,
            Name = "默认配置",
        };

        preset.Apps.Add(new AppSetEntry
        {
            Id = DefaultAppSetId,
            Name = "default",
            IsDefault = true,
            Macros = v2?.Macros is null ? new List<MacroEntry>() : new List<MacroEntry>(v2.Macros),
        });

        document.Presets.Add(preset);
        document.Settings.ActivePresetId = preset.Id;
        return document;
    }

    /// <summary>
    /// v3 → v4：**结构升级**（版本号 + 落盘形状），不动任何宏字段。
    ///
    /// 为什么不在这一层把参数值"猜"成类型化 JSON：Core 不认识任何动作，也无法知道
    /// `"3"` 到底是一个整数字段还是一个内容就是 "3" 的文本字段 —— 猜错的后果是把用户正文
    /// 静默改成数组。真正的类型化发生在**知道 schema 的地方**：界面（按字段类型写值）
    /// 与插件的 <c>Normalize</c>（引擎加载目录后调用）。读取侧本来就容错，所以这里不转也不会丢东西。
    /// </summary>
    public static PresetDocument UpgradeV3ToV4(PresetDocument? v3, string? generator = null)
    {
        var document = v3 ?? new PresetDocument();
        document.Version = PresetDocument.CurrentVersion;
        if (!string.IsNullOrWhiteSpace(generator)) document.Generator = generator;

        document.Presets ??= new List<PresetEntry>();
        document.Settings ??= new SettingsEntry();
        return document;
    }

    /// <summary>v1（旧 macros.json）→ 当前版本：链式复用 v1→v2 再 v2→当前。</summary>
    public static PresetDocument FromLegacyToPresetDocument(LegacyConfig? legacy, string? generator = null) =>
        ToPresetDocument(FromLegacy(legacy, generator), generator);

}

/// <summary>打开项（v2 参数里以 JSON 存放的结构化数据）。</summary>
public sealed record LaunchItemData(string Path, string Args);
