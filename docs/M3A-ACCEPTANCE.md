# M3a 验收记录：动作插件化 + 参数 schema 驱动的配置界面

本片把"动作"从宿主的硬编码实现改成**插件**，把右栏参数界面从"每个动作写死的面板"改成
**按插件描述渲染的通用表单**。本文件是这一片的边界、交付物、实测证据与未做清单。

- 交付产物：`dist\m3a\`（引擎 + 界面 + `plugins\`），tag `v0.1.0-m3a`
- 上一片：`docs/M2B-ACCEPTANCE.md`（界面主体）；稳定性验收见 `docs/M1-ACCEPTANCE.md`
- 相关文档：`docs/PLUGIN-AUTHORING.md`（怎么写插件）、`docs/CONFIG-COMPAT.md`（配置格式兼容）、
  `docs/ACTION-UI.md`（界面怎么按描述渲染）、`docs/HOTKEY-INPUT.md`（输入拦截与录制）、
  ADR `0007`（界面由描述驱动）、`0008`（输入拦截与录制的归属）

---

## 一、边界（冻结的 21 条决策 + 两条修订 + 三条输入语义）

决策来自 grill 会话（`/grill-me`），逐条记录如下。**"落地"列写的是它在代码/文档里的位置**，
这样日后读的人能直接对回实现，而不是只看到一句结论。

### 1.1 契约与传输

| # | 决策 | 落地 |
|---|---|---|
| 1 | **声明式 schema**：插件返回一组字段描述（键/标签/类型/默认值/约束/分组），界面据此通用渲染；插件不接触任何 UI | `Kmt.Contracts/Actions/ActionDescriptors.cs`、`IPluginContract.cs` |
| 2 | **引擎经 IPC 下发目录**（新增 `GetActions`/`Actions`）：引擎是唯一真源，**界面不加载插件程序集** | `IpcMessages.cs`、`docs/M2-IPC.md` §5.10、`EngineConnection.GetActions` |
| 3 | **字段类型最小集**：单行文本、多行文本、整数、布尔、枚举（下拉）、热键、颜色、文件路径 | `ActionFieldType`（8 种）、`docs/ACTION-UI.md` §1 |
| 4 | **`validation` = 两者都要**：schema 做声明式校验（必填/长度/范围/正则）给界面即时提示，插件的 `Validate` 作为兜底 | `ActionFormRenderer.Validate`、`ActionExecutor.SafeValidate` |
| 5 | **`test-action`**：随本片落地为"引擎侧试运行一次"，插件可声明不建议试运行 | `TryRunAction`/`TryRunResult`、`AllowTryRun`、界面「测试动作」 |

### 1.2 配置与存储

| # | 决策 | 落地 |
|---|---|---|
| 6 | **`value-form` = 全类型化 JSON**：数字/布尔/数组按类型存 | `ActionParameters`（`Kmt.Contracts`） |
| 7 | **`readability`**：按大类分开存储便于查找 → `engine.json` 索引 + `presets/<预设id>.json` | `PresetFileLayout`、`ConfigStore` |
| 8 | **`split-storage`**：索引放设置与文件清单，单个预设文件自包含 | 同上；`docs/M2-IPC.md` §九 |
| 9 | **v4 迁移只做结构升级**：Core 不认识动作，**不猜标量类型** | `ConfigMigration.UpgradeV3ToV4`（注释里写明理由） |
| 10 | 比引擎新的版本号一律拒绝 + 迁移前留快照 | `ConfigDocumentReader`、`ConfigStore.BackupEngineFile` |
| 11 | **`migration-order`**：先迁"无副作用"的 text / open_app / key_map，有副作用的最后 | `Kmt.Plugins.BuiltIn`（三个动作）、`docs/PLUGIN-AUTHORING.md` |

### 1.3 界面

| # | 决策 | 落地 |
|---|---|---|
| 12 | **`ui-presentation`**：保持现有骨架（上面通用字段、下面 schema 表单）；"动作"下拉来自引擎下发的目录 | `MacroEditorPane`、`ActionFormRenderer` |
| 13 | **`migration-transition` = 绝不做双路径**：只保留一条渲染路径，未迁移的动作**只读** | `ActionFormRenderer.BuildReadOnly` |
| 14 | **`unknown-action`**：只读展示原始 id 与参数（灰底 + 标注缺少插件），不让改动作 id 与参数，名称/分组/热键仍可改 | 同上（只读文本框，**不绑定**控件 ⇒ 保存时原样保留） |
| 15 | **`invalid-save-policy`**：必填缺失**拦住保存**（聚焦该字段）；格式/范围只警告；引擎在试运行**与执行**前重新校验 | `MacroEditorPane.ValidateForSave`、`MainForm.Save`、`ActionExecutor.Execute` |
| 16 | **`i18n`**：不做 i18n，中文写死，文档明确"界面只提供中文"（字段的 `Key` 保留） | `docs/ACTION-UI.md`、描述里保留 `Key` |
| 17 | 动作目录为空时**弹一次提示**（"其余功能正常使用"），且只在连上引擎且确实为空时弹 | `MacroEditorPane.SetCatalog`、`MainForm.ShowCatalogEmptyNotice` |

### 1.4 插件加载与执行

| # | 决策 | 落地 |
|---|---|---|
| 18 | **插件只扫程序目录下 `plugins\`**（安装/更新需要管理员权限，换取"用户目录 DLL 被替换"这类风险消失） | `PluginHost.DefaultDirectory`、`--plugins-dir` |
| 19 | **`execute-order`**：专用执行线程 + 队列，超时 2 秒、连续失败 5 次会话内熔断 | `ActionExecutor`（环形队列 + `Task.Wait` 超时 + 熔断） |
| 20 | 坏插件不拖垮引擎：契约版本不匹配 / 不是 .NET 程序集 / 构造抛异常 → 记为加载失败并继续 | `PluginHost.LoadModule` |
| 21 | **`sample-plugin`**：写一个示例插件，放在 `plugins\` 下当第三方插件用 | `Kmt.Plugins.Sample`（`open_url`） |

### 1.5 两条边界修订（实施前并入并冻结）

| # | 修订 | 落地 |
|---|---|---|
| 22 | **宿主零内置动作知识**：`Kmt.Engine`/`Kmt.App` 不得引用任何动作实现、不得硬编码动作 id 或字段；内置三个动作改为插件程序集 `Kmt.Plugins.BuiltIn.dll` 随产物放进 `plugins\`；界面里 7 条硬编码中文名删除 | `Kmt.Plugins.BuiltIn`、`MacroListPane`（改为目录查表）；体检命令见 §三.5 |
| 23 | **找不到动作实现时弹窗 + 其余模块照常**：插件目录为空或全部加载失败时，引擎记日志与状态、界面**弹一次提示**，预设/应用套/热键/分组/搜索/通用字段与保存全部照常 | `MainForm`, `StatusPane`（"动作：0 个（未找到动作插件）"） |

### 1.6 三条输入语义（实施期间由使用者追加并确认）

| # | 决策 | 落地 |
|---|---|---|
| 24 | **leader 先扣住、再决定**：序列宏的具体键（Copilot/F23 这类）按下即扣住；命中则整组吞掉；无匹配 / 全部松开 / 空闲 5 秒则**回放**（两趟：先补齐缺的按下，再补已松开的释放） | `LeaderHoldSession`、`EngineHost.OnLeaderAwareKeyDown`、`docs/HOTKEY-INPUT.md` |
| 25 | **只延迟"具体键"**（不延迟 Ctrl/Shift/Alt/Win）：回放靠 `SendInput`，注入在管理员窗口（UIPI）与部分游戏里会被丢，而 Shift 是打字语义的一部分 | 同上（`KeyCatalog.IsPlainModifier`） |
| 26 | **录制归引擎**：按下第一个键开始、**全部松开**才结束、Esc 取消；录制期间吞掉所有按键；录到什么就是什么（保留重复键） | `HotkeyRecordingSession`、`BeginHotkeyRecording`/`hotkey_recorded`、`HotkeyRecorder` |

---

## 二、交付物

| 项 | 内容 |
|---|---|
| `Kmt.Contracts` | 动作契约（`IMacroAction`/`IPluginModule`/`IActionContext`）、描述符与 8 种字段类型、类型化参数包、协议 v3（动作目录 / 试运行 / 录制） |
| `Kmt.Core` | v4 文档形状与拆分映射、类型化参数、迁移链（v1→v2→v3→v4）、leader 延迟状态机、录制状态机 |
| `Kmt.Infrastructure` | 插件宿主（collectible ALC、契约解析到宿主副本、SHA256）、动作目录、动作执行器、配置存储（索引 + 预设文件、原子多文件写、回滚、备份） |
| `Kmt.Engine` | 插件在配置之前加载、执行器在配置之后启动、钩子线程上录制优先于一切、leader 延迟窗口、`--plugins-dir`/`--no-plugins` |
| `Kmt.App` | `ActionFormRenderer`（schema → 控件）、目录驱动的动作下拉、必填拦保存、未知动作只读、试运行按钮、插件统计与「打开插件目录」、状态行提示 |
| `Kmt.Plugins.BuiltIn` | `text` / `open_app` / `key_map`（只引用 `Kmt.Contracts`） |
| `Kmt.Plugins.Sample` | `open_url`（第三方插件的活模板） |
| 工具 | `tools/plugins.ps1`（构建并安装插件）、`tools/demo-plugins.ps1`（一键演示）、`tools/soak.ps1`（默认挂冻结产物 + 测试配置） |

---

## 三、验收判据与实测

### 3.1 常驻测试（每次提交都跑，`tools\run-tests.ps1`）

| 段 | 内容 | 结果 |
|---|---|---|
| 单元测试 | `Kmt.Core.Tests`：**186** 个用例（含参数包/描述符契约、v4 拆分与原子写、leader 延迟、录制状态机、leader 抢占、重复键与长序列） | PASS |
| 写路径自测 | 进程内托管引擎：写入 / 拒绝 / 切换 / 磁盘是否被动过 | PASS |
| 布局检查 | 真 `MainForm` 离屏 + 八种字段类型各渲染一遍 + 只读视图 + 三条规则 | PASS |
| 配置存储自测 | v4 拆分往返 / 原子写失败回滚 / 备份与孤儿文件 / 索引越界防护 | PASS |
| 插件自测 | 坏插件（版本不匹配/构造抛异常/非程序集）跳过、超时、熔断、执行前校验、试运行不写盘 | PASS |
| 动作插件自测 | 内置与示例插件的目录形状、校验、旧参数归并、执行走宿主能力、状态文件计数 | PASS |

### 3.2 真机清单（需要真键盘，由使用者实测）

| 项 | 结论 |
|---|---|
| 右栏按插件描述渲染（text/open_app/key_map 三种形态） | 通过（用户实测） |
| 按住 Copilot + m、c：不弹系统窗口、宏照常触发 | 通过 |
| 单独按一下 Copilot：**原生 Copilot 照常弹出**（回放生效） | 通过 |
| 按住 Copilot 再按无关键：两个键都还给系统 | 通过 |
| 录制多键序列（含重复键、长序列 10 键以上） | 通过 |
| 录制期间不触发系统快捷键（Win+S/Win+E）、Esc 取消、只按修饰键给提示 | 通过 |
| 用户原话 | "OK功能正常了" |

### 3.3 真实配置迁移（用副本实测，真实文件不动）

真实配置当时是 **v2、6 条宏**。用引擎跑一份副本的实测结果：

```
[PLUGIN] builtin 3 个动作（text、open_app、key_map）；sample 1 个（open_url）
[PARAMS_NORMALIZED] 插件归并了 3 条宏的旧参数
[CONFIG_MIGRATED] 已把 v2 配置迁移到 v4（迁移前快照 engine-v2-…）
迁移后三条 open_app 只剩 launches 一个键：
  D:\Tools\SomeElevatedApp.exe|--silent
  D:\Demo\app.exe|--silent
  D:\ProgramFlies\bilibili\哔哩哔哩.exe
