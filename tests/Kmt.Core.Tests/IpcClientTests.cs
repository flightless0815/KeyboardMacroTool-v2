using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Kmt.Contracts;

namespace Kmt.Core.Tests;

/// <summary>
/// <see cref="IpcClient"/> 的零依赖单测。
///
/// 做法：在测试进程里用**匿名管道**手写一个"只会照剧本念台词"的假引擎 —— 它不做任何业务判断，
/// 只按协议回消息。这样客户端与协议之间的约定（先发 Hello、请求-应答配对、事件走回调、
/// 对端关闭要报告而不是死等）全都能在普通终端里回归，不需要真的起引擎，也不需要命名管道权限。
/// </summary>
internal static class IpcClientTests
{
    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("客户端：连接 → 握手 → 请求应答（Hello/HelloAck、GetState/State）", () =>
        {
            using var engine = FakeEngine.Start(server =>
            {
                server.Expect("Hello");
                server.Send(new HelloAckMessage(IpcProtocol.Version, "0.1.0-test", "fake", 7, false, true));

                server.Expect("GetState");
                server.Send(FakeEngine.StateWithOneMacro(revision: 7));
            });

            using var client = engine.CreateClient();
            Assert.True(client.Connect(), "握手应成功：" + client.LastError);
            Assert.Equal(IpcConnectionState.Connected, client.State, "握手成功状态应为已连接");
            Assert.Equal("fake", client.Handshake?.Profile ?? "", "应记下握手应答里的实例名");
            Assert.Equal(7L, client.Handshake?.Revision ?? -1, "应记下握手应答里的修订号");

            var state = client.Request<StateMessage>(new GetStateMessage());
            Assert.True(state is not null, "GetState 应拿到 State：" + client.LastError);
            Assert.Equal(7L, state!.Revision, "State.revision 应原样回传");
            Assert.Equal("CAD", state.ActiveAppSetName ?? "", "运行期字段应被解析出来");
            Assert.Equal("CADAPP", state.ForegroundProcess ?? "", "前台进程字段应被解析出来");

            Assert.True(engine.SawNothingUnexpected(), "假引擎不应收到剧本之外的消息：" + engine.Unexpected);
        });

        yield return new TestCase("客户端：协议版本不匹配 → 只读状态（界面据此切只读界面）", () =>
        {
            using var engine = FakeEngine.Start(server =>
            {
                server.Expect("Hello");
                server.Send(new HelloAckMessage(IpcProtocol.Version, "0.1.0-test", "fake", 1, true, false,
                    "客户端协议版本不匹配：本次连接降级为只读"));
            });

            using var client = engine.CreateClient();
            Assert.True(client.Connect(), "只读降级仍算连接成功：" + client.LastError);
            Assert.Equal(IpcConnectionState.ReadOnly, client.State, "降级后状态应为只读");
            Assert.True(client.ReadOnly, "ReadOnly 属性应反映降级");
            Assert.True(!string.IsNullOrEmpty(client.Handshake?.Warning), "降级时必须带回原因");
        });

        yield return new TestCase("客户端：引擎推事件 → 走 EventReceived 回调；订阅能得到起始序号", () =>
        {
            using var engine = FakeEngine.Start(server =>
            {
                server.Expect("Hello");
                server.Send(new HelloAckMessage(IpcProtocol.Version, "0.1.0-test", "fake", 3, false, true));

                server.Expect("Subscribe");
                server.Send(new SubscribedMessage(42));

                server.Send(FakeEngine.Event(42, IpcEventKinds.ForegroundChanged, "{\"process\":\"CADAPP\"}"));
                server.Send(FakeEngine.Event(43, IpcEventKinds.ConfigApplied, "{\"revision\":4}"));
                server.Pause(300);   // 给客户端读完再收摊
            });

            using var client = engine.CreateClient();
            Assert.True(client.Connect(), "握手应成功：" + client.LastError);

            var received = new List<EventMessage>();
            using var signal = new ManualResetEventSlim(false);
            client.EventReceived += evt =>
            {
                lock (received) received.Add(evt);
                if (received.Count >= 2) signal.Set();
            };

            Assert.True(client.Subscribe(), "Subscribe 应成功：" + client.LastError);
            Assert.Equal(42L, client.NextSeq, "订阅应答里的起始序号应被记下");
            Assert.True(signal.Wait(TimeSpan.FromSeconds(5)), "应在超时内收到两个事件");

            lock (received)
            {
                Assert.Equal(2, received.Count, "应收到两个事件");
                Assert.Equal(IpcEventKinds.ForegroundChanged, received[0].Kind, "第一个事件类型");
                Assert.Equal("CADAPP", received[0].Payload.GetProperty("process").GetString()!, "事件负载应原样带出");
                Assert.Equal(43L, received[1].Seq, "事件序号应原样带出（界面据此判断漏收）");
            }
        });

