# KMT 引擎本体 0.1.5 运行逻辑审查（只诊断，未改任何代码）

> 基准：git tag `v0.1.5` 的引擎侧源码（对应本机安装目录里正在运行的那份）。
> 0.1.6 / 0.1.7 **不作为基准**（0.1.6 的提权入口会带来权限继承、0.1.7 的子进程降权真机不可用），本文不评估、不引用它们的修复。
> 结论来自两部分：静态读 v0.1.5 源码（行号均按该 tag，见附录"复现快照"）＋ 本机只读运行数据（`C:\ProgramData\KeyboardMacroTool`）。**全程未启动/停止/重启任何引擎实例，未写 ProgramData，未改安装目录。**

---

## 0. 证据基线

| 项 | 值 |
|---|---|
| 会话历史 | 150 场 `default` 会话，累计自报 **1090.6 h**、419.76 万次按键事件 |
| 当前实例 | PID 22916，2026-12-07 09:55 启动，已跑 2.7 h；线程 17，句柄 ~630，CPU 累计 17.8 s（≈0.19%） |
| 回调耗时 | 累计 `slowCallbacks` **318** 次（>5000 µs）；历史单次最大 **426,255 µs（426 ms）**，另有 270 ms、235 ms、53 ms |
| 今日回调 | 2 次超阈值：11.8 ms / 12.2 ms（11:04:31、11:04:38），紧邻 `扣住 <具体键>（组合 [win+修饰键+具体键]）` 与随后 `宏「宏A」被触发` |
| 钩子 | 累计安装 464 次（单场最多 22 次），真·被摘后自愈 14 次，计划内重装 ≈300 次，`inputThreadFaults` 全程 0 |
| 状态一致性 | `stateResets` 累计 1979（单场最高 485）；`keyUpsWithoutDown` 累计 2631（单场最高 421）；`matchRejections` ≈ 0 |
| 结束方式 | 150 场里 76 场记为"未正常结束（按最后一次快照补记）"、43 场"托盘退出"、31 场"系统关机" |

---

## 1. 三个先纠偏的数（不先修这些，其余判读都会歪）

### A0 · `status.json` 里的内存数字是**过期值**，实测同刻差 2 倍以上
- **证据**：同一时刻（12:33:54）`status.json` 报 `workingSet=49.5 MB / private=15.55 MB`，而系统的同一 PID 读数是 `66.8 MB / 37.9 MB`。成因：`ProcessMetrics.Self` 是 `static readonly Process`（`Kmt.Infrastructure\Diagnostics\ProcessMetrics.cs:67`），`Sample()` 直接读 `self.WorkingSet64 / self.PrivateMemorySize64`（`:53-54`）**从不 `Refresh()`**。本机对照实验：缓存 `Process` 实例在分配 250 MB 后仍报旧值（63.6/52.9 MB），`Refresh()` 或新建实例立刻变成 358.8/348.0 MB。
- **影响**：0.1.5 新加的"可观测性"（内存与 GC 指标）是**唯一判读口径**，而它只报出真实值的约四成（私有 15.55 vs 37.9 MB），"私有 24 小时增量 < 5 MB"这条判据是在错误数据上得出的。任何"内存没涨"的结论都不能用这份数据下。
- **改法**：`Sample()` 里先 `Self.Refresh()`；`gcHeapCommittedBytes` 改用 `GC.GetGCMemoryInfo().TotalCommittedBytes`（`HeapSizeBytes` 冻结在上一次 GC，`gen0` 很久不发生时同样过期），并在字段旁注明"取到的是最近一次采样值"。
- **收益**：内存判读恢复可用。**风险**：`Refresh()` 每 5 秒一次，代价可忽略。
- **怎么验**：同刻对照 `status.json.privateBytes` 与 `Get-Process -Id <pid>` 的 `PrivateMemorySize64`，差值应在读盘抖动范围内（< 1 MB）。

