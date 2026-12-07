using Kmt.Contracts.Actions;

namespace Kmt.Plugins.Text;

/// <summary>
/// 文本插件：一个动作 <c>text</c>（以 Unicode 方式输入一段文本，不占用剪贴板）。
///
/// 它没有任何特殊地位：与第三方插件同一套契约、同一条加载路径、同样的失败处理。
/// 参数界面完全由下面声明的字段决定 —— 宿主与界面都不认识这个动作。
/// </summary>
public sealed class TextModule : IPluginModule
{
    public int ContractVersion => ActionContract.Version;

    public string Id => "text";

    public IEnumerable<IMacroAction> CreateActions() => new IMacroAction[] { new TextAction() };

    /// <summary>把一段文本打进去（不占用剪贴板；试运行会真的打进当前窗口）。</summary>
    private sealed class TextAction : IMacroAction
    {
        public ActionDescriptor Describe() => new(
            "text",
            "输入文本",
            "以 Unicode 方式输入一段文本（不占用剪贴板）",
            AllowTryRun: true,
            new[]
            {
                new ActionFieldDescriptor("text", "文本内容", ActionFieldType.MultilineText,
                    Required: true, Group: "内容",
                    Hint: "支持中文；试运行会真的把这段文字打进当前窗口"),
            });

        public ActionValidation Validate(ActionParameters parameters) =>
            string.IsNullOrEmpty(parameters.GetString("text"))
                ? ActionValidation.Invalid("文本内容不能为空")
                : ActionValidation.Valid;

        public ActionParameters? Normalize(ActionParameters parameters) => null;

        public Task ExecuteAsync(IActionContext context, ActionParameters parameters, CancellationToken cancellationToken)
        {
            context.TypeText(parameters.GetString("text"));
            return Task.CompletedTask;
        }
    }
}
