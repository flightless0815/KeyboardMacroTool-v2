using System.Text;
using System.Text.Json;
using Kmt.Contracts;

namespace Kmt.Core.Tests;

/// <summary>
/// IPC 契约的零依赖单测：编解码、版本协商、错误分类、寻址与限额。
///
/// 为什么这些用例放在 Kmt.Core.Tests：这是本仓库唯一的零依赖 runner（见 TestFramework.cs），
/// 而**契约必须在没有管道、没有 Windows 的环境里被验证** —— 一旦它只能靠"起引擎连一次"来验证，
/// 任何消息表改动都会变成不可回归的改动。
/// </summary>
internal static class IpcContractTests
{
    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("契约：每条消息都能编解码往返（两个方向、逐条对照 docs/M2-IPC.md 的消息表）", () =>
        {
            foreach (IpcMessage message in SampleMessages())
            {
                string line = IpcCodec.Encode(message);
                var decoded = IpcCodec.Decode(line);

                Assert.True(decoded.Ok, $"{message.Type} 应当能解码：{decoded.ErrorCode} {decoded.ErrorMessage}");
                Assert.Equal(message.Type, decoded.Message!.Type, $"{message.Type} 往返后类型必须不变");

                // 用"再编码一次"做等价判定：Payload 里的 JsonElement 来自不同文档，直接比较记录相等不可靠。
                Assert.Equal(line, IpcCodec.Encode(decoded.Message), $"{message.Type} 往返后必须逐字节等价");
            }
        });

        yield return new TestCase("契约：type 字段出现在 JSON 里且与常量一致", () =>
        {
            string line = IpcCodec.Encode(new GetStateMessage());
            Assert.Equal("{\"type\":\"GetState\"}", line, "GetState 的最小形式应只有 type 字段");

            using var document = JsonDocument.Parse(IpcCodec.Encode(new HelloMessage(IpcProtocol.Version, "Kmt.App/0.1.0")));
            Assert.Equal("Hello", document.RootElement.GetProperty("type").GetString()!, "type 字段必须写出");
            Assert.Equal(IpcProtocol.Version, document.RootElement.GetProperty("protocolVersion").GetInt32(), "protocolVersion 必须写出");
        });

        yield return new TestCase("契约：字段缺失回 EBadRequest（标志性字段用 JsonRequired 钉住）", () =>
        {
            // 没有这条用例，"字段全丢"也测不出来：反序列化会静默填默认值（net8.0 的
            // RespectRequiredConstructorParameters 默认不开），于是一条只有 type 的消息也能"成功"解码。
            foreach (string line in new[]
                     {
                         "{\"type\":\"Hello\"}",
                         "{\"type\":\"HelloAck\",\"protocolVersion\":1}",
                         "{\"type\":\"Pong\",\"nonce\":\"x\"}",
                         "{\"type\":\"Error\",\"message\":\"缺 code\"}",
                         "{\"type\":\"Event\",\"seq\":1}",
                         "{\"type\":\"ApplyChanges\",\"baseRevision\":1}",
                         "{\"type\":\"SelectPreset\"}",
                     })
            {
                var decoded = IpcCodec.Decode(line);
                Assert.False(decoded.Ok, $"缺必需字段不应解码成功：{line}");
                Assert.Equal(IpcErrorCodes.BadRequest, decoded.ErrorCode!, $"缺必需字段应回 EBadRequest：{line}");
            }
        });

        yield return new TestCase("契约：帧读取 —— 正常行、CRLF、末行无换行都能读出来", () =>
        {
            var reader = new IpcLineReader(new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":1}\n{\"b\":2}\r\n{\"c\":3}")));

            IpcLineResult first = reader.ReadLineAsync(default).AsTask().Result;
            IpcLineResult second = reader.ReadLineAsync(default).AsTask().Result;
            IpcLineResult third = reader.ReadLineAsync(default).AsTask().Result;
            IpcLineResult end = reader.ReadLineAsync(default).AsTask().Result;

