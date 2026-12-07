# M2 第一片：命名管道 IPC 协议（先写文档再实现）

> 状态：**设计已冻结（2026-09-15）**，实现待做。实现完成后在本文末尾「实测结果」一节回填证据。
> 上位约定：`docs/ARCHITECTURE.md` 第六节（IPC 契约）。本文把第六节细化到可实现、可测试的粒度。
> 本片边界：只做「契约 + 管道服务端 + 无 GUI 测试客户端 + 本文档」；GUI、`ApplyChanges`/revision 写入路径、
> 自启注册、进程守护、崩溃兜底、动作执行都不在本片（见 `docs/ARCHITECTURE.md` 第十节里程碑）。

## 一、为什么需要这份文档

IPC 是两个进程之间的长期契约：**界面侧与引擎侧一旦分头实现，改一处就要同时改两处**，而且改错的代价
（配置被覆盖、状态显示错乱、引擎被误关）远高于普通代码。这个项目的历史教训正是"文档事后补写必然漂移"
（见 `docs/RETROSPECTIVE.md` 第一节）。所以本片**先冻结消息表与错误模型，再写实现**，
并要求"文档里的每条消息都能指到实现与测试"。

## 二、传输与寻址

| 项 | 约定 |
|---|---|
| 传输 | Windows 命名管道（`NamedPipeServerStream`），消息模式（`PipeTransmissionMode.Message` 不用，按字节流自己分帧） |
| 管道名 | 默认 profile：`kmt-engine`；其它 profile：`kmt-engine-<profile>`。完整路径为 `\\.\pipe\<名>` |
| 与单实例的关系 | 与既有互斥名 `Local\Kmt.Engine.<profile>` **一一对应**：一个 profile 一个引擎实例、一个管道名 |
| 为什么带 profile | 挂机（`soak`）、验收（`acceptance`）、IPC 测试（`ipc-test`）要能并行运行，互不抢同一个管道 |
| ACL | 只允许**当前用户**与 `SYSTEM`。实现方式：`CreateNamedPipeW` + `SECURITY_ATTRIBUTES`，**ACL 在创建时就带上**（不是"先建后改"——先建后改存在"管道已存在但 DACL 还是默认值"的窗口；实测本机受限环境也会拒绝 `SetSecurityInfo`，而创建时带 DACL 正常）。回读用 `GetSecurityInfo` + **`SE_KERNEL_OBJECT`(6)**（对管道句柄传 `SE_FILE_OBJECT`(1) 会得到 `ERROR_INVALID_PARAMETER(87)`），验收脚本据此断言"没有别人"。**不用 `PipeSecurity`**：`System.IO.Pipes.AccessControl` 在 .NET Core 之后不随默认引用集提供，而本仓库的构建环境连不上 NuGet |
| 并发连接 | 最多 8 个；超出时新连接收到 `Error[ETooManyConnections]` 后由服务端关闭 |
| 握手超时 | 连接建立后 5 秒内未收到 `Hello` 即断开（防止半开连接堆积） |
| 慢客户端 | 每连接有独立写队列（上限 4096 条）；写不动说明客户端不读，**断开该连接**并记日志，绝不阻塞引擎 |

## 三、帧格式

- 一行一条 JSON，UTF-8 编码，以 `\n`（LF）结尾；JSON 内的换行由序列化器转义，因此**行内不会出现裸换行**。
- 单行长度上限 **1 MiB**。超过上限 → 丢弃该行、回 `Error[EBadFrame]`，**连接保持可用**。
- 非法 UTF-8 / 非法 JSON / 缺 `type` 字段 → 回 `Error[EBadFrame]`，连接保持可用。
- `type` 已识别但字段缺失/类型错 → 回 `Error[EBadRequest]`，连接保持可用。
- `type` 未识别 → 回 `Error[EUnknownMessage]`，连接保持可用（**不断连**：断连会让客户端把一个协议笔误
  误判成"引擎挂了"，而引擎必须活着——这是 M1 的核心价值）。

## 四、协议版本与握手

- 常量 `protocolVersion = 4`（定义在 `Kmt.Contracts`，引擎与客户端共用）。
  - 版本 1 = M2a；版本 2 = M2a + M2b 的写路径（`ApplyChanges` / `ChangeApplied`）、运行期切换
    （`SelectPreset` / `SelectAppSet` / `SwitchResult`）与四个事件（见 5.6、5.8）；
  - **版本 3 = 上面全部 + M3a 的动作目录**（`GetActions` / `Actions`）、**试运行**（`TryRunAction` /
    `TryRunResult`）与三个新事件（`actions_changed` / `action_failed` / `plugin_failed`，见 5.6、5.10），
    以及 `State` 里的插件统计字段（见 5.4）；
  - **版本 4 = 上面全部 + M3b 的全局「启用宏」开关**（`SetMacrosActive` / `MacrosActiveResult`、
    事件 `macros_active`，见 5.13），`State` 增加 `macrosActive`。这一条**必须升版本**：
    老界面不认识这个字段，放行只会让它显示一个不存在的状态；
  - 旧版本客户端仍能连上，但会被降级为只读；**动作目录也不对只读连接开放**（旧客户端渲染不出新 schema，
    给它目录只会让它显示出错误的界面）；`SetMacrosActive` 是写操作，只读连接同样被拒。
