namespace Kmt.Core.Config;

/// <summary>
/// 新建条目的 id 生成。
///
/// 为什么不用递增序号：两个界面/界面与托盘可能同时新建，递增序号会撞车，而撞车在 v3 里意味着
/// "改到别人的东西"（差异计算按 id 配对）。随机短 id 把这件事的成本降到可以忽略。
/// 前缀保留可读性：日志与差异清单里 `macro-a1b2c3d4` 比裸 id 好认得多。
/// </summary>
public static class ConfigIds
{
    public static string New(string prefix) => prefix + "-" + Guid.NewGuid().ToString("N")[..8];
}
