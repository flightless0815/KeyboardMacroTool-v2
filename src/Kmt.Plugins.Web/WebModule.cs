using Kmt.Contracts.Actions;

namespace Kmt.Plugins.Web;

/// <summary>
/// 网址插件：一个动作 <c>open_url</c>（用系统默认浏览器打开网址）。
///
/// 它是**正常发货的功能插件**（不是样例）：与其它插件走同一条加载路径，宿主不认识它，
/// 参数界面由它自己声明的字段渲染。想写自己的插件时，它是仓库里**最小的完整参考**
/// （一个模块 + 一个动作 + 描述字段 + 校验），完整指引见 docs/PLUGIN-AUTHORING.md。
/// </summary>
public sealed class WebModule : IPluginModule
{
    public int ContractVersion => ActionContract.Version;

    public string Id => "web";

    public IEnumerable<IMacroAction> CreateActions() => new IMacroAction[] { new OpenUrlAction() };

    private sealed class OpenUrlAction : IMacroAction
    {
        public ActionDescriptor Describe() => new(
            "open_url",
            "打开网址",
            "用系统默认浏览器打开一个网址",
            AllowTryRun: false,
            new[]
            {
                new ActionFieldDescriptor("url", "网址", ActionFieldType.Text,
                    Required: true, Group: "目标",
                    Hint: "例如 https://example.com",
                    Pattern: @"^\s*(https?|file)://",
                    MaxLength: 2000),
            });

        public ActionValidation Validate(ActionParameters parameters)
        {
            string url = parameters.GetString("url").Trim();
            if (url.Length == 0) return ActionValidation.Invalid("网址不能为空");
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                return ActionValidation.Invalid("网址要以 http:// 或 https:// 开头");
            }

            return ActionValidation.Valid;
        }

        /// <summary>没有旧字段要归并：这个动作是新的，历史配置里不可能出现它。</summary>
        public ActionParameters? Normalize(ActionParameters parameters) => null;

        public Task ExecuteAsync(IActionContext context, ActionParameters parameters, CancellationToken cancellationToken)
        {
            string url = parameters.GetString("url").Trim();
            context.Log($"open_url: {url}");
            context.Launch(url, "");
            return Task.CompletedTask;
        }
    }
}
