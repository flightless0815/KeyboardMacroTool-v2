using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Kmt.Contracts;
using Kmt.Infrastructure.Diagnostics;

namespace Kmt.Infrastructure.Ipc;

/// <summary>管道服务端的配置。</summary>
public sealed record IpcServerOptions
{
    /// <summary>管道名（不含 <c>\\.\pipe\</c> 前缀）。默认实例是 <c>kmt-engine</c>，其它 profile 带后缀。</summary>
    public string PipeName { get; init; } = IpcProtocol.DefaultPipeName;

    /// <summary>并发连接上限，超过时新连接收到 <c>ETooManyConnections</c> 后被关闭。</summary>
    public int MaxConnections { get; init; } = IpcProtocol.MaxConnections;
}

/// <summary>
/// 命名管道服务端。协议与错误模型见 <c>docs/M2-IPC.md</c>。
///
/// 三条设计要点：
///  1. **不碰输入线程**：监听与读写都在自己的线程/任务上；钩子回调不做任何与 IPC 有关的事（触发事件是从
///     触发环形缓冲的消费端发布的）；
///  2. **错误不断连**：坏帧/未知消息/字段错只回 <c>Error</c>，连接保留 —— 让客户端把协议笔误与"引擎挂了"区分开；
///  3. **先设 ACL 再接受连接**：默认 DACL 可能比"当前用户 + SYSTEM"更宽，必须在第一个连接进来之前收紧。
/// </summary>
public sealed class IpcPipeServer : IDisposable
{
    private readonly IIpcEngine _engine;
    private readonly EngineLog _log;
    private readonly IpcServerOptions _options;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly List<IpcConnection> _connections = new();

    /// <summary>累计计数（服务端与各连接共享一份，状态文件与验收都读它）。</summary>
    private readonly IpcServerStats _stats = new();

    private Thread? _listenThread;
    private int _started;
    private int _stopping;
    private int _listenLogged;

    public IpcPipeServer(IIpcEngine engine, EngineLog log, IpcServerOptions? options = null)
    {
        _engine = engine;
        _log = log;
        _options = options ?? new IpcServerOptions();
    }

    public IpcEventBus Events { get; } = new();

    public string PipePath => @"\\.\pipe\" + _options.PipeName;

    /// <summary>启动时读回的 DACL 身份列表（供日志与验收断言"只有当前用户与 SYSTEM"）。</summary>
    public IReadOnlyList<string> AclIdentities { get; private set; } = Array.Empty<string>();

    public bool IsRunning => Volatile.Read(ref _started) == 1 && Volatile.Read(ref _stopping) == 0;

    public int ActiveConnections
    {
        get { lock (_gate) return _connections.Count; }
    }

    public int SubscriberCount => Events.SubscriberCount;

    public long MessagesIn => _stats.MessagesIn;
    public long MessagesOut => _stats.MessagesOut;
    public long Errors => _stats.Errors;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;

