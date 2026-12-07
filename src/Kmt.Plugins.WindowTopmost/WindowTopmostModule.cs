using Kmt.Contracts.Actions;

namespace Kmt.Plugins.WindowTopmost;

/// <summary>
/// 窗口置顶插件（M3b 切片②）：把 v1 的 <c>toggle_topmost</c> 动作搬成独立插件。
///
/// 之所以要独立 DLL：这个动作**必须自己碰 Win32**（读/改窗口的 WS_EX_TOPMOST、画一圈边框），
/// 而契约里刻意没有窗口 API。宿主与界面因此完全不认识它 —— 界面上出现的字段、动作名、说明，
/// 全部来自下面这份描述。
/// </summary>
public sealed class WindowTopmostModule : IPluginModule
{
    public int ContractVersion => ActionContract.Version;

    public string Id => "window_topmost";

    public IEnumerable<IMacroAction> CreateActions() => new IMacroAction[] { new ToggleTopmostAction() };
}

/// <summary>
/// <c>toggle_topmost</c>：把**当前前台窗口**在"始终置顶"和普通之间切换。
///
/// 三条判据（都是实测踩出来的）：
///   · 切换看的是**窗口真实状态**（GWL_EXSTYLE 里有没有 WS_EX_TOPMOST），不是"我们上次做过什么" ——
///     所以引擎重启之后按第一下，结果依然正确；
///   · 置顶期间画一圈可配颜色的边框（插件自己的 UI 线程画的，见 <see cref="TopmostHighlight"/>）；
///   · 改不动就**只记一行日志**：提权窗口（UIPI）拒绝 SetWindowPos 是环境问题，
///     不弹窗、不重试、更不该被当成插件故障。
/// </summary>
internal sealed class ToggleTopmostAction : IMacroAction
{
    /// <summary>动作 id：配置里存的就是它（v1→v4 迁移写的也是它，见 ConfigMigration）。</summary>
    internal const string Id = "toggle_topmost";

    /// <summary>边框颜色字段名：迁移写入的键名就是它，**不能改**。</summary>
    internal const string ColorField = "topmostColor";

    public ActionDescriptor Describe() => new(
        Id,
        "窗口置顶",
        "把当前前台窗口在「始终置顶」与普通之间切换；置顶期间在窗口四周画一圈彩色边框，再按一次取消",
        AllowTryRun: false,
        new[]
        {
            new ActionFieldDescriptor(ColorField, "高亮颜色", ActionFieldType.Color,
                Required: false, Group: "高亮",
                DefaultValue: ActionJson.Of(TopmostColor.Default),
                Hint: $"写成 #rrggbb；置顶期间窗口四周会画一圈这个颜色的边框。" +
                      $"留空或写错时按默认色 {TopmostColor.Default} 处理"),
        });

    /// <summary>
    /// 唯一的字段是颜色，而颜色坏了会退回默认色（见 <see cref="TopmostColor.Resolve"/>），
    /// 所以这里没有"拦下来"的场合：**颜色打错不该让置顶这个主功能失效**。
    /// 置顶本身也没有必填参数（目标就是"当前前台窗口"）。
    /// </summary>
    public ActionValidation Validate(ActionParameters parameters) => ActionValidation.Valid;

    /// <summary>
    /// 没有历史字段要归并：老配置里的 <c>topmostColor</c> 与现在的**是同一个键**
    /// （v1→v4 迁移已经把它写进来了，默认值也一致），所以永远返回 null（= 无需改动）。
    /// </summary>
    public ActionParameters? Normalize(ActionParameters parameters) => null;

    public Task ExecuteAsync(IActionContext context, ActionParameters parameters, CancellationToken cancellationToken)
    {
        nint target = ForegroundWindowProbe.Resolve();
        if (target == nint.Zero)
        {
            context.Log("窗口置顶：当前没有前台窗口，本次不做任何事");
            return Task.CompletedTask;
        }

        // 判据：窗口的**真实**状态（这样就自然实现了"置顶 → 再按取消"两个方向）
        bool wantTopmost = !WindowNativeApi.IsTopmost(target);
        bool accepted = WindowNativeApi.TrySetTopmost(target, wantTopmost, out int error);
        bool actual = WindowNativeApi.IsTopmost(target);

        if (wantTopmost)
        {
            if (!actual)
            {
                context.Log(Failure("置顶", accepted, error));
                return Task.CompletedTask;
            }

            TopmostHighlight.Show(target, TopmostColor.Resolve(parameters.GetString(ColorField)));
            context.Log("窗口置顶：已置顶，并在窗口四周画上高亮边框");
            return Task.CompletedTask;
        }

        if (actual)
        {
            // 置顶还挂着（提权窗口）：边框也留着 —— 它表示的是"这个窗口现在确实置顶"，
            // 关掉它反而会让使用者以为置顶被取消了。
            context.Log(Failure("取消置顶", accepted, error));
            return Task.CompletedTask;
        }

        TopmostHighlight.Close(target);
        context.Log("窗口置顶：已取消置顶，高亮边框已关闭");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 一行日志说清"为什么没成"：**不弹窗、不重试**（见类注释）。
    /// 日志里必须没有换行 —— 一行就是一条事件。
    /// </summary>
    private static string Failure(string what, bool accepted, int error) =>
        accepted
            ? $"窗口置顶：{what}没有生效（窗口状态没有变化），本次不重试"
            : $"窗口置顶：{what}失败（SetWindowPos 被系统拒绝，错误 {error}：{Describe(error)}）" +
              "；目标窗口可能是提权窗口（管理员权限），普通权限的引擎改不动它，本次不重试、不弹窗";

    private static string Describe(int error) => error switch
    {
        5 => "拒绝访问",           // ERROR_ACCESS_DENIED：提权窗口的典型症状（UIPI）
        87 => "参数不正确",
        1400 => "无效的窗口句柄",   // ERROR_INVALID_WINDOW_HANDLE：那个窗口已经没了
        _ => "系统错误",
    };
}

/// <summary>
/// "当前前台窗口"的来源。**自测缝隙**：把 <see cref="SetOverride"/> 设成一个返回自建窗口句柄的委托，
/// 就能在没人真的切换窗口的机器上验证"置顶 → 再按取消"两个方向（自测绝不该依赖真实前台窗口 ——
/// 那会随机器状态随机变红）。
///
/// 它**不是配置参数**：动作描述里没有它，界面上就看不到它，使用者改不到它。
/// </summary>
internal static class ForegroundWindowProbe
{
    private static Func<nint>? _override;

    /// <summary>装/卸自测钩子（null = 恢复成真的问系统要前台窗口）。</summary>
    internal static void SetOverride(Func<nint>? probe) => Volatile.Write(ref _override, probe);

    internal static nint Resolve()
    {
        Func<nint>? probe = Volatile.Read(ref _override);
        return probe is null ? WindowNativeApi.GetForegroundWindow() : probe();
    }
}