### A1 · 累计挂机时长**虚高 7.5%**：6 场会话被记了两遍
- **证据**：`soak-history.jsonl` 里 6 组 `startedAt` 完全重复、`uptimeSeconds` 相同，一条 `endedBy=系统关机（查询阶段）`、另一条 `未正常结束（按最后一次状态快照补记）`。重复计入 **82.1 h / 210,874 次按键**，1090.6 h 的真实值约 1008.5 h。典型：`2026-12-05T05:05:57` 那场 35.4 h —— 日志里明明有 `SYSTEM_SHUTDOWN`（16:31:32.691）、`ENGINE_STOP`、`ENGINE_SUMMARY`（16:31:32.780），记录却仍是"未正常结束"。
- **根因**（两处，任一处都会导致）：①`Stop()` 的记账（`SessionHistoryStore.TryAppend` + `ClearRunning`）排在**所有技术清理之后**（`Kmt.Engine\EngineHost.cs:2062-2067`，而 `_input?.Dispose()` 在 `:2036`、IPC 停止在 `:2024`），任一步抛异常或系统在终止进程，记账就丢；②`_statusTimer.Dispose()`（`:2027`）**不保证在飞到一半的回调已结束**，而那个回调经 `WriteStatusFile` → `SessionHistoryStore.UpdateRunning`（`:1944`、`SessionHistory.cs:111`）会在 `ClearRunning` 之后把标记文件**重新写回来**，于是下次启动被 `RecoverAbandoned` 再记一遍（`SessionHistory.cs:123-147`）。
- **改法**：①记账提前到任何 Dispose 之前，单独 try/catch 兜住（顺带补上从未 Dispose 的 `_foregroundTimer`，见 S6）；②加 `_stopping` 守卫：`WriteStatusFile` 一旦进入停止流程就不再刷新会话标记；③补记按 `startedAt` 去重（`RecoverAbandoned` 里若已有同 `startedAt` 的记录就只删标记、不再追加）。
- **收益**：累计时长/按键数恢复真实；"未正常结束"重新变成有意义的告警。**风险**：无（纯记账路径）。
- **怎么验**：`soak-history.jsonl` 中 `startedAt` 重复组数应为 0；连续 `--duration 30` 跑若干次后每次只新增一行、且 `session-current.default.json` 每次都被删掉。

### A2 · 慢回调只有一个数字，没法归因（先量后改）
- **证据**：`HookCallback` 的 `finally` 只算了整段耗时（`Kmt.Infrastructure\Input\InputHost.cs:512-528`），超阈值时只发一个事件；426 ms 那种量级目前只能靠猜。今天两次 11.8/12.2 ms 恰好挨着 leader 回放（见 L1），但拿不出"哪一段慢"。
- **改法**：回调里把耗时写进**预分配的分段环**（入口→映射→判定→执行器入队→回放注入，各 1 个 `long`，无分配），超阈值时把该环 + `GC.CollectionCount(0..2)` + 当时是否在回放/是否刚切套，一起落一行日志。**不改阈值、不改行为。**
- **收益**：下一次 426 ms 出现时，日志能直接指向具体阶段，而不是继续猜。**风险**：无（只加观测）。
- **怎么验**：`--simulate-hook-drop` 与真实使用时，`回调耗时偏高` 行里带上分段字段；`maxCallbackMicros` 语义不变。

---

## 2. 延迟：钩子回调与按键路径

### L1 · `SendInput` 在钩子回调里执行（回放计划）
- **证据**：`EngineHost.cs:1493 / 1464` 在按键路径上调用 `ReplayLeaderHold`（`:1577-1586`）→ `InputHost.ReplayKeys`（`InputHost.cs:185-199`）→ `InputInjector.KeyDown/KeyUp` → `SendInput`（`InputInjector.cs:132-148`）。注入的事件会**再进一次我们自己的钩子**（同文件 `:471` 的 echo 识别只为 `--allow-injected` 准备），即回调中递归回调。实机 2 次 11.8/12.2 ms 都贴着 leader 路径。
- **根因**：把"回放"当成本地内存操作；`SendInput` 是内核往返，且它触发的事件要重新过钩子链，最坏情况下是毫秒级。
- **改法**：回放改成"把计划放进输入线程的待办、`PostMessage` 一个 `WM_APP` 号，等当前回调返回后在下一条消息里注入"。顺序不受影响：注入事件本来就会被排在当前事件之后处理（代码注释自己写了这一点）。
- **收益**：回调尾部去掉内核往返与递归；慢回调尖峰的一类来源消失。**风险**：回放延迟增加一个消息轮次（微秒级）；需回归"按一下 Copilot 松手仍弹原生功能"。
- **怎么验**：`status.json.slowCallbacks` / `maxCallbackMicros` 前后对比；日志里"扣住 copilot → 回放"的时间差仍在毫秒级。