- 连接建立后，**客户端必须首先发 `Hello`**；在收到 `Hello` 之前发任何其它消息 → `Error[ENotHandshaken]`。
- 版本相等 → `HelloAck{readOnly:false}`，进入正常模式。
- 版本不等 → `HelloAck{readOnly:true, protocolVersion:<引擎支持的最高版本>}`，并附 `warning`。
  此后除 `Ping` / `GetState` 外一律回 `Error[EProtocolVersionMismatch]` —— 这就是契约里的
  **"协议版本不匹配 → GUI 只读并提示"**，在协议层落到具体行为。
- 引擎侧记录：握手成功/失败、只读降级都写日志（`IPC_HANDSHAKE` / `IPC_READONLY`）。

## 五、消息表

字段命名一律 camelCase（与 `engine.json` / `status.*.json` 一致）。下表 `C→S` = 客户端到引擎，`S→C` = 引擎到客户端。

### 5.1 `Hello`（C→S）

| 字段 | 类型 | 必填 | 说明 |
|---|---|---|---|
| `type` | string | 是 | `"Hello"` |
| `protocolVersion` | int | 是 | 客户端实现的协议版本 |
| `client` | string | 否 | 客户端标识，如 `Kmt.App/0.1.0`（日志用） |

```json
{"type":"Hello","protocolVersion":1,"client":"Kmt.App/0.1.0"}
```

### 5.2 `HelloAck`（S→C）

| 字段 | 类型 | 说明 |
|---|---|---|
| `type` | string | `"HelloAck"` |
| `protocolVersion` | int | 引擎支持的最高版本 |
| `engineVersion` | string | 引擎程序集版本 |
| `profile` | string | 引擎实例名（管道名与之一一对应） |
| `revision` | long | 当前配置修订号（见第九节） |
| `readOnly` | bool | 版本不匹配时为 `true` |
| `warning` | string? | `readOnly` 时的原因说明 |
| `noHook` | bool | 该实例是否以 `--no-hook` 启动（IPC 测试实例） |

```json
{"type":"HelloAck","protocolVersion":1,"engineVersion":"0.1.0","profile":"soak","revision":3,"readOnly":false,"noHook":false}
```

### 5.3 `Ping` / `Pong`

`Ping`（C→S）：`{"type":"Ping","nonce":"abc"}`（`nonce` 可选，原样回传）
`Pong`（S→C）：`{"type":"Pong","nonce":"abc","uptimeMs":1561000}`

用途：界面判活、脚本探活；`uptimeMs` 取引擎单调时钟。

### 5.4 `GetState`（C→S） / `State`（S→C）

`GetState`：`{"type":"GetState"}`

`State`（字段与 `status.*.json` 同源，避免两套口径）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `revision` | long | 配置修订号 |
| `configSource` | string | 当前配置来源路径 |
| `configHealthy` | bool | 配置解析是否健康（不健康=只读模式，不覆写文件） |
| `macros` | object | **完整配置文档**：M2b 之前是 v2 扁平结构，M2b 起是 v3 两层结构（`presets[].apps[].macros[]` + `settings`），界面拿这一份就能渲染预设树、应用套与编辑器 |
| `counters` | object | 计数快照：`hookInstalls/hookReinstalls/keyEvents/triggersFired/rawInputEvents/rawEventsWithoutVKey/slowCallbacks/maxCallbackMicros/stateResets/livenessRacesIgnored/configReloads` |
| `lastErrors` | string[] | 最近的错误（环形，最多 10 条） |
| `hookInstalled` | bool | 钩子是否在装（`--no-hook` 恒为 `false`） |
| `noHook` | bool | 是否 `--no-hook` 实例 |
| `statusWrittenAt` | string | 最近一次状态文件写入时间（ISO 8601） |
| `activePresetId` / `activePresetName` | string? | 当前生效的顶层宏配置（M2b） |
| `activeAppSetId` / `activeAppSetName` | string? | 当前生效的应用套（M2b；自动跟随前台或手动锁定） |
| `appSetLocked` | bool | 应用套是否处于"手动锁定"状态（锁定期间不跟随前台） |
| `appSetCount` | int | 当前顶层下的应用套数量（界面画树用） |
| `foregroundProcess` | string? | 最近一次探测到的前台进程名（已去目录与 `.exe`） |
| `configError` | string? | 配置不可用时的原因（与 `configHealthy` 配套） |

> 为什么 `GetState` 直接给完整宏文档：本机管道，138 条宏的 JSON 约 130 KB，代价可忽略；
> 而"配置只有一份真源、由引擎持有"是已冻结决策（`config-ownership`）。分页/增量留到宏数量真的大到影响体验时再说。

### 5.5 `ReloadFromDisk`（C→S） / `ReloadResult`（S→C）

`ReloadFromDisk`：`{"type":"ReloadFromDisk"}` —— 语义：引擎按 `configSource` 重新读取并重建预编译宏集合，
等价于现有 `CONFIG_RELOADED` 路径，成功则 `revision + 1`。