```

**执行时抓到两个真 bug（都已修，且都有回归用例）**：

1. **启动顺序错了**：原来是"配置 → 插件"，而配置加载里有一件事要问插件（旧参数归并）——
   首次迁移落盘时目录还是空的，归并没有发生，用户配置被"迁移了但没有归一化"地写下去。
   现在拆成 `LoadPluginAssemblies`（早于配置）→ `LoadConfig` → `StartActionExecutor`（晚于配置）。
2. **v2 里的 `launches` 不是数组，是转义 JSON 文本**（`"[{\"Path\":…}]"`）：只按真数组处理会把那段
   JSON 当成"一行路径"塞回去，宏从此启动不起来。现在两种形态都认。

顺带修掉一处真实数据缺陷：用户 bilibili 那条宏的 `path` 字段是乱码（早期编码问题），
而 `launches` 里是正确的中文 —— 归并以 `launches` 为准，所以迁移后的路径是对的。

### 3.4 输入路径（本片追加，独立验收）

见 `docs/HOTKEY-INPUT.md` 第三节的清单（9 条，全部需要真键盘）。
自动化部分：`LeaderHoldTests` 7 条 + `LeaderSwallowTests` 9 条 + `HotkeyRecordingTests` 10 条
+ `TriggerEngineTests` 里的重复键/长序列 3 条；协议分派由 `ipc --case protocol` 覆盖。

### 3.5 边界硬指标的体检命令

```powershell
# 宿主零内置动作知识：这三个目录里不得出现任何具体动作 id
Get-ChildItem src\Kmt.App,src\Kmt.Engine,src\Kmt.Infrastructure -Recurse -File -Include *.cs |
  Select-String '"(text|open_app|key_map|toggle_topmost|toggle_all|mouse_playback|powershell)"'
