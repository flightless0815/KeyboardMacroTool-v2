namespace Kmt.Core.Config;

/// <summary>读到的配置版本该怎么处理。</summary>
public enum ConfigVersionVerdict
{
    /// <summary>就是当前版本，直接使用。</summary>
    Current,

    /// <summary>旧版本，需要迁移到当前版本（迁移后另存备份）。</summary>
    NeedsMigration,

    /// <summary>比当前版本更新：必须拒绝读取并进入只读模式（绝不按"没有宏"处理）。</summary>
    TooNew,

    /// <summary>版本号非法（缺失 / 不是正整数）。</summary>
    Invalid,
}

/// <summary>
/// 版本策略：**把"版本号怎么处理"做成一个纯函数**，因为它决定的是"会不会把用户配置清空"这种
/// 不可逆后果 —— 必须能被单测逐条钉住，而不是散落在读取路径里靠人记。
///
/// 背景：M1 的读取路径只会拒绝"解析失败"，不会拒绝"结构变了但解析成功"的文档；
/// 一旦新结构里没有旧字段（例如 v3 的 macros 在 presets 里），旧引擎会按"没有宏"处理，
/// 接着一次保存就把宏写没了。所以版本号必须是唯一的拒绝依据。
/// </summary>
public static class ConfigVersionPolicy
{
    public static ConfigVersionVerdict Check(int version, int currentVersion)
    {
        if (version <= 0) return ConfigVersionVerdict.Invalid;
        if (version == currentVersion) return ConfigVersionVerdict.Current;
        return version < currentVersion ? ConfigVersionVerdict.NeedsMigration : ConfigVersionVerdict.TooNew;
    }

    /// <summary>该判定是否允许引擎使用这份配置（只有 Current 与 NeedsMigration 可以）。</summary>
    public static bool IsUsable(ConfigVersionVerdict verdict) =>
        verdict is ConfigVersionVerdict.Current or ConfigVersionVerdict.NeedsMigration;

    /// <summary>给用户看的说明（进入只读模式时写进日志与状态）。</summary>
    public static string Describe(ConfigVersionVerdict verdict, int version, int currentVersion) => verdict switch
    {
        ConfigVersionVerdict.Current => $"配置版本 {version} 与引擎一致",
        ConfigVersionVerdict.NeedsMigration => $"配置版本 {version} 需要迁移到 {currentVersion}",
        ConfigVersionVerdict.TooNew =>
            $"配置版本 {version} 比本引擎支持的 {currentVersion} 更新：已拒绝读取并进入只读模式" +
            "（请升级引擎；在此期间引擎不会覆写你的配置文件）",
        _ => $"配置版本号非法（读到的值：{version}）：已拒绝读取并进入只读模式",
    };
}