`ReloadResult`：

| 字段 | 类型 | 说明 |
|---|---|---|
| `revision` | long | 重载后的修订号 |
| `healthy` | bool | 解析是否成功 |
| `macroCount` | int | 文档里的宏总数 |
| `compiledMacroCount` | int | 成功编译可用的宏数 |
| `warnings` | string[] | 编译告警（坏热键等） |
| `error` | string? | 失败原因（`healthy=false` 时） |

### 5.6 `Subscribe`（C→S） / `Subscribed`（S→C） / `Event`（S→C）

`Subscribe`：`{"type":"Subscribe"}`
`Subscribed`：`{"type":"Subscribed","nextSeq":42}` —— `nextSeq` 是**下一个**事件的序号，客户端可据此判断是否漏收。

`Event`：

| 字段 | 类型 | 说明 |
|---|---|---|
| `seq` | long | 单调递增，每次引擎启动从 1 开始（进程生命周期内唯一） |
| `monotonicMs` | long | 引擎单调时钟（毫秒），用于算间隔，不受改系统时间影响 |
| `at` | string | 本地时间（ISO 8601），给人读 |
| `kind` | string | 见下表 |
| `payload` | object | 与 `kind` 对应 |

| `kind` | payload 关键字段 | 何时产生 |
|---|---|---|
| `trigger` | `macroId`、`macroName`、`key`（虚拟键码） | 宏被触发（来自现有触发环形缓冲，**不在钩子线程上格式化**） |
| `hook_reinstalled` | `reason`、`installs`、`reinstalls` | 看门狗判定钩子被摘除并重装 |
| `config_reloaded` | `revision`、`macroCount`、`compiledMacroCount`、`warnings` | 配置重载成功 |
| `slow_callback` | `micros`、`thresholdMicros` | 回调耗时超过阈值 |
| `engine_stopping` | `reason`、`uptimeMs` | 引擎即将退出（见 5.7） |
| `foreground_changed` | `process`、`appSetId`、`appSetName`、`locked` | 前台进程变了（状态条刷新"当前软件 → 应用套"） |
| `appset_switched` | `fromAppSetId`、`toAppSetId`、`toAppSetName`、`reason`（`foreground` / `manual` / `auto`） | 生效的应用套换了（跟随前台、手动锁定、恢复自动） |
| `preset_changed` | `presetId`、`presetName` | 顶层宏配置被切换（界面下拉框 / 托盘菜单 / 其它客户端） |
| `config_applied` | `revision`、`source`、`changeCount`、`changes`（`scope`/`kind`/`path`/`detail`） | 整档替换成功（与引擎日志的 `CONFIG_APPLIED` 同源） |
| `actions_changed` | `actionCount`、`pluginCount`、`pluginFailureCount` | 动作目录变了（插件加载完成 / 配置重载后重新编译）——界面据此重新拉目录 |
| `action_failed` | `macroId`、`actionId`、`pluginId`、`reason`（`validate` / `exception` / `timeout` / `circuit_open`） | 动作执行失败（校验不过 / 抛异常 / 超时 / 插件已熔断） |
| `plugin_failed` | `moduleId`、`assemblyPath`、`error` | 插件加载失败（版本不匹配 / 不是 .NET 程序集 / 构造抛异常） |

**不补发**：断线期间产生的事件不保留、不重发；客户端重连后先 `GetState` 对齐全量状态，
再 `Subscribe` 从 `nextSeq` 继续。这样服务端不需要为每个客户端维护事件缓冲，也不会因为慢客户端拖垮引擎。

> **事件与应答在同一条流上，先后不定 —— 客户端必须按类型分发。**
> 引擎在很多请求的处理过程中就会广播事件（例如 `ApplyChanges` 先发 `config_applied` 再回 `ChangeApplied`，
> `SelectPreset` 先发 `preset_changed` 再回 `SwitchResult`），而两者走的是不同的写路径（事件泵 / 应答直写），
> 所以到达顺序**不保证**。客户端如果写"期待 A，收到 B 就丢弃 B"，就会把紧随其后的应答一起吃错位 ——
> 实测症状是"写入成功了，但界面报 `ApplyChanges 应收到 ChangeApplied` 失败、而真正的应答在下一次读里冒出来"。
> 正确做法：非目标类型（尤其是 `Event`）先收下/缓存，继续读到目标类型或超时。

### 5.7 `Shutdown`（C→S） / `ShutdownAck`（S→C） / `EngineStopping`（S→C）

`Shutdown`：`{"type":"Shutdown","reason":"界面请求重启引擎"}`

语义：请求引擎**正常停止**（走与托盘退出相同的收尾：卸载钩子、写会话记录、清会话标记）。
`ShutdownAck{accepted:true}` 先回，随后引擎向**所有订阅连接**广播 `EngineStopping`，再关闭管道并退出。

`ShutdownAck`：`{"type":"ShutdownAck","accepted":true}`
`EngineStopping`（事件流里的 `kind`，也作为独立消息发一次，保证未订阅的客户端也能收到）：

```json
{"type":"EngineStopping","reason":"界面请求重启引擎","uptimeMs":5320000}
```

