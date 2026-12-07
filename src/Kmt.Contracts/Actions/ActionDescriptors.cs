using System.Text.Json;

namespace Kmt.Contracts.Actions;

/// <summary>
/// 参数字段的类型。**这是界面通用渲染器的唯一依据** —— 界面不认识任何具体动作，
/// 只认识这几种类型；插件通过声明字段类型来决定"用户看到什么控件"。
/// </summary>
public enum ActionFieldType
{
    /// <summary>单行文本。</summary>
    Text,

    /// <summary>多行文本（例如 PowerShell 脚本、大段正文）。</summary>
    MultilineText,

    /// <summary>整数（可带 Min/Max 约束）。</summary>
    Integer,

    /// <summary>布尔（复选框）。</summary>
    Boolean,

    /// <summary>枚举（下拉；取值来自 <see cref="ActionFieldDescriptor.Choices"/>）。</summary>
    Enum,

    /// <summary>热键文本（界面提供"录制热键"）。</summary>
    Hotkey,

    /// <summary>颜色（例如 #00ff66，界面提供取色）。</summary>
    Color,

    /// <summary>文件路径（界面提供"浏览…"）。</summary>
    FilePath,
}

/// <summary>
/// 一个参数字段的描述。约束（Min/Max/MaxLength/Pattern/Choices）是**声明式校验**的输入：
/// 界面据此即时提示，插件再用自己的 <c>Validate</c> 兜底。
/// </summary>
public sealed record ActionFieldDescriptor(
    string Key,
    string Label,
    ActionFieldType Type,
    bool Required = false,
    JsonElement? DefaultValue = null,
    string? Group = null,
    string? Hint = null,
    double? Min = null,
    double? Max = null,
    int? MaxLength = null,
    string? Pattern = null,
    IReadOnlyList<string>? Choices = null);

/// <summary>
/// 一个动作（内置或第三方插件提供）对界面与引擎的全部自我介绍：标识、显示名、参数字段、能否试运行。
/// 界面拿到它就能渲染表单；引擎拿到它就能在保存前做声明式校验。
/// </summary>
public sealed record ActionDescriptor(
    string Id,
    string DisplayName,
    string? Description,
    bool AllowTryRun,
    IReadOnlyList<ActionFieldDescriptor> Fields);

/// <summary>
/// 一个插件程序集的加载结果（成功或失败都如实带出来，界面要能显示"哪个插件没起来、为什么"）。
/// </summary>
public sealed record PluginDescriptor(
    string ModuleId,
    string AssemblyPath,
    string Sha256,
    int ContractVersion,
    string? Error,
    IReadOnlyList<string> ActionIds)
{
    public bool Loaded => Error is null;
}

/// <summary>
/// 动作目录快照：**界面渲染动作界面的唯一输入**。
/// 引擎是它的真源（插件只在引擎进程里加载一次），界面通过 IPC 取这一份。
/// </summary>
public sealed record ActionCatalogSnapshot(
    int ContractVersion,
    string PluginsDirectory,
    IReadOnlyList<ActionDescriptor> Actions,
    IReadOnlyList<PluginDescriptor> Plugins)
{
    public static ActionCatalogSnapshot Empty(string pluginsDirectory) =>
        new(ActionContract.Version, pluginsDirectory, Array.Empty<ActionDescriptor>(), Array.Empty<PluginDescriptor>());

    public ActionDescriptor? Find(string? actionId) =>
        string.IsNullOrWhiteSpace(actionId)
            ? null
            : Actions.FirstOrDefault(action => string.Equals(action.Id, actionId, StringComparison.OrdinalIgnoreCase));

    /// <summary>目录里一个动作都没有（插件缺失或全部加载失败）—— 界面据此弹一次提示。</summary>
    public bool IsEmpty => Actions.Count == 0;

    public int FailedPluginCount => Plugins.Count(plugin => !plugin.Loaded);
}

/// <summary>插件的校验结论：不通过时给一句人能看懂的原因（界面直接显示）。</summary>
public sealed record ActionValidation(bool Ok, string? Message)
{
    public static readonly ActionValidation Valid = new(true, null);

    public static ActionValidation Invalid(string message) => new(false, message);
}

/// <summary>把普通值包成 <see cref="JsonElement"/> 的小工具（插件声明默认值时用）。</summary>
public static class ActionJson
{
    public static JsonElement Of(string value) => JsonSerializer.SerializeToElement(value);

    public static JsonElement Of(int value) => JsonSerializer.SerializeToElement(value);

    public static JsonElement Of(bool value) => JsonSerializer.SerializeToElement(value);

    public static JsonElement Of(IEnumerable<string> values) => JsonSerializer.SerializeToElement(values.ToList());
}
