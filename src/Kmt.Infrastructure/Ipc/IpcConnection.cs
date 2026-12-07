using System.Text;
using System.Threading.Channels;
using Kmt.Contracts;
using Kmt.Infrastructure.Diagnostics;

namespace Kmt.Infrastructure.Ipc;

/// <summary>服务端累计计数（服务端与各连接共享一份）。</summary>
public sealed class IpcServerStats
{
    private long _messagesIn;
    private long _messagesOut;
    private long _errors;

    public long MessagesIn => Interlocked.Read(ref _messagesIn);
    public long MessagesOut => Interlocked.Read(ref _messagesOut);
    public long Errors => Interlocked.Read(ref _errors);

    public void OnMessageIn() => Interlocked.Increment(ref _messagesIn);
    public void OnMessageOut() => Interlocked.Increment(ref _messagesOut);
    public void OnError() => Interlocked.Increment(ref _errors);
}

/// <summary>
/// 一条客户端连接：读循环解码分派、写循环串行发送、订阅者泵按序号推送事件。
///
/// **刻意只依赖一个 <see cref="Stream"/> 而不是命名管道**：协议与传输分开之后，
/// 同一套连接代码既能跑在命名管道上（生产），也能跑在匿名管道上（进程内验收）——
/// 后者让"握手/错误不断连/事件序号"这些协议行为可以在不允许命名管道客户端的环境里被验证。
/// </summary>
public sealed class IpcConnection
{
    /// <summary>编码不抛异常：错误信息里可能带客户端给的字符串，不能因为一个代理项把发送线程搞崩。</summary>
    private static readonly UTF8Encoding SafeUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly Stream _stream;
    private readonly IIpcEngine _engine;
    private readonly EngineLog _log;
    private readonly IpcEventBus _events;
    private readonly IpcServerOptions _options;
    private readonly IpcServerStats _stats;
    private readonly Action<IpcConnection>? _onClosed;
    private readonly CancellationTokenSource _cts;
    private readonly Channel<string> _out = Channel.CreateBounded<string>(new BoundedChannelOptions(IpcProtocol.MaxPendingWrites)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait,
    });

    private bool _handshaken;
    private bool _readOnly;
    private int _pumpStarted;
    private int _closed;
    private IpcEventBus.Subscriber? _subscriber;

    public IpcConnection(
        Stream stream,
        IIpcEngine engine,
        EngineLog log,
        IpcEventBus events,
        IpcServerOptions options,
        IpcServerStats stats,
        CancellationToken serverToken = default,
        Action<IpcConnection>? onClosed = null)
    {
        _stream = stream;
        _engine = engine;
        _log = log;
        _events = events;
        _options = options;
        _stats = stats;
        _onClosed = onClosed;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
    }

    public bool Closed => Volatile.Read(ref _closed) != 0;

    /// <summary>握手是否已完成（验收与诊断用）。</summary>
    public bool Handshaken => _handshaken;

    /// <summary>本连接是否被降级为只读（协议版本不匹配）。</summary>
    public bool ReadOnly => _readOnly;

    /// <summary>写队列里还没发出去的条数（停止时用来等"最后一条真的发出去了"）。</summary>
    public int PendingWrites => _out.Reader.Count;

    /// <summary>读循环 + 写循环，直到对端关闭、被停止或被断开。</summary>
    public async Task RunAsync()
    {
        Task writer = Task.Run(WriterLoopAsync);

        try
        {
            await ReadLoopAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常收摊（引擎停止、连接数超限、事件队列溢出都会走到这里）
        }
        catch (IOException)
        {
            // 对端关闭或被 ForceClose 强制断开：同属正常收摊，不能算错误（否则每次正常停止都会污染 ipcErrors）
        }
        catch (ObjectDisposedException)
        {
            // 同上：停止过程中流被释放
        }
        catch (Exception ex)
        {
            _stats.OnError();
            _log.Warn($"IPC 连接异常：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _closed, 1);
            if (_subscriber is not null) _events.Unsubscribe(_subscriber);

            _out.Writer.TryComplete();
            try { _cts.Cancel(); } catch { }
            try { _stream.Dispose(); } catch { }
            try { await writer.ConfigureAwait(false); } catch { }
            _cts.Dispose();
            _onClosed?.Invoke(this);
        }
    }

    /// <summary>连接数超限时的收场：先明确回错误再关闭（客户端据此知道是"人满"而不是"引擎挂了"）。</summary>
    public async Task RejectTooManyAsync()
    {
        try
        {
            TrySend(new ErrorMessage(
                IpcErrorCodes.TooManyConnections,
                $"并发连接已达上限 {_options.MaxConnections}，本次连接被拒绝",
                Fatal: true));
            await Task.Delay(50).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _closed, 1);
            try { _stream.Dispose(); } catch { }
            _cts.Dispose();
            _onClosed?.Invoke(this);
        }
    }

    public void ForceClose()
    {
        try { _cts.Cancel(); } catch { }
        try { _stream.Dispose(); } catch { }
    }

    /// <summary>把一条消息排进本连接的写队列；队列满说明客户端不读 → 直接断链（不阻塞引擎）。</summary>
    public void TrySend(IpcMessage message)
    {
        if (_out.Writer.TryWrite(IpcCodec.Encode(message))) return;

        _log.Warn("IPC 发送队列已满（客户端长时间不读），断开该连接");
        try { _cts.Cancel(); } catch { }
    }

    private async Task ReadLoopAsync()
    {
        var reader = new IpcLineReader(_stream);

        while (!_cts.IsCancellationRequested)
        {
            IpcLineResult outcome;
            if (_handshaken)
            {
                outcome = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
            }
            else
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                handshake.CancelAfter(IpcProtocol.HandshakeTimeout);
                try
                {
                    outcome = await reader.ReadLineAsync(handshake.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
                {
                    _log.Warn($"IPC 连接 {IpcProtocol.HandshakeTimeout.TotalSeconds:F0} 秒内未完成握手，已断开");
                    return;
                }
            }

            switch (outcome.Kind)
            {
                case IpcLineKind.EndOfStream:
                    return;

                case IpcLineKind.TooLong:
                case IpcLineKind.BadEncoding:
                    _stats.OnError();
                    TrySend(new ErrorMessage(IpcErrorCodes.BadFrame,
                        outcome.Kind == IpcLineKind.TooLong
                            ? $"单行超过 {IpcProtocol.MaxLineBytes} 字节上限"
                            : "非法 UTF-8 字节序列"));
                    continue;
            }

            _stats.OnMessageIn();

            IpcDecodeResult decoded = IpcCodec.Decode(outcome.Text!);
            if (!decoded.Ok)
            {
                _stats.OnError();
                TrySend(new ErrorMessage(decoded.ErrorCode!, decoded.ErrorMessage ?? "解码失败"));
                continue;
            }

            Dispatch(decoded.Message!);
        }
    }

    private void Dispatch(IpcMessage message)
    {
        string type = message.Type;

        if (!_handshaken)
        {
            if (message is not HelloMessage hello)
            {
                _stats.OnError();
                TrySend(new ErrorMessage(IpcErrorCodes.NotHandshaken, "必须先发送 Hello 完成握手"));
                return;
            }

            HandshakeDecision decision = IpcHandshake.Evaluate(hello.ProtocolVersion);
            _readOnly = decision.ReadOnly;
            _handshaken = true;

            TrySend(new HelloAckMessage(
                IpcProtocol.Version,
                _engine.EngineVersion,
                _engine.Profile,
                _engine.Revision,
                decision.ReadOnly,
                _engine.NoHook,
                decision.Warning,
                _engine.ConfigDirectory));

            _log.Event(decision.ReadOnly ? "IPC_READONLY" : "IPC_HANDSHAKE",
                decision.ReadOnly
                    ? $"客户端协议版本 {hello.ProtocolVersion} 与引擎的 {IpcProtocol.Version} 不匹配：本连接降级为只读"
                    : $"客户端已连接（{hello.Client ?? "未署名"}，协议 v{hello.ProtocolVersion}）");
            return;
        }

        if (_readOnly && !IpcHandshake.IsAllowedWhenReadOnly(type))
        {
            _stats.OnError();
            TrySend(new ErrorMessage(IpcErrorCodes.ProtocolVersionMismatch,
                $"只读连接不允许 {type}（客户端协议版本与引擎不一致）"));
            return;
        }

        switch (message)
        {
            case HelloMessage:
                TrySend(new HelloAckMessage(
                    IpcProtocol.Version, _engine.EngineVersion, _engine.Profile,
                    _engine.Revision, _readOnly, _engine.NoHook, null, _engine.ConfigDirectory));
                break;

            case PingMessage ping:
                TrySend(new PongMessage(ping.Nonce, _engine.UptimeMs));
                break;

            case GetStateMessage:
                TrySend(_engine.BuildState());
                break;

            case ReloadFromDiskMessage:
                TrySend(_engine.ReloadFromDisk());
                break;

            case ApplyChangesMessage apply:
                TrySend(_engine.ApplyChanges(apply));
                break;

            case SelectPresetMessage selectPreset:
                TrySend(_engine.SelectPreset(selectPreset));
                break;

            case SelectAppSetMessage selectAppSet:
                TrySend(_engine.SelectAppSet(selectAppSet));
                break;

            case GetActionsMessage:
                TrySend(_engine.GetActions());
                break;

            case TryRunActionMessage tryRun:
                TrySend(_engine.TryRunAction(tryRun));
                break;

            case SetMacrosActiveMessage setActive:
                TrySend(_engine.SetMacrosActive(setActive));
                break;

            case BeginHotkeyRecordingMessage beginRecording:
                TrySend(_engine.BeginHotkeyRecording(beginRecording));
                break;

            case CancelHotkeyRecordingMessage cancelRecording:
                TrySend(_engine.CancelHotkeyRecording(cancelRecording));
                break;

            case SubscribeMessage:
                _subscriber ??= _events.Subscribe();
                TrySend(new SubscribedMessage(_events.NextSeq));
                if (Interlocked.Exchange(ref _pumpStarted, 1) == 0) _ = Task.Run(PumpEventsAsync);
                break;

            case ShutdownMessage shutdown:
                TrySend(new ShutdownAckMessage(true));
                _log.Warn($"收到 IPC 停止请求：{shutdown.Reason ?? "(未说明原因)"}");
                // 必须异步：RequestShutdown 会走包含"等输入线程退出"的收尾流程，在 IPC 线程上同步调用会自锁。
                _engine.RequestShutdown(shutdown.Reason ?? "IPC 请求停止");
                break;

            default:
                TrySend(new ErrorMessage(IpcErrorCodes.UnknownMessage, "该消息不应由客户端发往引擎：" + type));
                break;
        }
    }

    private async Task PumpEventsAsync()
    {
        IpcEventBus.Subscriber? subscriber = _subscriber;
        if (subscriber is null) return;

        try
        {
            await foreach (EventMessage message in subscriber.Channel.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                TrySend(message);
                if (subscriber.Overflowed)
                {
                    _log.Warn("IPC 订阅者读得太慢：事件队列溢出，断开该连接（引擎不受影响）");
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log.Warn("IPC 事件推送失败：" + ex.Message);
        }
        finally
        {
            try { _cts.Cancel(); } catch { }
        }
    }

    private async Task WriterLoopAsync()
    {
        try
        {
            await foreach (string line in _out.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                byte[] bytes = SafeUtf8.GetBytes(line + "\n");
                await _stream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
                await _stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                _stats.OnMessageOut();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
