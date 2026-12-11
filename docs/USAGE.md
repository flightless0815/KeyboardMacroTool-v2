# 功能清单与启动参数（验收用手册）

这份文件回答两个问题：**现在已经能做什么**、**怎么把它跑起来并验收**。
按模块列，每条都写清"在哪里实现 / 怎么验证"；参数一律以代码与脚本里的真实定义为准。

- 分片与验收结论：[M1](M1-ACCEPTANCE.md) / [M2b](M2B-ACCEPTANCE.md) / [M3a](M3A-ACCEPTANCE.md)
- 专项说明：[HOTKEY-INPUT.md](HOTKEY-INPUT.md)（输入与录制）、[ACTION-UI.md](ACTION-UI.md)（参数界面）、
  [PLUGIN-AUTHORING.md](PLUGIN-AUTHORING.md)（写插件）、[CONFIG-COMPAT.md](CONFIG-COMPAT.md)（配置格式）、
  [M2-IPC.md](M2-IPC.md)（协议）、[ARCHITECTURE.md](ARCHITECTURE.md)（结构真源）

---

## 一、总览：现在有哪几个东西

| 东西 | 说明 | 怎么起 |
|---|---|---|
| `Kmt.Engine.exe` | **常驻引擎**：装键盘钩子、判定触发、执行动作、持有配置、宿主插件、IPC 服务端、托盘 | `dist\m3a\Kmt.Engine.exe`（或开发版 `src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe`） |
| `Kmt.App.exe` | **配置界面**（按需）：三栏编辑，通过管道读写配置 | `dist\m3a\Kmt.App.exe`；引擎没在跑时它会自己拉起引擎 |
| `plugins\*.dll` | **动作插件**：动作的实现与参数描述。没装插件引擎照常跑（宏只触发不执行） | 由 `tools\plugins.ps1` 装进引擎目录旁的 `plugins\`；发布时在 `dist\m3a\plugins\` |
| `tools\*.ps1` | **工具链**：构建、测试、发布、演示、挂机、各类验收 | 见 §四 |

两个进程的关系：引擎是**唯一写者**也是**插件唯一宿主**；界面从不加载插件、也不直接读写配置文件。

---

## 二、已经实现的功能（按模块）

### 2.1 配置与存储

| 功能 | 状态 | 在哪里 / 怎么验证 |
|---|---|---|
| 配置 v4 = `engine.json` 索引 + `presets/<顶层id>.json`（每个顶层自包含） | ✅ | `PresetFileLayout`；`tools\verify-config-compat.ps1` |
| 迁移链 v1(`macros.json`) → v2 → v3 → v4，**旧文件永不改写** | ✅ | `ConfigDocumentReader`/`ConfigMigration`；同上脚本 case 1/2 |
| 版本比引擎新 → **拒绝读取 + 只读**（绝不按"没有宏"处理，也绝不覆写） | ✅ | 同上 case 3 |
| 多文件**原子写**：全部 `.tmp` → 全部成功再替换；失败**回滚到写入前快照** | ✅ | `harness store` 自测（断言"磁盘一个字节没变"） |
| 备份：每次保存前整目录快照，名字唯一，最多保留 20 份；孤儿预设文件**移进备份**而不是删除 | ✅ | `harness store`；`backups\` 目录 |
| 索引里的 `file` 路径**钉死在配置目录内**（手改索引也读不到外面） | ✅ | `harness store`（"路径越界"用例） |
| 手改配置容错：参数读取一律容错（数字写成字符串也能读） | ✅ | `ActionParameters` 的 `Get*` + 单测 |
| 两层结构：顶层宏配置（preset）+ 应用套（app set，按前台进程自动切） | ✅ | 界面左栏；`PresetResolver` 单测 |
| 设置项：前台探测间隔、日志详细度/**清理策略（保留天数 + 占用上限）**/触发记录、按键与 Raw 追踪条数、**动作超时**、**熔断阈值** | ✅ | 界面"高级/诊断"折叠区；写进 `engine.json` 的 `settings` |

### 2.2 触发与热键（输入路径）

| 功能 | 状态 | 在哪里 / 怎么验证 |
|---|---|---|
| 全按触发（chord）与顺序触发（按住 leader 依次敲） | ✅ | `TriggerEngine`；单测一大组 |
| 部分匹配 / 严格匹配、序列超时（默认 3000ms，旧版死常量复活） | ✅ | `MacroEntry.Trigger`；单测 |
| **顺序宏的严格/宽松**：`允许非完全匹配` 对顺序宏同样生效 —— 严格＝从保持键按下起，按到任何不是"当前期待步骤"的普通按键就把这条宏**本次作废**（保持键、其它普通修饰键、长按重复不算；已凑齐的不作废；保持键松开/全部键松开/顺序超时清除）；宽松＝外来按键忽略、按序推进 | ✅ | `TriggerEngine.RejectStrictBreakers`；单测 6 条 |
| **互相重叠的顺序宏不让位就双触发**：完整敲 `comic`（`…+j+m+c+o+m+i+c`）只触发 comic，短的那条（`…+m+c`）在按下 `j` 时已被作废；只敲 `m,c` 立刻触发 MC | ✅ | `ContainedTriggerTests`（用真实配置的两条定义） |
| **让位判据＝"整段包含且窗口落在长宏当前进度上"**（不是前缀包含）：已凑齐的宏在有更长候选活着时先扣住，长的凑齐/挡它的那条死掉/松手/超时再按最长结算 | ✅ | `CompiledMacroSet.SequenceWindowsFor`；单测 |
| **全按宏的扣住与结算**：短的满足而更长候选还没被排除 → 先扣住，松开修饰键或更长候选被外来键排除时结算（旧实现只扣不结算，触发会丢） | ✅ | `TriggerEngine.PickPendingAll`/`PickFlushableAll`；单测 4 条 |
| **新建/录制的多步顺序宏默认严格**（`允许非完全匹配` 默认不勾），已经是老宏的不动 | ✅ | `PresetEditor.SetHotkey`；单测 3 条 |
| **重复键**（`copilot+p+n+p`）与**长序列**（除修饰键外 10 个以上） | ✅ | 单测 3 条；`docs/HOTKEY-INPUT.md` §「重复键与长度」 |
| **leader 先扣住再决定**：具体键（Copilot/F23）按下即扣住；命中则整组吞掉；无匹配/全松开/空闲 5 秒则**回放** | ✅ | `LeaderHoldSession`；单测 7 条 + 真机清单 |
| 只延迟"具体键"，Ctrl/Shift/Alt/Win 立即放行（避免注入被丢时丢字符） | ✅ | `KeyCatalog.IsPlainModifier`；单测 |
| 吞键（`屏蔽原热键`）与"成对吞键"（只吞自己吞过按下的键的 up） | ✅ | `InputHost`；需 `--allow-swallow` |
| 热键**录制**：按下第一个键开始、全部松开结束、Esc 取消；录制期间吞掉所有按键 | ✅ | `HotkeyRecordingSession`；界面「录制热键」 |
| 热键文本规范化（修饰键前置、左右折叠成通用写法）与解析容错（全角冒号、大小写） | ✅ | `HotkeyText`/`HotkeyParser`；单测 |
| 忽略注入按键（默认），避免自触发与工具间互触发 | ✅ | `--allow-injected` 才接受；压测用 |

### 2.3 动作与插件

| 功能 | 状态 | 在哪里 / 怎么验证 |
|---|---|---|
| 插件契约（只引用 `Kmt.Contracts`）：描述 / 校验 / 归并旧参数 / 执行 | ✅ | `IPluginContract.cs`；`docs/PLUGIN-AUTHORING.md` |
| 插件宿主：只扫**程序目录下 `plugins\*.dll`**，collectible 加载上下文，`Kmt.Contracts` 解析到宿主副本，留 SHA256 | ✅ | `PluginHost`；`harness plugins` |
| 坏插件不拖垮引擎（版本不匹配 / 不是 .NET 程序集 / 构造抛异常 / 没有模块） | ✅ | 同上（用一个 DLL 放四种形态） |
| 动作目录（引擎是唯一真源，经 IPC 下发；**界面不加载插件**） | ✅ | `ActionCatalog`、`GetActions`/`Actions` |
| 动作执行：专用线程 + 环形队列，**执行前过 `Validate`**，超时（默认 2s）、连续失败熔断（默认 5 次，会话内） | ✅ | `ActionExecutor`；`harness plugins` |
| 试运行（不写配置、不改宏状态），插件可声明 `AllowTryRun=false` | ✅ | `TryRunAction`；界面「测试动作」 |
| 原来的三个内置动作（现在是三个独立插件，**一个 DLL 一个功能**）：`text`（多行文本）、`open_app`（每行一个目标，`路径\|参数`）、`key_map`（映射到某个按键） | ✅ | `Kmt.Plugins.Text` / `Kmt.Plugins.OpenApp` / `Kmt.Plugins.KeyMap`；`harness catalog` |
| `key_map` 的两种语义：**单击**（默认，敲一下目标，适合 `ctrl+c`）、**按住穿透**（勾上 `hold`：按住触发键期间目标键一直按住，松开才抬起 —— `Ralt`→`Rctrl` 这类**改键**） | ✅ | ADR [0009](adr/0009-hold-through-key-mapping.md)；`harness catalog` 的 `HoldMappingSemantics` |
| 按住语义的收尾：触发键抬起回调插件放开；配置重载 / 引擎停止 / 钩子失效时**兜底放开**（绝不留下按住的键） | ✅ | `TriggerHoldRegistry`、`EngineHost.ReleaseHeldTriggers`；真机清单 §4.2 |
| 网址插件 `open_url`（用系统默认浏览器打开网址；也是仓库里**最小的完整插件**，写自己的插件时照它改） | ✅ | `Kmt.Plugins.Web` |
| 旧参数归并（`launches` 数组 / 转义 JSON 文本 / `path`+`args` → 每行一个目标） | ✅ | 插件 `Normalize`；`harness catalog` 5 条断言 |
| 动作 id 不在目录里 → 不执行、记日志、参数**原样保留** | ✅ | `ActionExecutor.Execute`；`harness catalog` |
| **M3b 三个动作**：`toggle_topmost`（前台窗口置顶 + 可配颜色边框，按窗口真实状态切换）、`powershell`（隐藏执行脚本，脚本/stdout/stderr/退出码或 timeout 写 `<配置目录>\powershell_last.log`）、`toggle_all`（全局「启用宏」开关，**引擎原生动作**：不发 DLL 但同样进目录） | ✅ | `Kmt.Plugins.WindowTopmost`、`Kmt.Plugins.Shell`、`Kmt.Engine/NativeActions.cs`；`harness catalog`（形状 + 真跑 + 自建窗口两向）与 `harness plugins`（原生动作端到端） |
| **动作自带超时**（`IActionTimeoutBudget`）：慢动作按参数声明预算，宿主取 `max(全局, 声明)`；**这类超时不计入熔断**（日志与失败事件照发） | ✅ | `ActionExecutor.RunOnce`；ADR [0011](adr/0011-engine-native-actions.md)；`harness catalog` 两条断言 |
| 插件也能拿到**引擎实际在用的配置目录**（`IActionContext.DataDirectory`） | ✅ | `IPluginContract.cs`；`docs/PLUGIN-AUTHORING.md` |
| 扩展材料随包发出：`plugins\README.md`（简版指引）、**`plugins\_template\`（未编译的插件工程模板，包内可直接 `dotnet build`）**、包根 `PLUGIN-AUTHORING.md`（完整指引） | ✅ | `packaging\`、`tools\pack.ps1`；`harness catalog` 断言每个插件恰好 1 个动作 |

### 2.4 配置界面（`Kmt.App`）

| 功能 | 状态 | 在哪里 / 怎么验证 |
|---|---|---|
| 三栏：左（顶层配置 + 应用套）、中（宏列表）、右（编辑区）；顶栏保存/重载/未保存计数 | ✅ | `harness layout` + `tools\verify-ui.ps1` |
| 宏列表：分组（单层）、搜索（名称/热键/动作/参数）、仅当前应用套、启用/停用、整组启停、新建/复制/删除 | ✅ | 同上 |
| 右栏**按插件描述渲染参数**（8 种字段类型 → 控件：文本/多行/整数/布尔/枚举/热键/颜色/文件路径） | ✅ | `ActionFormRenderer`；`harness layout` 八种类型各渲染一遍 |
| 动作下拉来自引擎下发的目录；动作不在目录里 → **只读展示参数**并标注 | ✅ | 同上；`docs/ACTION-UI.md` |
| **必填缺项拦住保存**（聚焦该字段并说明原因）；格式问题只提示 | ✅ | `MacroEditorPane.ValidateForSave`；`harness layout` 规则断言 |
| 「测试动作」按钮 → 引擎试运行一次，结果进状态栏 | ✅ | 界面右栏；`TryRunAction` |
| 插件目录为空 → **弹一次**提示"动作参数暂不可编辑，其余功能正常使用"（未连接时**不**弹） | ✅ | `MainForm.ShowCatalogEmptyNotice`；`harness layout` 规则断言 |
| 状态栏：连接状态、修订号、当前顶层/应用套、前台进程、钩子是否在装、**动作/插件计数**、事件流（最近 20 条）、「打开日志目录」「打开插件目录」「立即刷新」 | ✅ | 界面左侧栏 |
| 状态行即时提示（录制状态与结果、保存被拒原因） | ✅ | 同上 |
| 定时刷新**绝不覆盖未保存的草稿**（这条坏掉的表现是"改什么都留不住"） | ✅ | `MainForm.ShouldReloadDraft`；`harness layout` 三条规则断言 |
| **刷新分两级**：选条目只重绑右栏（中间列表、左树、状态栏设置区都不重建）；列表走**差量同步**（同一行还是那个 `ListViewItem` 实例）；左树在前台变化时只更新"✔ 生效中"标记 | ✅ | ADR [0010](adr/0010-ui-refresh-levels.md)；`harness layout` 的"选择不得重建列表"回归 |
| **匹配框输入不被任何刷新覆盖**：输入期间前台事件/定时刷新都不改写它；未提交输入算"有改动"（跳过引擎覆盖）；失焦/切条目自动提交回**当时**那个应用套 | ✅ | ADR [0010](adr/0010-ui-refresh-levels.md)；`harness layout` 的防丢字回归 |
| **「选择进程…」**：枚举正在运行的进程（默认只列有可见窗口的），支持搜索、点列头排序、多选追加进匹配；default 应用套下禁用 | ✅ | `ProcessPicker`；`harness layout`（对话框布局 + 搜索 + 排序比较） |
| **中间栏多选**：Ctrl 点选切换、Shift 连选、右键「全选（可见）/反选（可见）」；右栏始终加载**最后点的那条**（焦点行），批量操作作用于整批选中、右栏表单只改焦点那一条；摘要行写明「已选中 N 条；右侧编辑：<宏名>」 | ✅ | `MacroListPane`；`harness layout` 的 `CheckMiddleListSelection`（21 条断言） |
| **拖动重排**：门槛＝搜索为空 + 分组＝全部 + 勾选「仅当前应用套」；落点是"丢在哪一行前面"（屏幕坐标 → 落盘下标），**视图排序生效时也能拖**（换算成那一行的落盘位置，松手后自动清排序） | ✅ | `MacroListPane.StoredDropTargetFromScreenPoint`；`harness layout` 的 `CheckDropIndex` |
| **分组可复用**：右栏「分组」下拉列出**整份配置用过的分组名**（跨应用套、去重排序），也可直接打新的；右键「设置分组…」在多选之后**作用于整批**（默认值取这批共同的分组） | ✅ | `PresetEditor.AllGroups` / `SetMacroGroup`；`harness layout` 的 `CheckGroupEditing` |
| **顶栏「启用宏」勾选框**：直接反映引擎的全局开关状态（不写配置、只在本会话内有效），点它＝切一次开关；与热键、托盘菜单三处状态一致 | ✅ | `MainForm.SwitchMacrosActive`；`harness layout` 的 `CheckMacrosActiveToggle` + `harness ipc` inproc 用例 |
| 单实例（同一 profile 只允许一个界面）；界面关闭不影响引擎 | ✅ | `Program.cs` 互斥量 |
| 引擎没在跑时由界面按需拉起（30 秒内只拉一次，避免拉一堆） | ✅ | `EngineConnection.LaunchEngine` |

### 2.5 IPC（引擎 ↔ 界面）

| 功能 | 状态 | 在哪里 / 怎么验证 |
|---|---|---|
| 命名管道，一行一条 JSON（UTF-8/LF），单行上限 1 MiB | ✅ | `IpcCodec`；单测（分帧/坏帧/超长行/非法 UTF-8） |
| 管道名与实例一一对应（`kmt-engine[-profile]`），可与挂机/验收并存 | ✅ | `IpcProtocol.PipeNameFor` |
| ACL 只允许 SYSTEM + 当前用户；连接上限 8；慢客户端只丢它自己 | ✅ | `PipeAcl`、`IpcPipeServer` |
| 握手与版本协商：版本不一致 → **只读降级**并说明原因（不掐连接） | ✅ | 单测 + `ipc` 用例 |
| 错误不中断连接（未知消息/坏帧/请求字段错 → 回 Error 并保留连接） | ✅ | 单测；只有连接超限与内部异常才断 |
| 写入路径：`ApplyChanges` 带 `baseRevision` 乐观并发；被拒时磁盘一个字节不动 | ✅ | `harness selftest` + `ipc` 用例 |
| 动作目录 / 试运行 / 热键录制（协议 v3 新增） | ✅ | `docs/M2-IPC.md` §5.10–5.12；`ipc --case protocol` |
| 事件流：触发、配置应用、前台变化、预设/应用套切换、动作失败、插件失败、录制结果 | ✅ | 状态栏事件流；`Subscribe` |
| 收尾：`Shutdown` 走正常收尾（卸钩子、写会话记录、清标记），并先广播 `EngineStopping` | ✅ | `ipc` 用例 + `verify-session-record.ps1` |

### 2.6 诊断与稳定性

| 功能 | 状态 | 在哪里 / 怎么验证 |
|---|---|---|
| 钩子在专用线程 + 自己的消息循环；回调零分配、不做 IO（触发记录走环形缓冲） | ✅ | `InputHost`；`harness stress` 的 p99/max 判据 |
| 存活判定：Raw Input 交叉验证（排除"钩子永远看不到"的无映射报文），被摘除即重装并清状态 | ✅ | `ChannelLiveness` 单测 13 条；`harness liveness/watchdog` |
| 状态文件（`status.<profile>.json`，默认 5 秒一写）：计数、钩子安装/重装、按键/Raw、触发、吞键、慢回调、动作/插件、前台、当前预设与应用套、IPC、最近错误 | ✅ | `report` 命令；`StatusSnapshot` |
| 心跳日志（默认 300 秒一行）——长跑里区分"没人用"与"进程已死" | ✅ | 引擎日志 `[HEARTBEAT]` |
| 会话记录 `soak-history.jsonl`：起止、时长、计数、结束原因；**未正常结束的会话下次启动按快照补记** | ✅ | `verify-session-record.ps1` |
| 日志分级与**清理策略**（按天数 + 按占用，可改、即时生效）、`--report` 摘要、`--verbose` 镜像到控制台 | ✅ | 引擎日志目录；`settings.logRetainDays` / `logMaxMB` |
| 托盘：存活指示、状态摘要（含重装次数）、打开日志、重新加载配置、宏配置子菜单、退出；重装时可见提示 | ✅ | 托盘右键；`--no-tray` 关闭 |
| 自启动：HKCU `Run` 指向**引擎**（界面不参与） | ✅ | `tools\autostart.ps1` |
| `--simulate-hook-drop` / `--simulate-shutdown` / `--simulate-foreground` 三个验收注入点 | ✅ | `acceptance.ps1`、`harness watchdog` |

### 2.7 工具链（`tools\`）

| 脚本 | 干什么 |
|---|---|
| `dotnet.ps1` | 构建入口（强制单 MSBuild 节点，本机环境必须走它） |
| `run-tests.ps1` | 六段常驻测试：212 单元 + 写路径自测 + 布局检查 + 配置存储 + 插件 + 动作插件 |
| `plugins.ps1` | 构建插件并把 DLL 装进 `plugins\`（默认引擎开发版目录，可 `-OutDirectory`） |
| `publish.ps1` | 发布到 `dist\<里程碑>\`（默认 `m3a`），并打印每个产物的 SHA256；`-SelfContained` 出免装 .NET 的版本 |
| `pack.ps1` | 打成**可以发给别人试用**的 zip：发布 + 使用者视角的 `README.md` + 启动脚本 + 演示配置，最后打印 zip 的 SHA256；**zip 只写到 `KeyboardMacroTool_v2_HistoryVersions\`**（构建区 `dist\` 不留包，临时目录打完即删；`-ZipRoot` 可改留档位置） |
| `demo-plugins.ps1` | 一键演示：引擎（带插件）+ 界面，跑在**真实配置的副本**上；可按热键看动作真的执行 |
| `soak.ps1` | 长时间挂机（默认冻结产物 + 测试配置目录；支持 `-AttachOnly` / `-Detach`） |
| `soak-config.ps1` | 生成挂机用的测试配置（真实宏 + 练习宏，放独立目录） |
| `verify-config-compat.ps1` | 配置兼容：v1→v4 迁移、v3 升级、坏配置只读保护 |
| `verify-ipc.ps1` | IPC 端到端（起一个 `--no-hook` 实例，跑全部用例 + 对比挂机计数不受干扰） |
| `verify-ui.ps1` | 界面人工清单（隔离配置目录；`-FromDist` 用发布产物） |
| `verify-real-hotkeys.ps1` | 用真实配置逐条注入热键，核对"每条启用的宏都能触发" |
| `acceptance.ps1` | M1 完整验收：压测 + 看门狗自愈 + 卡键恢复 |
| `verify-watchdog-fix.ps1` / `verify-session-record.ps1` | 两个定向回归（存活判定误判、关机落账） |
| `measure-many-macros.ps1` / `probe-foreground.ps1` | 上百条宏时的回公开销测量 / 前台探测排查 |
| `autostart.ps1` | 自启动项的安装 / 移除 / 查看 |

**当前待办与阶段计划**见 `docs/ROADMAP.md`。已落地的：输入语义的"多条宏互相包含"（严格/宽松 + 让位）、
保存时提示重复触发、列头排序与 `#` 列、拖动重排、右键菜单与多选批量、分组下拉与批量设分组、
开机自启动与旧版本残留清理，以及 **M3b 的三个动作**（窗口置顶 / 全局宏开关 / 执行 PowerShell，0.1.3）；
**鼠标录制/回放（M4）已取消**（2026-09-23 决定，`mouse_playback` 的参数继续只读保留）；
其余待办（含进程守护、v1 剪贴板文本块导入导出）见 ROADMAP 第五节。

