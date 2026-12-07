using System.Drawing;
using System.Windows.Forms;

namespace Kmt.Plugins.WindowTopmost;

/// <summary>
/// 置顶边框的宿主：一条**插件自己的 UI 线程** + 每个被置顶的窗口一圈边框。
///
/// 为什么必须是自己的线程与消息循环：引擎可以用 <c>--no-tray</c> 启动，那种进程里**没有 UI 线程**
/// （也就没有消息泵）。窗口只能由创建它的线程处理消息，在别人的（或不存在的）线程上建窗口，
/// 等于建一个永远不会重画、也不会响应 WM_TIMER 的空壳。所以这里按需起一条 STA 线程，
/// 自己跑 <see cref="Application.Run()"/>，所有窗口操作都排到那条线程上去做。
///
/// 三条不打扰使用者的性质（前两条来自 v1 的 <c>UI/HighlightForm.cs</c>，使用者熟悉的就是那一圈边框）：
///   · 不抢焦点：WS_EX_NOACTIVATE + WS_EX_TRANSPARENT（**不是** WinForms 的 ShowWithoutActivation ——
///     见 <see cref="HighlightBorderForm"/> 的注释：那样显示的窗口置不了顶）；
///   · 不挡鼠标：窗口底色 = TransparencyKey（透明键），只剩画出来的那一圈边框；
///   · 不白占资源：**第一次真的置顶时才起线程**（装个插件不该凭空多出一个线程），
///     空闲时它停在 GetMessage 上不占 CPU；线程一直活到进程退出（原因见 <see cref="OverlayUiThread"/>）。
/// </summary>
internal static class TopmostHighlight
{
    /// <summary>跟随间隔：约 100ms —— 拖动/缩放窗口时边框贴得住，又不值得为此把 CPU 烧起来。</summary>
    internal const int FollowIntervalMs = 100;

    private static readonly object Gate = new();
    private static readonly EventHandler ProcessExitHandler = OnProcessExit;

    private static OverlayUiThread? _ui;

    // —— 自测用的观察点（自测缝隙）——
    // 都是计数/句柄/最后取值，不暴露窗口对象本身：那条线程上的对象不该被别的线程摸。
    private static int _created;
    private static int _closed;
    private static int _lastColorArgb = -1;
    private static long _lastBorderWindow;

    /// <summary>已经画出来的边框条数（自测断言"置顶时真的画了边框"）。</summary>
    internal static int CreatedCount => Volatile.Read(ref _created);

    /// <summary>已经关掉的边框条数（自测断言"取消置顶时边框真的关了"）。</summary>
    internal static int ClosedCount => Volatile.Read(ref _closed);

    /// <summary>当前还开着的边框条数（0 = 屏幕上一个多余的窗口都没有）。</summary>
    internal static int LiveCount => CreatedCount - ClosedCount;

    /// <summary>最后一次画边框用的颜色（ARGB，-1 表示还没画过）：自测验证 topmostColor 真的传到了绘制那一步。</summary>
    internal static int LastColorArgb => Volatile.Read(ref _lastColorArgb);

    /// <summary>最近画出来的那条边框的窗口句柄（0 = 还没画过）：自测用它验证"边框确实是个置顶且可见的窗口"。</summary>
    internal static nint LastBorderWindow => (nint)Volatile.Read(ref _lastBorderWindow);

    static TopmostHighlight()
    {
        try
        {
            // 引擎退出时把边框关掉（它们是置顶窗口，留着会挡住别人）。
            // 注意这只是"尽量"：进程被强杀时这个事件根本不会来 —— 那种情况下窗口由系统销毁，
            // 所以这里不需要、也不该做任何兜底重活。
            AppDomain.CurrentDomain.ProcessExit += ProcessExitHandler;
        }
        catch
        {
            // 挂不上就算了：退出路径上的兜底不值得为此让插件加载失败
        }
    }

    /// <summary>给某个窗口画上（或更新）高亮边框。窗口早就没了也不会抛异常。</summary>
    internal static void Show(nint target, Color color)
    {
        Volatile.Write(ref _lastColorArgb, color.ToArgb());
        Dispatch(ui => ui.ShowBorder(target, color));
    }

    /// <summary>关掉某个窗口的高亮边框（重复调用无害）。</summary>
    internal static void Close(nint target) => Dispatch(ui => ui.RemoveBorder(target));

