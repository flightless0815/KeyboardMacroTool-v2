using System.Text;
using Kmt.Core.Config;
using Kmt.Infrastructure.Interop;

namespace Kmt.Infrastructure.Input;

/// <summary>
/// 前台窗口所属进程的探测（M2b：应用套按当前软件自动切换的输入）。
///
/// 设计约束（来自 M2b 边界与 M1 的教训）：
///  1. **不引入第二个系统钩子**：只用最轻的轮询（由引擎按 `settings.foregroundPollMs` 驱动），
///     不碰 SetWinEventHook —— 那种钩子同样会被系统静默摘除，等于再养一个需要看门狗的部件；
///  2. **按键路径要便宜**：钩子线程上只允许"读缓存 + 一个 user32 调用"。
///     `TryGetCachedProcessName` 就是给按键路径用的：拿窗口句柄 → 进程 id → 查缓存；
///     缓存里没有就返回 false，由调用方继续用上一次的应用套，同时由轮询线程补上。
///  3. 拿不到进程名（受保护进程、权限不足）一律返回 null/false，绝不抛异常。
/// </summary>
public sealed class ForegroundWatcher
{
    private readonly object _gate = new();
    private readonly Dictionary<uint, string> _cache = new();

    /// <summary>缓存插入顺序（用于按上限淘汰最旧的一条）。只在 <see cref="_gate"/> 内访问。</summary>
    private readonly Queue<uint> _cacheOrder = new();
    private int _simulatedIndex;
    private string? _simulatedCurrent;

    /// <summary>
    /// pid→名字缓存的条数上限（0.1.5）。以前这个字典**永不清理**：机器上进程来来去去，
    /// 条目只增不减。它只服务"按键路径读一眼"，留几十条足够；超出按最旧淘汰。
    /// </summary>
    private const int CacheCapacity = 64;

    /// <summary>
    /// 查询进程镜像名时复用的缓冲（0.1.5）。以前**每一拍都 new StringBuilder(1024)** ——
    /// 轮询默认 300 毫秒一次，实测这就是约 0.5 MB/分钟分配 churn 的主体
    /// （排查过程见 docs/ROADMAP.md 第十一节）。
    /// 只在轮询线程（<see cref="Poll"/>）上使用，不参与按键路径。
    /// </summary>
    private readonly StringBuilder _pathBuffer = new(1024);

    /// <summary>上一拍探测到的窗口句柄 / 进程 id / 进程名（前台没变时直接复用，零分配零系统调用）。</summary>
    private IntPtr _lastPolledWindow = new(-1);
    private uint _lastPolledPid;
    private string? _lastPolledName;

    /// <summary>
    /// 最近一轮轮询发布的结果（L2，0.2.0）：(窗口句柄, 进程号, 进程名) 一起替换。
    ///
    /// 为什么需要它：按键路径原本每键都要 <c>GetForegroundWindow</c> +
    /// <c>GetWindowThreadProcessId</c> + 取锁 + 查字典。轮询线程 300 毫秒前刚算过同一件事，
    /// 却没人把它交出来。现在按键路径先比窗口句柄 —— 命中就直接拿名字，不调第二个系统调用、
    /// 不取锁、不查字典。整体替换的理由：分开读写会拿到"新窗口 + 旧名字"。
    /// </summary>
    private sealed record ForegroundSnapshot(IntPtr Window, uint ProcessId, string? Name);

    private ForegroundSnapshot? _published;

    /// <summary>
    /// 验收测试用：假装前台按这个序列变化（每次轮询取下一个，最后一个重复）。
    /// 元素为空串表示"这一拍没有前台窗口"。
    ///
    /// 存在的理由很实际：强制切前台会被系统的前台锁拒绝（实测 SetForegroundWindow 返回 False），
    /// 所以要确定性地验证"前台进程 → 应用套"这条判定，必须能注入这个输入。
    /// </summary>
    public string[]? SimulatedProcessNames { get; set; }

    /// <summary>最近一次成功探测到的前台进程名（已归一化：无目录、无 .exe）。</summary>
    public string? LastProcessName { get; private set; }

    /// <summary>最近一次探测到的前台窗口句柄（0 = 没有前台窗口，例如桌面被切换）。</summary>
    public IntPtr LastWindow { get; private set; }

    /// <summary>
    /// 轮询用：真的查询一次前台进程（会 OpenProcess，属于"每秒几次"级别的开销，不要放进按键路径）。
    /// 返回归一化后的进程名；查不到返回 null。
    /// </summary>
    public string? Poll()
    {
        if (SimulatedProcessNames is { Length: > 0 } simulated)
        {
            string next = simulated[Math.Min(_simulatedIndex, simulated.Length - 1)];
            if (_simulatedIndex < simulated.Length - 1) _simulatedIndex++;

            _simulatedCurrent = next.Length == 0 ? null : PresetNormalizer.NormalizeProcessName(next);
            LastProcessName = _simulatedCurrent;
            return _simulatedCurrent;
        }

        IntPtr window = NativeMethods.GetForegroundWindow();
        uint processId = ProcessIdOf(window);

        LastWindow = window;
        if (processId == 0)
        {
            LastProcessName = null;
            _lastPolledWindow = window;
            _lastPolledPid = 0;
            _lastPolledName = null;
            return null;
        }

        // 0.1.5：前台窗口与上一拍**完全相同** → 直接复用上一拍的结果，一次系统调用都不做。
        // 正常使用下前台窗口几秒才变一次，而这条轮询每秒跑 3 次多：短路掉的是绝大部分拍子。
        if (window == _lastPolledWindow && processId == _lastPolledPid && _lastPolledName is not null)
        {
            LastProcessName = _lastPolledName;
            Publish(window, processId, _lastPolledName);
            return _lastPolledName;
        }

        string name = QueryProcessName(processId) ?? "";
        lock (_gate)
        {
            if (name.Length > 0) CacheName(processId, name);
        }

        LastProcessName = name.Length > 0 ? name : LastProcessName;
        _lastPolledWindow = window;
        _lastPolledPid = processId;
        _lastPolledName = name.Length > 0 ? name : null;   // 这次没读到就下次重试，不缓存"空名字"
        Publish(window, processId, _lastPolledName);
        return LastProcessName;
    }

