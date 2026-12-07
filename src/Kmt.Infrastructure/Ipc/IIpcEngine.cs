using System.Text.Json;
using System.Threading.Channels;
using Kmt.Contracts;

namespace Kmt.Infrastructure.Ipc;

/// <summary>
/// 引擎向 IPC 层暴露的能力。放在 Infrastructure 里让管道服务端不必反向依赖 <c>Kmt.Engine</c>：
/// 服务端只负责协议，状态怎么来、重载怎么做、停止怎么停，都由引擎实现这个接口给出。
/// </summary>
public interface IIpcEngine
{
    string Profile { get; }
    string EngineVersion { get; }
    bool NoHook { get; }
    long Revision { get; }

    /// <summary>引擎的配置目录：握手时告诉客户端，界面据此"打开日志目录"（不必猜默认路径）。</summary>
    string ConfigDirectory { get; }

    /// <summary>构造 <c>GetState</c> 的应答（含完整 v2 宏文档与计数快照）。</summary>
    IpcMessage BuildState();

    /// <summary>按当前配置来源重新加载并重建预编译宏集合。</summary>
    IpcMessage ReloadFromDisk();

    /// <summary>
    /// 整档替换（M2b 写路径）：校验版本号与 <c>baseRevision</c> → 归一化 → 算差异 → 原子落盘 →
    /// 重建触发集 → 审计日志（CONFIG_APPLIED）→ 广播 <c>config_applied</c>。
    /// **任何一步失败都不碰磁盘**，失败时回 <c>ChangeApplied{applied:false,error:...}</c>。
    /// </summary>
    IpcMessage ApplyChanges(ApplyChangesMessage request);

    /// <summary>切换顶层宏配置（写 <c>settings.activePresetId</c> 并落盘，同时解除应用套手动锁定）。</summary>
    IpcMessage SelectPreset(SelectPresetMessage request);

    /// <summary>手动选择应用套（只改运行期状态，不落盘）；<c>AppSetId = null</c> 表示恢复自动跟随前台。</summary>
    IpcMessage SelectAppSet(SelectAppSetMessage request);

    /// <summary>
    /// 动作目录（M3a）：界面渲染动作界面所依据的 schema 全部来自这里 ——
    /// 界面不加载插件程序集，引擎是插件的唯一宿主。
    /// </summary>
    IpcMessage GetActions();

    /// <summary>试运行一个动作一次：不写配置、不改宏状态，只回结果与耗时。</summary>
    IpcMessage TryRunAction(TryRunActionMessage request);

    /// <summary>
    /// 设置全局「启用宏」开关（M3b）：**只改运行期状态、不写配置**，重启后恢复启用。
    /// 关掉之后普通宏完全不判定（连 leader 抢占与吞键都停），只有引擎原生的 `toggle_all` 仍然有效。
    /// </summary>
    IpcMessage SetMacrosActive(SetMacrosActiveMessage request);

    /// <summary>
    /// 开始录制热键：引擎在**自己的键盘钩子**上录一段真实按键，录制期间吞掉全部按键
    /// （否则 win+shift+F23 会在录制时弹出 Copilot/搜索）。结果经 <c>hotkey_recorded</c> 事件回给界面。
    /// </summary>
    IpcMessage BeginHotkeyRecording(BeginHotkeyRecordingMessage request);

    /// <summary>取消正在进行的录制（界面关掉编辑区/失去焦点）。</summary>
    IpcMessage CancelHotkeyRecording(CancelHotkeyRecordingMessage request);

    /// <summary>
    /// 请求引擎正常停止（卸载钩子、写会话记录、清会话标记）。**必须异步执行**：
    /// 它包含"等待输入线程退出"的收尾流程，若在 IPC 线程上同步调用会自锁。
    /// </summary>
    void RequestShutdown(string reason);

    /// <summary>引擎已就绪的时刻（单调时钟毫秒），用于 <c>Pong.uptimeMs</c> 与 <c>EngineStopping</c>。</summary>
    long UptimeMs { get; }
}