# 期望：只命中"读录制事件载荷的 text 字段"这类无关名字（当前 2 处），动作 id 一处都没有
```
（动作 id 允许出现在 `src\Kmt.Plugins.*` 与 `Kmt.Core` 的"读旧文件"迁移代码里。）

### 3.6 验收期修正：归并必须先于宏编译（`c911bd6`）

真机验收时报的现象：**按键触发了（日志里有 `TRIGGER`），但没有任何真实动作**；`open_app` 报
「系统找不到指定的文件」，而它试图启动的"路径"是整段旧 JSON —— `[{"Path":"…","Args":"…"}]`，
也就是迁移前的 `launches` 写法。

根因既不在插件也不在配置，而在顺序：宏是**编译**进触发引擎的，参数在编译那一刻被**克隆**
（`ConfigMigration.ToDefinition` → `Parameters.Clone`），而执行器读的正是这份克隆。
`EngineHost.LoadConfig` 里两行反了（先 `RebuildTriggerSets` 再 `ApplyPluginParameterNormalization`），
于是归并只改到了文档对象：磁盘上的 v4 文件是对的、界面显示是对的、日志也写着
「插件归并了 3 条宏的旧参数」—— 唯独执行器手里那份永远是迁移前的老参数。
影响面不止 `open_app`：**任何声明了 `Normalize` 的动作都会"看起来生效、实际没生效"**。
`ReloadConfig`（托盘"重新加载配置"）→ `LoadConfig` 走同一条链，一并修好。
（已经跑着的引擎不会自己更新内存里那份克隆，需重启才重新编译。）

判据补在 `catalog` 用例里，同一份断言修复前红、修复后绿：

```
[FAIL] 执行器手里的 launches 也必须是归并后的「每行一个目标」
       （实际 "[{\"Path\":\"D:\\Tools\\a.exe\",\"Args\":\"--silent\"},…]"）