        _listenThread = new Thread(ListenLoop)
        {
            IsBackground = true,
            Name = "kmt-ipc",
        };
        _listenThread.Start();
    }

    /// <summary>发布一个事件给所有订阅者（内部用：触发、重装、重载、慢回调）。</summary>
    public void Publish(string kind, string payloadJson) => Events.Publish(_engine.UptimeMs, kind, payloadJson);

    private void ListenLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;

            try
            {
                // maxAllowedInstances 比连接上限略大：这样"超限"能由我们接受后明确回 ETooManyConnections，
                // 而不是让第 9 个客户端在系统层面连不上、误以为引擎挂了。
                // ACL 在创建时带上（不是先建后改）：管道一存在就只允许当前用户与 SYSTEM，
                // 不存在"默认 DACL 还没收紧"的窗口。
                server = PipeAcl.CreateServer(
                    _options.PipeName,
                    Math.Max(_options.MaxConnections + 4, 4));

                if (Interlocked.Exchange(ref _listenLogged, 1) == 0)
                {
                    AclIdentities = PipeAcl.Describe(server.SafePipeHandle);
                    _log.Event("IPC_LISTEN",
                        $"IPC 管道监听中：{PipePath}（实例 {_engine.Profile}；" +
                        $"ACL：{string.Join(" + ", AclIdentities)}；连接上限 {_options.MaxConnections}）");
                }

                server.WaitForConnectionAsync(_cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                if (_cts.IsCancellationRequested) break;

                _stats.OnError();
                _log.Error("IPC 监听失败（1 秒后重试）", ex);
                Thread.Sleep(TimeSpan.FromSeconds(1));
                continue;
            }

            var connection = new IpcConnection(server, _engine, _log, Events, _options, _stats, _cts.Token, Untrack);
            bool rejected;
            lock (_gate)
            {
                rejected = _connections.Count >= _options.MaxConnections;
                if (!rejected) _connections.Add(connection);
            }

            if (rejected)
            {
                _stats.OnError();
                _log.Warn($"IPC 连接数已达上限 {_options.MaxConnections}：拒绝新连接（回 ETooManyConnections）");
                _ = Task.Run(connection.RejectTooManyAsync);
                continue;
            }

            _ = Task.Run(connection.RunAsync);
        }

        _log.Event("IPC_LISTEN_ENDED", "IPC 监听线程已退出");
    }

    /// <summary>
    /// 停止服务端：先广播"引擎即将停止"，再停监听、收摊连接。
    /// 顺序很重要 —— 客户端要靠 <c>EngineStopping</c> 区分"引擎主动停"和"管道坏了"。
    /// </summary>
    public void Stop(string reason, TimeSpan gracefulTimeout)
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0) return;

        if (Volatile.Read(ref _started) == 1)
        {
            try
            {
                Publish(IpcEventKinds.EngineStopping,
                    $"{{\"reason\":{JsonSerializer.Serialize(reason)},\"uptimeMs\":{_engine.UptimeMs}}}");
                Broadcast(new EngineStoppingMessage(reason, _engine.UptimeMs));

                // 等各连接的写队列真的排空再撤管道：否则最后一条 EngineStopping（以及 ShutdownAck）
                // 可能还躺在队列里就被断开 —— 客户端会把"引擎主动停"误读成"管道坏了"。
                DateTime drainDeadline = DateTime.UtcNow.AddMilliseconds(500);
                while (DateTime.UtcNow < drainDeadline && PendingWrites() > 0) Thread.Sleep(10);
            }
            catch (Exception ex)
            {
                _log.Error("广播 EngineStopping 失败", ex);
            }
        }

        _cts.Cancel();
        _listenThread?.Join(TimeSpan.FromSeconds(1));

        IpcConnection[] snapshot;
        lock (_gate)
        {
            snapshot = _connections.ToArray();
            _connections.Clear();
        }

        foreach (IpcConnection connection in snapshot) connection.ForceClose();

        DateTime deadline = DateTime.UtcNow + gracefulTimeout;
        while (DateTime.UtcNow < deadline && snapshot.Any(c => !c.Closed)) Thread.Sleep(20);
    }

    private void Broadcast(IpcMessage message)
    {
        IpcConnection[] snapshot;
        lock (_gate) snapshot = _connections.ToArray();
        foreach (IpcConnection connection in snapshot) connection.TrySend(message);
    }

    /// <summary>所有连接写队列里尚未发出的条数之和。</summary>
    private int PendingWrites()
    {
        IpcConnection[] snapshot;
        lock (_gate) snapshot = _connections.ToArray();

        int pending = 0;
        foreach (IpcConnection connection in snapshot) pending += connection.PendingWrites;
        return pending;
    }

    private void Untrack(IpcConnection connection)
    {
        lock (_gate) _connections.Remove(connection);
    }

    public void Dispose() => Stop("引擎退出", TimeSpan.FromSeconds(1));
}
