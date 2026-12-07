# 目标结构（KeyboardMacroTool_v2）

> 技术栈：**.NET 8 + WinForms + csproj**；发布形态：**self-contained 目录**（主 exe + 若干 dll，目标机不装运行时）
> 进程模型：**双进程**（引擎常驻 + 界面按需）
> 第一版（M1）目标：**只做引擎与钩子，不接任何动作**，用配置验证"连续挂 24–72 小时不漏触发、不卡键"

---

## 一、仓库与项目划分

```
KeyboardMacroTool_v2/
├─ KeyboardMacroTool.sln
├─ Directory.Build.props                 版本号唯一来源 / 语言与可空性约定
├─ .gitignore  .editorconfig  README.md
├─ docs/
│   ├─ RETROSPECTIVE.md                  复盘（为什么重写）
│   ├─ ARCHITECTURE.md                   本文（要长成什么样）
│   └─ adr/                              关键决策记录
├─ src/
│   ├─ Kmt.Contracts/    插件契约 + IPC 消息契约（引擎/GUI/插件共同引用，不含实现）
│   ├─ Kmt.Core/         纯领域：宏模型、热键解析、触发匹配、序列状态机、配置模型与 v1→v2 迁移
│   │                    约束：零 Win32、零 UI、零 IO、零计时器 → 100% 可单测
│   ├─ Kmt.Infrastructure/  Win32 P/Invoke、钩子宿主、Raw Input 探测、输入模拟、窗口/进程/注册表/文件/管道
│   ├─ Kmt.Engine/       引擎 exe：装配，管钩子线程、配置、插件、动作执行、IPC 服务端、托盘、日志与计数
│   ├─ Kmt.App/          界面 exe（M2）：WinForms，编辑配置、IPC 客户端、托盘
│   └─ Kmt.Plugins.*/    随包发货的动作插件（一个 DLL 一个功能：Text / OpenApp / KeyMap / Web / Shell / WindowTopmost）
├─ tests/
│   ├─ Kmt.Core.Tests/           xunit：解析、匹配、序列状态机、配置迁移、边界用例
│   └─ Kmt.Stability.Harness/    注入式压测工具（M1 验收）
└─ tools/publish.ps1             self-contained 目录发布
```

依赖方向（单向，禁止反向引用）：

```
Kmt.Contracts  ←  Kmt.Core  ←  Kmt.Infrastructure  ←  Kmt.Engine / Kmt.App
      ↑                                                        ↑
      └────────────── Kmt.Plugins.*（只引用 Contracts）─────────┘
```

---

## 二、双进程职责与生命周期

| | 引擎 `Kmt.Engine.exe` | 界面 `Kmt.App.exe` |
|---|---|---|
| 职责 | 持钩子、判定触发、**执行全部动作**、持有配置、宿主插件、IPC 服务端、托盘、日志与计数 | 只编辑配置；通过管道提交变更；展示引擎状态 |
| 生命周期 | **常驻**、单实例；**无常驻主窗口，但带托盘图标**用于存活指示与状态查看；开机自启只启它 | **按需**：打开时若引擎不在就拉起并等待管道就绪；关闭不影响引擎 |
| 崩溃影响 | 全局异常兜底 + 内部看门狗（钩子级） | 无影响 |

**托盘（M1 即提供）**

- 引擎主线程跑 WinForms 消息循环（`ApplicationContext`，无主窗口），承载 `NotifyIcon`；
- 提示文本 / 状态摘要：运行时长、触发次数、**钩子重装次数**、最近错误；
- 右键菜单：状态摘要、打开日志目录、重新加载配置、**重启**（0.1.5.2，当前权限、不弹 UAC）、以管理员身份重启、退出；
- **钩子被判定摘除并重装时给一次可见提示**（气泡或图标状态变化）—— 把"静默失效"变成用户可见事件；
- `--no-tray` 开关供压测/挂机使用（跑无人值守长测时不受托盘干扰）；
- 设计属性：托盘在**主线程**，钩子在**专用线程**，因此托盘弹窗/卡顿**不会**阻塞触发；这条是"UI 与热键解耦"的直接体现。

