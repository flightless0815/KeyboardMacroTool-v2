using Kmt.Contracts.Actions;

namespace Kmt.Engine;

/// <summary>
/// 引擎**原生动作**的标记：它的实现编译在引擎里（不发 DLL、不占 <c>plugins\</c> 一个文件），
/// 但走与插件完全一样的路径 —— 同样进动作目录、同样被界面按 schema 渲染、同样经执行器执行。
///
/// 为什么要有这一类（M3b 边界，使用者确认）：`toggle_all` 切的是**引擎自己的状态**（全局「启用宏」），
/// 而插件拿不到引擎状态、也不该拿到。M3a 的「宿主零内置动作知识」约束的是**界面与判定路径**
/// （界面不许按动作 id 写死面板、判定路径不许特判动作）—— 原生动作不破坏这两条：
/// 它照样只通过描述符与目录表达自己。豁免也按"动作声明"走（见 <see cref="IgnoresGlobalSwitch"/>），
/// 不是按 id 硬编码在执行路径里。
/// </summary>
internal interface IEngineNativeAction : IMacroAction
{
    /// <summary>全局「启用宏」关掉时，这条动作**仍然可以触发**。</summary>
    bool IgnoresGlobalSwitch { get; }
}

/// <summary>
/// `toggle_all`：切换全局「启用宏」开关。
///
/// v1 的语义就是这个（不是"所有窗口置顶"）：`MacrosActive = !MacrosActive`，
/// 而且**在宏被关闭时也必须能触发** —— 否则开关只能关不能开。开关只影响本会话、不写配置。
/// </summary>
internal sealed class ToggleAllAction : IEngineNativeAction
{
    /// <summary>配置里存的动作 id（v1 老配置就是这个，改不得）。</summary>
    public const string ActionId = "toggle_all";

    private readonly Func<bool> _read;
    private readonly Func<string, bool> _toggle;

    public ToggleAllAction(Func<bool> read, Func<string, bool> toggle)
    {
        _read = read;
        _toggle = toggle;
    }

    public bool IgnoresGlobalSwitch => true;

    public ActionDescriptor Describe() => new(
        ActionId,
        "切换全局宏开关",
        "暂停或恢复所有宏。只在本会话内有效、不写配置：重启引擎后恢复为「启用」。",
        AllowTryRun: false,          // 试运行同样会真的改开关状态，不能算"试"
        Array.Empty<ActionFieldDescriptor>());

    public ActionValidation Validate(ActionParameters parameters) => ActionValidation.Valid;

    public ActionParameters? Normalize(ActionParameters parameters) => null;

    public Task ExecuteAsync(IActionContext context, ActionParameters parameters, CancellationToken cancellationToken)
    {
        bool before = _read();
        bool after = _toggle("toggle_all 宏");

        context.Log(after
            ? $"全局宏开关：已启用（切换前={(before ? "启用" : "暂停")}）"
            : $"全局宏开关：已暂停（切换前={(before ? "启用" : "暂停")}）");

        return Task.CompletedTask;
    }
}
