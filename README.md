# KeyboardMacroTool v2

Windows 键盘宏工具的重写版。旧仓库（`../KeyboardMacroTool/`）冻结为参考，本仓库从零开始。

> **本项目 100% vibe coding**：需求讨论、设计取舍、实现、验收与文档全部由人与 AI 对话产出。

> **最新版本：`0.2.1`（2026-12-10）。** 0.2.x 是引擎底层重做（量具 / 热路径 / 稳定性 / 资源四类），
> 范围与判据见 [REQUIREMENTS-0.2.0.md](docs/REQUIREMENTS-0.2.0.md)，取舍见 [ADR 0012](docs/adr/0012-engine-rework-020.md)；
> 0.2.1 追加**启动预热**与**录制保留左右修饰键**。
>
> **里程碑阶段的收尾记录（0.1.5）：**
> 里程碑 M1 / M2a / M2b / M3a / M3b 全部落地；**M4（鼠标录制/回放）已取消**；
> 登记在案的引擎侧欠账与真机问题在 `0.1.4` 里清零，`0.1.5` 又做了内存与三个误报的修复
> （见 [COMPLETION.md](docs/COMPLETION.md) 完工说明）。
>
> | 里程碑 | 内容 | 状态 |
> |---|---|---|
> | M1 | 引擎与钩子稳定性核心（专用输入线程、看门狗、Raw Input 探活、日志计数） | 完成并验收 |
> | M2a / M2b | 契约 + 命名管道 IPC / 界面 + 写入路径 + 自启 + 托盘 | 完成并验收（tag `v0.1.0-m2a` / `-m2b`） |
> | M3a | 动作插件化 + 描述驱动界面 + 配置 v4 | 完成并验收（tag `v0.1.0-m3a`） |
> | M3b | `toggle_topmost` / `toggle_all` / `powershell` | 完成（`0.1.3`） |
> | M4 | 鼠标录制 / 回放 | **取消**（2026-09-23 使用者决定） |
> | 收尾版 | 看门狗会话感知与证据加固、摘钩成因埋点、回调不再写日志、全按宏 leader 预吞键 | 完成（`0.1.4`） |
> | 内存修订 | 前台轮询 churn 修复（增长降 5.4 倍）、内存/GC 指标、`hookReinstalls` 口径、`open_app` 超时预算、日志队列 5 MB 上限 | 完成（`0.1.5`） |
>
> 验收记录：[M1](docs/M1-ACCEPTANCE.md)（挂机 17.8 小时零重装、零漏看）、
> [M2b](docs/M2B-ACCEPTANCE.md)（界面 + 写入路径）、[M3a](docs/M3A-ACCEPTANCE.md)（插件 / schema 界面 / v4 配置）。
> 输入路径（leader 延迟与录制）见 [HOTKEY-INPUT.md](docs/HOTKEY-INPUT.md)，写插件见 [PLUGIN-AUTHORING.md](docs/PLUGIN-AUTHORING.md)。
> **功能清单 + 全部启动参数 + 验收运行手册：[`docs/USAGE.md`](docs/USAGE.md)**（想验收就先看这一份）；
> **交付物、边界与判读口径：[`docs/COMPLETION.md`](docs/COMPLETION.md)**。

## 快速开始

