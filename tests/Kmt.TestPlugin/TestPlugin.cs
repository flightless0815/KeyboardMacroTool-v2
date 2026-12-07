using Kmt.Contracts.Actions;

namespace Kmt.TestPlugin;

/// <summary>正常插件：四个动作分别覆盖"成功 / 必填校验 / 超时 / 必失败"。</summary>
public sealed class GoodModule : IPluginModule
{
    public int ContractVersion => ActionContract.Version;

    public string Id => "test-good";

    public IEnumerable<IMacroAction> CreateActions() => new IMacroAction[]
    {
        new SimpleAction("test.echo", "回显", "把文本写进引擎日志（不注入按键，验收用）", allowTryRun: true,
            fields: new[]
            {
                new ActionFieldDescriptor("text", "文本内容", ActionFieldType.MultilineText, Required: true, Group: "内容"),
                new ActionFieldDescriptor("count", "重复次数", ActionFieldType.Integer, DefaultValue: ActionJson.Of(1), Min: 1, Max: 10),
            },
            execute: (context, parameters) =>
            {
                context.Log($"echo: {parameters.GetString("text")} x{parameters.GetInt("count", 1)}");
                return Task.CompletedTask;
            }),

        new SimpleAction("test.never", "会卡住", "永不返回（验收超时与熔断用）", allowTryRun: false,
            fields: Array.Empty<ActionFieldDescriptor>(),
            execute: (context, parameters) =>
            {
                // 故意忽略取消令牌：插件代码不可信，宿主的超时必须自己成立
                while (true) Thread.Sleep(50);
            }),

        new SimpleAction("test.fail", "必失败", "每次都抛异常（验收熔断用）", allowTryRun: true,
            fields: Array.Empty<ActionFieldDescriptor>(),
            execute: (context, parameters) => throw new InvalidOperationException("这是测试插件故意抛的异常")),

        new SimpleAction("test.required", "必填校验", "text 为空时校验不通过（验收校验路径用）", allowTryRun: true,
            fields: new[] { new ActionFieldDescriptor("text", "文本", ActionFieldType.Text, Required: true) },
            execute: (context, parameters) =>
            {
                context.Log("required: " + parameters.GetString("text"));
                return Task.CompletedTask;
            },
            validate: parameters => string.IsNullOrWhiteSpace(parameters.GetString("text"))
                ? ActionValidation.Invalid("文本不能为空")
                : ActionValidation.Valid),

        new HoldAction(),
    };

    /// <summary>
    /// 按住类动作：声明"触发键松开时要收尾"，执行时**只写日志**（绝不注入按键 —— 自测不碰真实输入）。
    /// 验收两件事：执行器会不会为它排队一个收尾作业、那个作业会不会真的回调到插件。
    /// </summary>
    private sealed class HoldAction : IMacroAction, ITriggerReleaseAction
    {
        public ActionDescriptor Describe() => new(
            "test.hold", "按住", "声明需要触发键松开回调（验收收尾路径用）", AllowTryRun: true,
            new[]
            {
                new ActionFieldDescriptor("key", "目标键", ActionFieldType.Text, Required: true),
                new ActionFieldDescriptor("hold", "按住", ActionFieldType.Boolean, DefaultValue: ActionJson.Of(false)),
            });

        public ActionValidation Validate(ActionParameters parameters) =>
            string.IsNullOrWhiteSpace(parameters.GetString("key"))
                ? ActionValidation.Invalid("目标键不能为空")
                : ActionValidation.Valid;

        public ActionParameters? Normalize(ActionParameters parameters) => null;

        public bool WantsTriggerRelease(ActionParameters parameters) => parameters.GetBool("hold");

        public Task ExecuteAsync(IActionContext context, ActionParameters parameters, CancellationToken cancellationToken)
        {
            context.Log((WantsTriggerRelease(parameters) ? "hold-down: " : "tap: ") + parameters.GetString("key"));
            return Task.CompletedTask;
        }

        public Task OnTriggerReleasedAsync(IActionContext context, ActionParameters parameters, CancellationToken cancellationToken)
        {
            context.Log("hold-up: " + parameters.GetString("key"));
            return Task.CompletedTask;
        }
    }

    /// <summary>通用动作实现：字段、可试运行、校验、执行都由构造参数给出。</summary>
    private sealed class SimpleAction(
        string id,
        string displayName,
        string description,
        bool allowTryRun,
        IReadOnlyList<ActionFieldDescriptor> fields,
        Func<IActionContext, ActionParameters, Task> execute,
        Func<ActionParameters, ActionValidation>? validate = null) : IMacroAction
    {
        public ActionDescriptor Describe() => new(id, displayName, description, allowTryRun, fields);

        public ActionValidation Validate(ActionParameters parameters) => validate?.Invoke(parameters) ?? ActionValidation.Valid;

        public ActionParameters? Normalize(ActionParameters parameters) => null;

        public Task ExecuteAsync(IActionContext context, ActionParameters parameters, CancellationToken cancellationToken)
            => execute(context, parameters);
    }
}

/// <summary>契约版本比宿主新：必须被跳过并记录原因，且不影响其它插件。</summary>
public sealed class WrongVersionModule : IPluginModule
{
    public int ContractVersion => ActionContract.Version + 99;

    public string Id => "test-wrong-version";

    public IEnumerable<IMacroAction> CreateActions() =>
        throw new InvalidOperationException("版本不匹配的插件不该被调用 CreateActions");
}

/// <summary>构造就抛异常：必须被记成加载失败，而不是让引擎倒下。</summary>
public sealed class ThrowingModule : IPluginModule
{
    public ThrowingModule() => throw new InvalidOperationException("这是测试插件故意在构造里抛的异常");

    public int ContractVersion => ActionContract.Version;

    public string Id => "test-throwing";

    public IEnumerable<IMacroAction> CreateActions() => Array.Empty<IMacroAction>();
}
