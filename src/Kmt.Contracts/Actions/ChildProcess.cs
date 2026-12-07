using System.Text;

namespace Kmt.Contracts.Actions;

/// <summary>
/// 启动一个子进程的要求（0.1.5.2 新加的宿主能力，见 <see cref="IActionContext.StartChildProcess"/>）。
///
/// **为什么要有它**：0.1.5.1 让引擎可以提权运行，结果引擎启动的一切（open_app 打的程序、
/// powershell 跑的脚本）都跟着变成管理员 —— 那是不可接受的。降权本身必须由**宿主**做
/// （只有宿主知道自己是提权还是普通；插件也不该自己 P/Invoke 玩令牌），
/// 所以这里只描述"要启动什么"，"用什么权限"由 <see cref="Elevate"/> 表达、由宿主决定。
///
/// 默认语义（<see cref="Elevate"/> = false）：**宁可普通，不可悄悄提权**。
/// 引擎是普通权限时就是普通权限；引擎已提权时**降回普通权限**。
/// </summary>
public sealed class ChildProcessSpec
{
    public ChildProcessSpec(string fileName, string arguments = "")
    {
        FileName = (fileName ?? "").Trim();
        Arguments = arguments ?? "";
    }

    /// <summary>可执行文件（可以是绝对路径；也可以在 PATH 里按名字找）。</summary>
    public string FileName { get; }

    /// <summary>命令行参数（**已经是拼好的命令行**，宿主不再重新加引号）。</summary>
    public string Arguments { get; }

    /// <summary>把 stdout 接到 <see cref="IChildProcessHandle.StandardOutput"/>。</summary>
    public bool RedirectStandardOutput { get; init; }

    /// <summary>把 stderr 接到 <see cref="IChildProcessHandle.StandardError"/>。</summary>
    public bool RedirectStandardError { get; init; }

    /// <summary>不显示控制台窗口（默认 true：引擎是后台程序，弹黑框等于打扰）。</summary>
    public bool CreateNoWindow { get; init; } = true;

    /// <summary>
    /// 要求管理员权限。默认 false —— **这是 0.1.5.1 事故之后定下的规矩**：
    /// 提权要显式要求，绝不因为引擎恰好是提权运行的就把子进程连坐。
    /// 为 true 时：引擎已提权 → 跟随引擎（不弹 UAC）；引擎没提权 → runas（弹 UAC）。
    /// </summary>
    public bool Elevate { get; init; }
}

/// <summary>
/// 已启动的子进程（0.1.5.2）。只暴露插件真正需要的那点能力，避免把
/// <see cref="System.Diagnostics.Process"/> 的整套 API 摊进契约。
///
/// **权限是怎么来的**由 <see cref="Privilege"/> 如实说明（降回普通权限 / 跟随引擎 / runas），
/// 插件应当把它写进自己的执行记录 —— "这次到底以什么身份跑的"是排查的第一条线索。
/// </summary>
public interface IChildProcessHandle : IDisposable
{
    /// <summary>进程 id（超时/取消时要终止它）。</summary>
    int ProcessId { get; }

    /// <summary>stdout 读取端；没要求重定向时为 null。</summary>
    TextReader? StandardOutput { get; }

    /// <summary>stderr 读取端；没要求重定向时为 null。</summary>
    TextReader? StandardError { get; }

    /// <summary>已经退出（可能还没被回收）。</summary>
    bool HasExited { get; }

    /// <summary>退出码（进程还在跑时访问没有意义）。</summary>
    int ExitCode { get; }

    /// <summary>一直等到退出。</summary>
    bool WaitForExit();

    /// <summary>最多等这么多毫秒；超时返回 false。</summary>
    bool WaitForExit(int milliseconds);

    /// <summary>终止（连同它自己起的子进程）。</summary>
    void Kill();

    /// <summary>这次子进程以什么权限运行（中文短语，直接进日志）。</summary>
    string Privilege { get; }
}

/// <summary>
/// Windows 命令行的加引号规则（**纯函数**，便于自测）。
///
/// 为什么放在契约层：宿主启动子进程（<see cref="ChildProcessSpec"/>）和引擎重启自己
/// （<c>ElevatedRestart</c>）都要按同一套规则拼命令行 —— 两份实现迟早会不一致，
/// 而"引号少了一层"正是那种只在参数含空格时才爆炸的缺陷。
/// </summary>
public static class CommandLine
{
    /// <summary>
    /// 按 Windows 的规则给一个参数加引号：只在含空白或引号时才加，反斜杠按标准算法翻倍
    /// （"反斜杠只在引号前面才翻倍"）。
    /// </summary>
    public static string Quote(string argument)
    {
        if (argument.Length > 0 && !argument.Any(char.IsWhiteSpace) && !argument.Contains('"'))
        {
            return argument;
        }

        var builder = new StringBuilder("\"");
        int backslashes = 0;

        foreach (char c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
            {
                builder.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0;
                continue;
            }

            builder.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }

        return builder.Append('\\', backslashes * 2).Append('"').ToString();
    }

    /// <summary>把参数逐个加引号后拼成一行（参数**各自独立**时用这个）。</summary>
    public static string Join(IEnumerable<string> arguments) => string.Join(" ", arguments.Select(Quote));

    /// <summary>
    /// 拼"程序 + 已经是一整行的参数"：程序名该加引号就加，参数原样跟在后面。
    /// 用于 <see cref="ChildProcessSpec.Arguments"/>（它本身就是一整行）。
    /// </summary>
    public static string Compose(string fileName, string arguments)
    {
        string quoted = Quote(fileName);
        return string.IsNullOrEmpty(arguments) ? quoted : quoted + " " + arguments;
    }
}
