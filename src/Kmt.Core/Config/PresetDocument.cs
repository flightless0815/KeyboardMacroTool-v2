using System.Text.Json.Serialization;

namespace Kmt.Core.Config;

/*
 * v3 配置文档（engine.json）—— 两层模型：
 *
 *   顶层「宏配置」(preset)：互斥，手动切换（例如 日常 / 游戏 / 直播）。
 *     每个顶层下按应用分成若干「应用套」(app set)：按当前前台软件的进程名自动切换，
 *     另外每个顶层恰好有一个 default 套，用来兜住"当前软件没有专属套"的情况。
 *
 * 为什么放在配置里而不是界面里：引擎是配置的唯一真源（ADR 0004），界面与托盘都只是
 * "提交一份新文档 + 让引擎重载"，所以这层结构必须落在文档结构里。
 *
 * 兼容性：version 是**唯一的拒绝依据** —— 读到比 CurrentVersion 新的版本号必须拒绝读取并进入
 * 只读模式，绝不按"没有宏"处理（那会让一次保存把用户配置清空；见 docs/M2-IPC.md 与 M2b 边界）。
 */

public sealed class PresetDocument
{
    /// <summary>
    /// 当前配置版本。
    ///
    /// 3 → 4（M3a）：动作参数改为**类型化 JSON**（数字/布尔/数组按其类型存，不再是被转义的字符串），
    /// 落盘改为**按顶层预设拆文件**（`engine.json` 索引 + `presets/&lt;id&gt;.json`）。
    /// 版本号仍是唯一的拒绝依据：读到比这个更大的版本 → 拒绝读取并进入只读模式。
    /// </summary>
    public const int CurrentVersion = 4;

    [JsonPropertyName("version")] public int Version { get; set; } = CurrentVersion;

    /// <summary>写入者标识（引擎名 + 版本），便于日后排查配置来自哪一版。</summary>
    [JsonPropertyName("generator")] public string? Generator { get; set; }

    [JsonPropertyName("presets")] public List<PresetEntry> Presets { get; set; } = new();

    [JsonPropertyName("settings")] public SettingsEntry Settings { get; set; } = new();

    /// <summary>按下标找预设；越界返回 null。</summary>
    public PresetEntry? PresetAt(int index) => index >= 0 && index < Presets.Count ? Presets[index] : null;

    /// <summary>按 id 找预设（忽略大小写）；找不到返回 null。</summary>
    public PresetEntry? FindPreset(string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : Presets.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>当前生效的顶层预设：按 settings.activePresetId 找，找不到就用第一个。</summary>
    public PresetEntry? ActivePreset()
    {
        PresetEntry? active = FindPreset(Settings.ActivePresetId);
        if (active is not null) return active;
        return Presets.Count > 0 ? Presets[0] : null;
    }

    /// <summary>当前生效应用套里的宏（引擎触发判定的输入）。</summary>
    public List<MacroEntry> ActiveMacros(string? foregroundProcess = null)
    {
        PresetEntry? preset = ActivePreset();
        if (preset is null) return new List<MacroEntry>();

        AppSetSelection? selection = PresetResolver.Resolve(preset, foregroundProcess);
        if (selection is not { } chosen) return new List<MacroEntry>();

        return preset.Apps.FirstOrDefault(a => string.Equals(a.Id, chosen.AppSetId, StringComparison.OrdinalIgnoreCase))?.Macros
               ?? new List<MacroEntry>();
    }

    /// <summary>文档里所有宏（跨预设、跨应用套）—— 搜索、冲突检测、工具脚本用。</summary>
    public IEnumerable<MacroEntry> AllMacros()
    {
        foreach (PresetEntry preset in Presets)
        {
            foreach (AppSetEntry app in preset.Apps)
            {
                foreach (MacroEntry macro in app.Macros) yield return macro;
            }
        }
    }
}

public sealed class PresetEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    [JsonPropertyName("name")] public string Name { get; set; } = "";

    [JsonPropertyName("apps")] public List<AppSetEntry> Apps { get; set; } = new();

    /// <summary>该顶层的 default 套：没有任何应用命中时使用（归一化后必然存在且唯一）。</summary>
    public AppSetEntry? DefaultAppSet() =>
        Apps.FirstOrDefault(a => a.IsDefault) ?? (Apps.Count > 0 ? Apps[0] : null);
}

public sealed class AppSetEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    [JsonPropertyName("name")] public string Name { get; set; } = "";

    /// <summary>
    /// 匹配的进程名（不含扩展名、忽略大小写）。为空表示这是一个"不匹配任何具体应用"的套，
    /// 通常就是 default 套。
    /// </summary>
    [JsonPropertyName("match")] public List<string> Match { get; set; } = new();

    /// <summary>是否 default 套：每个顶层恰好一个。</summary>
    [JsonPropertyName("isDefault")] public bool IsDefault { get; set; }

    [JsonPropertyName("macros")] public List<MacroEntry> Macros { get; set; } = new();
}

public sealed class SettingsEntry
{
    /// <summary>当前生效的顶层预设 id（写进配置，重启后保持）。</summary>
    [JsonPropertyName("activePresetId")] public string? ActivePresetId { get; set; }

    /// <summary>前台进程探测轮询间隔（毫秒）；每次按键时另有一次即时核对。</summary>
    [JsonPropertyName("foregroundPollMs")] public int ForegroundPollMs { get; set; } = 300;

    [JsonPropertyName("logVerbose")] public bool LogVerbose { get; set; }

    /// <summary>
    /// 日志保留天数（0 = 不按天数清理）。两条清理策略并存：这条管"时长"，
    /// <see cref="LogMaxMB"/> 管"占用"，任一超限即清理，0 表示关掉该条。
    /// </summary>
    [JsonPropertyName("logRetainDays")] public int LogRetainDays { get; set; } = Diagnostics.LogCleanupPolicy.DefaultRetainDays;

    /// <summary>日志占用上限（MB，0 = 不按占用清理）。引擎与界面各清自己的文件，共用这一个阈值。</summary>
    [JsonPropertyName("logMaxMB")] public int LogMaxMB { get; set; } = Diagnostics.LogCleanupPolicy.DefaultMaxMB;

    [JsonPropertyName("logTriggers")] public bool LogTriggers { get; set; } = true;

    /// <summary>记录前 N 个按键事件的原始键码（0 = 关闭；排查热键问题时临时开启）。</summary>
    [JsonPropertyName("traceKeyCount")] public int TraceKeyCount { get; set; }

    /// <summary>记录前 N 个 Raw Input 事件的原始信息（0 = 关闭）。</summary>
    [JsonPropertyName("traceRawCount")] public int TraceRawCount { get; set; }

    /// <summary>单个动作的执行超时（毫秒）。插件代码不可信，必须有上限。</summary>
    [JsonPropertyName("actionTimeoutMs")] public int ActionTimeoutMs { get; set; } = 2000;

    /// <summary>同一插件连续失败多少次就熔断（本次会话内不再执行它的动作）。</summary>
    [JsonPropertyName("pluginFailureThreshold")] public int PluginFailureThreshold { get; set; } = 5;
}
