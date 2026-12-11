namespace Kmt.Core.Config;

/// <summary>
/// v3 文档的**归一化**：把手改配置、迁移残留、界面半成品等各种输入收敛成"引擎能直接用的形状"。
///
/// 为什么需要它、以及为什么是**警告而不是报错**：
/// 配置文件是可以被人手改的（这正是"配置文件是唯一真源"的代价）。归一化要保证引擎永远拿得到一份
/// 结构完整的文档（每个顶层至少一个应用套、恰好一个 default 套、合理的轮询间隔），
/// 但**不能**因为一个小毛病就拒绝整份配置 —— 那等于让用户改错一个字段就失去全部宏。
/// 所以：能补的补上、能修的修好，每一处修正都留下警告（界面与日志都能看到）。
///
/// 纯函数：不碰文件、不抛异常、可反复调用（幂等）。
/// </summary>
public static class PresetNormalizer
{
    /// <summary>前台轮询间隔的允许范围（毫秒）：下限避免变成忙轮询，上限保证切换手感。</summary>
    public const int MinForegroundPollMs = 100;
    public const int MaxForegroundPollMs = 5000;

    /// <summary>动作超时的允许范围（毫秒）：太小会误判正常动作，太大等于没有上限。</summary>
    public const int MinActionTimeoutMs = 200;
    public const int MaxActionTimeoutMs = 30000;

    /// <summary>插件熔断阈值的允许范围（连续失败次数）。</summary>
    public const int MinPluginFailureThreshold = 1;
    public const int MaxPluginFailureThreshold = 50;

    public static List<string> Normalize(PresetDocument document)
    {
        var warnings = new List<string>();

        if (document.Presets is null) document.Presets = new List<PresetEntry>();
        document.Settings ??= new SettingsEntry();

        if (document.Presets.Count == 0)
        {
            // 空文档也得能用：给一个「默认配置 → default」骨架，而不是让界面面对"什么都没有"。
            document.Presets.Add(new PresetEntry
            {
                Id = ConfigMigration.DefaultPresetId,
                Name = "默认配置",
                Apps = { new AppSetEntry { Id = ConfigMigration.DefaultAppSetId, Name = "default", IsDefault = true } },
            });
            warnings.Add("配置里没有任何顶层预设：已补一个「默认配置」（含 default 应用套）");
        }

        for (int i = 0; i < document.Presets.Count; i++)
        {
            PresetEntry preset = document.Presets[i];

            if (string.IsNullOrWhiteSpace(preset.Id))
            {
                preset.Id = $"preset-{i + 1}";
                warnings.Add($"第 {i + 1} 个预设缺少 id：已补为 {preset.Id}");
            }

            if (string.IsNullOrWhiteSpace(preset.Name)) preset.Name = $"配置 {i + 1}";

            preset.Apps ??= new List<AppSetEntry>();

            if (preset.Apps.Count == 0)
            {
                preset.Apps.Add(new AppSetEntry
                {
                    Id = preset.Id + "-default",
                    Name = "default",
                    IsDefault = true,
                });
                warnings.Add($"预设「{preset.Name}」没有任何应用套：已补一个 default 套");
            }

            NormalizeAppSets(preset, warnings);
        }

        NormalizeSettings(document, warnings);
        return warnings;
    }

    private static void NormalizeAppSets(PresetEntry preset, List<string> warnings)
    {
        List<AppSetEntry> defaults = preset.Apps.Where(a => a.IsDefault).ToList();

        if (defaults.Count == 0)
        {
            preset.Apps[0].IsDefault = true;
            warnings.Add($"预设「{preset.Name}」没有标记 default 套：已把第一个应用套「{preset.Apps[0].Name}」设为 default");
        }
        else if (defaults.Count > 1)
        {
            for (int i = 1; i < defaults.Count; i++) defaults[i].IsDefault = false;
            warnings.Add($"预设「{preset.Name}」有 {defaults.Count} 个 default 套：只保留第一个，其余已取消标记");
        }

        for (int i = 0; i < preset.Apps.Count; i++)
        {
            AppSetEntry app = preset.Apps[i];
            app.Match ??= new List<string>();
            app.Macros ??= new List<MacroEntry>();

            if (string.IsNullOrWhiteSpace(app.Id))
            {
                app.Id = $"{preset.Id}-app-{i + 1}";
                warnings.Add($"预设「{preset.Name}」第 {i + 1} 个应用套缺少 id：已补为 {app.Id}");
            }

            if (string.IsNullOrWhiteSpace(app.Name)) app.Name = app.IsDefault ? "default" : $"应用 {i + 1}";

            // default 套的语义是"没有应用命中时用它"，所以它自己不该带匹配条件 ——
            // 带了会让"未命中"这件事变得含糊（到底算命中还是没命中？），这里直接清掉。
            if (app.IsDefault && app.Match.Count > 0)
            {
                app.Match.Clear();
                warnings.Add($"预设「{preset.Name}」的 default 套「{app.Name}」带有匹配条件：已清空（default 只用于兜底）");
            }

            // 匹配项统一成"不含扩展名、去空白"的形式，并去重（比较忽略大小写）。
            if (!app.IsDefault)
            {
                var cleaned = new List<string>();
                foreach (string? raw in app.Match)
                {
                    string name = NormalizeProcessName(raw);
                    if (name.Length == 0) continue;
                    if (!cleaned.Contains(name, StringComparer.OrdinalIgnoreCase)) cleaned.Add(name);
                }

                if (cleaned.Count != app.Match.Count || !cleaned.SequenceEqual(app.Match, StringComparer.Ordinal))
                {
                    app.Match = cleaned;
                }
            }
        }
    }

