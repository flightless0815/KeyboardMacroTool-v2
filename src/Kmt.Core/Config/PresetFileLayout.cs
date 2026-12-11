using System.Text.Json.Serialization;

namespace Kmt.Core.Config;

/*
 * v4 的**落盘形状**（内存里仍然是 PresetDocument 这一份聚合，见 PresetDocument.cs）。
 *
 * 为什么要拆：
 *   · 一个顶层预设（含它的应用套与宏）就是一个完整的使用场景，自包含地放一个文件里，
 *     人才找得到、diff 才看得清、手改才敢改；
 *   · 原先是单个 engine.json：138 条宏的配置动一个字就是一整块 diff，且"我想看看游戏那套"
 *     要先在文件里翻半天。
 *
 * 分工（这条边界很重要）：
 *   · **纯映射逻辑在这里**（Core，可单测、不碰文件）；
 *   · 真实的读写、原子替换、备份与回滚在 Kmt.Infrastructure 的 ConfigStore 里。
 */

/// <summary>索引里的一个顶层预设：只有 id / 名字 / 它的文件名。</summary>
public sealed class PresetIndexEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    [JsonPropertyName("name")] public string Name { get; set; } = "";

    /// <summary>相对于配置目录的文件名，例如 <c>presets/preset-default.json</c>。</summary>
    [JsonPropertyName("file")] public string File { get; set; } = "";
}

/// <summary>
/// <c>engine.json</c>：索引 + 全局设置。**不再包含任何宏**。
/// </summary>
public sealed class PresetIndexDocument
{
    public const string FileName = "engine.json";

    /// <summary>预设文件所在子目录（同样在配置目录下）。</summary>
    public const string PresetDirectory = "presets";

    [JsonPropertyName("version")] public int Version { get; set; } = PresetDocument.CurrentVersion;

    [JsonPropertyName("generator")] public string? Generator { get; set; }

    [JsonPropertyName("presets")] public List<PresetIndexEntry> Presets { get; set; } = new();

    [JsonPropertyName("settings")] public SettingsEntry Settings { get; set; } = new();
}

/// <summary>
/// <c>presets/&lt;id&gt;.json</c>：一个顶层预设的全部内容（应用套与宏），自包含。
/// </summary>
public sealed class PresetFileDocument
{
    [JsonPropertyName("version")] public int Version { get; set; } = PresetDocument.CurrentVersion;

    [JsonPropertyName("id")] public string Id { get; set; } = "";

    [JsonPropertyName("name")] public string Name { get; set; } = "";

    [JsonPropertyName("apps")] public List<AppSetEntry> Apps { get; set; } = new();
}

/// <summary>
/// 聚合文档 ↔ 拆分文件的**纯映射**。
///
/// 两个方向都必须是**信息无损**的：拆出去再合回来要和原来逐字段一致（有单测钉着），
/// 否则一次保存就可能悄悄丢掉用户的宏 —— 这类问题在"配置文件是唯一真源"的架构里代价最大。
/// </summary>
public static class PresetFileLayout
{
    /// <summary>预设文件名：只允许安全字符（id 可由人手写，不能让它跑到目录外面去）。</summary>
    public static string FileNameFor(string presetId) => $"{PresetIndexDocument.PresetDirectory}/{SafeId(presetId)}.json";

    /// <summary>
    /// 把 id 收敛成安全的文件名片段：只保留字母/数字/<c>-</c>/<c>_</c>，其余（含**点号**）一律换成下划线。
    /// 点号一刀切是为了彻底断掉 <c>..</c> 这类目录上跳的可能 —— 文件名是从配置里读出来的，
    /// 不能假设它是善意的。
    /// </summary>
    public static string SafeId(string? presetId)
    {
        string raw = (presetId ?? "").Trim();
        if (raw.Length == 0) return "preset";

        var builder = new System.Text.StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }

