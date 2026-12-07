using System.Text.Json;

namespace Kmt.Core.Config;

/// <param name="Version">读到的版本号（-1 = 缺失或非法）。</param>
/// <param name="Verdict">版本判定结果。</param>
/// <param name="Document">可用文档；<see cref="ConfigVersionVerdict.TooNew"/> / <see cref="ConfigVersionVerdict.Invalid"/> 时为 null。</param>
/// <param name="Warnings">归一化过程中补做/修正过的地方。</param>
/// <param name="Error">不可用时的原因（写进日志与状态，界面据此提示）。</param>
public readonly record struct ConfigReadResult(
    int Version,
    ConfigVersionVerdict Verdict,
    PresetDocument? Document,
    IReadOnlyList<string> Warnings,
    string? Error)
{
    public bool IsUsable => Document is not null;
}

/// <summary>
/// 配置文本 → 当前版本（v4）文档的**纯读取器**（不碰文件、不备份、不落盘）。
///
/// 为什么把它放在 Core 而不是存储层：这一段逻辑决定的是"会不会把用户配置读成空并覆写掉"，
/// 属于最该被单测钉死的部分；存储层（Kmt.Infrastructure）只负责读写文件、拆文件、备份与原子替换，
/// 于是"版本拒绝 / 迁移链 / 归一化"全都可以在零依赖测试里逐条验证。
///
/// 版本处置（当前版本 4）：
///   · version == 4  → 直接反序列化 + 归一化；
///   · version == 3  → 结构升级到 v4（形状未变，只升版本号）+ 归一化，落盘时会被拆成索引 + 预设文件；
///   · version == 2  → 链式迁移 v2→v3→v4；
///   · version &gt; 4  → **拒绝**（TooNew）：绝不按"没有宏"处理，否则一次保存就会清空用户配置；
///   · 其它（缺失/0/负数）→ **拒绝**（Invalid）。
///
/// 额外守一条：**索引文件不能被当成完整文档读**（`presets[].file` 而没有 `apps`）——
/// 那样每个顶层都会变成"没有应用套"，归一化再补一个空套，用户看到的就是"宏全没了"。
/// </summary>
public static class ConfigDocumentReader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>只读版本号（不解析全文）；缺失或非法返回 -1。</summary>
    public static int ReadVersion(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            if (document.RootElement.ValueKind != JsonValueKind.Object) return -1;
            if (!document.RootElement.TryGetProperty("version", out JsonElement version)) return -1;
            return version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int value) ? value : -1;
        }
        catch (JsonException)
        {
            return -1;
        }
    }

    public static ConfigReadResult Read(string json, string? generator = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new ConfigReadResult(-1, ConfigVersionVerdict.Invalid, null, Array.Empty<string>(), "配置内容为空");

        if (LooksLikeIndex(json))
        {
            return new ConfigReadResult(-1, ConfigVersionVerdict.Invalid, null, Array.Empty<string>(),
                "这是一份索引文件（只有 presets[].file，没有 apps）：它必须和 presets/ 下的预设文件一起读，" +
                "单独读会把每个顶层当成空配置");
        }

        int version = ReadVersion(json);
        ConfigVersionVerdict verdict = ConfigVersionPolicy.Check(version, PresetDocument.CurrentVersion);

        if (!ConfigVersionPolicy.IsUsable(verdict))
            return new ConfigReadResult(version, verdict, null, Array.Empty<string>(),
                ConfigVersionPolicy.Describe(verdict, version, PresetDocument.CurrentVersion));

        try
        {
            PresetDocument? document = verdict switch
            {
                ConfigVersionVerdict.Current => JsonSerializer.Deserialize<PresetDocument>(json, Options),
                ConfigVersionVerdict.NeedsMigration when version == 3 =>
                    ConfigMigration.UpgradeV3ToV4(JsonSerializer.Deserialize<PresetDocument>(json, Options), generator),
                ConfigVersionVerdict.NeedsMigration when version == 2 =>
                    ConfigMigration.ToPresetDocument(JsonSerializer.Deserialize<MacroDocument>(json, Options), generator),
                _ => null,
            };

            if (document is null)
            {
                return new ConfigReadResult(version, ConfigVersionVerdict.Invalid, null, Array.Empty<string>(),
                    "配置内容为空或不是合法对象");
            }

            var warnings = new List<string>();
            if (verdict == ConfigVersionVerdict.NeedsMigration)
            {
                warnings.Add(version == 3
                    ? $"已把版本 3 的配置升级到 v{PresetDocument.CurrentVersion}（结构未变；落盘时会拆成 " +
                      $"{PresetIndexDocument.FileName} 索引 + {PresetIndexDocument.PresetDirectory}/ 下每个顶层一个文件）"
                    : $"已把版本 {version} 的配置迁移到 v{PresetDocument.CurrentVersion}（原文件不会被改写，迁移前另有 backups/ 快照）");
            }

            if (!string.IsNullOrWhiteSpace(generator)) document.Generator = generator;
            warnings.AddRange(PresetNormalizer.Normalize(document));

            return new ConfigReadResult(version, verdict, document, warnings, null);
        }
        catch (JsonException ex)
        {
            return new ConfigReadResult(version, ConfigVersionVerdict.Invalid, null, Array.Empty<string>(),
                "解析配置失败：" + ex.Message);
        }
    }

    private static bool LooksLikeIndex(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            return PresetFileLayout.LooksLikeIndexDocument(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