### L2 · 按键路径每个按键仍有 2 次 Win32 + 一次取锁
- **证据**：`ActiveRuntime()`（`EngineHost.cs:1285-1313`）→ `ForegroundWatcher.TryGetCachedProcessName`（`ForegroundWatcher.cs:149-173`）：每键 `GetForegroundWindow()` + `GetWindowThreadProcessId()` + `lock (_gate)` + 字典查；而轮询线程 300 ms 前刚算过同一结果（`:91-97` 已有窗口/pid 短路）。累计 419.76 万次按键事件，就是约 419 万次锁 + 838 万次 user32 调用。
- **根因**：按键路径与轮询路径各自独立查，缓存只做了"进程名"这一层，没做"最新一轮探测结果"这一层。
- **改法**：`Poll()` 结束时把一个 `(窗口句柄, pid, 名称)` 三元组以 `volatile` 字段发布；按键路径先比窗口句柄，命中就直接用名字（无锁、无 user32），未命中再回落到现有路径。
- **收益**：热路径去掉一次锁与两次系统调用。**风险**：与现有 pid→名字缓存同一失效模型，无新语义。
- **怎么验**：`foregroundProcess` 与切套日志不变；`ForegroundWatcher` 的缓存上限自测（`CachedCountForTest`）照旧通过。

### L3 · 诊断环里塞的是**拼好的字符串**
- **证据**：`InputHost.cs:520` 的注释写"回调里绝不写日志"，但按键路径上仍在拼串：`EngineHost.cs:1504-1506`（`$"扣住 {Format(vk)}（组合 [{string.Join("+", Keys.Select(Format))}]）"`）、`:1499`（`SnapshotPressed()` 每次 `ToArray`）、`:1583-1585`、`TriggerEngine.cs:697-701`（`_pressed.Format()`）。`DiagnosticRingSize=64` 只是环预分配，字符串本身不是。
- **改法**：诊断环改成定长数字结构（kind 枚举 + vk + 宏下标 + 时间毫秒），由状态线程 `DrainDiagnosticLog` 时再拼文案（`:1700-1719` 已经是那条线程）。
- **收益**：leader 路径与"匹配被污染"路径的分配归零，回调方差下降。**风险**：`HOOK_DIAG` 文案在 Drain 侧重写，历史 grep 习惯会变（行里带事件时刻即可缓解）。
- **怎么验**：`maxCallbackMicros` 与 `callbackBuckets` 前几档的分布；触发 copilot 类组合时日志文案仍可读。

### L4 · 每次触发都用 `DateTime.Now.Ticks` 取墙钟
- **证据**：`RecordTrigger`（`EngineHost.cs:1660`）在钩子线程上 `DateTime.Now.Ticks`（本地时区换算 + 系统时间读取）。
- **改法**：环里存 `MonotonicClock.NowMs`，Drain 时用"启动时的 `DateTime` 基址 + 单调差值"换算成时间戳（`:1735` 目前是 `new DateTime(ticks).ToString(...)`）。
- **收益**：回调少一次墙钟调用；跨夏令时的显示问题一并消失。**风险**：时间戳精度仍是毫秒。
- **怎么验**：`TRIGGER` 行的时刻与心跳/日志行仍对得上。

### L5 · 同一次按键里 `MonotonicClock` 取了 2–3 次
- **证据**：`HookCallback`（`InputHost.cs:447,460,514`）+ `OnKeyEvent`（`EngineHost.cs:1407,1482`）各自取时。
- **改法**：把入口时间戳往下传（多余的取值删掉即可，等价改写）。
- **收益**：单次约 20-40 ns × 2，量小，属顺手清理。**风险**：无。
- **怎么验**：无专门判据（纯等价改写）。

---

## 3. 资源：内存、IO、线程

### R1 · 每 5 秒两次**整份同步落盘**（`status.json` + 会话标记）
- **证据**：`EngineHost.cs:1941` `snapshot.Save(_statusPath)`（temp + `File.Move`，`StatusSnapshot.cs:213-218`），紧接着 `:1944` `SessionHistoryStore.UpdateRunning(...)`（`SessionHistory.cs:111` `File.WriteAllText`）。标记自述频率是"30–60 秒一次"（`SessionHistory.cs:90`）。
- **收益点**：一天 17,280 次状态写 + 17,280 次标记写；1090 小时约 78 万次几乎不变的 JSON 重写。
- **改法**：标记刷新节流到每 6 拍（30 秒）；状态写复用 `Utf8JsonWriter` + `FileStream`（保留 temp+rename 原子性）。**风险**：强杀最多丢 30 秒进度（本来就只用于补记）。
- **怎么验**：`writtenAt` 仍 5 秒一档、`session-current.default.json` 的 `updatedAt` 变 ~30 秒一档。