        string cleaned = builder.ToString().Trim('_');
        return cleaned.Length == 0 ? "preset" : cleaned;
    }

    /// <summary>聚合 → 索引 + 每个顶层一个文件。</summary>
    public static (PresetIndexDocument Index, Dictionary<string, PresetFileDocument> Files) Split(PresetDocument document)
    {
        var index = new PresetIndexDocument
        {
            Version = document.Version,
            Generator = document.Generator,
            Settings = document.Settings,
        };

        var files = new Dictionary<string, PresetFileDocument>(StringComparer.OrdinalIgnoreCase);

        foreach (PresetEntry preset in document.Presets)
        {
            string file = FileNameFor(preset.Id);
            index.Presets.Add(new PresetIndexEntry { Id = preset.Id, Name = preset.Name, File = file });

            files[file] = new PresetFileDocument
            {
                Version = document.Version,
                Id = preset.Id,
                Name = preset.Name,
                Apps = preset.Apps,
            };
        }

        return (index, files);
    }

    /// <summary>
    /// 索引 + 文件 → 聚合。<paramref name="files"/> 里缺哪个文件，就在结果里如实反映
    /// （该顶层变成一个空壳），由调用方决定是"报错"还是"降级"—— 这里不做判断，只做映射。
    /// </summary>
    public static (PresetDocument Document, List<string> MissingFiles) Merge(
        PresetIndexDocument index,
        IReadOnlyDictionary<string, PresetFileDocument> files)
    {
        var document = new PresetDocument
        {
            Version = index.Version,
            Generator = index.Generator,
            Settings = index.Settings ?? new SettingsEntry(),
        };

        var missing = new List<string>();

        foreach (PresetIndexEntry entry in index.Presets)
        {
            if (!files.TryGetValue(entry.File, out PresetFileDocument? file) || file is null)
            {
                missing.Add(entry.File);
                document.Presets.Add(new PresetEntry { Id = entry.Id, Name = entry.Name });
                continue;
            }

            document.Presets.Add(new PresetEntry
            {
                Id = string.IsNullOrWhiteSpace(file.Id) ? entry.Id : file.Id,
                Name = string.IsNullOrWhiteSpace(file.Name) ? entry.Name : file.Name,
                Apps = file.Apps ?? new List<AppSetEntry>(),
            });
        }

        return (document, missing);
    }

    /// <summary>
    /// 判断一段 JSON 是不是"索引文件"（只有 presets[].file、没有 apps）。
    /// 用途：防止把索引当成完整文档读进来 —— 那样每个顶层都会变成"没有应用套"，
    /// 归一化再补一个空套，用户看到的就成了"宏全没了"（绝不能靠运气）。
    /// </summary>
    public static bool LooksLikeIndexDocument(System.Text.Json.JsonElement root)
    {
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
        if (!root.TryGetProperty("presets", out System.Text.Json.JsonElement presets)) return false;
        if (presets.ValueKind != System.Text.Json.JsonValueKind.Array || presets.GetArrayLength() == 0) return false;

        foreach (System.Text.Json.JsonElement preset in presets.EnumerateArray())
        {
            if (preset.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            if (preset.TryGetProperty("apps", out _)) return false;
            if (!preset.TryGetProperty("file", out _)) return false;
        }

        return true;
    }

    /// <summary>
    /// 只从 <c>engine.json</c> 的文本里取出 <c>settings</c> 段（0.2.1）。
    ///
    /// 用途：界面启动时要在**连上引擎之前**就知道日志清理策略（引擎没跑时也得按用户的设置清理），
    /// 而界面又不该持有配置权威。所以这里只做"读一段 JSON"的事：不归一化整份文档、不迁移、不落盘，
    /// 取不到就返回 false，由调用方落回默认值。写配置依然只有引擎一条路（走 IPC）。
    /// </summary>
    public static bool TryReadSettings(string json, out SettingsEntry settings)
    {
        settings = new SettingsEntry();
        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(json, new System.Text.Json.JsonDocumentOptions
            {
                CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            if (!document.RootElement.TryGetProperty("settings", out System.Text.Json.JsonElement element)) return false;
            if (element.ValueKind != System.Text.Json.JsonValueKind.Object) return false;

            SettingsEntry? parsed = System.Text.Json.JsonSerializer.Deserialize<SettingsEntry>(element, SettingsOptions);
            if (parsed is null) return false;

            settings = parsed;
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions SettingsOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}