[FAIL] 执行器手里的参数不该再带 path（带了说明归并没走到编译后的那份）
```

原先的判据只看**磁盘上的文件**，所以它一直是绿的 —— "文件对了"不等于"执行器对了"。
这是同一份参数在系统里的三份投影（磁盘 / IPC 文档 / 编译后的克隆）造成的盲区；
自测现在直接检查第三份（反射取引擎的 `_macroTable`，理由写在该用例的注释里）。

同一次提交顺带两处诊断加强：

- 插件目录在 `PluginHost` 构造时规范化为**绝对路径**：`AssemblyLoadContext` 只收绝对路径，
  传相对路径会让**每条插件都加载失败**，而错误只出现在"每条都失败"的日志里（`plugins` 用例
  曾经就是这么红的）；
- `plugins` 用例装载失败时转储宿主日志 + 每个程序集的装载结论：自测红了只写"实际 0"，
  等于把"为什么"留给下一个人猜。

### 3.7 验收期增补：`key_map` 的"按住穿透"（改键）

使用者在验收时提出：他要的是**单键对单键的改键**（他的真实配置里就是 `Ralt`→`Rctrl` 与 `vk12`→`vk35`），
而现在 `key_map` 把目标当**组合键敲一下** —— 裸修饰键敲一下对系统等于什么都没发生（旧工具当年也一样）。

边界（使用者当场定的三条）：

| 决策 | 结论 |
|---|---|
| 语义 | **两种都支持，宏里选**：默认「单击」保持 M3a 行为，新增「按住穿透」（按住触发键期间目标键一直按住） |
| 能力放在哪一层 | **仍是 `key_map` 动作插件**：引擎给"触发键松开"回调与按下/抬起能力，插件声明按住语义；宿主不认识 `key_map` 这个 id |
| 老配置怎么迁 | **不改写使用者的参数**：`hold` 默认关 = 现在的语义，他自己在界面里勾 |

实现（细节与理由见 ADR [0009](adr/0009-hold-through-key-mapping.md)）：

- 契约：`IActionContext` 加 `KeyDown`/`KeyUp`/`IsTryRun`；新增可选接口 `ITriggerReleaseAction`
  （`WantsTriggerRelease` + `OnTriggerReleasedAsync`）。**兼容性新增**，`ActionContract.Version` 不变；
- 核心：`TriggerHoldRegistry`（按住登记表，钩子线程上零分配、可单测）——触发键**任意一个**抬起即结束，
  已在按住时不重复执行；
- 执行器：环形队列加"收尾作业"，`ReleaseNow` 供兜底同步收尾；收尾**不经过熔断与校验**（善后必须执行）；
- 引擎：加载配置时算好"哪些宏要收尾回调"（不在钩子线程上问插件）；触发键抬起时排队收尾并吞掉这次抬起；
  **配置重载 / 引擎停止 / 钩子失效**三条路径全部兜底放开（`HOLD_RELEASED`）；
- 插件：`key_map` 加 `hold` 复选框（`Boolean` 字段，界面自动渲染，无需改界面代码），
  按住模式只接受单个按键目标（组合键在保存时被拒）；试运行时退化成"敲一下"，**绝不留卡键**。

自动化判据（都不需要真键盘）：

| 覆盖 | 位置 |
|---|---|
| 配对规则：登记/重复按下/任意键抬起/组合键/多条不串味/兜底取回/容量 | `Kmt.Core.Tests` 的 `TriggerHoldTests` 8 条 |
| 收尾作业：排队 → 插件被回调、计数、重复收尾无害 | `harness plugins` 的 `ExecutorReleasesHeldAction` |
| 插件语义：字段形状、按住+组合键被拒、按住时按下而非敲一下、试运行退化 | `harness catalog` 的 `HoldMappingSemantics` + 字段/校验断言 |
| 引擎的读：加载配置时确实算出了"要收尾回调" | `harness catalog` 的 `EngineSeesHoldDeclarations`（判据 `HOLD_ACTIONS` 日志） |
| 真机："按住 Ralt 期间系统看到 Rctrl" | 见 `docs/USAGE.md` §4.2「改键怎么验」（记事本里 RAlt+A = 全选） |

顺带修掉的一个自测缺陷：`harness plugins` 的日志/事件收集器原来是 `List<string>`，插件在工作线程写、
用例在测试线程读 —— 偶发 `Collection was modified`，那两条超时断言因此会随机变红。
现在改成加锁的 `Sink`（快照后断言）。**随机变红的自测比没有自测更糟**：它教人忽略红色。

### 3.8 验收期增补：界面刷新语义 + 「选择进程…」

使用者连续使用时报的两个现象（同一个根因的两面，细节与决策见 ADR [0010](adr/0010-ui-refresh-levels.md)）：

| 现象 | 根因（查证到具体一行） | 修法 |
|---|---|---|
| 中间栏选条目会闪 | `SelectMacro/SelectAppSet/SelectPreset` 发的是**结构变化**事件 → `MainForm.RefreshPanes()` 重建"列表 + 左树 + 右栏 + 状态栏设置区"，列表是全清全加 | 选择变化独立成 `SelectionChanged`；列表改**差量同步**；左树在前台变化时只更新"✔ 生效中"标记 |
| 匹配框输入一定字符后被清空（**不需要失焦**） | `PresetPane.RefreshView()` 末尾无条件重写匹配框，而输入只在点「保存匹配」时提交 —— 打字期间到达的前台事件（`UpdateStatus()` → `RefreshView()`）就会吃掉它 | 未提交输入是主人（输入期间任何刷新都不改写）；失焦/切条目自动提交回**当时**那个应用套；未提交输入算"有改动"，`ApplyState` 因此跳过引擎覆盖 |

新增「选择进程…」（`src/Kmt.App/ProcessPicker.cs`）：枚举正在运行的进程（默认只列有可见窗口的，
进程名/窗口标题/PID 三列），搜索＝名称或标题子串，点列头排序（默认进程名升序、同值按名称兜底），
多选后**追加**进匹配（去目录、去 .exe、去重由 `PresetEditor` 负责）。不新增 IPC 契约、不改引擎。
窗口标题用 `SendMessageTimeout + SMTO_ABORTIFHUNG` 读（`Process.MainWindowTitle` 碰到无响应窗口会把界面线程挂住）。

回归（都在 `harness layout`，判据是可观测事实而不是"有没有调某个方法"）：

- 选择变化不得重建列表 —— 抓 `ListViewItem` 实例引用，选完必须还是同一个对象；
- 前台事件的刷新不得改写匹配框 —— 打字后走一遍 `UpdateStatus`，文本一字不改；
- 切条目自动提交、输入不丢；「保存匹配」写入并规范化（去目录、去 .exe）；
- 对话框：能构造能显示、布局无违规、搜索只过滤不增行、排序比较单调（`ColumnClick` 外部触发不了，查纯函数 `CompareRows`）。

自测自身踩到的两件事也一并修掉（都写进 ADR 的"后果"）：回归里"打字"是真在改文档，
收尾必须 `AcceptSaved` 把草稿标回已保存 —— 否则关窗会弹"有 N 项改动未保存"的确认框，
而**离屏窗体的模态框照样显示在使用者屏幕上**、并把检查线程卡到看门狗超时（实测连跑几次就是连弹几次）；
以及断言不要抓 `AppSetEntry` 的旧引用（文档重载后它就成了过期对象，断言会随机变红）。

---

## 四、计划步骤与提交对应

| 步骤 | 提交 | 内容 |
|---|---|---|
| 1 | `c008a35` | 动作插件契约 + 参数包 + 协议 v3 |
| 2 | `a35eef3` | 类型化参数 + v4 文档形状与拆分映射 |
| 3 | `b3d8d57` | v4 拆分存储 + 多文件原子写/回滚/备份 |
| 4 | `319755a` | 插件宿主 + 动作目录 + 执行器 |
| 5 | `b2efc77` | 内置动作插件 + 示例插件 + 安装脚本 |
| — | `c1435a8` | 一键演示脚本（引擎带插件 + 界面，跑在真实配置的副本上） |
| 输入① | `bc12453` | leader 抢占（序列宏的 leader 不再漏给系统） |
| 输入② | `1a6b72d` | 引擎侧热键录制（录制期间吞掉全部按键） |
| 输入③ | `a200143` | 界面录制改走引擎钩子 + 状态行即时提示 |
| 输入④ | `2f06525` | leader 改成"先扣住、再决定"（延迟窗口 + 回放） |
| 输入⑤ | `ab402d7` | 顺序触发支持重复键 + 长序列（10 个以上按键） |
| 输入⑥ | `dc77779` | 录到什么就是什么（不再按触发方式去重；提示行与文本框同一份内容） |
| 6 | `e48ab1a` | 右栏改成按插件描述渲染 |
| — | `85f166d` | 复盘补的三个缺口（执行前校验 / 只读展示参数 / 状态文件计数） |
| 验收 | `c911bd6` | 验收期修正：旧参数归并必须先于宏编译（否则"触发了但动作不生效"），见 §3.6 |
| 增补 | `99fd880` / `ed724c8` / `8ee8525` | `key_map` 的"按住穿透"（改键）+ 界面异常兜底 + 打包脚本，见 §3.7 与 ADR [0009](adr/0009-hold-through-key-mapping.md) |
| 增补 | `e998cea` / `f84ace7` | 界面刷新语义：选择不再重建整块界面、匹配框不再被刷新吃掉、「选择进程…」对话框，见 §3.8 与 ADR [0010](adr/0010-ui-refresh-levels.md) |

---

## 五、未做与已知限制（如实列出，含理由）

| 项 | 状态 | 理由/去向 |
|---|---|---|
| **全按模式（非序列）宏的 leader 不提早抢占** | 已知限制 | `win+shift+copilot+t` 这种全按写法里 Copilot 键仍会漏给系统；需要就别用全按模式。写在 `docs/HOTKEY-INPUT.md` |
| **回放依赖 `SendInput`**，在管理员窗口（UIPI）与部分游戏里可能被丢 | 已知限制 | 因此只对"具体键"延迟（Ctrl/Shift/Alt/Win 立即放行），把风险限制在不会丢字符的键上 |
| **"污染拒绝"诊断在钩子回调里写日志**（实测顶到 7.7 ms） | 待修（留给 M3） | 违反"回调不分配、不做 IO"；建议并进触发环形缓冲。`docs/M1-ACCEPTANCE.md` §9.6 |
| **鼠标录制/回放（M4）** | 未做（计划内） | `mouse_playback` 现在走"动作不在目录里 → 只读"，参数原样保留 |
| **有副作用的动作迁移**（`toggle_topmost`/`toggle_all`/`powershell`） | 未做（按 `migration-order` 决定放最后） | 那几条宏现在只读展示；要做时按 `docs/PLUGIN-AUTHORING.md` 写成插件即可，界面无需改动 |
| **枚举/颜色/文件路径/整数/布尔字段** | 渲染器已支持并有布局检查覆盖 | 但当前没有真实插件用到这几种类型（内置三个动作只用文本/多行文本/热键），首次真实使用时要留意 |
| **i18n** | 不做（决策 16） | 中文写死，字段 `Key` 保留 |
| **M1 §七 的"钩子被摘除成因区分"埋点** | 未做 | 修复后连续 17.8 小时零摘除，优先级下降；仍记在 `docs/M1-ACCEPTANCE.md` |

---

## 六、产物与复现

| 项 | 值 |
|---|---|
| 产物目录 | `dist\m3a\`（`Kmt.Engine.exe` / `Kmt.App.exe` / 依赖 dll / `plugins\Kmt.Plugins.BuiltIn.dll` / `plugins\Kmt.Plugins.Sample.dll`） |
| tag | `v0.1.0-m3a` |
| 发布命令 | `powershell -File tools\publish.ps1`（默认 `-Milestone m3a`，Release） |

**产物哈希（`dist\m3a`，Release）**：

> 注意：下表对应 tag `v0.1.0-m3a` 那一刻的代码。`c911bd6`（§3.6 的顺序修正）晚于该产物 ——
> 要拿产物去验收"动作类"功能，先重新发布并更新哈希：
> `powershell -File tools\publish.ps1` 然后 `Get-FileHash dist\m3a\Kmt.Engine.exe,dist\m3a\Kmt.App.exe -Algorithm SHA256`。

| 文件 | SHA256 |
|---|---|
| `Kmt.Engine.exe` | `DCCDB54137AE97370B7B5486A89F7E7E61B4D3004C6034860BA20805ECE7B331` |
| `Kmt.App.exe` | `C8A4B10DBCFABFE6F75E5998A9A82F6F2E25C54C145DEDD011CDDF682A651D56` |
| `Kmt.Contracts.dll` | `5E751C4940393BF251D04CA21A5758CDEBBA0B935A0AF425FF77ADEDF30F0C78` |
| `Kmt.Core.dll` | `C2E8C460E0808355F754410AB184B44D9C3FEA4B787B4E261789B9390F17BD99` |
| `Kmt.Infrastructure.dll` | `EBCB2CCCA7159598CF3F58B981B3B1CD67A6A5C798822771C3B654DDA1586EC1` |
| `plugins\Kmt.Plugins.BuiltIn.dll` | `7963AF57ED2D096C766A3A2F123B717C02589F3A5D638A9B63358878BC7A1F8B` |
| `plugins\Kmt.Plugins.Sample.dll` | `D9ECBB6F1CC8E66D4DD3827F025D0615E37959E238B4B132D4AAE2656F455C8E` |

**发布产物冒烟（无人值守、不装钩子）**：

```powershell
dist\m3a\Kmt.Engine.exe --no-tray --no-hook --no-ipc --profile m3a-smoke `
  --config-dir .tooling\m3a-smoke --duration 4 --heartbeat 0 --status-interval 1
```
实测结果（退出码 0）：