/// <summary>
/// 事件总线：把引擎侧发生的事（触发、钩子重装、配置重载、慢回调）扇出给订阅了 <c>Subscribe</c> 的连接。
///
/// 三条硬约束来自 docs/M2-IPC.md：
///  1. **断线不补发**：没人订阅时事件直接丢弃（序号照常推进），客户端重连后用 <c>GetState</c> 对齐；
///  2. **慢客户端不拖累引擎**：每订阅者一个上限队列，写不进去就标记该连接为"溢出"，由连接自己收摊；
///  3. **不碰输入线程**：发布者只在非热路径上调用（触发事件由触发环形缓冲的消费端发布，钩子回调里不做任何事）。
/// </summary>
public sealed class IpcEventBus
{
    private readonly object _gate = new();
    private readonly List<Subscriber> _subscribers = new();
    private long _nextSeq = 1;
    private long _published;
    private long _dropped;

    /// <summary>下一个事件将获得的序号（<c>Subscribed.nextSeq</c> 就取它）。</summary>
    public long NextSeq
    {
        get { lock (_gate) return _nextSeq; }
    }

    public long Published => Interlocked.Read(ref _published);
    public long Dropped => Interlocked.Read(ref _dropped);

    public int SubscriberCount
    {
        get { lock (_gate) return _subscribers.Count; }
    }

    public Subscriber Subscribe()
    {
        var channel = Channel.CreateBounded<EventMessage>(new BoundedChannelOptions(IpcProtocol.MaxPendingWrites)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });

        var subscriber = new Subscriber(channel);
        lock (_gate) _subscribers.Add(subscriber);
        return subscriber;
    }

    public void Unsubscribe(Subscriber subscriber)
    {
        lock (_gate) _subscribers.Remove(subscriber);
        subscriber.Channel.Writer.TryComplete();
    }

    /// <summary>
    /// 发布一个事件（任何线程可调，但**不是热路径**：会分配 JSON 元素与序列化所需的对象）。
    /// 返回分配到的序号。没有订阅者时同样推进序号并记一次丢弃 —— 这就是"不补发"的实现。
    /// </summary>
    public long Publish(long monotonicMs, string kind, string payloadJson)
    {
        // R3（0.2.0）：没有订阅者时只推进序号，**不解析、不克隆**。
        // 0.1.5 无条件 JsonDocument.Parse + RootElement.Clone()，而"没人听"是最常见的情况
        // （引擎一直在跑，界面往往没打开）。序号契约不变："不补发"的语义本来就是这么写的。
        lock (_gate)
        {
            if (_subscribers.Count == 0)
            {
                long seqOnly = _nextSeq++;
                Interlocked.Increment(ref _published);
                return seqOnly;
            }
        }

        EventMessage message;
        using (var document = JsonDocument.Parse(payloadJson))
        {
            lock (_gate)
            {
                long seq = _nextSeq++;
                message = new EventMessage(seq, monotonicMs, DateTimeOffset.Now, kind, document.RootElement.Clone());

                foreach (Subscriber subscriber in _subscribers)
                {
                    if (subscriber.Channel.Writer.TryWrite(message)) continue;

                    // 客户端不读、队列满了：标记溢出（由连接自己收摊）并记一次丢弃。
                    subscriber.MarkOverflowed();
                    Interlocked.Increment(ref _dropped);
                }
            }
        }

        Interlocked.Increment(ref _published);
        return message.Seq;
    }

    /// <summary>订阅者：一个上限队列 + 溢出标记（溢出由连接处理，总线不替它做决定）。</summary>
    public sealed class Subscriber
    {
        private int _overflowed;

        internal Subscriber(Channel<EventMessage> channel) => Channel = channel;

        internal Channel<EventMessage> Channel { get; }

        public bool Overflowed => Volatile.Read(ref _overflowed) != 0;

        internal void MarkOverflowed() => Interlocked.Exchange(ref _overflowed, 1);
    }
}
