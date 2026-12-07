using Kmt.Contracts.Actions;
using Kmt.Core.Keys;
using Kmt.Core.Triggers;

namespace Kmt.Core.Model;

/// <summary>
/// 一条宏的领域模型。动作参数统一为 <see cref="Parameters"/> 字典（内置动作与插件动作同一模型）。
/// </summary>
public sealed class MacroDefinition
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>分组（用途维度，单层字符串；仅界面组织与组级开关用，不参与触发判定）。</summary>
    public string Group { get; set; } = "";

    /// <summary>热键原始文本。</summary>
    public string TriggerText { get; set; } = "";

    public TriggerMode TriggerMode { get; set; } = TriggerMode.All;

    /// <summary>非完全匹配（仅全按模式有意义）。</summary>
    public bool PartialMatch { get; set; } = true;

    /// <summary>触发后是否吞掉原按键。</summary>
    public bool BlockOriginal { get; set; }

    /// <summary>
    /// 动作本身要求吞掉触发键（例如按键映射）。M1 没有动作，默认 false；
    /// 动作插件在 M3 落地后可自行置位，核心逻辑无需认识具体动作。
    /// </summary>
    public bool SwallowByDefault { get; set; }

    /// <summary>顺序触发的进度超时（毫秒）。</summary>
    public int SequenceTimeoutMs { get; set; } = TriggerSpec.DefaultSequenceTimeoutMs;

    /// <summary>
    /// 这条宏**不受全局「启用宏」开关管**（M3b）。
    ///
    /// 为什么必须存在：`toggle_all` 的用途就是"把宏关掉"，如果它自己也被关掉，开关就只能关不能开。
    /// 引擎加载配置时按"这个动作是不是引擎原生豁免动作"给它打标（**不进配置**，纯运行期状态）。
    /// </summary>
    public bool IgnoresGlobalSwitch { get; set; }

    /// <summary>动作标识，例如 text / open_app。M1 不执行动作，仅保存与校验。</summary>
    public string ActionId { get; set; } = "";

    /// <summary>动作参数（v4 起是类型化 JSON；读取容错，见 <see cref="ActionParameters"/>）。</summary>
    public ActionParameters Parameters { get; set; } = new();

    /// <summary>编译好的触发条件；为 null 表示该宏当前不可用。</summary>
    public TriggerSpec? Trigger { get; private set; }

    /// <summary>
    /// 编译触发条件。返回 null 表示成功，否则返回错误文本（该宏会被引擎跳过并记录，而不是让整个引擎失败）。
    /// </summary>
    public string? Compile()
    {
        bool ok = HotkeyParser.TryParse(
            TriggerText,
            TriggerMode,
            PartialMatch,
            BlockOriginal || SwallowByDefault,
            SequenceTimeoutMs,
            out var spec,
            out var error);

        Trigger = ok ? spec : null;
        return ok ? null : error;
    }

    public MacroDefinition Clone()
    {
        var copy = new MacroDefinition
        {
            Id = Id,
            Name = Name,
            Enabled = Enabled,
            Group = Group,
            TriggerText = TriggerText,
            TriggerMode = TriggerMode,
            PartialMatch = PartialMatch,
            BlockOriginal = BlockOriginal,
            SwallowByDefault = SwallowByDefault,
            SequenceTimeoutMs = SequenceTimeoutMs,
            ActionId = ActionId,
            Parameters = Parameters.Clone(),
            IgnoresGlobalSwitch = IgnoresGlobalSwitch,
        };
        copy.Compile();
        return copy;
    }
}