        yield return new TestCase("客户端：对端关闭连接 → 状态回未连接并给出原因（不能死等）", () =>
        {
            using var engine = FakeEngine.Start(server =>
            {
                server.Expect("Hello");
                server.Send(new HelloAckMessage(IpcProtocol.Version, "0.1.0-test", "fake", 1, false, true));
                server.Pause(300);          // 先让客户端完成握手（"握手期间被关掉"是另一种时序，见下一条用例）
                server.CloseImmediately();
            });

            using var client = engine.CreateClient();
            Assert.True(client.Connect(), "握手应成功：" + client.LastError);

            // 对端可能在 Connect 返回前就关掉了（协议里这是合法时序），所以这里"等到状态变了"而不是"等事件"。
            Assert.True(WaitUntil(() => client.State == IpcConnectionState.Disconnected, TimeSpan.FromSeconds(5)),
                $"对端关闭后状态应变为未连接（实际 {client.State}，读循环在跑={client.IsReadLoopRunning}，" +
                $"原因 {client.LastError ?? "(无)"}）");
            Assert.True(!string.IsNullOrEmpty(client.LastError), "断开必须带原因（界面要显示它）");
            Assert.True(client.Handshake is null, "断开后握手信息应清空");

            // 断开之后请求要立刻失败并给出提示，而不是永久阻塞。
            Assert.True(client.Request(new GetStateMessage(), timeoutMs: 500) is null, "断开后请求应失败");
            Assert.True(client.LastError is not null, "失败必须留下原因");
        });

        yield return new TestCase("客户端：握手期间对端就关了 → 连接判定为失败（不能显示成已连接）", () =>
        {
            using var engine = FakeEngine.Start(server =>
            {
                server.Expect("Hello");
                server.Send(new HelloAckMessage(IpcProtocol.Version, "0.1.0-test", "fake", 1, false, true));
                server.CloseImmediately();
            });

            using var client = engine.CreateClient();

            // 这里刻意接受两种合法结果：要么 Connect 判定失败（读到关闭更快），
            // 要么连接成功但状态立刻变回未连接。**不允许**的结果是"停在已连接"。
            bool connected = client.Connect();
            bool settled = WaitUntil(() => !connected || client.State == IpcConnectionState.Disconnected,
                TimeSpan.FromSeconds(5));

            Assert.True(settled, $"对端已关闭时不能停在「已连接」（connected={connected}，状态={client.State}）");
        });

