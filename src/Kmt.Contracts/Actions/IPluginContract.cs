namespace Kmt.Contracts.Actions;

/// <summary>
/// 宿主交给插件的能力集合（**能力式接口**，插件不直接碰 Win32、也不需要引用 Infrastructure）。
///
/// 为什么这么设计：
///   · 插件只引用 <c>Kmt.Contracts</c> 就能写完整动作（注入文本、发按键、启动程序、写日志），
///     不必也不该自己 P/Invoke —— 输入注入的签名标记、SendInput 结构体尺寸校验这些坑由宿主统一处理；
///   · 宿主仍然掌控"能做什么"：以后要限制某个插件的能力，改这里的实现即可，不用去审插件的 P/Invoke。
/// </summary>
public interface IActionContext
{
    /// <summary>以 Unicode 方式输入文本（不占用剪贴板）。</summary>
    void TypeText(string text);

    /// <summary>发送一段热键（文本形如 <c>ctrl+alt+f10</c>，由宿主解析后注入）。</summary>
    void SendKeys(string hotkeyText);

    /// <summary>
    /// 按住一个键（文本形如 <c>Rctrl</c>；**单键**，可以是不带别的键的修饰键）。
    ///
    /// 与 <see cref="SendKeys"/> 的分工：SendKeys 是"敲一下"（按下+抬起，适合 ctrl+c 这类组合键），
    /// 而按下/抬起分开的这两条是给"按住穿透"用的 —— 触发键按住期间目标键一直按住，
    /// 松开触发键才抬起（<c>Ralt</c> → <c>Rctrl</c> 这类改键只有这样才能成立）。
    ///
    /// 规矩：**成对**。宿主会在"触发键松开"、配置重载、引擎停止、钩子失效时兜底调用
    /// <see cref="KeyUp"/>（见 <see cref="ITriggerReleaseAction"/>），但插件自己该抬起时也要抬起。
    /// </summary>
    void KeyDown(string keyText);

    /// <summary>抬起一个键（与 <see cref="KeyDown"/> 成对；重复抬起是无害的）。</summary>
    void KeyUp(string keyText);

    /// <summary>
    /// 这次执行是不是"试运行"（界面上按「试运行」按钮触发的那一次）。
    ///
    /// 为什么插件必须知道：试运行没有"触发键松开"这一环（那是真触发才有的收尾），
    /// 所以任何"先按下、等松开再抬"的动作在试运行里都必须换一种不留痕的做法
    /// （例如按住穿透改成敲一下）。**试运行绝不能留下持久副作用**。
    /// </summary>
    bool IsTryRun { get; }

    /// <summary>启动一个程序。</summary>
    void Launch(string path, string arguments);

    /// <summary>
    /// 引擎的配置目录（`--config-dir` 那一个，默认 `%ProgramData%\KeyboardMacroTool`）。
    ///
    /// 为什么插件需要它：像 PowerShell 这种动作要把"这次跑了什么、输出是什么、退出码是多少"落成一份
    /// 日志 —— 落点必须是**引擎实际在用的**那个配置目录（它可能被 `--config-dir` 改过），
    /// 插件自己拼 `%ProgramData%` 会写到另一个地方去。
    /// </summary>
    string DataDirectory { get; }

    /// <summary>写一行引擎日志（排查"这个动作到底跑没跑"用；不要刷屏）。</summary>
    void Log(string message);

    /// <summary>超时或引擎停止时会取消；插件应当尽快返回。</summary>
    CancellationToken CancellationToken { get; }

    /// <summary>
    /// 启动一个子进程（0.1.5.2 加，**追加在接口末尾**：老插件照旧只调用前面那些成员）。
    ///
    /// 与 <see cref="Launch"/> 的分工：Launch 是"开个程序/文档/网址就走"（ShellExecute 语义、不关心结果）；
    /// 这里要的是一个能等、能抓输出、能终止的句柄（例如 powershell 动作要把它写的输出落进执行记录）。
    ///
    /// **权限由宿主决定**：引擎已提权时，这个子进程默认被**降回普通权限**（镜像令牌）——
    /// "因为引擎恰好提权了，所以它启动的一切也都是管理员"是不可接受的（0.1.5.1 的教训）。
    /// 确实要管理员，就在 <see cref="ChildProcessSpec.Elevate"/> 里显式写。
    /// </summary>
    IChildProcessHandle StartChildProcess(ChildProcessSpec spec);
}