---

## 三、启动参数

### 3.1 引擎 `Kmt.Engine.exe`

**默认行为**：`--profile default`、配置目录 `%ProgramData%\KeyboardMacroTool`、状态文件每 5 秒一写、
心跳每 300 秒一行、**不吞键**、**忽略注入按键**、插件目录 = 程序目录下 `plugins\`。

| 参数 | 默认 | 什么时候用 |
|---|---|---|
| `--report` | — | 只看摘要就退出（读状态文件，不启动引擎） |
| `--profile <名称>` | `default` | 并存实例（挂机/验收/测试各一个）；决定状态文件名、单实例互斥名、管道名 |
| `--config-dir <路径>` | `%ProgramData%\KeyboardMacroTool` | 用副本配置做验收（**强烈建议**：别拿真实配置试迁移） |
| `--duration <秒>` | 无限 | 跑一会儿就自动退出（冒烟、验收脚本用） |
| `--status-interval <秒>` | 5 | 状态文件写入间隔（越小越及时，越费 IO） |
| `--heartbeat <秒>` | 300 | 心跳日志间隔；0 关闭 |
| `--no-tray` | 关（即**有**托盘） | 挂机/压测用（无人值守） |
| `--allow-swallow` | **关** | **要用 leader 延迟/回放与「屏蔽原热键」就必须开** |
| `--allow-injected` | 关 | 压测时接受注入按键（`harness stress` 需要它） |
| `--plugins-dir <路径>` | 程序目录下 `plugins\` | 验收/排查时换插件目录 |
| `--no-plugins` | 关 | 完全不加载插件（宏照常触发与计数，但不执行动作） |
| `--no-hook` | 关 | **不装钩子**：只做配置与 IPC（IPC 验收专用；不给 profile 时自动用 `ipc-test`） |
| `--no-ipc` | 关 | 不启动管道服务端（挂机可关，少一个线程） |
| `--log-keys <条数>` / `--log-raw <条数>` | 0 | 记录前 N 个按键 / Raw Input 事件原始键码（排查"热键按不出来"与"钩子静默"） |
| `--no-trigger-log` | 关（即**会**记触发） | 压测时量纯净回调开销 |
| `--verbose` | 关 | 日志同时打到控制台 |
| `--simulate-hook-drop <秒>` | — | 验收：届时摘钩不重装，验看门狗自愈 |
| `--simulate-shutdown <秒>` | — | 验收：届时模拟系统关机，验关机也落账 |
| `--simulate-foreground <名字[,名字…]>` | — | 验收：假装前台进程按序列变化（`none` = 这一拍没有前台窗口） |

### 3.2 界面 `Kmt.App.exe`

| 参数 | 默认 | 说明 |
|---|---|---|
| `--profile <名称>` | `default` | 连哪个实例（管道名与单实例名都由它决定） |
| `--engine <路径>` | 界面同目录下的 `Kmt.Engine.exe` | 引擎没在跑时用它拉起（开发版目录里没有引擎 exe，所以要显式给） |
| `--config-dir <路径>` | 无 | 转交给它拉起的引擎（验收时把两边对齐；界面自己不读配置文件） |

### 3.3 配置里的 `settings`（影响行为，改完保存即生效）

| 键 | 默认 | 作用 |
|---|---|---|
| `activePresetId` | 第一个顶层 | 当前生效的顶层宏配置 |
| `foregroundPollMs` | 300 | 前台进程探测间隔（100–5000；按键时另有一次即时核对） |
| `actionTimeoutMs` | 2000 | 单个动作的执行超时（200–30000） |
| `pluginFailureThreshold` | 5 | 同一插件连续失败多少次后会话内熔断（1–50） |
| `logTriggers` / `logVerbose` | true / false | 是否记录每次触发 / 详细日志（详细度需重启引擎） |
| `logRetainDays` / `logMaxMB` | 7 / 20 | 日志清理：按天数 + 按占用，两条同时生效；`0` = 关掉该条（见 3.3b） |
| `traceKeyCount` / `traceRawCount` | 0 | 等价于 `--log-keys` / `--log-raw` |

### 3.3b 日志清理（按天数 + 按占用）

引擎与界面各写一份日志（`logs\engine-*.log` / `logs\app-*.log`），清理规则两边一致：

- **各清各的**：引擎只删自己的前缀，界面只删自己的前缀，共用同一组阈值；最坏总占用约为 2 × `logMaxMB`。
- **按天数**：最后写入时间早于「今天 − `logRetainDays`」的文件删掉；`0` = 不按天数清理。
- **按占用**：本前缀总量超过 `logMaxMB` 时，从最旧的非当天文件开始删，删到不超为止；`0` = 不按占用清理。
- **当天那份永不删**（它正在写）；它自己就超上限时只在日志里记一条 WARN，第二天滚动后自动处理。
- 触发时机：进程启动先清一次，之后写日志触发 + 30 秒节流；界面里改设置**立即生效**（引擎不再要求重启）。
- 界面「高级 / 诊断」底部有一行只读文本，显示两个进程各自的占用与上次清理删了几个/释放多少。

### 3.4 常用脚本参数（只列你会用到的）

| 命令 | 关键参数 |
|---|---|
| `run-tests.ps1` | `-Acceptance`（追加跑 M1 压测验收）、`-AcceptanceCount <次数>`（默认 1000） |
| `plugins.ps1` | `-Configuration Debug\|Release`、`-OutDirectory <目录>`、`-Quiet` |
| `publish.ps1` | `-Configuration Release`、`-Milestone m3a`、`-DistRoot <目录>` |
| `demo-plugins.ps1` | `-AllowSwallow:$false`（不吞键）、`-NoUi`（只起引擎）、`-KeepConfig`（复用上次副本）、`-AutoStopSeconds <秒>`（非交互）、`-TraceKeys <条数>`（抓原始键码） |
| `verify-ui.ps1` | `-FromDist`（用 `dist\m3a`）、`-Keep`、`-ConfigDir <目录>`、`-WaitSeconds <秒>` |
| `verify-ipc.ps1` | `-Profile ipc-test`、`-TimeoutSeconds 15`、`-KeepEngine` |
| `verify-config-compat.ps1` | `-Source <macros.json>`、`-SkipRealConfig`、`-WorkRoot <目录>` |
| `verify-real-hotkeys.ps1` | `-ConfigDir <目录>`、`-Count 10`、`-TraceKeys 0` |
| `soak.ps1` | `-Hours 72`、`-ConfigDir <目录>`（默认测试配置目录）、`-EngineExe <路径>`、`-AttachOnly`、`-Detach`、`-NoTray` |
| `acceptance.ps1` | `-Count 10000`、`-SkipStress`/`-SkipWatchdog`/`-SkipStuckKey`、`-PartialFixture`、`-HookDropDelay 8` |
| `autostart.ps1` | `-Install`、`-Remove`、`-Status`、`-Profile soak`、`-ConfigDir <目录>` |
| `soak-config.ps1` | `-Target <目录>`、`-NoExercise`、`-PrefixMacros 100`、`-Force` |

### 3.5 稳定性/验收工具 `Kmt.Stability.Harness.exe`

```
Kmt.Stability.Harness.exe <命令> [选项]