    /// <summary>发布最新一轮探测结果（只有轮询线程会写）。</summary>
    private void Publish(IntPtr window, uint processId, string? name) =>
        Volatile.Write(ref _published, new ForegroundSnapshot(window, processId, name));

    /// <summary>写入缓存并维持条数上限（超出按最旧淘汰）。只在锁内调用。</summary>
    private void CacheName(uint processId, string name)
    {
        if (_cache.ContainsKey(processId))
        {
            _cache[processId] = name;   // 已有条目只更新，不改插入顺序
            return;
        }

        _cache[processId] = name;
        _cacheOrder.Enqueue(processId);

        while (_cacheOrder.Count > CacheCapacity)
        {
            _cache.Remove(_cacheOrder.Dequeue());
        }
    }

    /// <summary>自测用：当前缓存条数（验证上限与最旧淘汰）。</summary>
    internal int CachedCountForTest { get { lock (_gate) return _cache.Count; } }

    /// <summary>自测用：某个 pid 是否仍在缓存里。</summary>
    internal bool HasCachedForTest(uint processId)
    {
        lock (_gate) return _cache.ContainsKey(processId);
    }

    /// <summary>
    /// 自测用：直接塞一条缓存。
    /// 为什么需要它：真实路径只能缓存"当前前台进程"，一个测试里造不出 200 个前台进程，
    /// 于是验证不了上限与淘汰。
    /// </summary>
    internal void CacheForTest(uint processId, string name) { lock (_gate) CacheName(processId, name); }

    /// <summary>按键路径用：只看当前前台窗口的进程 id，并在缓存里查名字（无 OpenProcess、无分配）。
    /// 缓存未命中返回 false —— 调用方应沿用上一次的应用套，并请求一次即时轮询。
    /// </summary>
    public bool TryGetCachedProcessName(out string name)
    {
        name = "";

        if (SimulatedProcessNames is { Length: > 0 })
        {
            // 模拟模式：按键路径读的是"最近一拍"的结果，不推进序列（推进只发生在轮询线程）。
            if (string.IsNullOrEmpty(_simulatedCurrent)) return false;
            name = _simulatedCurrent;
            return true;
        }

        IntPtr window = NativeMethods.GetForegroundWindow();
        LastWindow = window;

        // L2：先比窗口句柄。命中就说明"上一次轮询算的就是这个窗口"，名字直接可用。
        ForegroundSnapshot? snapshot = Volatile.Read(ref _published);
        if (snapshot is not null && snapshot.Window == window && snapshot.Name is { Length: > 0 })
        {
            name = snapshot.Name;
            return true;
        }

        uint processId = ProcessIdOf(window);

        if (processId == 0) return false;

        lock (_gate)
        {
            if (!_cache.TryGetValue(processId, out string? cached) || string.IsNullOrEmpty(cached)) return false;
            name = cached;
            return true;
        }
    }

    /// <summary>当前前台窗口的进程 id（0 = 无前台窗口）。便宜到可以放在按键路径上。</summary>
    public uint ForegroundProcessId()
    {
        IntPtr window = NativeMethods.GetForegroundWindow();
        LastWindow = window;
        return ProcessIdOf(window);
    }

    private static uint ProcessIdOf(IntPtr window)
    {
        if (window == IntPtr.Zero) return 0;

        try
        {
            _ = NativeMethods.GetWindowThreadProcessId(window, out uint processId);
            return processId;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// 查一次进程的镜像名（会 OpenProcess）。**只在轮询线程上调用**：它复用实例上的
    /// <see cref="_pathBuffer"/>，因此不是线程安全的（以前每拍新建缓冲时是 static 的）。
    /// </summary>
    private string? QueryProcessName(uint processId)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, processId);
            if (handle == IntPtr.Zero)
            {
                // 权限不足（例如以管理员身份运行的程序）：退回 .NET 的进程名读取。
                return FallbackProcessName(processId);
            }

            StringBuilder buffer = _pathBuffer;
            buffer.Clear();                       // 复用同一块缓冲：容量不变，长度归零
            uint size = (uint)buffer.Capacity;
            if (!NativeMethods.QueryFullProcessImageNameW(handle, 0, buffer, ref size))
            {
                return FallbackProcessName(processId);
            }

            return PresetNormalizer.NormalizeProcessName(buffer.ToString());
        }
        catch
        {
            return null;
        }
        finally
        {
            if (handle != IntPtr.Zero) NativeMethods.CloseHandle(handle);
        }
    }

    private static string? FallbackProcessName(uint processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)processId);
            return PresetNormalizer.NormalizeProcessName(process.ProcessName);
        }
        catch
        {
            return null;
        }
    }
}