        yield return new TestCase("客户端：引擎拒绝写入 → 结论在 ChangeApplied 里如实带回（applied=false 不是异常）", () =>
        {
            using var engine = FakeEngine.Start(server =>
            {
                server.Expect("Hello");
                server.Send(new HelloAckMessage(IpcProtocol.Version, "0.1.0-test", "fake", 5, false, true));

                server.Expect("ApplyChanges");
                server.Send(new ChangeAppliedMessage(5, false, Array.Empty<IpcConfigChange>(), Array.Empty<string>(),
                    false, IpcErrorCodes.StaleRevision + "：配置已被改动"));
            });

            using var client = engine.CreateClient();
            Assert.True(client.Connect(), "握手应成功：" + client.LastError);

            var result = client.Request<ChangeAppliedMessage>(new ApplyChangesMessage(4,
                JsonSerializer.SerializeToElement(new { version = 3 })));

            // M2b 的约定：业务性拒绝（revision 过期、版本过新）是**正常应答**，带 applied=false 与 error，
            // 不是 ErrorMessage。界面据 result.Error 的前缀（错误码）决定提示什么。
            Assert.True(result is not null, "业务性拒绝应有应答：" + client.LastError);
            Assert.False(result!.Applied, "被拒绝时 applied 应为 false");
            Assert.True(result.Error!.StartsWith(IpcErrorCodes.StaleRevision, StringComparison.Ordinal),
                "错误码应带在 error 字段前缀：" + result.Error);
            Assert.Equal(IpcConnectionState.Connected, client.State, "业务性拒绝不是断连（连接必须保住）");
        });

        yield return new TestCase("客户端：协议层错误（ErrorMessage）→ LastErrorCode 原样带出", () =>
        {
            using var engine = FakeEngine.Start(server =>
            {
                server.Expect("Hello");
                server.Send(new HelloAckMessage(IpcProtocol.Version, "0.1.0-test", "fake", 1, false, true));

                server.Expect("GetState");
                server.Send(new ErrorMessage(IpcErrorCodes.BadRequest, "字段缺失或类型错误", null, false));
            });

            using var client = engine.CreateClient();
            Assert.True(client.Connect(), "握手应成功：" + client.LastError);

            Assert.True(client.Request<StateMessage>(new GetStateMessage()) is null, "协议错误不应被当成成功结果");
            Assert.Equal(IpcErrorCodes.BadRequest, client.LastErrorCode!, "错误码必须原样带出");
            Assert.Equal(IpcConnectionState.Connected, client.State, "协议错误不是断连");
        });

