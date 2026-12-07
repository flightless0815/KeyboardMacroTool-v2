using Kmt.Contracts;

namespace Kmt.App;

/// <summary>
/// 「录制热键」需要宿主（主窗口）提供的三件事。
///
/// 为什么录制必须走引擎：界面是 WinForms 窗口，拿不到 Win 组合（录制时按 Win+S 直接弹出搜索、
/// Win+L 直接锁屏），看不到 Copilot 键（被 shell 当成 win+shift+F23 拦掉），也没有办法屏蔽它们。
/// 引擎手上有唯一的那个键盘钩子，录制期间它把按键全部吞掉，再把"录到了什么"回给界面。
///
/// 抽成接口是为了让编辑区只关心"按钮状态 + 结果文本"，不直接依赖 EngineConnection
/// （也就能在离屏布局检查里构造出来并断言按钮行为）。
/// </summary>
internal interface IHotkeyRecordingHost
{
    /// <summary>现在能不能录；不能则给出给用户看的一行原因。</summary>
    bool CanRecord(out string? reason);

    /// <summary>
    /// 请求引擎开始录制。回调在界面线程上执行、参数是引擎的应答
    /// （null 表示连接层失败，原因见 <see cref="EngineConnection.LastError"/>）。
    /// </summary>
    void BeginRecording(Action<HotkeyRecordingMessage?> completed);

    /// <summary>请求引擎取消录制（按钮再点一次、编辑区切走、界面关闭时调用）。</summary>
    void CancelRecording();

    /// <summary>把一行提示交给状态栏（录制中、录制结果、失败原因）。</summary>
    void ShowRecordingHint(string message);
}
