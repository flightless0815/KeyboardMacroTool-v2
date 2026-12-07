using Kmt.Contracts.Actions;

namespace MyPlugin;

/// <summary>
/// 插件模板（一个 DLL 一个功能）。
///
/// 把 <see cref="MyModule"/> 改名成你的模块、把 <c>MyAction</c> 改成你的动作即可。
/// 这里没有一行宿主内部代码：插件只认识 Kmt.Contracts 里的这几样东西 ——
/// 模块入口、动作描述、参数字段类型、校验结果、执行时拿到的那组能力（IActionContext）。
///
/// 四个必改点：命名空间、<see cref="MyModule.Id"/>、动作 id、参数字段。
/// 完整指引见同目录上一级的 PLUGIN-AUTHORING.md。
/// </summary>
public sealed class MyModule : IPluginModule
{
    /// <summary>契约版本。照抄这一行即可；版本不一致时引擎会跳过你的插件并在界面上说明原因。</summary>
    public int ContractVersion => ActionContract.Version;

    /// <summary>
    /// 插件 id：日志与界面上用来指认"这个动作来自谁"。
    /// 约定：一个 DLL 一个功能（只提供一个动作）；id 用你的功能名即可
    /// （发货插件里 text / open_app / key_map 与动作同名，web / shell / window_topmost 用的是功能名）。
    /// </summary>
    public string Id => "my_action";

    public IEnumerable<IMacroAction> CreateActions() => new IMacroAction[] { new MyAction() };

    private sealed class MyAction : IMacroAction
    {
        /// <summary>
        /// 动作的自我介绍 —— **界面完全按这份描述渲染参数表单**（宿主与界面都不认识你的动作）。
        /// 动作 id 一旦发布就别再改：配置里存的就是它，改了等于把使用者的宏改坏。
        /// </summary>
        public ActionDescriptor Describe() => new(
            "my_action",
            "我的动作",
            "一句话说明这个动作做什么（鼠标悬停时显示）",
            AllowTryRun: true,   // 试运行会不会留下副作用？会（例如真的启动程序）就写 false
            new[]
            {
                // 字段类型只有这几种：Text / MultilineText / Integer / Boolean / Enum / Hotkey / Color / FilePath
                new ActionFieldDescriptor("message", "要说的话", ActionFieldType.Text,
                    Required: true, Group: "参数",
                    Hint: "界面会在这一栏下面显示这行提示",
                    MaxLength: 200),

                new ActionFieldDescriptor("repeat", "重复次数", ActionFieldType.Integer,
                    DefaultValue: ActionJson.Of(1), Group: "参数",
                    Hint: "整数字段可以带上下限，界面会照着拦",
                    Min: 1, Max: 20),
            });

        /// <summary>
        /// 执行前的校验：不通过时引擎跳过这一次并记日志（不打断引擎、不影响别的动作）。
        /// 界面在保存前会先按字段约束拦一遍，这里兜底那些"约束表达不了"的规则。
        /// </summary>
        public ActionValidation Validate(ActionParameters parameters) =>
            parameters.GetString("message").Trim().Length == 0
                ? ActionValidation.Invalid("「要说的话」不能为空")
                : ActionValidation.Valid;

        /// <summary>
        /// 参数归一化（可选）：历史配置里的旧字段要不要改写成新形状？
        /// 新动作没有历史包袱 → 返回 null 表示"无需改动"。
        /// （真需要时看 src/Kmt.Plugins.OpenApp 怎么做：v1/v2/v3 的四种写法都在插件里归并，宿主一点都不用知道。）
        /// </summary>
        public ActionParameters? Normalize(ActionParameters parameters) => null;

        /// <summary>
        /// 执行：**只能用 context 给的能力**（见下），不要自己 P/Invoke 注入按键 ——
        /// 输入注入的坑（签名标记、结构体尺寸、按键抬起兜底）由宿主统一处理。
        ///
        /// context 上还有什么：SendKeys（敲一段热键）/ KeyDown / KeyUp（按住穿透用，必须成对）/
        /// Launch（启动程序）/ DataDirectory（写自己的日志到引擎的配置目录）/ IsTryRun / CancellationToken。
        /// </summary>
        public Task ExecuteAsync(IActionContext context, ActionParameters parameters, CancellationToken cancellationToken)
        {
            string message = parameters.GetString("message");
            int repeat = parameters.GetInt("repeat", 1);

            context.Log($"my_action: 输入 {message.Length} 个字符 ×{repeat}");   // 写进引擎日志，别刷屏

            for (int i = 0; i < repeat; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                context.TypeText(message);
            }

            return Task.CompletedTask;
        }

        // 另外两种可选能力（需要时把接口加到类上，宿主会自动认）：
        //
        //   · ITriggerReleaseAction —— "按住"这类横跨按下与抬起两个时刻的语义：
        //       public bool WantsTriggerRelease(ActionParameters p) => p.GetBool("hold");
        //       public Task OnTriggerReleasedAsync(...) { context.KeyUp(...); return Task.CompletedTask; }
        //     宿主会在触发键松开、配置重载、引擎停止时回调你收尾（绝不能把按键留在按下状态）。
        //     例子见 src/Kmt.Plugins.KeyMap。
        //
        //   · IActionTimeoutBudget —— 天生慢的动作自己声明超时预算（宿主取 max(全局超时, 你声明的)）：
        //       public int TimeoutMs(ActionParameters p) => p.GetInt("timeoutMs", 5000);
        //     由你声明的预算超时**不计入插件熔断**（脚本慢不是插件故障）。例子见 src/Kmt.Plugins.Shell。
    }
}