    private static void NormalizeSettings(PresetDocument document, List<string> warnings)
    {
        SettingsEntry settings = document.Settings;

        if (settings.ForegroundPollMs < MinForegroundPollMs)
        {
            settings.ForegroundPollMs = MinForegroundPollMs;
            warnings.Add($"前台轮询间隔过小（下限 {MinForegroundPollMs} 毫秒）：已修正");
        }
        else if (settings.ForegroundPollMs > MaxForegroundPollMs)
        {
            settings.ForegroundPollMs = MaxForegroundPollMs;
            warnings.Add($"前台轮询间隔过大（上限 {MaxForegroundPollMs} 毫秒）：已修正");
        }

        // 日志清理（0.2.1）：两条策略并存，0 = 关掉该条，所以 0 是**合法值**，只有负数/超上限才修。
        if (settings.LogRetainDays < 0 || settings.LogRetainDays > Diagnostics.LogCleanupPolicy.MaxRetainDays)
        {
            settings.LogRetainDays = Diagnostics.LogCleanupPolicy.DefaultRetainDays;
            warnings.Add($"日志保留天数非法：已改回默认 {Diagnostics.LogCleanupPolicy.DefaultRetainDays} 天");
        }

        if (settings.LogMaxMB < 0 || settings.LogMaxMB > Diagnostics.LogCleanupPolicy.MaxMaxMB)
        {
            settings.LogMaxMB = Diagnostics.LogCleanupPolicy.DefaultMaxMB;
            warnings.Add($"日志占用上限非法：已改回默认 {Diagnostics.LogCleanupPolicy.DefaultMaxMB} MB");
        }

        if (settings.TraceKeyCount < 0) settings.TraceKeyCount = 0;
        if (settings.TraceRawCount < 0) settings.TraceRawCount = 0;

        // 动作执行的上限：太小的超时会让正常动作被误判为超时，太大则等于没有上限（钩子被摘除的风险）。
        if (settings.ActionTimeoutMs < MinActionTimeoutMs)
        {
            settings.ActionTimeoutMs = MinActionTimeoutMs;
            warnings.Add($"动作超时过小（下限 {MinActionTimeoutMs} 毫秒）：已修正");
        }
        else if (settings.ActionTimeoutMs > MaxActionTimeoutMs)
        {
            settings.ActionTimeoutMs = MaxActionTimeoutMs;
            warnings.Add($"动作超时过大（上限 {MaxActionTimeoutMs} 毫秒）：已修正");
        }

        if (settings.PluginFailureThreshold < MinPluginFailureThreshold)
        {
            settings.PluginFailureThreshold = MinPluginFailureThreshold;
            warnings.Add($"插件熔断阈值过小（下限 {MinPluginFailureThreshold} 次）：已修正");
        }
        else if (settings.PluginFailureThreshold > MaxPluginFailureThreshold)
        {
            settings.PluginFailureThreshold = MaxPluginFailureThreshold;
            warnings.Add($"插件熔断阈值过大（上限 {MaxPluginFailureThreshold} 次）：已修正");
        }

        if (document.FindPreset(settings.ActivePresetId) is null)
        {
            string? previous = settings.ActivePresetId;
            settings.ActivePresetId = document.Presets[0].Id;
            warnings.Add(string.IsNullOrWhiteSpace(previous)
                ? $"未指定当前顶层预设：已选「{document.Presets[0].Name}」"
                : $"当前顶层预设 id「{previous}」不存在：已改回「{document.Presets[0].Name}」");
        }
    }

    /// <summary>
    /// 进程名归一化：去掉目录与 .exe 后缀、去首尾空白。匹配规则是"不含扩展名、忽略大小写"
    /// （M2b 边界第一节），所以存储时就统一成这个名字，避免"chrome.exe"与"chrome"两种写法打架。
    /// </summary>
    public static string NormalizeProcessName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";

        string name = raw.Trim().Trim('"');
        int slash = name.LastIndexOfAny(new[] { '\\', '/' });
        if (slash >= 0) name = name[(slash + 1)..];

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.Trim();
    }
}