            Assert.Equal(IpcLineKind.Line, first.Kind, "第一行应正常");
            Assert.Equal("{\"a\":1}", first.Text!, "第一行内容");
            Assert.Equal("{\"b\":2}", second.Text!, "CRLF 的 CR 应被去掉");
            Assert.Equal("{\"c\":3}", third.Text!, "末行没有换行也按一行处理");
            Assert.Equal(IpcLineKind.EndOfStream, end.Kind, "读完之后是对端关闭");
        });

        yield return new TestCase("契约：帧读取 —— 单行跨越多次读入也能拼回一行（分帧不依赖一次读完）", () =>
        {
            // 用小缓冲强制跨读：协议不能假设"一行一定在一次 Read 里到齐"。
            byte[] payload = Encoding.UTF8.GetBytes("{\"type\":\"Ping\",\"nonce\":\"split-across-reads\"}\n");
            var reader = new IpcLineReader(new MemoryStream(payload), bufferSize: 8);

            IpcLineResult result = reader.ReadLineAsync(default).AsTask().Result;
            Assert.Equal(IpcLineKind.Line, result.Kind, "跨多次读入的一行仍应完整读出");
            Assert.Equal("{\"type\":\"Ping\",\"nonce\":\"split-across-reads\"}", result.Text!, "内容必须逐字节一致");
        });

        yield return new TestCase("契约：帧读取 —— 超长行判为 TooLong 且**不把字节读进内存**，之后的行照常可读", () =>
        {
            const int limit = 256;
            string huge = new string('x', limit * 4);
            byte[] payload = Encoding.UTF8.GetBytes(huge + "\n" + "{\"type\":\"Ping\"}\n");
            var reader = new IpcLineReader(new MemoryStream(payload), maxLineBytes: limit, bufferSize: 32);

            IpcLineResult first = reader.ReadLineAsync(default).AsTask().Result;
            Assert.Equal(IpcLineKind.TooLong, first.Kind, "超过上限应判为 TooLong（而不是截断成一行）");
            Assert.True(first.Text is null, "TooLong 不应带出内容");

            IpcLineResult second = reader.ReadLineAsync(default).AsTask().Result;
            Assert.Equal("{\"type\":\"Ping\"}", second.Text!, "超长行之后必须能继续读下一行（丢弃到换行为止）");
        });

        yield return new TestCase("契约：帧读取 —— 非法 UTF-8 判为 BadEncoding，连接层面回坏帧但不断连", () =>
        {
            byte[] payload = { (byte)'{', 0xFF, 0xFE, (byte)'}', (byte)'\n' };
            var reader = new IpcLineReader(new MemoryStream(payload));

            IpcLineResult result = reader.ReadLineAsync(default).AsTask().Result;
            Assert.Equal(IpcLineKind.BadEncoding, result.Kind, "非法 UTF-8 必须被判为坏帧，不能当乱码照收");
        });

        yield return new TestCase("契约：消息表的类型常量集合与样例消息完全对应（避免文档加了消息、实现漏了分支）", () =>
        {
            var declared = new[]
            {
                IpcMessageTypes.Hello, IpcMessageTypes.HelloAck, IpcMessageTypes.Ping, IpcMessageTypes.Pong,
                IpcMessageTypes.GetState, IpcMessageTypes.State, IpcMessageTypes.ReloadFromDisk, IpcMessageTypes.ReloadResult,
                IpcMessageTypes.ApplyChanges, IpcMessageTypes.ChangeApplied,
                IpcMessageTypes.SelectPreset, IpcMessageTypes.SelectAppSet, IpcMessageTypes.SwitchResult,
                IpcMessageTypes.GetActions, IpcMessageTypes.Actions, IpcMessageTypes.TryRunAction, IpcMessageTypes.TryRunResult,
                IpcMessageTypes.SetMacrosActive, IpcMessageTypes.MacrosActiveResult,
                IpcMessageTypes.BeginHotkeyRecording, IpcMessageTypes.CancelHotkeyRecording, IpcMessageTypes.HotkeyRecording,
                IpcMessageTypes.Subscribe, IpcMessageTypes.Subscribed, IpcMessageTypes.Event, IpcMessageTypes.Shutdown,
                IpcMessageTypes.ShutdownAck, IpcMessageTypes.EngineStopping, IpcMessageTypes.Error,
            };

            var implemented = SampleMessages().Select(m => m.Type).Distinct().OrderBy(t => t, StringComparer.Ordinal).ToArray();
            Assert.SequenceEqual(declared.OrderBy(t => t, StringComparer.Ordinal), implemented,
                "类型常量集合必须与样例消息集合一一对应（新增消息要同时加常量、分支与用例）");
        });

        yield return new TestCase("契约：未知 type 回 EUnknownMessage（不断连的依据）", () =>
        {
            var decoded = IpcCodec.Decode("{\"type\":\"NoSuchMessage\"}");
            Assert.False(decoded.Ok, "未知类型不应解码成功");
            Assert.Equal(IpcErrorCodes.UnknownMessage, decoded.ErrorCode!, "未知类型应回 EUnknownMessage");
            Assert.False(IpcErrorCodes.IsFatal(decoded.ErrorCode!), "EUnknownMessage 不是致命错误（连接必须保留）");
        });

        yield return new TestCase("契约：坏帧（空行/非法 JSON/非对象/缺 type）一律回 EBadFrame", () =>
        {
            foreach (string line in new[] { "", "   ", "not json", "[1,2,3]", "\"just a string\"", "{\"noType\":1}" })
            {
                var decoded = IpcCodec.Decode(line);
                Assert.False(decoded.Ok, $"应判为坏帧：{line}");
                Assert.Equal(IpcErrorCodes.BadFrame, decoded.ErrorCode!, $"应回 EBadFrame：{line}");
            }
        });

        yield return new TestCase("契约：超长行回 EBadFrame（限额 1 MiB）", () =>
        {
            string huge = "{\"type\":\"Ping\",\"nonce\":\"" + new string('x', IpcProtocol.MaxLineBytes + 16) + "\"}";
            var decoded = IpcCodec.Decode(huge);

            Assert.False(decoded.Ok, "超过单行上限必须判为坏帧");
            Assert.Equal(IpcErrorCodes.BadFrame, decoded.ErrorCode!, "超长行应回 EBadFrame");
        });

        yield return new TestCase("契约：字段类型错回 EBadRequest（不是坏帧，客户端要能区分）", () =>
        {
            var decoded = IpcCodec.Decode("{\"type\":\"Hello\",\"protocolVersion\":\"one\"}");
            Assert.False(decoded.Ok, "字段类型错不应解码成功");
            Assert.Equal(IpcErrorCodes.BadRequest, decoded.ErrorCode!, "字段类型错应回 EBadRequest");
        });

        yield return new TestCase("契约：版本协商 —— 相同放行、不同降级为只读并给出原因", () =>
        {
            var same = IpcHandshake.Evaluate(IpcProtocol.Version);
            Assert.False(same.ReadOnly, "版本相同不应降级");
            Assert.True(same.Warning is null, "版本相同时没有告警");

            foreach (int other in new[] { 0, IpcProtocol.Version - 1, IpcProtocol.Version + 1, 999 })
            {
                var decision = IpcHandshake.Evaluate(other);
                Assert.True(decision.ReadOnly, $"版本 {other} 必须降级为只读");
                Assert.True(!string.IsNullOrWhiteSpace(decision.Warning), $"版本 {other} 必须给出原因");
            }
        });

        yield return new TestCase("契约：只读连接只允许 Ping / GetState / Hello", () =>
        {
            Assert.True(IpcHandshake.IsAllowedWhenReadOnly(IpcMessageTypes.Ping), "Ping 必须放行");
            Assert.True(IpcHandshake.IsAllowedWhenReadOnly(IpcMessageTypes.GetState), "GetState 必须放行");
            Assert.True(IpcHandshake.IsAllowedWhenReadOnly(IpcMessageTypes.Hello), "Hello 必须放行（重连握手用）");

            foreach (string blocked in new[]
                     {
                         IpcMessageTypes.ReloadFromDisk, IpcMessageTypes.Subscribe,
                         IpcMessageTypes.Shutdown, IpcMessageTypes.HelloAck,
                         // M2b 的写路径与运行期切换：老客户端不知道 v3 的两层结构，
                         // 放行等于让它用旧模型整档覆盖新配置。
                         IpcMessageTypes.ApplyChanges, IpcMessageTypes.SelectPreset, IpcMessageTypes.SelectAppSet,
                         // M3a 的动作目录与试运行：目录本身是只读的，但按协议"只读连接只放行 Ping/GetState"，
                         // 升级期的旧客户端不该拿到新目录（它渲染不出新 schema），所以这里也不放行。
                         IpcMessageTypes.GetActions, IpcMessageTypes.TryRunAction,
                         // M3b 的全局宏开关：它是写操作（改运行期状态），老客户端不知道这个开关，
                         // 更不该在"协议不匹配"的连接上改引擎状态。
                         IpcMessageTypes.SetMacrosActive,
                     })
            {
                Assert.False(IpcHandshake.IsAllowedWhenReadOnly(blocked), $"只读连接不应放行 {blocked}");
            }
        });

        yield return new TestCase("契约：M2b 写路径错误码都不是致命错误（磁盘没被改动时必须保住连接）", () =>
        {
            foreach (string code in new[]
                     {
                         IpcErrorCodes.InvalidConfig, IpcErrorCodes.StaleRevision,
                         IpcErrorCodes.NotFound, IpcErrorCodes.ReadOnly,
                     })
            {
                Assert.False(IpcErrorCodes.IsFatal(code), $"{code} 必须保持连接（断连会被误读成引擎挂了）");
            }
        });

        yield return new TestCase("契约：管道名与实例一一对应（挂机/验收/测试可并行）", () =>
        {
            Assert.Equal("kmt-engine", IpcProtocol.PipeNameFor("default"), "默认实例用不带后缀的名字");
            Assert.Equal("kmt-engine", IpcProtocol.PipeNameFor(null), "空 profile 视为默认实例");
            Assert.Equal("kmt-engine", IpcProtocol.PipeNameFor("  "), "空白 profile 视为默认实例");
            Assert.Equal("kmt-engine", IpcProtocol.PipeNameFor("DEFAULT"), "profile 比较不区分大小写");

            Assert.Equal("kmt-engine-soak", IpcProtocol.PipeNameFor("soak"), "挂机实例要有独立管道");
            Assert.Equal("kmt-engine-ipc-test", IpcProtocol.PipeNameFor("ipc-test"), "IPC 测试实例要有独立管道");
            Assert.Equal(@"\\.\pipe\kmt-engine-soak", IpcProtocol.PipePathFor("soak"), "完整路径按 Windows 管道路径拼接");
        });

        yield return new TestCase("契约：只有连接超限与内部异常是致命错误（其余错误必须保持连接）", () =>
        {
            Assert.True(IpcErrorCodes.IsFatal(IpcErrorCodes.TooManyConnections), "连接超限后服务端会关闭连接");
            Assert.True(IpcErrorCodes.IsFatal(IpcErrorCodes.Internal), "内部异常后服务端会关闭连接");

            foreach (string code in new[]
                     {
                         IpcErrorCodes.BadFrame, IpcErrorCodes.UnknownMessage, IpcErrorCodes.BadRequest,
                         IpcErrorCodes.NotHandshaken, IpcErrorCodes.ProtocolVersionMismatch, IpcErrorCodes.Unavailable,
                     })
            {
                Assert.False(IpcErrorCodes.IsFatal(code), $"{code} 必须保持连接（断连会被误读成引擎挂了）");
            }
        });
    }

    /// <summary>消息表样例：与 docs/M2-IPC.md 第五节逐条对应。新增消息时必须同步加到这里。</summary>
    private static IEnumerable<IpcMessage> SampleMessages()
    {
        yield return new HelloMessage(IpcProtocol.Version, "Kmt.Stability.Harness/0.1.0");
        yield return new HelloAckMessage(IpcProtocol.Version, "0.1.0", "soak", 3, false, false);
        yield return new PingMessage("nonce-1");
        yield return new PongMessage("nonce-1", 1_561_000);
        yield return new GetStateMessage();
        yield return SampleState();
        yield return new ReloadFromDiskMessage();
        yield return new ReloadResultMessage(4, true, 138, 138, Array.Empty<string>());
        yield return new ApplyChangesMessage(4, SampleDocument(), "界面保存");
        yield return new ChangeAppliedMessage(5, true,
            new[]
            {
                new IpcConfigChange("macro", "added", "日常 / CAD / 宏「SW 宏」", "all ctrl+alt+f10 → text"),
                new IpcConfigChange("settings", "changed", "全局设置 / 前台探测间隔", "300 毫秒"),
            },
            new[] { "默认应用套上的 match 已清空（默认套不参与匹配）" });
        yield return new SelectPresetMessage("preset-game");
        yield return new SelectAppSetMessage("appset-sw");
        yield return new SelectAppSetMessage(null);
        yield return new SwitchResultMessage(true, "preset-game", "游戏", "appset-sw", "CAD", true);
        yield return SampleActions();
        yield return new GetActionsMessage();
        yield return SampleTryRun();
        yield return new TryRunActionMessage("text", new Kmt.Contracts.Actions.ActionParameters(), "macro-1");
        yield return new TryRunResultMessage(false, "该动作不允许试运行", 0, false, IpcErrorCodes.TryRunNotAllowed);
        yield return new SetMacrosActiveMessage(false, "界面：勾选框");
        yield return new SetMacrosActiveMessage(true);
        yield return new MacrosActiveResultMessage(true, false);
        yield return new BeginHotkeyRecordingMessage();
        yield return new BeginHotkeyRecordingMessage { TotalTimeoutMs = 60_000, IdleTimeoutMs = 15_000 };
        yield return new CancelHotkeyRecordingMessage();
        yield return new HotkeyRecordingMessage(true, true, 60_000, null, null);
        yield return new HotkeyRecordingMessage(false, false, 0, IpcErrorCodes.Unavailable,
            "引擎没有键盘钩子（以 --no-hook 启动）：无法录制热键");
        yield return new SubscribeMessage();
        yield return new SubscribedMessage(42);
        yield return new EventMessage(42, 1_561_234, DateTimeOffset.Parse("2026-09-15T17:20:00+08:00"), IpcEventKinds.Trigger,
            JsonSerializer.Deserialize<JsonElement>("{\"macroId\":\"soak-key-a\",\"macroName\":\"soak: key a\",\"key\":65}"));
        yield return new ShutdownMessage("界面请求重启引擎");
        yield return new ShutdownAckMessage(true);
        yield return new EngineStoppingMessage("托盘退出", 5_320_000);
        yield return new ErrorMessage(IpcErrorCodes.BadFrame, "非法 JSON", "第 1 行", false);
    }

    /// <summary>动作目录应答（M3a）：界面渲染动作表单的唯一输入。</summary>
    private static ActionsMessage SampleActions() => new(
        Kmt.Contracts.Actions.ActionContract.Version,
        @"C:\app\plugins",
        new[]
        {
            new Kmt.Contracts.Actions.ActionDescriptor("text", "输入文本", "把一段文本打进去", true, new[]
            {
                new Kmt.Contracts.Actions.ActionFieldDescriptor("text", "文本内容",
                    Kmt.Contracts.Actions.ActionFieldType.MultilineText, Required: true, Group: "内容"),
            }),
        },
        new[]
        {
            new Kmt.Contracts.Actions.PluginDescriptor("builtin", @"C:\app\plugins\Kmt.Plugins.BuiltIn.dll",
                "SHA256-DEMO", Kmt.Contracts.Actions.ActionContract.Version, null, new[] { "text" }),
        });

    private static TryRunActionMessage SampleTryRun()
    {
        var parameters = new Kmt.Contracts.Actions.ActionParameters();
        parameters.Set("text", "hello");
        return new TryRunActionMessage("text", parameters, "m-sw");
    }

    private static StateMessage SampleState()
    {
        var counters = new IpcCounters(1, 0, 4363, 211, 8143, 3803, 1, 7001.5, 1, 0, 1);
        return new StateMessage(
            3,
            @"C:\ProgramData\KeyboardMacroTool\engine.json",
            true,
            SampleDocument(),
            counters,
            new[] { "示例错误" },
            true,
            false,
            "2026-09-15T17:20:00+08:00",
            "preset-default",
            "日常",
            "appset-sw",
            "CAD",
            false,
            3,
            "CADAPP",
            null);
    }

    /// <summary>一份最小可用的 v3 文档（两层结构：顶层宏配置 → 应用套 → 宏）。</summary>
    private static JsonElement SampleDocument() => JsonSerializer.Deserialize<JsonElement>(
        """
        {
          "version": 3,
          "generator": "Kmt.App/0.1.0",
          "presets": [
            {
              "id": "preset-default",
              "name": "日常",
              "apps": [
                { "id": "appset-default", "name": "默认", "isDefault": true, "match": [], "macros": [] },
                { "id": "appset-sw", "name": "CAD", "isDefault": false, "match": ["CADAPP"], "macros": [] }
              ]
            }
          ],
          "settings": { "activePresetId": "preset-default", "foregroundPollMs": 300 }
        }
        """);
}