### R2 · 每个 `WM_INPUT` 一次 `AllocHGlobal` / `FreeHGlobal`
- **证据**：`InputHost.cs:586` 分配、`:665` 释放，逐事件。
- **改法**：缓冲提升为实例字段，`ThreadMain` 分配、`Cleanup` 释放（只有输入线程用）。**风险**：`written == uint.MaxValue` 早退与异常路径的释放语义必须保持。
- **收益**：去掉输入线程的非托管堆往返（该线程同时要应答钩子回调，见 L1 的耦合）。**怎么验**：`rawInputEvents` 增长、`inputThreadFaults=0`。

### R3 · 零订阅者时 IPC 事件仍解析 + 克隆
- **证据**：`IIpcEngine.cs:128-151` `Publish` 无条件 `JsonDocument.Parse(payloadJson)` 并 `RootElement.Clone()`；调用方无从判断有没有人听（`EngineHost.cs:1740` 每条触发都发）。
- **改法**：`SubscriberCount == 0` 时只推进序号并计数，不解析（序号契约不变）。
- **收益**：状态线程锁内少一次解析 + 两次分配。**风险**：无（"不补发"语义本来就是这么写的）。
- **怎么验**：`ipcSubscribers=0` 时 `triggersFired` 照常增长；界面连上后事件序号连续。

### R4 · 三个后台线程的空转唤醒
- **证据**：动作执行器 `_signal.WaitOne(200)`（`ActionExecutor.cs:219`）、日志线程 `_signal.Wait(250)`（`EngineLog.cs:120`）、前台轮询 300 ms（`EngineHost.cs:997-1000`）→ 空闲约 12 次/秒唤醒。
- **改法**：前两者改无限等待（`Dispose` 里已经会 `Set`），日志的旧文件清理另用一个低频计时器。
- **收益**：约 43 万次/天多余唤醒消失。**风险**：退出路径必须确保 `Set`（已有）。**怎么验**：`threadCount` 与执行/触发计数不变；唤醒次数在现有观测下无法量化。

### R5 · 日志 `Drain` 每批新建 `StringBuilder` + 每批 `Flush`
- **证据**：`EngineLog.cs:141` `new StringBuilder()`、`:149-150` `Write(...)` + `Flush()`；队列按字节预算入账（`:99-107`）对同一行算了两遍。
- **改法**：复用实例缓冲，批次末 Flush 一次；`EstimateBytes` 只算一次。
- **收益**：日志线程分配与刷盘次数下降。**风险**：失去"整批全落或全丢"，诊断日志可接受。**怎么验**：`logQueueBytes` 0–几 KB、`logDroppedMessages` 不增。

### R6 · `Process.Threads.Count` 每 5 秒枚举一次线程
- **证据**：`ProcessMetrics.cs:41-51`（注释已承认"会枚举线程"）。空闲期实测 `gcHeapLiveBytes` 约 **+0.12 MB/分钟**，主要是这一类周期性分配（`gen0Collections` 在 2.7 h 内只有 1 次，说明 gen0 预算大、回收罕见）。
- **改法**：线程数采样降频到 30 秒一档（与 R1 的 30 秒节流同源）。
- **收益**：空闲分配下降一个档。**风险**：`threadCount` 不再每 5 秒刷新。**怎么验**：`threadCount` 仍在 17 附近；`gcHeapLiveBytes` 斜率变缓。

### R7 · 前台轮询默认 300 ms（**需改默认值·风险**）
- **证据**：`EngineHost.cs:997-1000`，来源 `settings.foregroundPollMs`。
- **说明**：这个值只影响"状态条/切套多快跟上"，但配合 S6 的"一有变化就清按下集合"，300 ms 会把前台抖动放大成状态重置。**不建议单独调**：先加 L6/S6 的迟到确认，再评估是否放宽到 500 ms。
- **怎么验**：`FOREGROUND_CHANGED` 条数、`stateResets` 与 `keyUpsWithoutDown` 的比值。

---

## 4. 稳定性与判读口径

### S1 · 计划内重装被当成"钩子被系统摘除"
- **证据**：日志已按 kind 分成 `HOOK_INSTALLED` / `HOOK_REINSTALLED` / `HOOK_REINSTALLED_PLANNED`（`InputHost.cs:430-436`），但事件只传字符串（`:439-440`），下游只能靠中文比对"启动"（`EngineHost.cs:1793`），于是所有计划内重装都写 `HOOK_RECOVERED`（`:1795`）、发 IPC、并在托盘弹"热键钩子已被系统摘除，现已自动恢复"（`TrayApplicationContext.cs:167-172`）。实机：`hookInstalls` 464 − 150 次启动 − 14 次真自愈 ≈ **300 次误报**（约每 3.6 小时一次气泡）。
- **改法**：`HookInstalled` 事件带上 `HookInstallReason`；只有 `WatchedDrop` 才写 `HOOK_RECOVERED`、弹气泡、发 `hook_reinstalled`；计划内落 `HOOK_DIAG`。
- **收益**：假的"又被摘了"提示消失，`HOOK_RECOVERED` 条数才等于 `hookReinstalls`。**风险**：依赖 `hook_reinstalled` 当心跳的客户端会变稀（可另加计划内事件）。**怎么验**：`grep HOOK_RECOVERED` 行数 == `status.json.hookReinstalls`。