verify      检查引擎是否在跑、钩子是否就绪、是否允许注入（读状态文件）
stress      注入 N 次热键，校验"触发次数 = 注入次数"，汇报回调耗时与重装
watchdog    等看门狗发现钩子失效并自愈，随后复测一轮
liveness    回归：反复"空闲 N 秒 → 敲一次键"，健康钩子不得被误判重装（--manual 用真人按键）
stuckkey    制造"丢 keyup"的卡键风险，验证状态恢复
selftest    进程内托管引擎，跑写路径自测（写入/拒绝/切换/磁盘是否被动过）
layout      进程内构造真界面，检查布局（重叠/零尺寸/越界）+ 八种字段类型与三条规则
store       配置存储自测（v4 拆分、原子写失败回滚、备份与孤儿文件）
plugins     插件宿主与执行器自测（坏插件/超时/熔断/执行前校验/试运行）
catalog     内置与网址插件自测（目录形状/校验/旧参数归并/执行/状态文件计数）
ipc         真命名管道 IPC 用例（--case protocol 是进程内版本）
report      打印运行摘要（读状态文件）

选项：--config-dir <路径> --profile <名称> --case <名称> --count <次数> --gap <毫秒>
      --hold <毫秒> --timeout <秒> --hotkey <文本> --sequential --relaxed --manual
      --idle <秒> --stuck-key <按键>