/// <summary>
/// 一个动作插件：描述自己 + 校验参数 + 归并旧参数 + 执行。
///
/// 契约里**没有任何 UI 类型**：界面完全是"读描述 → 画控件"的通用渲染器（ADR 0007）。
/// </summary>
public interface IMacroAction
{
    /// <summary>自我介绍（含参数字段）。同一个动作在进程生命周期内应当返回稳定的描述。</summary>
    ActionDescriptor Describe();

    /// <summary>执行前的校验：不通过则引擎跳过该次并记日志（不打断引擎、不影响其他动作）。</summary>
    ActionValidation Validate(ActionParameters parameters);

    /// <summary>
    /// 参数归一化（可选）：把老字段归并成新形状，例如"打开程序"把 <c>path</c>/<c>args</c>
    /// 并进 <c>launches</c> —— **规则属于插件，宿主不认任何具体动作**。
    /// 返回 null 表示无需改动。
    /// </summary>
    ActionParameters? Normalize(ActionParameters parameters);

    /// <summary>执行。由宿主的专用执行线程调用（绝不在钩子线程上），带超时与取消。</summary>
    Task ExecuteAsync(IActionContext context, ActionParameters parameters, CancellationToken cancellationToken);
}

/// <summary>
/// 可选能力：动作在触发键**按住期间**保持某种状态，需要宿主在触发键松开时回调它收尾。
///
/// 为什么需要它：动作契约是"一次性执行"（<see cref="IMacroAction.ExecuteAsync"/>），
/// 而"按住穿透"（<c>Ralt</c> 按住 → <c>Rctrl</c> 按住，松开一起松开）横跨按下与抬起两个时刻，
/// 一次性执行表达不了。宿主不能自己猜"该抬起哪个键"（那是插件的参数），所以：
///   · 插件声明 <see cref="WantsTriggerRelease"/>（按这次执行的参数判断）；
///   · 宿主在触发命中时就登记"这条宏正被按住"，在该宏触发键第一次抬起时回调
///     <see cref="OnTriggerReleasedAsync"/>；
///   · 宿主还会在配置重载 / 引擎停止 / 钩子失效时兜底回调（**绝不能把按键留在按下状态**）。
///
/// 宿主仍然不认识任何具体动作 id —— 它只认"这个动作要不要收尾回调"这个能力。
/// 老引擎不会调用这里（插件会表现为按住不放），所以按住语义要配合"触发键被吞掉"使用。
/// </summary>
public interface ITriggerReleaseAction
{
    /// <summary>这次执行是否需要"触发键松开"回调（例如"按住"选项打开时为 true）。</summary>
    bool WantsTriggerRelease(ActionParameters parameters);

    /// <summary>触发键松开（或兜底收尾）时调用：把按住的东西放开。</summary>
    Task OnTriggerReleasedAsync(IActionContext context, ActionParameters parameters, CancellationToken cancellationToken);
}

/// <summary>
/// 可选能力：这个动作**自己声明需要的执行超时**（M3b 加的，随 `powershell` 一起来）。
///
/// 为什么需要它：宿主的超时是**全局**的（`settings.actionTimeoutMs`，默认 2 秒），而有些动作天生慢
/// —— 跑一段 PowerShell 脚本等它结束，2 秒连启动都不够。让这类动作按参数声明预算，宿主取
/// `max(全局超时, 声明值)` 执行这一次；**由动作自己声明的预算超时的，不计入熔断**
/// （脚本慢不是插件故障），而没声明预算、撞上全局超时的照旧计入。
///
/// 与 <see cref="ITriggerReleaseAction"/> 同一种做法：宿主不认识任何具体动作，
/// 只认"这个动作要不要自己的预算"这个能力；方法**必须只依赖参数**（宿主在执行前问它）。
/// </summary>
public interface IActionTimeoutBudget
{
    /// <summary>这次执行需要多少毫秒（≤0 或抛异常时按"没有声明"处理，用全局超时）。</summary>
    int TimeoutMs(ActionParameters parameters);
}

/// <summary>
/// 一个插件程序集对外暴露的模块入口：契约版本 + 模块标识 + 它提供的动作。
///
/// 宿主只扫程序目录下 <c>plugins\*.dll</c>，用 collectible 加载上下文载入，
/// <see cref="ContractVersion"/> 与宿主不一致就跳过并记日志（不崩）。
/// </summary>
public interface IPluginModule
{
    int ContractVersion { get; }

    string Id { get; }

    IEnumerable<IMacroAction> CreateActions();
}

/// <summary>当前动作契约版本。任何不兼容的契约改动都必须 +1。</summary>
public static class ActionContract
{
    public const int Version = 1;
}