    /// <summary>
    /// 把一条指令排到插件自己的 UI 线程上执行（不等待）。
    ///
    /// 关键点：**投递失败不是错误**。唯一会失败的时刻是进程正在退出（UI 线程的消息循环已经停了），
    /// 那时边框画不画都无所谓；而动作本身（置顶/取消）早已生效 ——
    /// 绝不能因为"少画一圈边框"把一次执行变成异常（那会被宿主记成插件故障）。
    /// </summary>
    private static void Dispatch(Action<OverlayUiThread> work)
    {
        OverlayUiThread ui;
        lock (Gate)
        {
            ui = _ui ??= OverlayUiThread.Start();
        }

        ui.Post(() => work(ui));
    }

    /// <summary>
    /// 进程退出时的收尾。**必须极短、且绝不抛异常**：进程正在退出，
    /// 这里做重活只会拖住退出，而异常会让退出变得更难看。
    /// 只做一件事：把"关掉全部边框"这一条指令排进 UI 线程，不等结果。
    /// </summary>
    private static void OnProcessExit(object? sender, EventArgs e)
    {
        try
        {
            OverlayUiThread? ui;
            lock (Gate) ui = _ui;

            ui?.RequestCloseAll();
        }
        catch
        {
            // 退出路径：什么都不做才是对的
        }
    }

    /// <summary>UI 线程上记一笔"画了一条边框"（先记句柄再计数：自测据此判断"边框真的建出来了"）。</summary>
    private static void NoteBorderCreated(nint window)
    {
        Volatile.Write(ref _lastBorderWindow, (long)window);
        Interlocked.Increment(ref _created);
    }

    /// <summary>UI 线程上记一笔"关了一条边框"。</summary>
    private static void NoteBorderClosed() => Interlocked.Increment(ref _closed);

    /// <summary>
    /// 插件的 UI 线程：一条 STA 线程 + 它自己的消息循环 + 隐藏的"调度控件"。
    ///
    /// 别的工作线程靠 <c>Control.BeginInvoke</c> 把委托排到这条消息循环上（这是 WinForms 里
    /// "跨线程操作窗口"的标准做法），所以窗体、定时器全都在同一线程上创建与销毁。
    ///
    /// 它**不做空闲退出**：线程一旦起来就活到进程退出（空闲时停在 GetMessage 上，不占 CPU）。
    /// 让它在"没有边框了"时自己退出会引入一个静默的竞态 —— 退出与投递之间刚好挤进一次
    /// "置顶"请求时，那次边框就再也不会出现（而这种失败没有任何痕迹可查）。
    /// 后台线程不会拖住进程退出，代价只是常驻一条空闲线程。
    /// </summary>
    private sealed class OverlayUiThread
    {
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Dictionary<nint, HighlightBorderForm> _borders = new();
        private readonly Action _closeAllAction;

        private Control? _dispatcher;

        private OverlayUiThread()
        {
            // 委托缓存成字段：进程退出那条路径上不再分配（见 OnProcessExit）
            _closeAllAction = CloseAllBorders;
        }

        internal static OverlayUiThread Start()
        {
            var ui = new OverlayUiThread();
            var thread = new Thread(ui.Run)
            {
                IsBackground = true,                          // 后台线程：绝不拖住引擎退出
                Name = "Kmt.WindowTopmost.Overlay",
            };

            thread.SetApartmentState(ApartmentState.STA);      // WinForms 窗口线程
            thread.Start();
            ui._ready.Wait(TimeSpan.FromSeconds(5));           // 等句柄建好：否则第一次投递会落到"还没有窗口"上
            return ui;
        }