### 5.8 `ApplyChanges`（C→S） / `ChangeApplied`（S→C）（M2b 新增）

引擎是配置的唯一真源（ADR 0004），界面**不直接写文件**：它把编辑好的完整 v3 文档提交给引擎。

```json
{"type":"ApplyChanges","baseRevision":4,"document":{"version":3,"presets":[...],"settings":{...}},"note":"界面保存"}
```

| 字段 | 类型 | 说明 |
|---|---|---|
| `baseRevision` | long | 必需。客户端**手里那份文档**对应的修订号；与引擎当前 `revision` 不一致 → `EStaleRevision` |
| `document` | object | 必需。完整 v3 文档（整档替换，不是增量补丁） |
| `note` | string? | 可选。写进审计日志，说明这次改动来自谁（例如"界面保存"） |

处置顺序（任一步失败都不碰磁盘）：

1. `version` 必须是当前版本（`PresetDocument.CurrentVersion`），过新/缺失/非法 → `EInvalidConfig`；
2. `baseRevision` 必须等于当前 `revision` → 否则 `EStaleRevision`；
3. 归一化（`PresetNormalizer`）：补默认套、清默认套的 `match`、进程名去目录与 `.exe`、设置项夹取范围，
   归一化产生的修正会出现在 `warnings` 里；
4. 与旧文档算差异（`ConfigDiff`）→ 原子落盘 + 备份 → 重建触发集 → `revision + 1`；
5. 引擎日志写 `CONFIG_APPLIED`（含改动清单），并向所有订阅者广播 `config_applied`。

```json
{"type":"ChangeApplied","revision":5,"applied":true,
 "changes":[{"scope":"macro","kind":"added","path":"日常 / CAD / 宏「SW 宏」","detail":"all ctrl+alt+f10 → text"}],
 "warnings":[],"truncated":false}
```

`applied=false` 时 `revision` 不变、磁盘原封不动，`error` 为错误码
（`EInvalidConfig` / `EStaleRevision` / `EReadOnly`），`warnings` 说明原因。
改动清单超过 200 条时只回前 200 条并置 `truncated=true`（引擎日志里记的是总数）。

### 5.9 `SelectPreset` / `SelectAppSet`（C→S） / `SwitchResult`（S→C）（M2b 新增）

切换顶层宏配置与应用套都走引擎，界面与托盘菜单因此**共用同一条路径**（也就不会出现
"托盘切了、界面没切"的分叉）。

```json
{"type":"SelectPreset","presetId":"preset-game"}
{"type":"SelectAppSet","appSetId":"appset-sw"}     // appSetId = null 表示"恢复自动"（解除手动锁定）
```

- `SelectPreset`：写 `settings.activePresetId` 并落盘（`revision + 1`，审计日志同 5.8）；
  同时**解除应用套手动锁定**（M2b 边界：手动锁定只在当前顶层内有效）。
- `SelectAppSet`：只改运行期状态，**不落盘**（这是"临时看另一个套"的操作）；
  `null` = 恢复自动跟随前台。
- 两者都回 `SwitchResult`（成功失败都回当前运行期状态，界面不必再补一次 `GetState`）：

```json
{"type":"SwitchResult","applied":true,"activePresetId":"preset-game","activePresetName":"游戏",
 "activeAppSetId":"appset-sw","activeAppSetName":"CAD","appSetLocked":true}
```

### 5.10 `GetActions`（C→S） / `Actions`（S→C）（M3a 新增）

**界面渲染动作界面的唯一输入。** 界面不加载插件程序集：插件只在引擎进程里加载一次，
界面通过这条消息拿到"有哪些动作、每个动作有哪些参数字段"。

```json
{"type":"GetActions"}
```

```json
{"type":"Actions","actionContractVersion":1,"pluginsDirectory":"C:\\app\\plugins",
 "actions":[{"id":"text","displayName":"输入文本","description":"把一段文本打进去","allowTryRun":true,
   "fields":[{"key":"text","label":"文本内容","type":2,"required":true,"group":"内容",
              "defaultValue":"","hint":"支持中文","min":null,"max":null,"maxLength":null,"pattern":null,"choices":null}]}],
 "plugins":[{"moduleId":"builtin","assemblyPath":"C:\\app\\plugins\\Kmt.Plugins.BuiltIn.dll",
             "sha256":"…","contractVersion":1,"error":null,"actionIds":["text"]}]}
```

- `fields[].type` 是 `ActionFieldType` 的序号：`0 Text`、`1 MultilineText`、`2 Integer`、`3 Boolean`、
  `4 Enum`、`5 Hotkey`、`6 Color`、`7 FilePath`（界面按它决定画什么控件；**不认识具体动作**）。
- `plugins[]` 里 `error` 非空表示该插件没加载起来（版本不匹配、不是 .NET 程序集、构造抛异常）——
  界面据此区分"插件目录是空的"与"插件都在但全挂了"，并给出原因。
- 目录为空（`actions` 为空数组）时，界面**弹一次提示**并让动作参数只读，其余功能照常。

### 5.11 `TryRunAction`（C→S） / `TryRunResult`（S→C）（M3a 新增）