```powershell
# 构建（本机的 dotnet 需要特殊调用方式，见下方"环境注意"）
powershell -File tools/dotnet.ps1 build KeyboardMacroTool.sln

# 全部常驻测试（263 个单元用例 + 写路径自测 + 布局检查 + 配置存储 + 插件 + 动作插件，约 40 秒）
powershell -File tools/run-tests.ps1

# 单元测试 + 完整压测验收（压测 1000 次 + 看门狗自愈 + 卡键恢复，约 2 分钟）
powershell -File tools/run-tests.ps1 -Acceptance

# 按架构标准的完整压测（10000 次注入，约 8 分钟）
powershell -File tools/acceptance.ps1 -Count 10000

# 一键演示：引擎（带插件）+ 界面，跑在真实配置的副本上；按热键能看到动作真的执行
powershell -File tools/demo-plugins.ps1

# IPC 端到端验收（自己起一个 --no-hook 的实例，跑完全部用例并对比挂机计数）
powershell -File tools/verify-ipc.ps1

# 界面人工清单（M2b 骨架 + M3a 参数表单；隔离的配置目录，不动真实配置）
powershell -File tools/verify-ui.ps1

# 配置兼容（v1 → v4 链、旧文件不改写、坏配置只读保护）
powershell -File tools/verify-config-compat.ps1

# 长时间挂机（默认挂 dist\Kmt.Engine.exe + 测试配置目录；72 小时档）
powershell -File tools/soak.ps1 -Hours 72 -Detach

# 运行引擎（带托盘，可在托盘右键查看状态）
src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe

# 查看运行摘要（计数、累计挂机、动作/插件个数）
src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe --report
```

引擎**只执行动作目录里有的动作**：目录来自程序目录下 `plugins\*.dll`。
没装插件时引擎照常跑（宏照常触发与计数），界面会提示"动作参数暂不可编辑，其余功能正常使用"。
`tools\run-tests.ps1` 会把随产品发货的六个插件装进开发版目录，所以直接跑开发版就有动作。

### 引擎常用开关

| 开关 | 用途 |
|---|---|
| `--report` | 打印运行摘要（计数、累计挂机、IPC、动作/插件、看门狗误判抑制）后退出 |
| `--profile <名>` | 并存实例：状态文件名 `status.<profile>.json`、单实例互斥名与 IPC 管道名都带该 profile |
| `--plugins-dir <路径>` / `--no-plugins` | 插件目录覆盖 / 完全不加载插件（挂机压测可关掉） |
| `--allow-swallow` | 允许吞键（leader 延迟与回放、`屏蔽原热键` 都靠它；默认关闭） |
| `--allow-injected` | 接受注入按键（压测用；默认忽略，避免自触发与工具间互触发） |
| `--no-hook` | **不装键盘钩子**，只做配置与 IPC（IPC 端到端验收用：第二个钩子会污染挂机证据） |
| `--no-ipc` | 不启动命名管道服务端（挂机/压测可关掉） |
| `--log-keys <N>` / `--log-raw <N>` | 记录前 N 个钩子事件 / Raw Input 事件的原始键码（排查热键按不出来、或"钩子静默"时那几个事件是什么） |
| `--heartbeat <秒>` | 心跳日志间隔（默认 300；0 关闭）——长跑日志靠它区分"没人用"与"进程已死" |
| `--simulate-hook-drop <秒>` / `--simulate-shutdown <秒>` | 验收用：届时摘除钩子（验自愈）/ 模拟一次关机（验落账） |


## 环境注意（本机已踩过的坑）

| 现象 | 规避 |
|---|---|
| 裸敲 `dotnet` 报错 | PATH 上是 x86 运行时目录；用 `tools/dotnet.ps1` 或 `C:\Program Files\dotnet\dotnet.exe` |
| `dotnet build` 静默失败（0 错误） | 沙箱禁命名管道导致 MSBuild 多节点失败；`tools/dotnet.ps1` 已强制单节点 |
| NuGet 不可达 | 仓库根 `NuGet.Config` 已清空包源，全离线构建；测试为零依赖 runner |
| `.ps1` 里写中文会解析失败 | Windows PowerShell 5.1 按 ANSI 读无 BOM 脚本 → **脚本一律只用 ASCII** |

完整清单见 [`docs/M1-ACCEPTANCE.md`](docs/M1-ACCEPTANCE.md) 第五节。

## 为什么重写

旧版能跑，但结构与工作流导致"期望的功能与稳定性"始终没做扎实：钩子装在 UI 线程上会被系统静默摘除、判定逻辑与界面焊死无法测试、输入状态出错后无法恢复、故障没有日志可查。完整分析见 [`docs/RETROSPECTIVE.md`](docs/RETROSPECTIVE.md)。

