# 0.2.0 需求与边界（引擎底层重做）

> 本文件是 0.2.0 的**范围契约**：进什么、不进什么、凭什么算做完。
> 需求来源：`OPTIMIZATION-0.1.5.md`（0.1.5 引擎本体的静态审查 + 本机只读运行数据）为骨架，
> 加上对 `ROADMAP.md` / `CHANGELOG.md` 的通读（里程碑已收尾，只剩三条遗留，本次不纳入）。
> 冻结方式：`/grill-me` 会话逐条确认后定稿。

## 一、性质与不变量

| 项 | 结论 |
|---|---|
| 版本号 | **0.2.0**（存在可见契约变化：新增字段/事件、计数口径修正；且 0.1.6 这个号已被提权实验占用过） |
| 形态 | **就地重构**：保留现有分层与全部单测，按层推进，每层跑通并验收后再下一层 |
| 运行权限 | **始终 asInvoker 普通权限**（提权会破坏"钩子收得到按键"这个前提） |
| IPC 协议 | **协议版本保持 4 不变**，只做字段加法（握手是严格相等，一升版旧 UI 就被降级只读） |
| 插件接口 | **零改动**：`IActionContext` / `IMacroAction` / `ITriggerReleaseAction` / `IActionTimeoutBudget` / `IPluginModule` 一个成员都不加 |
| UI | **源码零改动**；行为上会感知三点差异（都不是破坏）：`stateResets` 口径 = 两新计数之和、`HOOK_RECOVERED` 变少、托盘多一个「重启引擎」 |
| 默认值 | **一个都不改**（前台轮询仍 300 ms、探针仍不注入） |

## 二、范围（25 项 + M 类 4 项低成本）

### A 量具（3）
| 项 | 内容 | 落点 |
|---|---|---|
| A0 | `ProcessMetrics.Sample()` 从不 `Refresh()`，内存数只报真实值的约四成 | 层 1 |
| A1 | `Stop()` 记账排在清理之后 + 标记被写回 → 6 场重复记账、累计虚高 82.1 h | 层 2 |
| A2 | 慢回调只有总耗时，426 ms 那种无从归因 | 层 1（分段 5 段 + GC 次数） |

### L 热路径（5）
| 项 | 内容 | 落点 |
|---|---|---|
| L1 | `SendInput` 在钩子回调里执行（回放） | 层 4 |
| L2 | 每键 2 次 user32 + 一次取锁 | 层 4 |
| L3 | 诊断环里塞拼好的字符串 | 层 4 |
| L4 | 回调里取 `DateTime.Now.Ticks` 墙钟 | 层 4 |
| L5 | 同一次按键取 2–3 次 `MonotonicClock` | 层 4 |

### R 资源（7）
| 项 | 内容 | 落点 |
|---|---|---|
| R1 | 每 5 秒两次整份同步落盘 | 层 5（标记节流到 ~30 秒；状态直写 UTF-8） |
| R2 | 每个 `WM_INPUT` 一次 `AllocHGlobal/FreeHGlobal` | 层 5 |
| R3 | 零订阅者时 IPC 事件仍 parse + clone | 层 5 |
| R4 | 三个后台线程空转唤醒 ≈12 次/秒 | 层 5（粘性信号 + 无限等待） |
| R5 | 日志 `Drain` 每批新建 `StringBuilder` + 每批 `Flush` | 层 5 |
| R6 | 每 5 秒枚举线程（空闲分配主因） | 层 5（30 秒一档） |
| R7 | 前台轮询默认 300 ms | **已是配置项**（`settings.foregroundPollMs`），本次不改默认值 |

### S 稳定性（10）
| 项 | 内容 | 落点 |
|---|---|---|
| S1 | 计划内重装被当成"被系统摘除"（≈300 次误报气泡） | 层 2 |
| S2 | 首装失败被记成自愈，且启动仍报成功 | 层 2 |
| S3 | 输入线程抛一次异常就永久失守 | 层 3（限频重建） |
| S4 | 看门狗探测二态（锁屏与权限不足混成一个 `false`） | 层 3（三态） |
| S5 | 三个定时器回调裸调用 | 层 3 |
| S6 | `stateResets` 混计 + `keyUpsWithoutDown` 的 Alt+Tab 成因 | 层 2 |
| S7 | 回放注入失败让被扣的键永久卡住 | 层 3 |
| S8 | 无进程级兜底 + 三个说谎字段（`pluginLoadFailures` 恒 0、`logRetainDays` 假开关、丢行只记 1） | 层 3 |
| S9 | 会话标记非原子写 + PID 复用误判 | 层 3 |
| S10 | **一键重启（本次新增）**：卡住时从托盘真·重启进程 | 层 3 |