```json
{"type":"TryRunAction","actionId":"text","macroId":"m-a1",
 "parameters":{"text":"hello","count":2,"launches":["C:\\a.exe"]}}
```

```json
{"type":"TryRunResult","ok":true,"message":"已执行","elapsedMs":42,"timedOut":false,"error":null}
```

- **不写配置、不改宏状态**：纯粹的"这么填能不能跑通"。
- 参数是**类型化 JSON**（数字是数字、列表是数组），不是转义字符串。
- `allowTryRun=false` 的动作回 `Error[ETryRunNotAllowed]`；`actionId` 不在目录里回 `Error[EUnknownAction]`；
  超时（默认 2 秒）时 `ok=false, timedOut=true` —— 三者在界面上是三种不同的提示。

### 5.12 `BeginHotkeyRecording` / `CancelHotkeyRecording`（C→S） / `HotkeyRecording`（S→C） / 事件 `hotkey_recorded`（M3a 输入片新增）

**录制热键必须由引擎做。** 界面是普通窗口：Win 组合不进窗口（录制时按 Win+S 直接弹出搜索、
Win+L 直接锁屏）、Copilot 键看不到（被 shell 当成 win+shift+F23 拦掉，表现就是"识别不到 copilot 键"），
也没办法屏蔽它们。引擎手上已经有唯一的那个键盘钩子 —— 录制期间它把按键**全部吞掉**，
只把"录到了什么"回给界面。

```json
{"type":"BeginHotkeyRecording","totalTimeoutMs":60000,"idleTimeoutMs":15000}
```

```json
{"type":"HotkeyRecording","active":true,"ok":true,"totalTimeoutMs":60000,"message":null}
```

```json
{"type":"CancelHotkeyRecording"}
{"type":"HotkeyRecording","active":false,"ok":true,"totalTimeoutMs":0,"message":null}
```

录制结束时引擎推事件（载荷）：

```json
{"reason":"completed","text":"shift+win+copilot+m+c","keys":["shift","win","copilot","m","c"],
 "message":"录到热键「shift+win+copilot+m+c」"}
```

- `reason` 取值见 `HotkeyRecordingReasons`：`completed` / `cancelled`（用户按了 Esc）/
  `timeout`（空等 15 秒或整段超过 60 秒）/ `modifiersOnly`（只按了修饰键，不是可用的热键）。
  只有 `completed` 时 `text` 非空。
- `text` 与 `keys` 是**同一份规范化结果**的两面（修饰键在前、普通键按按下顺序、**保留重复**）：
  录制录到什么就是什么，不按触发方式去重 —— 顺序触发要重复（`copilot+p+n+p`），
  全按触发在解析时自己把重复折叠成一组键。
- **结束条件由使用者定义**：按下第一个键开始录，**全部松开**才结束；Esc 取消且 Esc 不会进入热键。
- **只有引擎在录**：`--no-hook` 启动时回 `HotkeyRecording{ok:false, error:EUnavailable}`；
  未开 `--allow-swallow` 时仍允许录制，但 `message` 会写明"按键仍会传给系统"，不假装屏蔽了。
- **安全网**：空等 15 秒 / 整段 60 秒上限（由引擎的周期线程检查）、引擎停止时一并结束。
  没有这些，界面一旦崩掉或断开，键盘就会被一段永不结束的录制一直吃掉。

### 5.13 `SetMacrosActive`（C→S） / `MacrosActiveResult`（S→C） / 事件 `macros_active`（M3b 新增）

全局「启用宏」开关。**它不属于配置**：只影响本次引擎会话，重启引擎后恢复为「启用」；
三条入口（顶栏勾选框 / 托盘菜单 / `toggle_all` 热键）改的都是同一个运行期状态。

```json
{"type":"SetMacrosActive","active":false,"reason":"界面：顶栏勾选框"}
{"type":"MacrosActiveResult","applied":true,"macrosActive":false,"error":null}
```

- `active=false` 时**普通宏完全不判定** —— 连 leader 抢占与吞键都停（关了宏还在吞键比不关更糟）；
  唯一例外是引擎原生动作 `toggle_all` 的那条宏（否则开关只能关不能开）。
- `applied` 恒为 `true`（设置没有失败路径），`macrosActive` 回的是**设置之后**的真实状态；
  界面据此对齐勾选框，不必再补一次 `GetState`。
- 状态变化时引擎广播事件 `macros_active`，载荷 `{"active":false}`。
- `State` 里带 `macrosActive`（见 5.4），所以定时刷新也能发现"别人用热键改了"。
- 只读连接（协议版本不匹配）不允许这条消息：它是写操作，老客户端更不知道这个开关存在。
- 事件发给所有订阅者；界面只处理"自己发起的那一段"（用本地录制状态判断，收到别人的就忽略）。
- 这是**纯新增消息**，协议版本仍然是 3：老客户端不发这些消息，行为一字不变。

## 六、错误模型

`Error`（S→C）：`{"type":"Error","code":"EBadFrame","message":"...","detail":"...","fatal":false}`