### S2 · 首次安装失败被记成"被系统摘除后自愈"，且启动仍报成功
- **证据**：`InstallHook` 在判断 `_hookId == IntPtr.Zero` **之前**就写了 `_hookInstalledAtMs`（`InputHost.cs:406-407`）；失败只记日志返回，线程照常跑消息循环，`Start()` 只看 `_ready` 信号所以仍返回 true；5 秒后看门狗重试成功，记 `WatchedDrop`（`:812-813`）。
- **改法**：安装成功后才写时间基准；加 `_everInstalled` 标志，从未成功过时的重试按 `Startup` 口径记账并写 `HOOK_INSTALL_RETRIED`；`Start()` 把首装失败如实返回给 `Program.cs:63-68`（`ExitInputHostFailed` 目前几乎走不到）。
- **收益**：`hookReinstalls` 可以当判据；"装不上钩子"不再是静默状态。**风险**：`Start()` 语义收紧，第一次真失败会退出——这是期望行为。**怎么验**：日志首行序列 `HOOK_INSTALLED` 出现在 `ENGINE_READY` 之前。

### S3 · 输入线程抛一次异常就永久失守（没有重建入口）
- **证据**：`ThreadMain` 的 catch 只记日志 + `OnInputThreadFault()`，`finally { Cleanup(); }` 卸钩子（`InputHost.cs:357-366`、`:890-899`）后线程直接结束——看门狗是同一条线程上的 `WM_TIMER`（`:346`），一起消失；且窗口类从未 `UnregisterClassW`（`:312`），再调 `Start()` 会因类已存在失败。
- **改法**：catch 里置"需重建"标记，由线程池延时重建（重建前注销窗口类或给类名加实例后缀，并先发 `InputStateInvalidated` 清按下集合）；限频（30 秒内最多 3 次）。
- **收益**：单点异常从"整场会话没热键"降为可自愈事件。**风险**：重建瞬间的按键丢；异常可复现时会变成重装风暴（限频兜住）。**怎么验**：`inputThreadFaults` 与 `hookInstalled` 的组合；日志是否有 `输入线程异常` 后紧跟 `HOOK_INSTALLED`。

### S4 · 看门狗的两个盲区
- **证据**：真掉钩的发现延迟 = 静默 5000 ms（`InputHost.cs:18`）+ 3 个可映射 Raw 事件（`ChannelLiveness.cs:35`）+ 分歧 ≥1500 ms（`:46`）≈ **≥6.5 秒且必须继续按键**；纯鼠标期永不判定。桌面探测在 `OpenInputDesktop` 失败时一律返回"不是我们的桌面"（`InputDesktopProbe.cs:39-46`），把"锁屏/UAC"与"权限不足打不开"混成同一个 `false`，于是遇到后一种情况时**抑制**判定而不是报警。
- **改法**：探测结果改三态（Ours / NotOurs / Unknown）；Unknown 时既不抑制也不判定，只计数 + 写 `INPUT_DESKTOP_UNKNOWN`（等价改写，不动阈值）。缩短 6.5 秒只能动阈值或注入探针（**需改默认值·风险**，探针还会被游戏/保护进程过滤）。
- **收益**：误判面可数；不必再靠"再按几下"恢复。**风险**：三态改造需用 `--simulate-hook-drop` 回归确认不连环重装。**怎么验**：`inputDesktopAway/Returns`、`livenessSessionIgnored`、日志 `HOOK_DROP_CONTEXT`。

### S5 · 三个定时器回调裸调用：一次异常带走整个进程
- **证据**：`_heartbeatTimer`（`EngineHost.cs:986`）与 `_foregroundTimer`（`:999`）的 lambda 没有 try/catch；`TickHotkeyRecording()`（`:1930`）在 `WriteStatusFile` 的 `lock/try` **之前**（try 从 `:1936` 开始）。线程池定时器回调里的未捕获异常会终止进程。
- **改法**：三处各包 try/catch + `NoteError`；`TickHotkeyRecording` 移进 try。**收益**：把"偶发进程消失"变成一条可读错误。**风险**：无跨拍状态。**怎么验**：`lastError`/`inputThreadFaults` 可读；异常注入在现有观测下无法验证。