```

退出码：`0` 通过、`1` 不通过、`2` 用法/未构建、`3` **结论无效**（`stress`/`liveness` 遇到环境干扰）。

---

## 四、验收运行手册（照着做就行）

### 4.1 不需要真键盘（我可以代跑，也随时可复现）

| 想验什么 | 命令 | 期望证据 |
|---|---|---|
| 代码整体健康 | `powershell -File tools\run-tests.ps1` | 六段全绿：212 单测 / WRITE SELF-TEST / LAYOUT CHECK / CONFIG STORE / PLUGINS / CATALOG |
| 配置兼容与只读保护 | `powershell -File tools\verify-config-compat.ps1` | `CONFIG-COMPAT: PASS`（约 20 条断言） |
| 发布产物可用 | `powershell -File tools\publish.ps1` | `dist\m3a\` 打印产物哈希；`plugins\` 里两个插件 |
| 发布产物真的加载它旁边的插件 | `dist\m3a\Kmt.Engine.exe --no-tray --no-hook --no-ipc --profile m3a-smoke --config-dir .tooling\m3a-smoke --duration 4 --heartbeat 0` 然后看状态文件/日志 | 日志两条 `[PLUGIN] … 已加载`；状态 `actionCount=4 / pluginCount=2`；插件目录 = `…\dist\m3a\plugins` |
| 给别人试用的包 | `powershell -File tools\pack.ps1`（对方没装 .NET 8 就加 `-SelfContained`） | `..\KeyboardMacroTool_v2_HistoryVersions\KeyboardMacroTool-<版本>.zip` + SHA256（`dist\` 下不留包）；解压后双击 `start-engine.cmd` / `start-ui.cmd` 即可 |
| 上百条宏时的开销 | `powershell -File tools\measure-many-macros.ps1` | 每次按键的判定开销与 p99 |

### 4.2 需要真键盘（请你跑；都是隔离环境，不动真实配置）

| 想验什么 | 命令 | 期望结果 |
|---|---|---|
| **界面 + 参数表单**（M3a 主项） | `powershell -File tools\verify-ui.ps1`（或 `-FromDist`） | 右栏按插件描述渲染三种形态；清空必填项按 Ctrl+S **被拒**并聚焦；「测试动作」有结果；状态栏有动作/插件计数 |
| **动作真的执行 + 输入语义** | `powershell -File tools\demo-plugins.ps1` | 按住 Copilot+m、c → 不弹系统窗口且宏触发；**单独按一下 Copilot → 原生 Copilot 照常弹出**；按住 Copilot 再按无关键 → 两个键都还给系统；录制多键序列（含重复键）成功 |
| **改键（按住穿透）** | `powershell -File tools\demo-plugins.ps1` → 界面里选一条 `key_map` 宏，把目标填成 `Rctrl`、勾上「按住穿透」、保存 | 见下面「改键怎么验」 |
| **界面刷新与「选择进程」** | `powershell -File tools\demo-plugins.ps1` | 中间栏连续切换条目无可感知闪烁；在「应用套匹配」里连续输入的同时切窗口/等定时刷新，文本一字不丢（切条目或失焦会自动提交）；「选择进程…」能搜、点列头能排序、多选「添加」后匹配立即更新 |
| 每条启用的真实宏都能触发 | `powershell -File tools\verify-real-hotkeys.ps1 -ConfigDir "$env:ProgramData\KeyboardMacroTool"`（不给 `-ConfigDir` 时默认用 `.tooling\config-compat\real` 那份副本） | 逐条注入并核对触发；不动的宏会列出来 |
| M1 压测 + 自愈 + 卡键 | `powershell -File tools\acceptance.ps1 -Count 2000` | 触发=注入、钩子未漏看、看门狗自愈、卡键可恢复 |
| 存活判定误判回归 | `powershell -File tools\verify-watchdog-fix.ps1 -Manual` | 空闲后首次按键不重装（抑制计数增长才有效） |
| 关机落账 | `powershell -File tools\verify-session-record.ps1` | 模拟关机后 `soak-history.jsonl` 多一条、结束原因正确 |
| IPC 端到端（真命名管道） | `powershell -File tools\verify-ipc.ps1` | 全部用例 PASS；挂机计数不受干扰；状态文件含动作/插件字段 |
| 长时间挂机 | `powershell -File tools\soak.ps1 -Hours 72 -Detach`（先 `tools\soak-config.ps1` 生成测试配置） | `hookReinstalls=0`、慢回调≈0、Raw 不反超钩子（判读见 M1 文档 §三/§九） |
| 开机自启 | `powershell -File tools\autostart.ps1 -Install`（`-Status` 查看、`-Remove` 卸载） | `HKCU\...\Run` 里有 `KmtEngineSoak`，指向 `dist` 产物 + `--config-dir …\soak` |

#### 改键怎么验（`Ralt` → `Rctrl`）

拿记事本就能验，不需要额外工具：

1. `powershell -File tools\demo-plugins.ps1`，在界面里选中那条 `key_map` 宏（例如 `reset`，触发键 `Ralt`），
   把「映射到」填成 `Rctrl`，勾上「按住穿透」，Ctrl+S 保存；
2. 打开记事本，随便打几个字，然后**按住右 Alt 不放再按 A** —— 出现的应当是「全选」（等于 Ctrl+A）；
   只按一下右 Alt 再松开，什么也不该发生；
3. 松开右 Alt 后再按一次 A，应当是普通输入 `a`（说明改键没有残留）。

日志里能直接看到这条链：

```powershell
Select-String -Path .tooling\m3a-demo\logs\engine-*.log -Pattern 'HOLD_ACTIONS|TRIGGER|\[plugin\]|HOLD_RELEASED'
```

| 该看到 | 含义 |
|---|---|
| `HOLD_ACTIONS … 1 条宏的动作声明了「按住」语义` | 引擎认下了"这条宏的动作要收尾回调" |
| `[plugin] …` 两行（按下 / 抬起） | 插件在触发时按下目标键、在松开时抬起 |
| **不该**出现 `动作执行失败（release-…）` | 收尾失败意味着按住的键可能还留在按下状态 |
| 保存一次配置或停掉引擎后出现 `HOLD_RELEASED` | 兜底收尾生效（绝不把按键留在按下状态） |

两条限制：

- 勾了「按住穿透」就不能再把目标写成组合键（如 `ctrl+c`）—— 保存时会被拒：「按住」在系统里
  只对应**一个键**的状态；组合键用不勾的「单击」。
- 按住语义要配合"触发键被吞掉"（触发设置里的「吞掉原按键」，你的配置里都是开的）：
  不吞的话系统会同时看到原键和目标键。

### 4.3 三条并存纪律（否则证据会作废）

1. **同一时刻只允许一个键盘钩子**：跑验收引擎前先停掉挂机实例（两个钩子在链上会让后装的漏看事件，M1 实测过）。
2. **别拿真实配置做验收**：脚本默认都用 `.tooling\` 下的隔离目录或副本；只有在跑"真实配置逐条热键"时才显式指向 `%ProgramData%`。
3. **真实配置一旦被新引擎读过就会被迁移到 v4**（迁移前留 `backups/` 快照）。要回到旧形状见 `docs/CONFIG-COMPAT.md` §六。

---

## 五、常见问题（现象 → 原因 → 怎么办）

| 现象 | 原因 | 怎么办 |
|---|---|---|
| 界面显示"未连接引擎" | 引擎没跑 / profile 不一致 / 受限令牌连不了管道 | 用同一个 `--profile` 起引擎；受限终端里 IPC 会报"INCONCLUSIVE"，换普通终端 |
| 右栏说"动作参数暂不可编辑" | `plugins\` 里没有插件（或全部加载失败） | 看引擎日志的 `[PLUGIN]` 行；跑 `tools\plugins.ps1` 装插件后重启引擎 |
| 动作下拉显示"(不在目录里：xxx)" | 该动作还没迁成插件（如 `toggle_topmost`/`mouse_playback`） | 参数只读保留；要恢复执行就按 `docs/PLUGIN-AUTHORING.md` 写插件 |
| 按热键没反应 | 热键文本写错 / `--allow-swallow` 没开 / 钩子未装 | 界面热键框下方会提示"无法解析"；看状态栏"钩子：已装"与日志 `[TRIGGER]` |
| 按 `Ralt` 之类的改键宏"什么也没发生" | 目标写成了裸修饰键（如 `Rctrl`），但没勾「按住穿透」—— 那时只会把 `Rctrl` **敲一下**，对系统等于没发生 | 界面里勾上「按住穿透」（目标必须是单个按键）；见 §4.2「改键怎么验」 |
| 按住 leader 后系统弹了 Copilot/搜索 | 引擎没开 `--allow-swallow`，或该宏是全按模式（已知限制） | 加 `--allow-swallow`；序列宏请用"顺序按下触发" |
| `report` 显示的像是"正在挂机"其实没有 | 状态文件是上一次会话留下的 | 新版脚本会自动识别并警告（>180 秒未更新）；也可直接看文件时间 |
| 构建静默失败（0 错误） | 沙箱禁命名管道导致 MSBuild 多节点失败 | 一律用 `tools\dotnet.ps1` |
| `.ps1` 里写了中文就解析失败 | PowerShell 5.1 按 ANSI 读无 BOM 脚本 | `tools\*.ps1` 只用 ASCII（`run-tests.ps1` 会检查这条） |