**自启动**：只写 HKCU `Run` 指向引擎；启动参数必须真的被解析（旧版 `--minimized` 从未被解析，属于必须修掉的缺陷）。

**进程级守护**：M1 不做；M2 再定（候选：极简守护进程 / 计划任务带重启策略）。M1 依靠全局异常兜底 + 内部看门狗 + 日志证据。

---

## 三、钩子稳定性设计（M1 的核心）

### 3.1 宿主

- **专用钩子线程 + 自己的消息循环**（`GetMessage`/`TranslateMessage`/`DispatchMessage`）；
- 线程上创建 message-only 隐藏窗口（`HWND_MESSAGE`），同时用于 `RegisterRawInputDevices(RIDEV_INPUTSINK)` 做存活探测。

### 3.2 回调极简（零分配热路径）

1. 读 `KBDLLHOOKSTRUCT` → 组装轻量事件（key / down / injected / timestamp）；
2. 查**预编译索引**：`bool[256]` 兴趣位图 —— 无关按键**直接放行**，不做任何遍历或分配（绝大多数击键走这条路径）；
3. 只有相关按键才进入匹配，匹配基于**预编译的键位掩码 / 步骤数组**，不再 `Parse` / LINQ / `ToList`；
4. 需要吞键才吞，随后立即返回。

### 3.3 预编译与热替换

配置变更时把宏编译成不可变的 `CompiledMacroSet`（键位位图 + 必需键掩码 + 有序步骤），**原子替换**；回调只读，钩子线程不做配置相关计算。

### 3.4 状态与恢复

- `pressed` / `suppressed` / 序列进度**只在钩子线程内维护**（单线程，无锁）；
- 统一恢复路径：钩子重装后、`WM_POWERBROADCAST`（睡眠恢复）、会话解锁后 → **清空全部输入状态**，杜绝卡键；
- 吞键仍保持"keydown 被吞才吞对应 keyup"的成对语义。

### 3.5 存活探测与自愈（看门狗）

- 持续记录 `lastRawInputUtc` 与 `lastHookEventUtc`；
- **判据**：Raw Input 有活动，但钩子静默超过阈值 N 秒 → 判定钩子被系统摘除；
- **动作**：在钩子线程上 `UnhookWindowsHookEx` + `SetWindowsHookEx` 重装 → 清状态 → 记 `HOOK_REINSTALLED` → 托盘可见提示；
- 回调耗时统计：计数 + 最大值 + 超阈告警写日志。

### 3.6 注入事件

- 默认**忽略所有注入按键**（防止自触发循环），但**测试模式接受注入**（压测需要）；
- 自家 `SendInput` 的输出带签名标记，便于区分"自己产生的"与"外部注入的"。

---

## 四、触发模型（可测试化的切分）

```csharp
// Kmt.Core —— 纯逻辑，无 Win32 / UI 依赖
public readonly record struct KeyEvent(int VirtualKey, bool IsDown, long TimestampMs);

public interface ITriggerMatcher {
    MatchResult Match(KeyEvent e, IReadOnlySet<int> pressed);
}
public readonly record struct MatchResult(bool Fired, bool Swallow, int? MacroIndex);
```

| 实现 | 语义 |
|---|---|
| `AllKeysMatcher` | 全按触发：`partialMatch=true` 为"包含"，`false` 为严格集合相等（位掩码运算） |
| `SequenceMatcher` | 顺序触发：修饰键保持 + 有序步骤 + 允许重复键；**序列超时**（旧版 `SeqTimeout = 3000` 是死常量，从未生效） |

所有边界（左右修饰键、非完全匹配、重复键、超时丢弃、修饰键中途释放）都由 xunit 覆盖 —— 这是"漏触发/误触发"类问题第一次有了回归网。

---

## 五、插件契约（动作以运行期插件扩展）

```csharp
// Kmt.Contracts：插件唯一的依赖。M3a 起契约里带**声明式的参数字段描述**。
public interface IMacroAction {
    ActionDescriptor Describe();                 // id / 显示名 / 说明 / 能否试运行 / 字段列表
    ActionValidation Validate(ActionParameters p); // 引擎在试运行与执行前都会调用（兜底）
    ActionParameters? Normalize(ActionParameters p); // 可选：归并历史字段（宿主不认任何动作）
    Task ExecuteAsync(IActionContext ctx, ActionParameters p, CancellationToken ct);
}

public interface IPluginModule {
    int ContractVersion { get; }                 // 与宿主不匹配 → 跳过并记日志，不崩
    string Id { get; }
    IEnumerable<IMacroAction> CreateActions();
}
```