## 要长成什么样

[`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) 是唯一的结构真源：项目划分、双进程职责、钩子稳定性设计、触发模型、插件契约、IPC 契约、配置双格式、日志诊断、M1 验收标准与里程碑切片。

## 关键决策

| 编号 | 决策 |
|---|---|
| [0001](docs/adr/0001-engine-gui-split.md) | 引擎与界面拆成两个进程（引擎全责执行、界面只编辑配置） |
| [0002](docs/adr/0002-hook-thread-and-liveness.md) | 钩子跑在专用线程，并用 Raw Input 交叉验证存活、被摘除即重装 |
| [0003](docs/adr/0003-runtime-action-plugins.md) | 动作以运行期插件扩展（独立契约程序集 + AssemblyLoadContext 隔离） |
| [0004](docs/adr/0004-engine-owned-config.md) | 配置唯一真源在引擎，读写分离、原子落盘、新旧双格式并存 |
| [0005](docs/adr/0005-dotnet8-winforms-csproj.md) | 技术栈：.NET 8 + WinForms + csproj，self-contained 目录发布 |
| [0006](docs/adr/0006-engine-lifecycle-and-tray.md) | 引擎常驻（含托盘存活指示）、界面按需 |
| [0007](docs/adr/0007-schema-driven-action-ui.md) | 动作参数界面由插件描述驱动（界面不认识任何具体动作） |
| [0008](docs/adr/0008-input-interception-and-recording.md) | 输入拦截（leader 延迟与回放）与热键录制都放在引擎侧 |

## 开工前置条件

- **必须安装 .NET 8 SDK**（本机当前只有运行时，没有 SDK）。安装后用 `dotnet --list-sdks` 应能看到 `8.x`。
- 若需要引用第三方 NuGet 包（测试框架等），恢复阶段需要联网；否则测试退化为零依赖的断言 runner。

## 运行前提假设

单机单用户；配置仍在 `%ProgramData%\KeyboardMacroTool\`；自启写 HKCU `Run`；只支持 Windows 10/11 x64；不联网、不做自动更新；旧仓库原样冻结；界面语言中文；发布为 self-contained 目录（目标机不装运行时）。完整列表见 [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) 第十二节。

## M1（第一版）做什么

**只做引擎与钩子，不接任何动作**：加载配置、装钩子、判定触发、写日志与计数、托盘显示存活状态、`--report` 输出运行摘要；配合注入式压测工具与 24–72 小时挂机验证"不漏触发、不卡键"。验收判据见 [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) 第九节。

## M2a 做什么（已完成）

**契约 + 命名管道 IPC**：新增 `src/Kmt.Contracts`（消息契约、协议版本、管道命名、握手/只读降级、错误码、编解码与分帧），
引擎侧实现管道服务端（ACL 只允许当前用户与 SYSTEM、事件流带序号、错误不断连、`Shutdown` 走正常收尾），
并给引擎加了 `--no-hook`（IPC 验收专用：不装第二个钩子）。协议与验收判据见 [`docs/M2-IPC.md`](docs/M2-IPC.md)。

## M3a 做什么（已完成）

**动作插件化 + 参数界面由描述驱动**：

- 插件在 `Describe()` 里返回声明式 schema（8 种字段类型 + 必填/范围/正则等约束），界面据此渲染；
  引擎是插件的唯一宿主，**界面不加载插件程序集**，目录经 IPC 下发（[ACTION-UI.md](docs/ACTION-UI.md)）；
- **宿主零内置动作知识**：`text` / `open_app` / `key_map` 是 `plugins\` 下的普通插件（一个 DLL 一个功能），
  界面与引擎里搜不到任何动作 id（ADR [0007](docs/adr/0007-schema-driven-action-ui.md)）；
- 配置升到 **v4**：参数是类型化 JSON，`engine.json` 变成索引 + 每个顶层一个 `presets\*.json`
  （[CONFIG-COMPAT.md](docs/CONFIG-COMPAT.md)）；
- 输入路径补齐：序列宏的 leader 先扣住再决定（无匹配/松开/超时则回放）、热键录制改由引擎在钩子上做
  （ADR [0008](docs/adr/0008-input-interception-and-recording.md)、[HOTKEY-INPUT.md](docs/HOTKEY-INPUT.md)）；
- 验收：[M3A-ACCEPTANCE.md](docs/M3A-ACCEPTANCE.md)（含逐条决策、实测证据与未做清单）。

## 目录

```
src/Kmt.Contracts        插件契约（动作描述/参数）+ IPC 消息契约
src/Kmt.Core             纯领域逻辑（可单测，零 Win32 / 零 UI）
src/Kmt.Infrastructure   Win32 互操作、钩子宿主、插件宿主、动作执行器、IPC 管道、配置存储
src/Kmt.Engine           引擎 exe（常驻、托盘、日志计数、插件宿主、IPC 服务端）
src/Kmt.App              界面 exe（三栏；右栏按插件描述渲染）
src/Kmt.Plugins.Text      文本插件 text
src/Kmt.Plugins.OpenApp   打开程序插件 open_app
src/Kmt.Plugins.KeyMap    按键映射插件 key_map
src/Kmt.Plugins.Web       网址插件 open_url（仓库里最小的完整插件）
src/Kmt.Plugins.Shell     执行 PowerShell 插件 powershell
src/Kmt.Plugins.WindowTopmost  窗口置顶插件 toggle_topmost（唯一个 net8.0-windows）
packaging/plugins-template     未编译的插件工程模板（随包进 plugins\_template\）
tests/Kmt.Core.Tests     单元测试（263 个用例，零依赖 runner）
tests/Kmt.TestPlugin     测试插件（坏插件形态 + 超时/熔断/校验用例的靶子）
tests/Kmt.Stability.Harness  压测 + IPC 验收 + 配置/插件/布局自测
```

## 日志

两个进程（引擎、界面）各写一份日志，落在同一个目录：`…\KeyboardMacroTool\logs\`（`--config-dir` 指定别的目录时跟着走）。

| 文件 | 谁写 | 内容 |
|---|---|---|
| `engine-yyyyMMdd.log` | 引擎 | 启动/停止、钩子安装与重装、配置应用、触发、慢回调、清理记录 |
| `app-yyyyMMdd.log` | 界面 | 连接与握手、保存被拒、刷新异常、界面线程未处理异常（带堆栈） |

**自动清理**（两项策略同时生效，任一超限即清理，界面上「高级 / 诊断」里可改、写进 `engine.json` 的 `settings`）：

| 设置 | 默认 | 0 的含义 |
|---|---|---|
| `logRetainDays` | 7 天 | 不按天数清理 |
| `logMaxMB` | 20 MB | 不按占用清理 |

几条刻意定死的规则：

- **各清各的**：引擎只删 `engine-*.log`，界面只删 `app-*.log`，共用一个阈值，互不删对方文件（没有跨进程删除竞争）；
- **当天那份永远不删**：它正在被追加写；它自己就超上限时只在日志里记一条 WARN，第二天滚动后自动处理；
- **改完立即生效**，最迟 30 秒内清理一次（不必重启引擎）；
- 单个文件删不掉（被占用/无权限）只跳过并计数，不中断整轮。

清理逻辑的**判定**是 `Kmt.Core` 里的纯函数（`LogCleanupPlanner.Plan`），真实删除由两个进程各自的 IO 层做 —— 所以"删哪些文件"这条可以由单元测试逐条钉住。

## 版本约定

版本号唯一来源是 [`Directory.Build.props`](Directory.Build.props) 的 `<Version>`。本仓库使用自己的版本线，从 `0.1.0` 起。