        yield return new TestCase("客户端：引擎没在跑 → 连接失败并给出原因（界面提示引擎未启动）", () =>
        {
            // 一个几乎不可能存在的管道名：连接应当以失败收场，而不是抛异常穿透界面。
            using var client = new IpcClient("kmt-engine-tests-no-such-pipe", "Kmt.Core.Tests", connectTimeoutMs: 300);

            Assert.False(client.Connect(), "没有引擎时连接应失败");
            Assert.Equal(IpcConnectionState.Disconnected, client.State, "失败后状态应为未连接");
            Assert.True(!string.IsNullOrEmpty(client.LastError), "失败必须给出原因");
        });
    }

    /// <summary>等待某个条件成立（用于断言"最终会变成"而不是"此刻就是"的时序）。</summary>
    private static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(20);
        }

        return condition();
    }

    /// <summary>假引擎：匿名管道上的剧本服务器（只按台词回消息，不做业务判断）。</summary>
    private sealed class FakeEngine : IDisposable
    {
        private readonly AnonymousPipeServerStream _toClient;
        private readonly AnonymousPipeServerStream _fromClient;
        private readonly StreamWriter _writer;
        private readonly StreamReader _reader;
        private readonly Thread _thread;
        private readonly List<string> _unexpected = new();
        private volatile bool _finished;

        private FakeEngine(Action<FakeEngine> script)
        {
            _toClient = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
            _fromClient = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);

            _writer = new StreamWriter(_toClient, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
            _reader = new StreamReader(_fromClient, new UTF8Encoding(false));

            ReadHandle = _fromClient.GetClientHandleAsString();
            WriteHandle = _toClient.GetClientHandleAsString();

            _thread = new Thread(() =>
            {
                try { script(this); }
                catch (Exception ex) { _unexpected.Add("剧本异常：" + ex.Message); }
                finally { _finished = true; }
            })
            { IsBackground = true };

            _thread.Start();

            // 注意：这里**不能**调用 DisposeLocalCopyOfClientHandle —— 那是给"句柄要传给另一个进程"用的，
            // 在同一个进程里提前释放会让客户端拿着已经失效的句柄构造管道（实测报 "Invalid pipe handle"）。
        }

        public string ReadHandle { get; }
        public string WriteHandle { get; }

        public string Unexpected => string.Join(" | ", _unexpected);

        public static FakeEngine Start(Action<FakeEngine> script) => new(script);

        /// <summary>客户端的双向流：读来自服务器，写回到服务器。</summary>
        public IpcClient CreateClient() => new(new DuplexStream(
            new AnonymousPipeClientStream(PipeDirection.In, WriteHandle),
            new AnonymousPipeClientStream(PipeDirection.Out, ReadHandle)),
            "Kmt.Core.Tests");

        /// <summary>读一条消息并断言类型（剧本写错时立刻暴露，而不是等到超时）。</summary>
        public void Expect(string type)
        {
            string? line = _reader.ReadLine();
            if (line is null)
            {
                _unexpected.Add($"期待 {type}，但客户端关闭了连接");
                throw new InvalidOperationException($"期待 {type}，但客户端关闭了连接");
            }

            IpcDecodeResult decoded = IpcCodec.Decode(line);
            if (!decoded.Ok || decoded.Message is null)
            {
                _unexpected.Add($"收到无法解码的消息：{line}");
                throw new InvalidOperationException("收到无法解码的消息：" + line);
            }

            if (decoded.Message.Type != type)
            {
                _unexpected.Add($"期待 {type}，收到 {decoded.Message.Type}");
                throw new InvalidOperationException($"期待 {type}，收到 {decoded.Message.Type}");
            }
        }

        public void Send(IpcMessage message)
        {
            _writer.Write(IpcCodec.Encode(message) + "\n");
            _writer.Flush();
        }

        public void Pause(int milliseconds) => Thread.Sleep(milliseconds);

        public void CloseImmediately()
        {
            try { _writer.Dispose(); } catch { }
            try { _toClient.Dispose(); } catch { }
        }

        public bool SawNothingUnexpected() => _unexpected.Count == 0;

        public static StateMessage StateWithOneMacro(long revision) => new(
            revision,
            "(fake)",
            true,
            JsonSerializer.SerializeToElement(new
            {
                version = 3,
                presets = new[]
                {
                    new
                    {
                        id = "preset-default",
                        name = "日常",
                        apps = new[]
                        {
                            new
                            {
                                id = "appset-sw",
                                name = "CAD",
                                isDefault = false,
                                match = new[] { "CADAPP" },
                                macros = new[]
                                {
                                    new
                                    {
                                        id = "m-sw",
                                        name = "SW 宏",
                                        enabled = true,
                                        trigger = new { mode = "all", hotkey = "ctrl+alt+f10" },
                                        action = new { id = "text" },
                                    },
                                },
                            },
                        },
                    },
                },
                settings = new { activePresetId = "preset-default", foregroundPollMs = 300 },
            }),
            new IpcCounters(1, 0, 10, 2, 20, 0, 0, 100, 0, 0, 1),
            Array.Empty<string>(),
            true,
            false,
            "2026-09-15T19:20:00+08:00",
            "preset-default",
            "日常",
            "appset-sw",
            "CAD",
            false,
            1,
            "CADAPP",
            null);

        public static EventMessage Event(long seq, string kind, string payload) => new(
            seq, seq * 10, DateTimeOffset.Parse("2026-09-15T19:20:00+08:00"), kind,
            JsonSerializer.Deserialize<JsonElement>(payload));

        public void Dispose()
        {
            CloseImmediately();
            try { _reader.Dispose(); } catch { }
            try { _fromClient.Dispose(); } catch { }
            if (!_finished) _thread.Join(TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>把两个单向匿名管道拼成一个双向流（客户端侧只需要"读 + 写"两件事）。</summary>
    private sealed class DuplexStream(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);

        public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);

        public override void Flush() => write.Flush();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { read.Dispose(); } catch { }
                try { write.Dispose(); } catch { }
            }

            base.Dispose(disposing);
        }
    }
}