### S6 · `stateResets` 混计 + `keyUpsWithoutDown` 的真实成因
- **证据**：`TrySwitchAppSet` 切套时清**上一个**套的按下集合并 `OnStateReset()`（`EngineHost.cs:1326-1330`）；`OnInputStateInvalidated`（钩子重装/桌面回来）也记同一个计数（`:1774-1788`，只有这条写 `STATE_RESET` 日志）。而 `keyUpsWithoutDown` 来自"键在按下集合里却收到 up"（`TriggerEngine.cs:611-612`）——最典型是 **Alt+Tab**：前台变化 → 切套 → 清空（含仍按着的 Alt）→ Alt 抬起时被判成"没按下过"。
- **实机**：单场 485 次 `stateResets` / 421 次 `keyUpsWithoutDown`（10-31 那场 15 h）；另一场 23 次 reset 却有 205 次 up-without-down，说明还有录制期旁路（`EngineHost.cs:1404-1406`，录制时事件不进 TriggerEngine）与钩子重装两条来源。
- **改法**：①`stateResets` 拆成 `stateResetsByInvalidation` / `stateResetsByAppSetSwitch`（兼容旧字段=两者之和）；②`ResetInputState` 前把按下集合拷进预分配影子集，被清掉的键的 up 不计数、只做收尾；③选做：清空后对候选宏的保持键用 `GetAsyncKeyState` 对账一次（只在重置路径，不进热路径）。
- **收益**：`keyUpsWithoutDown` 回到接近 0，恢复"应为 0"的判据意义；顺手修掉 Alt+Tab 后修饰键失踪造成的漏触发/误触发。**风险**：影子集只能在钩子线程读写；`GetAsyncKeyState` 在高完整性前台不可靠，只能尽力补回、不能据此吞键。**怎么验**：`stateResets` 与 `keyUpsWithoutDown` 脱钩；`HOOK_DIAG`「收到未按下按键的释放事件」消失。

### S7 · 回放注入失败会让被扣住的键永久留在按下状态
- **证据**：`ReplayKeys` 先补 down 再补 up，两趟都没有 try/finally（`InputHost.cs:185-199`）；而 `SendInput` 在只发出部分事件时会抛（`InputInjector.cs:142-147`，UIPI/保护前台/安全桌面都会）。前面的 down 已注入、后面的 up 不再执行 → 卡键。
- **改法**：逐个 Send 各自 best-effort（try/catch），`releasedUps` 放 `finally` 无条件执行；失败只入诊断环 + 新增失败计数，不抛。
- **收益**：消除最难复现的一类"偶发卡键"。**风险**：吞掉失败会静默，必须留计数与诊断行；`_swallowedDown` 的成对撤记要回滚。**怎么验**：`swallowedKeys` 与新增失败计数；UIPI 场景在现有观测下无法复现。

### S8 · 进程级兜底缺失 + 会说谎的观测字段/假开关
- **证据**：`Program.Main` 只挂了 `Console.CancelKeyPress`（`Program.cs:100-105`），没有 `ProcessExit` / `UnhandledException` / `SetConsoleCtrlHandler`——关控制台窗口（文案自己写着"closing it also stops the engine"）时 `Stop()` 永不执行；`pluginLoadFailures` 计数器**全仓无调用点**（`RuntimeCounters.cs:195`）所以永远是 0；日志保留天数硬编码 14（`EngineHost.cs:912`），而 `settings.logRetainDays` 只在 `:802` 提示"需重启生效"、永远不生效；`Drain` 写盘失败时整批（≤64 KB）只加 1 个丢弃计数（`EngineLog.cs:152-156`）。
- **改法**：注册 `ProcessExit` / `UnhandledException` / `SetConsoleCtrlHandler`，内部走一条"只记账"的快速停止路径（`ProcessExit` 预算只有秒级，不能等 IPC 1 s + 输入线程 3 s）；`LoadPluginAssemblies` 失败时调 `OnPluginLoadFailure()`；`retainDays` 从配置/命令行传入；`Drain` 失败按实际丢失行数累加。
- **收益**：76 场"未正常结束"里由关窗口/强杀造成的部分大幅下降；三条观测恢复可信。**风险**：`ProcessExit` 里做重活会拖慢注销，必须走快路径。**怎么验**：关控制台窗口后 `soak-history.jsonl` 出现 `endedBy=进程退出` 且标记被删。

