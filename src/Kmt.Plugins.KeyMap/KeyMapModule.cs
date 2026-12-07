using Kmt.Contracts.Actions;

namespace Kmt.Plugins.KeyMap;

/// <summary>
/// 按键映射插件：一个动作 <c>key_map</c>（把触发键映射成另一个按键）。
///
/// 两种语义（由宏自己的参数选，默认"单击"）：
///   · 单击：触发时把目标敲一下（适合 ctrl+c 这类组合键）；
///   · 按住穿透：按住触发键期间目标键一直按住，松开触发键才抬起 —— Ralt→Rctrl 这类**改键**
///     只有这样才能成立（"敲一下裸修饰键"对系统等于什么都没发生）。
///
/// 它没有任何特殊地位：与第三方插件同一套契约、同一条加载路径、同样的失败处理。
/// </summary>
public sealed class KeyMapModule : IPluginModule
{
    public int ContractVersion => ActionContract.Version;

    public string Id => "key_map";

    public IEnumerable<IMacroAction> CreateActions() => new IMacroAction[] { new KeyMapAction() };

    /// <summary>
    /// "按住"横跨按下与抬起两个时刻，而动作契约是一次性执行 —— 靠 ITriggerReleaseAction：
    /// 插件声明这次执行需要收尾，宿主在触发键抬起时回调它（并在重载/停止/钩子失效时兜底）。
    /// </summary>
    private sealed class KeyMapAction : IMacroAction, ITriggerReleaseAction
    {
        /// <summary>"按住穿透"开关的字段名。</summary>
        public const string HoldField = "hold";

        public ActionDescriptor Describe() => new(
            "key_map",
            "按键映射",
            "把触发键映射成另一个按键：单击=触发时敲一下目标；按住=触发键按住期间目标键一直按住（改键）",
            AllowTryRun: true,
            new[]
            {
                new ActionFieldDescriptor("target", "映射到", ActionFieldType.Hotkey,
                    Required: true, Group: "映射",
                    Hint: "单个按键或组合键，例如 ctrl+c、Rctrl、vk35"),

                new ActionFieldDescriptor(HoldField, "按住穿透", ActionFieldType.Boolean,
                    DefaultValue: ActionJson.Of(false), Group: "映射",
                    Hint: "勾上：按住触发键期间目标键一直按住，松开触发键才抬起（Ralt→Rctrl 这类改键必须勾）。" +
                          "只支持单个按键（可以是不带别的键的修饰键）；组合键请用不勾的「单击」。"),
            });

        public ActionValidation Validate(ActionParameters parameters)
        {
            string target = parameters.GetString("target");
            if (string.IsNullOrWhiteSpace(target)) return ActionValidation.Invalid("映射目标不能为空");

            // 组合键文本里一定有 '+'（键名本身不含它）。插件不解析按键文本（那是宿主的活），
            // 但这一条必须在这里拦：按住语义只对"一个键"成立，而宿主是按单键按下/抬起的。
            if (WantsTriggerRelease(parameters) && target.Contains('+'))
            {
                return ActionValidation.Invalid("「按住穿透」只支持单个按键（例如 Rctrl）；组合键请改回「单击」");
            }

            return ActionValidation.Valid;
        }

        public ActionParameters? Normalize(ActionParameters parameters) => null;

        public bool WantsTriggerRelease(ActionParameters parameters) => parameters.GetBool(HoldField);

        public Task ExecuteAsync(IActionContext context, ActionParameters parameters, CancellationToken cancellationToken)
        {
            string target = parameters.GetString("target");

            if (!WantsTriggerRelease(parameters))
            {
                context.SendKeys(target);
                return Task.CompletedTask;
            }

            // 按住穿透：真触发时按下并等收尾回调；**试运行时改成敲一下** ——
            // 试运行没有"触发键松开"，按住不放等于留下一个抬不起来的键。
            if (context.IsTryRun) context.SendKeys(target);
            else context.KeyDown(target);

            return Task.CompletedTask;
        }

        public Task OnTriggerReleasedAsync(IActionContext context, ActionParameters parameters, CancellationToken cancellationToken)
        {
            context.KeyUp(parameters.GetString("target"));
            return Task.CompletedTask;
        }
    }
}