| 码 | 触发条件 | 客户端应有的反应 |
|---|---|---|
| `ENotHandshaken` | 未发 `Hello` 就发其它消息 | 先发 `Hello`（这是客户端 bug） |
| `EProtocolVersionMismatch` | 版本不匹配后发了只读模式下不允许的消息 | 切只读界面并提示升级 |
| `EBadFrame` | 超长行 / 非法 UTF-8 / 非法 JSON / 缺 `type` | 修客户端序列化；连接仍可用 |
| `EUnknownMessage` | `type` 未识别 | 检查协议版本，不要重连 |
| `EBadRequest` | 字段缺失或类型错 | 修请求；连接仍可用 |
| `ETooManyConnections` | 连接数超过 8 | 稍后重试（带退避）；说明有客户端泄漏 |
| `EUnavailable` | 引擎正在退出 / 只读模式下不允许的操作 | 停止重试，等引擎回来 |
| `EInternal` | 引擎内部异常 | 记日志并上报；连接可能被关闭 |
| `EInvalidConfig` | 提交的文档版本不是当前版本 / 无法解析 / 归一化失败 | 不要重试同一份内容；重新 `GetState` 再改（**磁盘未被改动**） |
| `EStaleRevision` | `ApplyChanges.baseRevision` 与引擎当前 `revision` 不一致 | 重新 `GetState` 拉最新文档，把用户的改动重新应用一遍 |
| `ENotFound` | `SelectPreset` / `SelectAppSet` 引用了不存在的 id | 刷新列表；界面不该给出不存在的选项 |
| `EReadOnly` | 只读连接（协议版本不匹配）发了写消息 | 与 `EProtocolVersionMismatch` 同样处理：切只读界面 |
| `EUnknownAction` | `TryRunAction.actionId` 不在当前动作目录里（插件未装 / 未加载） | 刷新动作目录；界面应把该动作显示为"缺少插件"而不是可试运行 |
| `ETryRunNotAllowed` | 该动作声明 `AllowTryRun=false`（例如会真的启动程序） | 把按钮变灰并给出插件声明的原因，不要重试 |

`fatal=true` 表示服务端将随后关闭该连接（目前只有 `ETooManyConnections` 与内部异常）。

## 七、线程与并发（不许碰输入线程）

这是 M1 立下的硬约束的延伸：**钩子线程只做常数级工作、绝不碰 IO**（`docs/RETROSPECTIVE.md` R1/R2）。

| 角色 | 归属 |
|---|---|
| 管道监听与读循环 | 引擎内的 **IPC 线程**（独立于输入线程与 UI 线程） |
| 事件产生 | 输入线程把事件写入**预分配的环形/队列**（无锁、无分配、无 IO），与现有触发环形缓冲同一思路 |
| 事件推送 | IPC 线程从队列取走并序列化；客户端不读则丢事件、必要时断开该客户端 |
| 停止顺序 | 先停 IPC（拒绝新连接、广播 `EngineStopping`），再停输入宿主，最后写会话记录 |

## 八、`--no-hook` 模式（IPC 测试专用）

- 语义：引擎**不安装键盘钩子**，只做配置加载与 IPC。用于在挂机实例照常运行时做 IPC 端到端验证
  （两个键盘钩子同时在链上会让后装的漏看事件，M1 实测过）。
- 账目口径：使用独立 profile（默认 `ipc-test`）；照常写状态文件/心跳/会话记录，但
  `status` 里 `hookInstalled=false`、`noHook=true`，`--report` 标注「无钩子（IPC 测试）」；
  **挂机累计（`soak-history.jsonl` 汇总）只统计 `profile=soak`**，避免把测试会话算进 24 小时。
- `--no-hook` 下 `hookInstalls/hookReinstalls` 必须恒为 0（验收判据③）。

## 九、revision 语义

- 引擎启动时 `revision = 1`；每次**成功的配置重载**（含 `ReloadFromDisk` 与文件变更触发的重载）`+1`。
- M2a 时本片没有写入路径；M2b 补上了 `ApplyChanges{baseRevision, document}` / `ChangeApplied`
  （见 5.8）：乐观并发就是"`baseRevision` 不匹配 → 拒绝并回带当前 `revision`"。
  **被拒绝的写入绝不改磁盘**，所以客户端拿到 `EStaleRevision` 后可以放心地重新拉取再改一遍。
- `revision` 的两个用途：判断"我手上这份宏文档是否已经过期"、界面标题上的"未保存"提示。

## 十、验收判据与验证方式（本片"算做完"的标准）

| # | 判据 | 怎么证明 |
|---|---|---|
| ① | 契约零依赖单测全绿 | `Kmt.Core.Tests` 追加契约用例：编解码往返、缺字段、坏 JSON、超长行、未知 `type`、版本协商判定（纯函数，不碰管道） |
| ② | 端到端全绿 | `Kmt.Stability.Harness ipc`（见下表），退出码 0/1/3 与现有 harness 一致 |
| ③ | 不打扰挂机 | `--no-hook` 实例跑测试：`hookInstalls` 恒为 0；测试前后读挂机会话的 `status.soak.json`，计数无异常跳变 |
| ④ | 文档与实现一致 | 本文第五节每条消息都能指到实现与测试用例；改动消息必须同改本文 |

