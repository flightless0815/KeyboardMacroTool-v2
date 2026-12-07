namespace Kmt.Engine;

/// <summary>
/// 重启意图（0.2.0 S10）：托盘「重启引擎」拉起新实例时，用一个**环境变量**把旧进程号传过去。
///
/// 为什么用环境变量而不是命令行开关：命令行开关是给使用者用的入口，而这次明确决定
/// "重启只从托盘触发、不加命令行入口"。环境变量只对本次启动有意义，读完就清掉，
/// 不会传染给引擎之后自己拉起的任何子进程。
/// </summary>
internal static class RestartIntent
{
    public const string ParentPidVariable = "KMT_RESTART_FROM_PID";

    /// <summary>读出（并立刻清掉）旧进程号；不是被重启拉起的返回 -1。</summary>
    public static int TakeParentPid()
    {
        string? raw = Environment.GetEnvironmentVariable(ParentPidVariable);
        if (raw is null) return -1;

        Environment.SetEnvironmentVariable(ParentPidVariable, null);

        return int.TryParse(raw, out int processId) && processId > 0 ? processId : -1;
    }
}