### S9 · 会话标记非原子写 + PID 复用误判
- **证据**：`session-current.<profile>.json` 用 `File.WriteAllText` 直接覆盖（`SessionHistory.cs:82`、`:111`）；写到一半被杀就留半截 JSON，`TryReadRunning` 整体 catch 成 `null`（`:163-175`），那段时长既不进历史也不会被标"未正常结束"。`IsProcessAlive(pid)` 只看 pid 是否被占用（`:127`），pid 复用会误判"上一场还活着"。
- **改法**：标记改 temp + `File.Move(overwrite)`（`StatusSnapshot.Save` 已有同款模式）；标记里加进程启动时间做二次校验（旧标记缺字段则跳过校验）。
- **收益**：崩溃不再吞掉整段时长。**风险**：多一次进程句柄查询（只在启动补记时）。**怎么验**：`未正常结束` 记录的 `uptimeSeconds` 与最后一次 `status.json.uptimeSeconds` 的差（改前可能丢整场）。

---

## 5. 可维护性（只记录，不建议本版动结构）

### M1 · `EngineHost.cs` 2074 行承担 7 类职责
配置装载/迁移（`:730-1110`）、宏表与预编译重建（`:1118-1251`）、钩子回调与判定（`:1400-1565`、`:1646-1772`）、日志排空（`:1700-1751`）、状态与会话（`:1827-1954`）、IPC 命令分发（`:218-536`、`:883-905`）、录制（`:496-536`）、退出（`:1996-2071`）。起停清单靠人工列举，已经漂移：`_foregroundTimer` 建于 `:999` 但 `Stop` 只 Dispose 四个定时器（`:2027-2030`）。
- **低成本建议**：把"定时器集合"做成一个字段数组统一 Dispose；`:1996-2071` 的收尾顺序加注释说明"记账必须在技术清理之前"（这正是 A1 的根因）。

### M2 · 注释与实现不符（可信度伤害最大）
- `InputHost.cs:520` 写"回调里绝不写日志"，但同函数 `:473-479`（`KEY_TRACE`）与 `:509`（异常）都在回调里写日志。
- `TriggerEngine.cs:17,24`、`EngineHost.cs:1667` 引用了 `HOLD_WAIT` / `LEADER_REPLAY` 两个日志标签，**全仓没有任何产出点**（实际落地是 `HOOK_DIAG`，`EngineHost.cs:1710`）。
- `EngineHost.cs:19-22`、`InputHost.cs:26`、`StatusSnapshot.cs:288` 仍写着"M1：只判定不执行动作"，而 `:1444`/`:1549` 确实会入队动作。
- **建议**：只改注释或只改标签，二选一；不要把两套名字都留着。

### M3 · 计数口径可读性
`OnHookInstalled` 里两次独立原子自增（`RuntimeCounters.cs:116-129`），读侧可能看到"总数已加、分类未加"的瞬间；`SessionRecord`（`SessionHistory.cs:15-16`）与 `IpcCounters`（`IpcMessages.cs:58-62`）都缺 `hookPlannedReinstalls`，因此 `--report` 无法解释这 300 次重装；`_triggerRingDrops` / `_diagnosticDrops` 只在日志里说一次、不进 `status.json`。

### M4 · 应用套解析有两份实现，且已经分歧
`PresetResolver.Resolve`（`PresetResolver.cs:41-71`）在"读不到前台"时兜底到 default 套；引擎自己的路径（`EngineHost.cs:1285-1313`、`:1345-1383`）在同样情况下**保持当前套**（这个行为是对的，注释也解释了原因）。两份实现并存，后来改一边就会不一致。
- **低成本建议**：保留引擎那份，把 `PresetResolver` 的注释标明"仅 UI 预览用，不代表引擎行为"。

### M5 · 假开关：状态面板里三个设置永远不生效
`logVerbose` / `logRetainDays` / `traceKeyCount` / `traceRawCount` 在设置里可改，引擎只在 `:802` 提示"需重启生效"，而 `:912` 硬编码 `retainDays: 14`、`:938-939` 只取命令行开关。用户改了没效果，会认为功能坏了。
- **低成本建议**：要么接上（读 `settings`），要么把这几项在 UI 里标成"仅命令行"。

### M6 · 模板重复
环形缓冲 4 份（`EngineHost.cs:145-152`、`:1673-1678`，`InputHost.cs:74-79`、`:690-706`，写法还不一致）、`LogBudget` 3 份（`:52`、`:138-139`、`:1757`/`:1768`）、`JsonSerializerOptions` 7 处、`uptime` 格式化 2 处。改一个漏一个的风险已经存在（M3 就是这类）。

---

## 6. 已经做得好的地方（别再动）

