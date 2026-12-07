using Kmt.Contracts;
using Kmt.Core.Keys;
using Kmt.Core.Triggers;

namespace Kmt.App;

/// <summary>
/// 「录制热键」按钮的行为：按下 → 请引擎开始录 → 引擎在钩子上录完 → 填回文本框。
///
/// 为什么不是"在窗口里收 KeyDown"（M2b 的做法，已废弃）：
///  1. Win 组合根本不进窗口（归 shell 处理）—— 录制时按 Win+S 直接弹出搜索、Win+L 直接锁屏；
///  2. Copilot 键在窗口层看不到（被 shell 当成 win+shift+F23 拦掉）—— 表现为"识别不到 copilot 键"；
///  3. 第一个非修饰键按下就结束 —— win+Lshift+copilot+m+c 这类多键序列永远录不出来。
///
/// 现在的规则由使用者定义：**按下第一个键开始录，全部松开才结束**（Esc 取消）。
/// 录制期间引擎吞掉所有按键，所以 Win 组合与 Copilot 键都不会触发系统动作。
/// </summary>
internal sealed class HotkeyRecorder
{
    private readonly TextBox _box;
    private readonly Button _button;
    private readonly IHotkeyRecordingHost _host;
    private readonly Action<string> _onCaptured;
    private readonly string _idleText;

    private bool _recording;

    private HotkeyRecorder(TextBox box, Button button, IHotkeyRecordingHost host, Action<string> onCaptured)
    {
        _box = box;
        _button = button;
        _host = host;
        _onCaptured = onCaptured;
        _idleText = button.Text;

        button.Click += (_, _) => Toggle();
        box.LostFocus += (_, _) => CancelIfRecording();
    }

    public static HotkeyRecorder Attach(TextBox box, Button button, IHotkeyRecordingHost host, Action<string> onCaptured) =>
        new(box, button, host, onCaptured);

    public bool IsRecording => _recording;

    /// <summary>按钮：开始录制；再点一次 = 取消。</summary>
    private void Toggle()
    {
        if (_recording)
        {
            CancelIfRecording();
            return;
        }

        if (!_host.CanRecord(out string? reason))
        {
            _host.ShowRecordingHint(reason ?? "现在无法录制热键");
            return;
        }

        _recording = true;
        _button.Text = "按键中…（Esc 取消）";
        _host.ShowRecordingHint("正在录制：按键会被引擎吞掉（不会触发系统快捷键），松开所有键结束，Esc 取消");

        _host.BeginRecording(response =>
        {
            if (response is null)
            {
                Finish("引擎没有响应，录制没有开始");
                return;
            }

            if (!response.Ok || !response.Active)
            {
                Finish(response.Message ?? response.Error ?? "引擎拒绝开始录制");
                return;
            }

            if (response.Message is { Length: > 0 } warning) _host.ShowRecordingHint("录制中（注意：" + warning + "）");
        });
    }

    /// <summary>引擎回报：录到一段热键。</summary>
    public void Complete(string text, string? keys)
    {
        if (!_recording) return;

        if (string.IsNullOrWhiteSpace(text))
        {
            Finish("没录到有效的热键");
            return;
        }

        _box.Text = text;
        _onCaptured(text);
        Finish($"已录到热键：{text}" + (string.IsNullOrEmpty(keys) ? "" : $"（{keys}）"));
    }

    /// <summary>引擎回报：取消 / 超时 / 只按了修饰键。</summary>
    public void Fail(string reason, string? message)
    {
        if (!_recording) return;

        string hint = reason switch
        {
            HotkeyRecordingReasons.Cancelled => "录制已取消",
            HotkeyRecordingReasons.TimedOut => "录制超时结束（没有按下任何键）",
            HotkeyRecordingReasons.ModifiersOnly => "只按了修饰键：热键还需要一个可触发的普通键（例如字母、F 键），请重录",
            _ => message ?? "没有录到热键",
        };

        Finish(hint);
    }

    /// <summary>界面侧放弃录制（切走编辑区、断开连接）。</summary>
    public void CancelIfRecording()
    {
        if (!_recording) return;

        _host.CancelRecording();
        Finish("已取消录制");
    }

    private void Finish(string hint)
    {
        _recording = false;
        _button.Text = _idleText;
        _host.ShowRecordingHint(hint);
    }

    /// <summary>把引擎回报的按键名拼成一行给人看的文本（只用于提示）。</summary>
    public static string DescribeKeys(IReadOnlyList<string> keys) => keys.Count == 0 ? "" : string.Join(" + ", keys);

    /// <summary>校验一段热键文本能否被引擎解析（保存前用它提示，而不是等引擎编译时报错）。</summary>
    public static bool TryValidate(string? text, string mode, out string? error)
    {
        bool ok = HotkeyParser.TryParse(
            text,
            string.Equals(mode, "sequence", StringComparison.OrdinalIgnoreCase) ? TriggerMode.Sequence : TriggerMode.All,
            partialMatch: true,
            swallowTriggerKey: false,
            sequenceTimeoutMs: 3000,
            out _,
            out error);

        return ok;
    }

    /// <summary>把 Keys 里的修饰键翻译成 Core 的通用修饰键码（供提示用）。</summary>
    public static string Describe(int virtualKey) => KeyCatalog.Format(virtualKey);
}