`harness ipc` 的用例（`--case` 可单选）：

> `protocol` 与 `write` 之外的用例都需要**真命名管道的客户端权限**；受限上下文（沙箱/受限令牌）
> 会被系统拒绝连接，此时 harness 判为"结论无效"（退出码 3）并提示到普通终端重跑。
> 写路径另有一条**进程内**自测：`Kmt.Stability.Harness selftest`（直接托管 `EngineHost`，
> 不装钩子、不开管道，逐条核对落盘/拒绝/切换），它由 `tools\run-tests.ps1` 常驻执行。

| case | 断言 |
|---|---|
| `protocol` | **进程内**（匿名管道，不依赖命名管道）：未握手先发别的消息 → `ENotHandshaken` 且连接保留；握手 → `HelloAck`；`Ping/Pong` 回传 nonce；`GetState` 带宏文档；`Subscribe` → `Subscribed.nextSeq` 起事件序号严格递增；**M2b 写路径分派**（`ApplyChanges`/`SelectPreset`/`SelectAppSet` 真的落到引擎、过期 revision 被拒且连接保留、**事件插在应答前面时也不能错位**）；超长行 / 非法 JSON / 未知类型 / 缺字段 → 各自错误码且**连接仍然可用**；版本不匹配 → 只读降级（`ReloadFromDisk`、`Subscribe` 被拒，`GetState`、`Ping` 放行）；`Shutdown` → `ShutdownAck` 且引擎收到停止请求。**这是"错误不断连""事件序号""只读降级""事件与应答交错"这些协议行为的常驻回归**，在受限环境里也能跑 |
| `handshake` | `Hello` → `HelloAck{readOnly:false}`；未握手先发 `Ping` → `ENotHandshaken` |
| `version-mismatch` | 伪造 `protocolVersion=999` → `readOnly:true` + `warning`；再发 `ReloadFromDisk` → `EProtocolVersionMismatch` |
| `getstate` | `State.macros` 与 `engine.json` 解析结果一致；`counters` 与 `status.json` 同源字段一致 |
| `reload` | 改动配置文件 → `ReloadFromDisk` → `revision` 递增、`macroCount` 变化、`warnings` 非空时如实返回 |
| `subscribe` | `Subscribe` → `Subscribed.nextSeq` → 注入一次按键（有钩子实例）/ 用测试模式制造重装 → 收到 `trigger` / `hook_reinstalled` 且 `seq` 连续递增 |
| `bad-frame` | 发送超长行与非法 JSON → 收到 `Error[EBadFrame]`；随后 `Ping` 仍成功（不断连） |
| `acl` | 从引擎日志的 `IPC_LISTEN` 行读回 ACL，断言只含当前用户与 SYSTEM（本机单用户，无法用另一个账户真实连接） |
| `shutdown` | `Shutdown` → `ShutdownAck` + `EngineStopping` → 引擎进程退出码 0、会话记录写盘、会话标记被清除 |
| `no-hook` | `--no-hook` 实例：`hookInstalls == 0`、`status.hookInstalled == false`、`report` 标注「无钩子（IPC 测试）」 |
| `write`（M2b） | 写路径端到端：`ApplyChanges` 成功 → `revision + 1`、`engine.json` 真的多了那条宏、改动清单里有「新增宏」、订阅者收到 `config_applied`；过期 `baseRevision` → `EStaleRevision` 且**磁盘一个字节不动**；版本号过新 → `EInvalidConfig` 且磁盘不动；被拒之后连接仍可用；`SelectPreset` 不存在的 id → `ENotFound`、存在的 id → `SwitchResult{applied:true}` 且解除锁定；`SelectAppSet` 锁定/恢复自动**不写盘** |

## 十一、本片不做（明确划出去，避免边界漂移）

