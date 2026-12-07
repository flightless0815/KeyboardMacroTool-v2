using System.Text.Json.Serialization;

namespace Kmt.Core.Config;

/*
 * 旧版配置（macros.json，v1）的数据传输对象。
 *
 * 字段名必须与旧文件里的 JSON 名称逐字一致 —— 这是"双格式并存"过渡期能读旧配置的前提。
 * 旧文件由 JavaScriptSerializer 生成，字段名即旧 C# 字段名（全小写驼峰）。
 */

public sealed class LegacyLaunchItem
{
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("args")] public string? Args { get; set; }
}

public sealed class LegacyMouseStep
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("x")] public int X { get; set; }
    [JsonPropertyName("y")] public int Y { get; set; }
    [JsonPropertyName("t")] public int T { get; set; }
    [JsonPropertyName("button")] public string? Button { get; set; }
    [JsonPropertyName("down")] public bool Down { get; set; }
    [JsonPropertyName("key")] public int Key { get; set; }
}

public sealed class LegacyMacro
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("hotkey")] public string? Hotkey { get; set; }
    [JsonPropertyName("hotkeyMode")] public string? HotkeyMode { get; set; }
    [JsonPropertyName("action")] public string? Action { get; set; }
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("partialMatch")] public bool PartialMatch { get; set; } = true;
    [JsonPropertyName("blockOriginal")] public bool BlockOriginal { get; set; }

    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("args")] public string? Args { get; set; }
    [JsonPropertyName("targetHotkey")] public string? TargetHotkey { get; set; }
    [JsonPropertyName("mappingTarget")] public string? MappingTarget { get; set; }
    [JsonPropertyName("mouseMode")] public string? MouseMode { get; set; }
    [JsonPropertyName("topmostColor")] public string? TopmostColor { get; set; }
    [JsonPropertyName("powershell")] public string? Powershell { get; set; }
    [JsonPropertyName("recordKeyboard")] public bool RecordKeyboard { get; set; }

    [JsonPropertyName("launches")] public List<LegacyLaunchItem>? Launches { get; set; }
    [JsonPropertyName("mouseEvents")] public List<LegacyMouseStep>? MouseEvents { get; set; }
}

public sealed class LegacyConfig
{
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("macros")] public List<LegacyMacro>? Macros { get; set; }
}
