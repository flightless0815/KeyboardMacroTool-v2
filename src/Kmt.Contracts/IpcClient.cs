using System.IO.Pipes;
using System.Text;
using System.Threading.Channels;

namespace Kmt.Contracts;

/// <summary>连接状态（界面状态栏直接显示它）。</summary>
public enum IpcConnectionState
{
    /// <summary>没有连接（初始状态，或已断开）。</summary>
    Disconnected,

    /// <summary>已连接且握手成功。</summary>
    Connected,

    /// <summary>已连接，但协议版本不一致 —— 引擎降级为只读：只能 GetState/Ping。</summary>
    ReadOnly,
}

/// <summary>
/// 引擎 IPC 的**客户端**（界面用）。一行一条 JSON，UTF-8 + LF 分帧，与 <see cref="IpcCodec"/> 同一套编解码。
///
/// 为什么放在 Kmt.Contracts：客户端与引擎必须用同一份协议定义，而界面只允许依赖
/// <c>Kmt.Core</c> + <c>Kmt.Contracts</c>（分层边界），所以协议的两端都在这里。
/// （验收工具 `Kmt.Stability.Harness` 另有一份**同步**的极简客户端：它按"下一条应答"顺序断言，
/// 那份写法更适合协议用例；两者都建立在同一套编解码与分帧之上。）
///
/// 线程模型：一个后台读循环独占读管道；读到事件走 <see cref="EventReceived"/>，其余进请求队列由
/// <see cref="Request"/> 取走。**不做自动重连** —— 重连策略属于界面（它还要更新状态栏、提示用户），
/// 客户端只如实报告断开与原因。
/// </summary>
public sealed class IpcClient : IDisposable
{
    private readonly string _clientName;
    private readonly Channel<IpcMessage> _responses = Channel.CreateUnbounded<IpcMessage>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = true });

    private readonly object _writeGate = new();
    private readonly Stream? _providedStream;
    private NamedPipeClientStream? _pipe;
    private Stream? _stream;
    private bool _ownsStream = true;
    private CancellationTokenSource? _cts;
    private Task? _readLoop;
    private int _disposed;
    private int _readLoopRunning;

    public IpcClient(string pipeName, string clientName = "Kmt.App", int connectTimeoutMs = 3000)
    {
        PipeName = pipeName;
        _clientName = clientName;
        ConnectTimeoutMs = connectTimeoutMs;
    }

    /// <summary>
    /// 进程内测试用：直接跑在给定的双向流上（例如匿名管道）。
    /// 存在的理由与验收工具里那份同步客户端一样 —— 受限上下文建不了命名管道客户端，
    /// 而"协议两端怎么对话"这件事必须能在任何环境里回归。<see cref="Connect"/> 不再建管道，只做握手。
    /// </summary>
    public IpcClient(Stream duplex, string clientName = "Kmt.App", int connectTimeoutMs = 3000)
    {
        _providedStream = duplex;
        PipeName = "(in-process)";
        _clientName = clientName;
        ConnectTimeoutMs = connectTimeoutMs;
    }

    public string PipeName { get; }

    public int ConnectTimeoutMs { get; }

    /// <summary>请求-应答的超时（引擎忙或已死时不能把界面挂住）。</summary>
    public int ResponseTimeoutMs { get; init; } = 8000;

    public IpcConnectionState State { get; private set; } = IpcConnectionState.Disconnected;

    /// <summary>握手应答（连接成功后可用）：引擎版本、实例名、只读标记、当前 revision。</summary>
    public HelloAckMessage? Handshake { get; private set; }

    public bool ReadOnly => State == IpcConnectionState.ReadOnly;

    /// <summary>最近一次失败原因（连接失败、对端关闭、协议错误）。界面把它显示出来，不要静默。</summary>
    public string? LastError { get; private set; }

    public event Action? StateChanged;

    /// <summary>引擎推来的事件（需要先 <see cref="Subscribe"/>）。回调在**读循环线程**上，界面须自行切回 UI 线程。</summary>
    public event Action<EventMessage>? EventReceived;

    /// <summary>
    /// 连接并握手。成功返回 true；失败时 <see cref="LastError"/> 说明原因（管道不存在 = 引擎没在跑）。
    /// </summary>
    public bool Connect()
    {
        if (_disposed != 0) throw new ObjectDisposedException(nameof(IpcClient));
        if (State != IpcConnectionState.Disconnected) return true;

        try
        {
            if (_providedStream is not null)
            {
                _stream = _providedStream;
                _ownsStream = false;
            }
            else
            {
                // PipeOptions.Asynchronous：读循环的 ReadAsync 走真正的重叠 I/O，而不是"占一个线程池线程
                // 去阻塞读"。后者在界面进程里很危险 —— 每次连接尝试都会park 一个池线程，
                // 而读循环本身也要池线程，池一饿就会表现为"连接建立了、Hello 却迟迟发不出去"
                // （实测引擎日志里出现过两条「IPC 连接 5 秒内未完成握手，已断开」）。
                var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                pipe.Connect(ConnectTimeoutMs);
                _pipe = pipe;
                _stream = pipe;
                _ownsStream = true;
            }

            // 上一次连接残留的应答必须清掉：否则重连后第一个请求会读到上一个连接的消息。
            while (_responses.Reader.TryRead(out _)) { }
            LastErrorCode = null;

            Stream stream = _stream;
            _cts = new CancellationTokenSource();
            _readLoopRunning = 1;
            _readLoop = Task.Run(() => ReadLoopAsync(stream, _cts.Token));

            HelloAckMessage? ack = Request<HelloAckMessage>(
                new HelloMessage(IpcProtocol.Version, _clientName), ConnectTimeoutMs);

            if (ack is null || _stream is null || _cts is null)
            {
                // 把底层原因带上（超时？错误应答？）—— 只说"没收到 HelloAck"会让排查从第一步就断线。
                string cause = LastError is null ? "" : "：" + LastError;
                Disconnect("握手没有收到 HelloAck" + cause);
                return false;
            }

            // 时序陷阱：对端完全可能在握手应答到达之后**立刻**关闭连接，读循环那时已经判定断开。
            // 若这里不核对，Connect 会把状态重新写成"已连接"，而管道其实已经没了 ——
            // 界面随后每个请求都超时，却显示"已连接"。（这个 bug 是被"对端关闭"那条单测抓到的。）
            if (Volatile.Read(ref _readLoopRunning) == 0)
            {
                Disconnect("握手期间连接被对端关闭");
                return false;
            }

            Handshake = ack;
            LastError = null;
            SetState(ack.ReadOnly ? IpcConnectionState.ReadOnly : IpcConnectionState.Connected);
            return true;
        }
        catch (TimeoutException)
        {
            Disconnect($"连接引擎超时（{ConnectTimeoutMs} 毫秒）：引擎可能没在运行");
            return false;
        }
        catch (Exception ex)
        {
            Disconnect("连接引擎失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>订阅事件流（成功后才会有 <see cref="EventReceived"/> 回调）。</summary>
    public bool Subscribe()
    {
        if (State == IpcConnectionState.Disconnected) return false;

        SubscribedMessage? subscribed = Request<SubscribedMessage>(new SubscribeMessage());
        if (subscribed is null) return false;

        NextSeq = subscribed.NextSeq;
        return true;
    }

    /// <summary>已订阅事件流的下一个序号（界面据此判断有没有漏收）。</summary>
    public long NextSeq { get; private set; }

    /// <summary>发一条消息并等它的应答；超时或断开返回 null 并记下原因。</summary>
    public IpcMessage? Request(IpcMessage message, int timeoutMs = 0)
    {
        // 注意判据只能是"管道在不在"：握手请求本身就是在 State 还是 Disconnected 时发出的，
        // 用 State 判断会把握手自己挡在门外（这个错误在测试里表现为"握手没有收到 HelloAck：尚未连接引擎"）。
        if (_stream is null)
        {
            LastError = "尚未连接引擎";
            return null;
        }

        if (!Send(message)) return null;

        int timeout = timeoutMs > 0 ? timeoutMs : ResponseTimeoutMs;
        try
        {
            // 读循环把非事件消息写进队列；这里带超时地取一条。
            var read = _responses.Reader.ReadAsync().AsTask();
            if (!read.Wait(timeout))
            {
                LastError = $"等待引擎应答超时（{timeout} 毫秒）";
                return null;
            }

            return read.Result;
        }
        catch (Exception ex)
        {
            LastError = "读取应答失败：" + ex.Message;
            return null;
        }
    }

    public T? Request<T>(IpcMessage message, int timeoutMs = 0) where T : class
    {
        IpcMessage? response = Request(message, timeoutMs);
        if (response is T typed) return typed;

        if (response is ErrorMessage error)
        {
            // 协议错误不是"崩了"：把错误码原样交给调用方决定怎么提示。
            LastError = $"{error.Code}：{error.Message}";
            LastErrorCode = error.Code;
            return null;
        }

        if (response is not null) LastError = $"期待 {typeof(T).Name}，收到 {response.Type}";
        return null;
    }

    /// <summary>最近一次协议错误的错误码（例如 <see cref="IpcErrorCodes.StaleRevision"/>）。</summary>
    public string? LastErrorCode { get; private set; }

    /// <summary>只发送、不等应答（<c>Shutdown</c> 这种"发完就走"的消息用）。</summary>
    public bool Send(IpcMessage message)
    {
        Stream? stream = _stream;
        if (stream is null) return false;

        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(IpcCodec.Encode(message) + "\n");
            lock (_writeGate)
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();      // 显式 Flush：管道没有"自动刷新"，攒在缓冲里服务端就收不到
            }

            return true;
        }
        catch (Exception ex)
        {
            Disconnect("发送失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>主动断开并记录原因（读循环发现对端关闭时也会走这里）。</summary>
    public void Disconnect(string? reason = null)
    {
        if (reason is not null) LastError = reason;

        try { _cts?.Cancel(); } catch { /* 已释放 */ }

        if (_ownsStream)
        {
            try { _stream?.Dispose(); } catch { /* 已关闭 */ }
            try { _pipe?.Dispose(); } catch { /* 已关闭 */ }
        }

        _stream = null;
        _pipe = null;
        _cts?.Dispose();
        _cts = null;

        Handshake = null;
        SetState(IpcConnectionState.Disconnected);
    }

    private async Task ReadLoopAsync(Stream stream, CancellationToken token)
    {
        var reader = new IpcLineReader(stream, maxLineBytes: IpcProtocol.MaxLineBytes);

        try
        {
            while (!token.IsCancellationRequested)
            {
                IpcLineResult line = await reader.ReadLineAsync(token).ConfigureAwait(false);

                if (line.Kind == IpcLineKind.EndOfStream)
                {
                    if (!token.IsCancellationRequested) Disconnect("引擎已关闭连接");
                    return;
                }

                if (line.Kind != IpcLineKind.Line || line.Text is null) continue;   // 坏帧：跳过，等下一次 Request 超时

                IpcDecodeResult decoded = IpcCodec.Decode(line.Text);
                if (!decoded.Ok || decoded.Message is null) continue;

                if (decoded.Message is EventMessage evt)
                {
                    try { EventReceived?.Invoke(evt); } catch { /* 界面回调异常不能拖垮读循环 */ }
                    continue;
                }

                // EngineStopping 也可能在没订阅时推来：丢掉也不影响，界面下一次 Request 会超时并重连。
                _responses.Writer.TryWrite(decoded.Message);
            }
        }
        catch (OperationCanceledException)
        {
            // 主动断开
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _disposed) == 0) Disconnect("读取引擎消息失败：" + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _readLoopRunning, 0);
        }
    }

    private void SetState(IpcConnectionState state)
    {
        if (State == state) return;

        State = state;
        try { StateChanged?.Invoke(); } catch { /* 界面回调异常不影响客户端 */ }
    }

    /// <summary>读循环是否还在跑（诊断用）。</summary>
    public bool IsReadLoopRunning => Volatile.Read(ref _readLoopRunning) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        Disconnect();
        try { _readLoop?.Wait(TimeSpan.FromMilliseconds(500)); } catch { /* 收尾失败不影响退出 */ }
    }
}