- 界面（`Kmt.App`）、`ApplyChanges`/revision 写入路径、配置编辑的 ops 模型；
- 自启注册（`--install-autostart` 一族）、进程守护、崩溃兜底与托盘标红；
- 动作执行与插件加载（M3）；
- 任何对旧仓库 `KeyboardMacroTool/` 与 `C:\ProgramData\KeyboardMacroTool\` 真实配置的改动。

## 十二、实测结果（2026-09-15，M2a 实现完成）

| # | 判据 | 结果 | 证据 |
|---|---|---|---|
| ① | 契约零依赖单测全绿 | **通过** | `Kmt.Core.Tests` 共 **78/78**，其中 16 条是 IPC 契约用例：编解码往返（两个方向）、`type` 字段、**消息表完备性**（类型常量集合与样例消息一一对应）、未知类型、坏帧（空行/非法 JSON/非对象/缺 `type`）、超长行、字段缺失、字段类型错、版本协商、只读白名单、管道命名、错误致命性、分帧（跨多次读入、CRLF、末行无换行）、非法 UTF-8 |
| ② | `harness ipc` 端到端 | **通过（10/10）** | 普通终端复跑 `tools/verify-ipc.ps1`：`IPC: PASS（10 个用例）`、`soak interference check` 显示挂机 `hookInstalls/reinstalls 1/0` 前后**零变化**、`IPC VERIFY: PASS`。受限上下文里协议层另有进程内回归（`--case protocol` 26 条断言），7 个走真管道的用例在那里会判"环境受限"而不是冒充通过 |
| ③ | 不打扰挂机 | **通过** | `--no-hook` 实例 `hookInstalls/hookReinstalls` 恒为 0；测试前后挂机实例的 `hookInstalls/reinstalls 1/0` 未变（`tools/verify-ipc.ps1` 每次运行都会打印这组对比） |
| ④ | 文档与实现一致 | **通过** | 消息表 15 条逐条有实现分支与用例，并有"常量集合 ↔ 样例消息"的自动断言守着 |

已经在本机验证到的细节：

- **管道 ACL 生效且可判读**：引擎启动日志里有
  `IPC_LISTEN … ACL：SYSTEM + 当前用户`，`harness ipc --case acl` 断言通过（恰好两项，无第三方）。
- **协议层与传输层分开**：`IpcConnection` 只依赖一个 `Stream`，所以同一套连接/分派代码既能跑命名管道（生产），
  也能跑匿名管道（进程内验收）—— 后者让"错误不断连、事件序号、只读降级"这些行为在受限环境里也能被回归。
- **三个由现象/测试抓出来的真 bug**（都已修，且留下注释说明为什么）：
  1. `SECURITY_DESCRIPTOR` 是变长结构（x64 下约 40 字节），按 `SECURITY_ATTRIBUTES` 的大小（24）分配 → 越界写坏堆，
     进程以 `STATUS_HEAP_CORRUPTION` 退出；
  2. 客户端 `StreamWriter` 在构造器里设 `AutoFlush = true` → 赋值即刻 Flush，而此时管道尚未连接，
     直接抛 `Pipe hasn't been connected yet`；改成"写完显式 Flush"后两个坑一起堵上
     （否则另一种表现是"写进了缓冲、服务端收不到"，表现为握手超时）；
  3. 帧读取器在对端不带尾换行关闭时会把最后一行**无限重复**返回（服务端读循环会空转）—— 由新增的分帧单测抓到。
- **`--no-hook` 的账目口径生效**：状态里 `noHook=true`、`hookInstalled=false`，报告里标注
  「无钩子（IPC 测试：--no-hook 实例，只做配置与 IPC）」；**未显式给 `--profile` 时自动落到 `ipc-test`**
  （实测 `status.ipc-test.json`），所以测试实例不会顶着生产实例的名字写状态与会话记录。
- **实现侧的四处加固**（都是把代码与本文档逐条对照读出来的，不是等测试报错）：
  1. `slow_callback` 不再在**钩子线程**上发布 —— 那里要拼 JSON、解析 `JsonDocument`，全是分配，
     而 M1 的 26 毫秒回调尾巴正是回调里拼字符串造成的；改为丢给线程池；
  2. 停止过程中的连接收摊（`IOException`/`ObjectDisposedException`）算**正常收尾**，不再计入 `ipcErrors`
     并刷 WARN（否则每次正常停止都会污染计数）；
  3. 发布 `EngineStopping` 后**等各连接写队列排空**（最多 500 毫秒）再撤管道，避免最后一条消息还躺在队列里
     就被断开，被客户端误读成"管道坏了"；
  4. `IpcEventBus.Dropped` 现在真的在计数（此前读的是一个没人自增的字段，旁边还挂着一个无用的静态计数器）。
- **尚未在本机覆盖的**：无（受限上下文覆盖不到的"监听循环 / 连接数超限 / 真命名管道收发"已由普通终端那次 10/10 通过补齐）。

### 复跑记录（2026-09-15，普通终端）

```
IPC: PASS（10 个用例）

===== soak interference check =====
soak after          : hookInstalls/reinstalls 1/0, keyEvents 7029, uptime 4561s
delta               : hookInstalls 0, hookReinstalls 0  (both must be 0)
[PASS] the soak instance was not disturbed (no hook installs, no reinstalls)

IPC VERIFY: PASS
```

本片完成时的提交与 tag（规则见 `docs/M1-ACCEPTANCE.md` 第八节）：

| 项 | 值 |
|---|---|
| 本片提交范围 | `6389063`（契约）→ `a6107de`（ACL）→ `d571be6`（服务端/`--no-hook`/客户端）→ `e86c8dc`（分帧）→ `dba4a0e`（传输/协议分离）→ `60b3b48`（四处加固） |
| git tag | `v0.1.0-m2a` |
| 未发布到 dist | **刻意**：挂机实例仍跑 `dist` 里的 `v0.1.0-m1`（冻结决策"开发期间不动挂机"）；发布时机由你定 |

复跑命令（在**普通终端**里执行，不需要管理员权限）：

```powershell
powershell -File tools\verify-ipc.ps1
```

判读：`IPC VERIFY: PASS` = 9/9 用例通过；`INCONCLUSIVE` = 当前上下文不允许连接命名管道（换普通终端重跑）；
`FAIL` = 真失败（会打印失败用例与堆栈）。该脚本会自己准备 `--no-hook` 的 `ipc-test` 实例、跑完用例、
再对比挂机实例的计数以证明"没有打扰挂机"。
