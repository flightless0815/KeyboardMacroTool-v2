using System.Text.Json;
using System.Text.Json.Serialization;
using Kmt.Contracts.Actions;

namespace Kmt.Core.Config;

/*
 * v2 配置文档（engine.json）。
 *
 * 设计要点：
 *   - 动作参数统一为 id + parameters（内置动作与后续插件动作同一模型），
 *     结构化数据（打开项列表、鼠标事件序列）以 JSON 文本存放在 parameters 里，
 *     这样核心模型不必认识任何具体动作。
 *   - 触发条件独立成 trigger 子对象，配置结构即领域结构，便于校验与迁移。
 */

public sealed class MacroDocument
{
    public const int CurrentVersion = 2;

    [JsonPropertyName("version")] public int Version { get; set; } = CurrentVersion;

    /// <summary>写入者标识（引擎名 + 版本），便于日后排查配置来自哪一版。</summary>
    [JsonPropertyName("generator")] public string? Generator { get; set; }

    [JsonPropertyName("macros")] public List<MacroEntry> Macros { get; set; } = new();
}

public sealed class TriggerEntry
{
    [JsonPropertyName("mode")] public string Mode { get; set; } = "all";

    [JsonPropertyName("hotkey")] public string Hotkey { get; set; } = "";

    [JsonPropertyName("partialMatch")] public bool PartialMatch { get; set; } = true;

    [JsonPropertyName("blockOriginal")] public bool BlockOriginal { get; set; }

    [JsonPropertyName("sequenceTimeoutMs")] public int SequenceTimeoutMs { get; set; } = 3000;
}

public sealed class ActionEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    /// <summary>
    /// 动作参数（v4 起为类型化 JSON：数字是数字、布尔是布尔、列表是真数组）。
    ///
    /// 读取一律容错：老配置里这些值是转义字符串（`"launches": "[{...}]"`），
    /// 手改配置的人也会把 <c>3</c> 写成 <c>"3"</c> —— 详见 <see cref="ActionParameters"/>。
    /// </summary>
    [JsonPropertyName("parameters")]
    public ActionParameters Parameters { get; set; } = new();

    public string Get(string key) => Parameters.GetString(key);

    public bool GetBool(string key) => Parameters.GetBool(key);

    public void Set(string key, string? value) => Parameters.Set(key, value);

    public void Set(string key, int value) => Parameters.Set(key, value);

    public void Set(string key, bool value) => Parameters.Set(key, value);

    /// <summary>把结构化数据写成真 JSON 数组（v4 起不再塞进字符串）。</summary>
    public void SetList<T>(string key, IReadOnlyCollection<T>? items) => Parameters.Set(key, items);

    public List<T>? GetList<T>(string key) => Parameters.GetList<T>(key)?.ToList();
}

public sealed class MacroEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    [JsonPropertyName("name")] public string Name { get; set; } = "";

    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;

    /// <summary>
    /// 分组（用途维度：截图/窗口/文本…），单层字符串，仅用于界面组织与组级启用/禁用。
    /// 空字符串表示未分组。v3 起新增；v2 阅读时缺失即为空，属向后兼容的加字段。
    /// </summary>
    [JsonPropertyName("group")] public string Group { get; set; } = "";

    [JsonPropertyName("trigger")] public TriggerEntry Trigger { get; set; } = new();

    [JsonPropertyName("action")] public ActionEntry Action { get; set; } = new();
}