1. 钩子回调整体包在 try/catch 里，异常绝不逃逸（`InputHost.cs:505-511`），`nCode < 0` 正确直通（`:445`）。
2. 钩子线程零分配的主干：触发环 4096 槽、诊断环 64 槽（`EngineHost.cs:145-152`、`:1646-1662`、`:1673-1697`）；慢回调/切套/录制结论全部挪去线程池（`:1818`、`:874`、`:1417`）。
3. 日志不阻塞调用方：4 MB 字节预算 + 丢行计数 + 后台线程落盘（`EngineLog.cs:38`、`:96-110`、`:115-132`）；日志条数预算已有多处（`EngineHost.cs:138-139`、`:1757`、`:1768`，`InputHost.cs:129`、`:697`）。
4. 前台探测已短路 + pid→名字缓存上限 64 + 缓冲复用（`ForegroundWatcher.cs:93-97`、`:32`、`:124-127`、`:214-216`）。
5. `status.json` 写盘 temp + `File.Move`，崩溃不会写坏（`StatusSnapshot.cs:213-218`）；`soak-history.jsonl` 逐行解析，单行损坏不影响其余（`SessionHistory.cs:238-251`）。
6. 应用套预编译、切套不重建（`EngineHost.cs:1118-1214`、`:1321-1336`）；动作执行器 1024 环形队列、满则丢（`ActionExecutor.cs:53`、`:128-145`）。
7. IPC 有界 Channel + 溢出断连 + 关闭退订（`IpcConnection.cs:44-49`、`:116-124`，`IIpcEngine.cs:106-111`、`:141-144`）。
8. 插件逐项降级、坏插件不拖垮引擎（`PluginHost.cs:106-114`、`EngineHost.cs:594-599`），collectible 上下文卸载。
9. 关机链路（WM_QUERYENDSESSION → 线程池 → 幂等 Stop）在 31 场会话上生效（`InputHost.cs:562-566`、`EngineHost.cs:1903-1922`、`:1998`）。
10. 0.1.5 已把"计划内重装"从计数里拆出来（`RuntimeCounters.cs:116-129`），日志也分类了——**只差事件层**（S1）。
11. `PressedKeys` 是 256 位位图，全部常数时间零分配（`PressedKeys.cs:15-36`）；`ChannelLiveness` 是纯策略、可单测。

---

## 7. 如果将来要动手，建议的批次

| 批次 | 内容 | 为什么这个顺序 |
|---|---|---|
| ① 修量具 | A0（`Refresh()`）、A2（分段耗时） | 现在内存数字偏小 40%、慢回调无法归因，后面所有判断都建在坏数据上 |
| ② 修记账 | A1（重复记账）、S1（误报自愈）、S6（口径拆分） | 成本极低、纯记账/观测，直接影响"这几天到底跑了多久、钩子到底掉没掉"的判断 |
| ③ 热路径低风险 | L1（回放挪出回调）、L2（按键路径免锁）、R2（复用缓冲）、R4/R5（空转与缓冲复用）、L3/L4（诊断环去字符串） | 都是等价改写，不动协议/配置/默认值，可用 `maxCallbackMicros` + `callbackBuckets` 直接对比 |
| ④ 收尾与兜底 | S5（定时器 try）、S7（回放 best-effort）、S8（进程级兜底 + 说谎字段）、S9（标记原子写） | 目标是"任何结束方式都不丢账、不卡键" |
| ⑤ 需改默认值/行为的 | R7（轮询间隔）、S4 的主动探针、S3 的输入线程重建 | 会改变可观测行为，单独一批并配回归方案 |

**不建议动的**：`TriggerEngine` 的判定顺序与"最长优先"结算、`_macroTable` 全局下标体系、`InputHost` 单线程架构（钩子/看门狗/RawInput 同线程）、`IpcProtocol` 的分层与手拼 JSON、`StatusSnapshot.ToReport` 的中文判读文案。这些地方看着乱，改了两边不讨好。

---

## 附录：复现快照

静态阅读用的是从仓库导出的 tag 快照（与 `v0.1.5` 逐字节一致），路径 `.tooling\kmt-v015-src\src\`：

```powershell
git archive --format=zip -o $env:TEMP\kmt-v015.zip v0.1.5 src
Expand-Archive -Path $env:TEMP\kmt-v015.zip -DestinationPath .tooling\kmt-v015-src -Force
```

运行时数据（只读）：`C:\ProgramData\KeyboardMacroTool\` 下的 `status.json`、`session-current.default.json`、`soak-history.jsonl`、`logs\engine-2026*.log`。本文所有"实机"数字都可由这几份文件复算。