        /// <summary>排一条指令到这条线程上（不等待；线程已退出时静默丢弃，见 TopmostHighlight.Dispatch）。</summary>
        internal void Post(Action action)
        {
            Control? dispatcher = _dispatcher;
            if (dispatcher is null) return;

            try
            {
                dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        action();
                    }
                    catch
                    {
                        // 画边框失败（DWM 不给边界、窗口刚好销毁……）只是少一圈提示，
                        // 既不该写日志刷屏，更不该让异常穿透到 WinForms 的消息循环上。
                    }
                }));
            }
            catch (InvalidOperationException)
            {
                // 句柄已销毁（ObjectDisposedException 也在这个分支里，它是 InvalidOperationException 的子类）
                // = 进程正在退出：这次边框不画了，动作本身早就生效了。
            }
        }

        /// <summary>进程退出路径专用：只排队关掉全部边框，不等待。</summary>
        internal void RequestCloseAll() => Post(_closeAllAction);

        /// <summary>在 UI 线程上给窗口画边框（重复调用只更新颜色，不重复建窗口）。</summary>
        internal void ShowBorder(nint target, Color color)
        {
            if (_borders.TryGetValue(target, out HighlightBorderForm? existing))
            {
                existing.UpdateColor(color);
                return;
            }

            var border = new HighlightBorderForm(target, color, RemoveBorder);
            _borders[target] = border;
            border.ShowAtTarget();
            NoteBorderCreated(border.Handle);
        }

        /// <summary>在 UI 线程上关掉某个窗口的边框（不存在就什么都不做 —— 幂等）。</summary>
        internal void RemoveBorder(nint target)
        {
            if (!_borders.Remove(target, out HighlightBorderForm? border)) return;

            border.CloseAndDispose();
            NoteBorderClosed();
        }

        private void CloseAllBorders()
        {
            // 一边遍历一边删是不行的：先取一份键的快照。这里在退出路径上分配一个数组是值得的
            // （它是"边框一定不会留在屏幕上"的最后一道保证）。
            nint[] targets = _borders.Keys.ToArray();
            foreach (nint target in targets) RemoveBorder(target);
        }

        /// <summary>
        /// UI 线程主体。异常**一律吞掉**：这条线程上的未处理异常会直接崩掉整个进程，
        /// 而它做的事只是"画一圈提示边框"。
        /// </summary>
        private void Run()
        {
            try
            {
                _dispatcher = new Control();
                _ = _dispatcher.Handle;      // 强制建句柄：BeginInvoke 要求句柄已存在
                _ready.Set();

                Application.Run(new ApplicationContext());
            }
            catch
            {
                // 见上：宁可不画边框，也不能把引擎带走
            }
            finally
            {
                _ready.Set();
                try { _dispatcher?.Dispose(); } catch { }
                _dispatcher = null;
            }
        }
    }
}

/// <summary>
/// 一圈边框：无边框、置顶、鼠标穿透、不抢焦点，用"透明键"把中间掏空 ——
/// 与 v1 的 <c>UI/HighlightForm.cs</c> 同一个做法（底色 = TransparencyKey，就只剩画出来的那一圈）。
///
/// 每 100ms 跟着目标窗口走（移动/缩放/最大化都跟得上）：位置取自 **DWM 扩展边界**，
/// 即使用者在屏幕上看到的那一圈，所以边框不会因为不可见的缩放边框而偏出去。
/// </summary>
internal sealed class HighlightBorderForm : Form
{
    private const int WsExTransparent = 0x00000020;
    private const int WsExNoActivate = 0x08000000;

    /// <summary>WS_EX_TOOLWINDOW：不进任务栏、不进 Alt+Tab（见构造函数里为什么不用 ShowInTaskbar）。</summary>
    private const int WsExToolWindow = 0x00000080;

    /// <summary>边框粗细（像素）：与 v1 一致（6px）。自测按它算"边框应当比窗口大多少"。</summary>
    internal const int BorderThickness = 6;

    private readonly nint _target;
    private readonly Action<nint> _onGone;
    private readonly System.Windows.Forms.Timer _follow;

    private Color _color;

    internal HighlightBorderForm(nint target, Color color, Action<nint> onGone)
    {
        _target = target;
        _color = color;
        _onGone = onGone;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;

        // **关掉 WinForms 的自动缩放**：这个窗口的尺寸/位置全部由我们自己按目标窗口算好
        // （见 MoveToTarget），绝不能让 WinForms 再按字体 DPI 换算一遍 ——
        // 那正是"边框偏移、目标窗口一缩放就对不上"的第二个来源。
        AutoScaleMode = AutoScaleMode.None;

        BackColor = Color.Fuchsia;
        TransparencyKey = Color.Fuchsia;        // 中间掏空：只剩边框，鼠标也点得穿
        Opacity = 0.9;                          // 与 v1 一致：不刺眼
        DoubleBuffered = true;

        // 刻意**不用** ShowInTaskbar=false：WinForms 为了"不在任务栏出现"会给窗口挂一个隐藏的
        // "停车窗口"当 owner，而被那种窗口拥有的窗口**置不了顶**（实测：SetWindowPos 返回 TRUE，
        // GWL_EXSTYLE 里就是没有 WS_EX_TOPMOST）—— 结果是边框被目标窗口盖住，画了等于没画。
        // 不进任务栏这件事改用 WS_EX_TOOLWINDOW 实现（见 CreateParams），效果一样且没有 owner。
        ShowInTaskbar = true;

        // 也**不在构造函数里**设 TopMost：WinForms 会在句柄创建（也就是窗口还没显示）的时候把它应用掉，
        // 而那时设置会被系统无声丢弃 —— 之后这个窗口就一直不是置顶的（实测：属性=true，GWL_EXSTYLE 里
        // 没有 WS_EX_TOPMOST）。置顶统一放到 Show 之后由 ApplyTopmost 做。
        _follow = new System.Windows.Forms.Timer { Interval = TopmostHighlight.FollowIntervalMs };
        _follow.Tick += OnFollowTick;
        _follow.Start();
    }