- **范围**：只有**动作**插件化；触发方式（全按/顺序）留在 `Kmt.Core`（跑在钩子热路径上，不引入插件开销）。
- **发现**：扫描程序目录下 `plugins/*.dll`。
- **隔离**：collectible `AssemblyLoadContext` 加载；`Kmt.Contracts` 解析到宿主副本（契约共享、实现隔离）。
- **失败处理**：加载失败 / `Validate` 抛异常 / `ExecuteAsync` 抛异常或超时 → 只记录并跳过该次；同一插件连续失败达阈值 → 会话内熔断。
- **参数模型**：动作配置统一为 `id + parameters`，且参数是**类型化 JSON**（数字是数字、布尔是布尔、列表是真数组）。
- **粒度**：随包发货的插件**一个 DLL 一个功能**（每个插件恰好 1 个动作，插件 id 用功能名，动作 id 是它写进
  配置里的名字）—— 想改哪个功能只动那一个工程，不想要哪个功能删掉那一个 DLL 即可，其余功能不受影响。
  契约本身允许多动作，但发货插件守这条约定（自测逐插件断言）。
- 写插件的完整指引（契约、8 种字段类型、装在哪、"为什么没加载"）：[PLUGIN-AUTHORING.md](PLUGIN-AUTHORING.md)；
  随包还有 `plugins\README.md`（简版）与 **`plugins\_template\`（未编译的工程模板，包内可直接编译）**。

### 5.1 宿主零内置动作知识（M3a 的硬规则）

`Kmt.Engine` 与 `Kmt.App` **不得引用任何动作实现、不得硬编码任何动作 id 或字段**：
原来是内置的三个动作（`text` / `open_app` / `key_map`）现在也各是一个普通插件
（`Kmt.Plugins.Text.dll` / `Kmt.Plugins.OpenApp.dll` / `Kmt.Plugins.KeyMap.dll`），
与第三方插件走同一条加载路径。验收方式是 grep —— 那两个目录加上 `Kmt.Infrastructure` 里搜不到动作 id
（命令与期望结果见 [M3A-ACCEPTANCE.md](M3A-ACCEPTANCE.md) §3.5）。

**一处例外，边界写在 [ADR 0011](adr/0011-engine-native-actions.md)**：`toggle_all`（切全局「宏启用」开关）
是**引擎原生动作** —— 它切的是引擎状态，插件拿不到。它同样注册进动作目录、同样由界面按 schema 渲染，
但编译在引擎里（不发 DLL）；"宏被暂停时它仍能触发"这条豁免由动作**自己声明**
（`IEngineNativeAction.IgnoresGlobalSwitch`），而不是在执行路径里按动作 id 特判。

### 5.2 界面由描述驱动（ADR [0007](adr/0007-schema-driven-action-ui.md)）

- 插件声明字段（8 种类型：文本 / 多行文本 / 整数 / 布尔 / 枚举 / 热键 / 颜色 / 文件路径 + 约束），界面按声明渲染
  （怎么做、为什么这么做：[ACTION-UI.md](ACTION-UI.md)）；
- **目录经 IPC 下发**（`GetActions`/`Actions`）：引擎是插件的唯一宿主，**界面不加载插件程序集**；
- **只保留一条渲染路径**：动作不在目录里（插件没装 / 该动作未迁移）→ 只读展示参数并原样保留，
  绝不与旧渲染并存（决策 `migration-transition`）；
- **必填拦保存、格式只提示**：引擎在试运行与执行前用插件的 `Validate` 再兜一次底。

### 5.3 动作执行（`ActionExecutor`）

- 钩子线程只把**全局宏下标**写进预分配环形队列（零分配、不做 IO），动作在**专用执行线程**上跑；
- 每次执行前过 `Validate`；执行带超时（`settings.actionTimeoutMs`，默认 2 秒），超时/异常计入失败数；
- 同一插件连续失败达阈值 → 会话内熔断（熔断后不再执行它的动作，其它插件照常）；
- 试运行（`TryRunAction`）走同一管线，但**不写配置、不改宏状态**。

### 5.4 输入拦截与录制都在引擎侧（ADR [0008](adr/0008-input-interception-and-recording.md)）

- 序列宏的 leader（`win+Lshift+copilot`）先**扣住**、再决定：命中则整组吞掉，无匹配/全松开/空闲 5 秒则**回放**；
- 只对"具体键"（Copilot/F23 这类非普通修饰键）延迟，Ctrl/Shift/Alt/Win 立即放行；
- 热键**录制**由引擎在钩子上做（界面拿不到 Win 组合与 Copilot 键，也无法屏蔽系统快捷键），
  规则：按下第一个键开始、全部松开结束、Esc 取消；
- 细节与真机清单：[HOTKEY-INPUT.md](HOTKEY-INPUT.md)。

---

## 六、IPC 契约

- **传输**：命名管道，一行一条 JSON（UTF-8、`\n` 分帧、单行上限 1 MiB）；**ACL 限当前用户 + SYSTEM**。
- **管道名与实例一一对应**：默认 profile 用 `kmt-engine`，其它 profile 用 `kmt-engine-<profile>` —— 与单实例互斥名
  `Local\Kmt.Engine.<profile>` 对齐，这样挂机 / 验收 / IPC 测试可以并行运行（见 [M2-IPC.md](M2-IPC.md) 第二节）。
- **消息**
  - GUI → 引擎：`Hello{protocolVersion}`、`GetState`、`ApplyChanges{ops, expectedRevision}`、`Subscribe`、`ReloadFromDisk`、`Ping`、`Shutdown`
  - 引擎 → GUI：`HelloAck{protocolVersion, engineVersion, revision, readOnly, noHook}`、`State{macros, counters, lastErrors}`、`ChangeApplied{revision}`、事件流、`EngineStopping`、`Error{code, message}`
- **错误不中断连接**：未知消息 / 坏帧 / 超长行一律回 `Error` 并**保持连接**（把协议笔误误判成"引擎挂了"的代价
  比断连大得多）；只有连接数超限与内部异常才关闭连接。
- **语义**：引擎是唯一写者；`revision` 乐观并发防止互相覆盖；GUI 断开不影响引擎；重连带退避；协议版本不匹配 → 只读降级并提示。
- **`--no-hook` 实例**（IPC 测试专用，M2a）：不装键盘钩子、只做 IPC 与配置，状态与报告里明确标注，
  挂机累计只统计 `profile=soak`。
- 否掉的备选：WCF / gRPC（依赖重，与"免安装小工具"不匹配）。
- 详细消息表、错误码与验收判据：[M2-IPC.md](M2-IPC.md)（本片先冻结文档再实现）。

---

## 七、配置（当前 v4：索引 + 每个顶层一个文件）

| 项 | 约定 |
|---|---|
| 读取 | `engine.json`（v4 索引 + `presets/*.json`）→ v3 升级 → v2/v1 链式迁移；版本比引擎新 → 拒绝 + 只读 |
| 写入 | 只写当前版本（v4 拆分）；**永不改写 v1 文件**（迁移前另存 `backups/macros-v1-*.json`） |
| 兼容面 | 界面继续支持 v1 文本块（`KeyboardMacroToolMacros:` 前缀）导入 / 导出 |
| 原子性 | 多文件：全部先写 `.tmp` → 全部成功再逐个替换；替换阶段失败**回滚到写入前快照** |
| 失败处理 | 解析失败 → 保留原文件、报错、**拒绝保存**（绝不静默降级为空列表那样把用户配置清空） |
| 路径 | `%ProgramData%\KeyboardMacroTool\`（沿用），日志在 `logs\`，备份在 `backups\`，预设文件在 `presets\` |
| 安全 | 索引里的 `file` 路径钉死在配置目录内（手改索引也读不到外面）；预设文件名经 `SafeId` 收敛 |

**唯一真源**：配置文件；引擎负责校验与落盘，界面通过管道提交变更，两个进程永不各写一份。
格式细节、旧字段归并规则与回滚办法：[CONFIG-COMPAT.md](CONFIG-COMPAT.md)。

---

## 八、日志与诊断

- **滚动日志**：`%ProgramData%\KeyboardMacroTool\logs\engine-yyyyMMdd.log`；后台队列写，**钩子线程绝不碰 IO**。
- **计数**：`hookInstalls`、`hookReinstalls`、`triggersFired`、`callbacks`、`maxCallbackMs`、`rawInputEvents`、`configReloads`、`pluginLoadFailures`。
- **运行摘要**：`Kmt.Engine.exe --report` 输出状态与计数（挂机验收与问题回溯都用它）。

---

## 九、M1 范围与量化验收

### 交付物
`Kmt.Core` + `Kmt.Infrastructure` + `Kmt.Engine`（无主窗口主体 + 托盘存活指示 + `--report` 运行摘要）+ `Kmt.Stability.Harness` + 单元测试 + README。
**不含**：界面、配置编辑 UI、任何动作、插件加载（动作与插件从 M3 起）。

**实现口径的两点说明**（与最初设想的差异，已落地并记录在 [M1-ACCEPTANCE.md](M1-ACCEPTANCE.md)）：

- **运行状态用快照文件而不是管道**：M1 由引擎周期性原子写 `status[.profile].json`，`--report` 与压测工具读它。
  命名管道服务端（含 ACL 与协议协商）随 M2 的界面一起做 —— M1 没有第二个进程需要通信，先做 IPC 只会增加无人验证的代码面。
- **M1 默认不吞键**（需显式 `--allow-swallow`）：本阶段不执行动作，吞键只会白白吃掉用户按键；成对吞键语义已实现并有单测，M3 动作落地时启用。

### 验收标准

| # | 验收项 | 判据 | 实测 |
|---|---|---|---|
| 1 | 压测不丢触发 | 注入 10,000 次组合键 → 触发次数 = 注入次数，丢失 **0** | 见 M1-ACCEPTANCE |
| 2 | 回调开销 | 回调耗时 p99 < 5ms、max < 50ms | 通过（p99 ≤ 200 微秒） |
| 3 | 自愈能力 | 测试模式人为摘除钩子 → 看门狗在阈值内发现并重装 → 之后触发恢复正常 | 通过（约 6 秒） |
| 4 | 长时间挂机无静默失效 | **累计挂机 ≥ 24 小时**（可跨多次会话）：期间钩子从未被系统摘除（累计重装 0 次）、无慢回调；每次正常结束的会话汇总累积在 `soak-history.jsonl` | 机制侧已验证，累计证据由日常使用累积（见 M1-ACCEPTANCE 第三节） |
| 5 | 不卡键 | 人为丢 keyup 后恢复 → 输入状态被清空，后续输入不受污染 | `harness stuckkey` 端到端验证 |
| 6 | 可见性与证据 | 托盘能反映存活状态与重装事件；`--report` 与日志可独立判读 | 通过 |

---

## 十、里程碑切片

| 里程碑 | 内容 |
|---|---|
| **M1** | 引擎与钩子的稳定性核心（见第九节）。热键可触发，但**动作不执行**，只记录 |
| **M2** | IPC 完整 + WinForms 界面平移（宏列表 / 编辑器 / 托盘）+ 引擎侧自启 + 配置编辑与状态回显 |
| **M3** | 动作插件逐个补齐：`text` → `open_app` → `toggle_topmost` → `toggle_all` → `key_map` → `mouse_playback` → `powershell`，每个一个文件 + 对应单测 |
| **M4** | 鼠标录制（引擎侧采集 + 界面侧编辑回放），以及按需新增的动作插件 —— **已取消**（2026-09-23，使用者：暂时用不上了），见 [ROADMAP](ROADMAP.md) 第五节 |

**M2 的分片**（2026-09-15 定，边界与验收见 [M2-IPC.md](M2-IPC.md)）：

| 片 | 内容 | 状态 |
|---|---|---|
| **M2a** | `Kmt.Contracts` + 命名管道服务端 + `--no-hook` + harness `ipc` 客户端 + 协议文档 | 完成（tag `v0.1.0-m2a`） |
| **M2b** | `Kmt.App` 界面（宏列表 / 编辑器 / 托盘）+ `ApplyChanges`/revision 写入路径 + 引擎侧自启 + 崩溃兜底与托盘标红 | 完成（tag `v0.1.0-m2b`，验收 [M2B-ACCEPTANCE.md](M2B-ACCEPTANCE.md)） |

**M3 的分片**（2026-09-15 定，边界与验收见 [M3A-ACCEPTANCE.md](M3A-ACCEPTANCE.md)）：

| 片 | 内容 | 状态 |
|---|---|---|
| **M3a** | 动作插件化 + 声明式参数 schema + **界面由描述驱动** + 配置 v4（类型化值、按顶层拆文件）；内置 `text`/`open_app`/`key_map` 与网址插件（当时叫 `Kmt.Plugins.Sample`，0.1.3 起改名 `Kmt.Plugins.Web`，动作 id 仍是 `open_url`）；输入路径的 leader 延迟/回放与引擎侧录制 | 完成（tag `v0.1.0-m3a`） |
| **M3b** | 其余动作（`toggle_topmost`/`toggle_all`/`powershell`）迁成插件 —— 按 `migration-order` 放在最后（有副作用，安全优先） | 完成（0.1.3）：`toggle_topmost` 与 `powershell` 各一个插件 DLL；`toggle_all` 做成**引擎原生动作**（它切的是引擎状态，插件拿不到），见 [ADR 0011](adr/0011-engine-native-actions.md) |

分片的理由：管道服务端是"两个进程之间的长期契约"，先把它连同 ACL、版本协商、错误模型一次性做对，
界面侧才有可依赖的东西；而界面与自启属于"看得见的产品面"，放在后面能一次性把交互定完。

**收尾（2026-09-23）**：M1–M3b 全部落地、M4 取消，计划范围走完 —— 交付物、判读口径与边界见
[COMPLETION.md](COMPLETION.md)，逐条待办与收尾划线见 [ROADMAP.md](ROADMAP.md)。

---

## 十一、已确认约定（2026-09-14 定稿）

| 编号 | 结论 |
|---|---|
| 1 | 命名采用 `Kmt.*` |
| 2 | 7 个项目切分：「契约 / 核心 / 基础设施 / 引擎 / 界面 / 内置插件 / 测试」 |
| 3 | **M1 保留托盘图标**：引擎无常驻主窗口，但托盘提供存活指示、状态摘要、重装提示与 `--no-tray` 开关 |
| 4 | 插件目录 = 程序目录下 `plugins/` |
| 5 | 新配置 `engine.json`；旧 `macros.json` 只读不写，迁移时另存备份 |
| 6 | 动作参数统一为 `id + parameters`（内置动作与插件动作同一模型） |
| 7 | 命名管道 ACL 限当前用户 + SYSTEM，并做协议版本协商 |
| 8 | 让旧代码里的死常量 `SeqTimeout = 3000` 复活为**序列超时**功能 |
| 9 | 默认忽略所有注入按键，仅测试模式接受注入 |
| 10 | 看门狗用 Raw Input 交叉验证判定钩子是否被摘除 |
| 11 | 引擎进程级守护 M1 不做、M2 再定 |

## 十二、运行前提假设（尚未被明确表态，若有误需修正）

| # | 假设 |
|---|---|
| a | 单机单用户，不做多用户 / 多机同步 |
| b | 配置仍在 `%ProgramData%\KeyboardMacroTool\` |
| c | 自启仍写 HKCU `Run`（不做机器级、不做 Windows 服务） |
| d | 只支持 Windows 10 / 11 x64 |
| e | 不联网、不做自动更新 |
| f | 旧仓库原样冻结（含其未提交改动），不清理、不迁移 |
| g | 界面语言继续中文 |
| h | 发布口径 = self-contained 目录（约 150MB），目标机不装任何运行时 |
| i | M1 的挂机验收由使用者亲手执行，工程侧提供工具、脚本与判读方法 |
| j | 开工前由使用者手动安装一次 .NET 8 SDK |