### M 可维护性（只做 4 项低成本）
- 定时器统一回收（0.1.5 漏了 `_foregroundTimer`）
- M2 注释与实现对齐（无产出点的日志标签、"回调里绝不写日志"的例外、"M1 只判定不执行"）
- M3 计数口径补字段（`hookPlannedReinstalls` 进历史/IPC；`stateResets` 拆分进历史）
- M4 `PresetResolver` 标注"仅供 UI 预览，不代表引擎行为"
- **M5（假开关）/ M6（模板重复）只登记不动**；配置里无效的 `elevate` 字段归 M5

## 三、每层门禁

- `tools\dotnet.ps1` 构建 **0 警告 0 错误**
- 单元测试全绿（0.1.5 的 244 例 + 本轮新增）
- 九段常驻自检全绿：`selftest` / `layout` / `store` / `plugins` / `catalog` / `metrics` / `seams` / `history` + 单元测试

## 四、判据（可量化）

| 项 | 判据 |
|---|---|
| A0 | 同刻 `status.json.privateBytes` 与 `Get-Process` 的 `PrivateMemorySize64` 差 < 1 MB。**比较必须在状态文件刚写完的瞬间做**：文件最多滞后一个写入周期（默认 5 s），间隔几秒再读会看到 1–3 MB 的差 —— 那不是缓存旧值，而是这几秒里进程又分配了几 MB（实测：写入瞬间差 0 / 868 / 932 KB；隔几秒读是 1.5–3.1 MB） |
| A1 | `soak-history.jsonl` 中 `startedAt` 重复组 = 0；连续短档跑多次每次只增一行 |
| A2 | 慢回调日志行带分段与 GC 次数；`maxCallbackMicros` 语义不变 |
| S1 | `grep HOOK_RECOVERED` 行数 == `status.json.hookReinstalls` |
| S6 | `stateResets` 与 `keyUpsWithoutDown` 脱钩；Alt+Tab 场景后者不增 |
| S7 | 注入失败只入计数与 `lastError`，被扣键不卡住 |
| S10 | 托盘点一次 → 旧实例落账 `endedBy=用户重启` + 新实例 `ENGINE_READY`；历史恰好 +1 行；`uptime` 归零；无卡键 |
| L1 | 回放不在回调内执行；`maxCallbackMicros`/`slowCallbacks` 相对改前下降 |
| R1 | `status.json.writtenAt` 仍 5 秒档；会话标记 `updatedAt` 约 30 秒档 |
| 长挂 | `privateBytes` 与 `gcHeapLiveBytes` 24 小时增量 < 5 MB（这一版起才第一次可信） |

## 五、明确不做

拆 `EngineHost` 文件、模板去重（M6）、改 GC 模式、`TrimWorkingSet`、注入探针、
改 `TriggerEngine` 判定顺序与"最长优先"结算、改 IPC 分层与手拼 JSON、改插件加载策略、
升 IPC 协议版本、加 IPC 命令、改插件接口、进程内软重启、重启的命令行入口与独立安装项、
引擎自动提权/权限观测字段（`isElevated`）、让配置里无效的 `elevate` 字段生效、
ROADMAP 遗留 3 项（leader 抢占边界的 Core 信号 / 远程桌面看门狗 / v1 剪贴板文本块）。

## 六、已知局限（如实登记）

1. **S10 的强杀路径**没有机会把 leader 扣住的键还给系统 —— 可能留下一个卡住的键，
   再按一次那个键即恢复（正常退出路径会正常归还）。
2. **托盘与引擎同进程**：真卡到 UI 线程不响应时，托盘的「重启引擎」也按不动，只能任务管理器。
3. 层次顺序与实现细节以各层提交信息为准；本文件只约束范围与判据。
