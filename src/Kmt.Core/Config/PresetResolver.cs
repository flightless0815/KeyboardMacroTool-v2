namespace Kmt.Core.Config;

/// <summary>手动锁定的应用套（"手动选过就锁定，直到切换顶层或点恢复自动"）。</summary>
public readonly record struct AppSetLock(string PresetId, string AppSetId);

/// <param name="PresetId">生效的顶层预设 id。</param>
/// <param name="AppSetId">生效的应用套 id。</param>
/// <param name="AppSetName">应用套名字（给状态条显示）。</param>
/// <param name="MatchedProcess">命中的进程名（未命中时为 null）。</param>
/// <param name="Locked">是否来自手动锁定。</param>
/// <param name="IsDefaultAppSet">是否落在该顶层的 default 套上。</param>
public readonly record struct AppSetSelection(
    string PresetId,
    string AppSetId,
    string AppSetName,
    string? MatchedProcess,
    bool Locked,
    bool IsDefaultAppSet);

/// <summary>
/// 「当前该用哪个应用套」的判定 —— 纯函数，可脱离界面与 Win32 逐条单测（M2b 验收判据③）。
///
/// **用途（0.2.0 M4）**：这份实现只服务界面预览（"我现在会落到哪个套"），**不代表引擎行为**。
/// 引擎自己那条路径见 EngineHost.ActiveRuntime：读不到前台时它**保持当前套**，而这里会兜底到
/// default 套 —— 两份实现当初就是这么分歧的。改判定语义时改引擎那份，别改这份。
///
/// 规则（M2b 边界第一节）：
///   1. **手动锁定优先**：锁定的应用套还在、且锁定是针对当前顶层预设的 → 直接用它；
///      切换顶层预设后锁定自动失效（用户换了"世界"，旧的锁定没有意义）；
///   2. 否则按该预设里应用套的**声明顺序**取第一个命中的（default 套不参与匹配，它只兜底）；
///   3. 都没命中 → default 套；
///   4. 没有 default 标记（手改配置）→ 退回第一个应用套（归一化本该补好它，这里再兜一层）。
///
/// 匹配口径：进程名**不含目录与扩展名、忽略大小写**，两侧都做归一化 —— 这样
/// 配置里写 "chrome"、"chrome.exe"、"C:\...\chrome.exe" 都是同一件事。
/// </summary>
public static class PresetResolver
{
    public static AppSetSelection? Resolve(PresetDocument document, string? foregroundProcess, AppSetLock? manualLock = null)
    {
        PresetEntry? preset = document.ActivePreset();
        return preset is null ? null : Resolve(preset, foregroundProcess, manualLock);
    }

    public static AppSetSelection? Resolve(PresetEntry preset, string? foregroundProcess, AppSetLock? manualLock = null)
    {
        if (preset.Apps is null || preset.Apps.Count == 0) return null;

        // 1) 手动锁定（仅当锁定针对当前预设、且目标应用套仍然存在）
        if (manualLock is { } @lock && string.Equals(@lock.PresetId, preset.Id, StringComparison.OrdinalIgnoreCase))
        {
            AppSetEntry? locked = preset.Apps.FirstOrDefault(a => string.Equals(a.Id, @lock.AppSetId, StringComparison.OrdinalIgnoreCase));
            if (locked is not null)
            {
                return new AppSetSelection(preset.Id, locked.Id, locked.Name, null, Locked: true, locked.IsDefault);
            }
        }

        // 2) 按声明顺序取首个命中（default 套不参与）
        string process = PresetNormalizer.NormalizeProcessName(foregroundProcess);
        if (process.Length > 0)
        {
            foreach (AppSetEntry app in preset.Apps)
            {
                if (app.IsDefault) continue;
                if (!Matches(app, process)) continue;

                return new AppSetSelection(preset.Id, app.Id, app.Name, process, Locked: false, IsDefaultAppSet: false);
            }
        }

        // 3) 兜底：default 套
        AppSetEntry? fallback = preset.Apps.FirstOrDefault(a => a.IsDefault) ?? preset.Apps[0];
        return new AppSetSelection(preset.Id, fallback.Id, fallback.Name, null, Locked: false, fallback.IsDefault);
    }

    /// <summary>某个应用套是否匹配这个（已归一化的）进程名。</summary>
    public static bool Matches(AppSetEntry app, string normalizedProcess)
    {
        if (app.IsDefault || app.Match is null) return false;

        foreach (string candidate in app.Match)
        {
            if (string.Equals(PresetNormalizer.NormalizeProcessName(candidate), normalizedProcess, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>切换顶层预设时锁定是否失效（用于引擎与界面同步状态）。</summary>
    public static bool IsLockStillValid(AppSetLock? manualLock, PresetEntry? preset)
    {
        if (manualLock is not { } @lock || preset is null) return false;
        return string.Equals(@lock.PresetId, preset.Id, StringComparison.OrdinalIgnoreCase)
               && preset.Apps.Any(a => string.Equals(a.Id, @lock.AppSetId, StringComparison.OrdinalIgnoreCase));
    }
}