```
[PLUGIN] 插件 Kmt.Plugins.BuiltIn.dll（builtin）已加载：动作 3 个（text、open_app、key_map）
[PLUGIN] 插件 Kmt.Plugins.Sample.dll（sample）已加载：动作 1 个（open_url）
状态文件：动作=4  插件=2（失败 0）  插件目录=…\dist\m3a\plugins
```

即：**发布出来的那份会加载它自己旁边的 `plugins\`**（不是开发版目录里的那一份）。

| 项 | 命令 |
|---|---|
| 常驻测试 | `powershell -File tools\run-tests.ps1`（六段全绿） |
| 真机演示 | `powershell -File tools\demo-plugins.ps1`（引擎带插件 + 界面，跑在真实配置的副本上） |
| 界面清单（隔离环境） | `powershell -File tools\verify-ui.ps1`（含 schema 表单、必填拦保存、未知动作只读、`-FromDist` 用 `dist\m3a`） |
| IPC 端到端 | `powershell -File tools\verify-ipc.ps1`（含动作目录、试运行、录制分派与状态文件字段） |
| 配置兼容 | `powershell -File tools\verify-config-compat.ps1`（v1 → v4 链、v3 升级、坏配置只读保护） |
| 挂机 | `powershell -File tools\soak.ps1 -Hours 72 -Detach`（默认挂 `dist\Kmt.Engine.exe` + 测试配置目录） |