    // 刻意**不重写 ShowWithoutActivation**。
    // 直觉上应该写它（"显示时不激活"），但实测：用那种方式显示的窗口**置不了顶** ——
    // SetWindowPos 返回 TRUE，GWL_EXSTYLE 里就是没有 WS_EX_TOPMOST，边框会被目标窗口盖住。
    // 不抢焦点这件事交给 Win32 那一层的 WS_EX_NOACTIVATE（见 CreateParams）：它从系统层面禁止该窗口
    // 被激活，比 WinForms 的"显示时不激活"更硬，也不会挡住置顶。

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            parameters.ExStyle |= WsExNoActivate | WsExTransparent | WsExToolWindow;
            return parameters;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        using var pen = new Pen(_color, BorderThickness);
        Rectangle frame = ClientRectangle;
        frame.Inflate(-BorderThickness / 2, -BorderThickness / 2);
        e.Graphics.DrawRectangle(pen, frame);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try
            {
                _follow.Stop();
                _follow.Dispose();
            }
            catch
            {
                // 定时器已经跟着消息循环一起没了：不算问题
            }
        }

        base.Dispose(disposing);
    }

    /// <summary>摆到目标窗口外沿并显示（目标已经不在了就不显示），随后把自己置顶。</summary>
    internal void ShowAtTarget()
    {
        if (!MoveToTarget()) return;

        Show();
        ApplyTopmost();
    }

    /// <summary>
    /// 让边框盖在目标窗口上。**必须在 Show 之后做**（见构造函数的注释）。
    ///
    /// 两条路一起走：WinForms 的 TopMost 属性（让它的内部状态与真实状态一致）＋ 我们自己的
    /// SetWindowPos（真正把窗口放进置顶层）。只做前者在实测里会失败。
    ///
    /// 只做一次、不循环重试：真被系统挡住（例如整个桌面会话不允许置顶）也就这一次，
    /// 不值得每 100ms 去敲一次。
    /// </summary>
    private void ApplyTopmost()
    {
        TopMost = true;
        WindowNativeApi.TrySetTopmost(Handle, true, out _);
    }

    /// <summary>同一条宏改了颜色时只重画，不重建窗口。</summary>
    internal void UpdateColor(Color color)
    {
        if (_color == color) return;
        _color = color;
        Invalidate();
    }

    /// <summary>关掉并释放（非模态窗口：Close 会顺带 Dispose，定时器在 Dispose 里收尾）。</summary>
    internal void CloseAndDispose()
    {
        try { Close(); } catch { /* 已经关了 */ }
    }

    private void OnFollowTick(object? sender, EventArgs e)
    {
        try
        {
            // 目标没了，或者置顶被别的程序/使用者取消了：边框跟着消失 ——
            // 边框画的永远是"这个窗口现在确实置顶"这件事实。
            if (!WindowNativeApi.IsWindow(_target) || !WindowNativeApi.IsTopmost(_target))
            {
                _onGone(_target);
                return;
            }

            if (WindowNativeApi.IsIconic(_target))
            {
                if (Visible) Hide();      // 最小化了：别把一圈边框留在屏幕角落
                return;
            }

            if (!Visible) Show();
            MoveToTarget();
        }
        catch
        {
            // 跟丢一次只是位置不对，下一拍会追回来：不写日志（会刷屏）、不抛异常
        }
    }

    private bool MoveToTarget()
    {
        if (!WindowNativeApi.TryGetVisibleBounds(_target, out WindowNativeApi.WindowRect bounds)) return false;

        // 画在窗口**外面**，不盖住窗口内容。
        int x = bounds.Left - BorderThickness;
        int y = bounds.Top - BorderThickness;
        int width = bounds.Width + BorderThickness * 2;
        int height = bounds.Height + BorderThickness * 2;

        // 一律用 SetWindowPos 摆（物理像素、不经 WinForms 换算）：
        // 位置**和大小**每次都要设 —— 目标窗口缩放时边框必须跟着变，只挪位置是不够的。
        // 句柄还没建出来时（Show 之前）退回 Bounds，那次只用于初始摆放。
        if (IsHandleCreated)
        {
            WindowNativeApi.TryMoveWindow(Handle, x, y, width, height);
            return true;
        }

        var rectangle = new Rectangle(x, y, width, height);
        if (Bounds != rectangle) Bounds = rectangle;
        return true;
    }
}
