# 复盘：为什么"期望的功能与程序结构"没有实现

> 对象：`KeyboardMacroTool/`（旧仓库，.NET Framework 4.x + C# 5 + WinForms，HEAD = tag `v1.1.2`，2026-06-24）
> 方法：只读分析源码、文档、git 历史与历史快照；每条结论附证据。
> 结论形态：一条因果链 —— **工作流 → 程序结构 → 功能/稳定性**。

---

## 一、工作流层：四个习惯性动作，每个都在削弱"可验证性"

| 习惯动作 | 仓库里的证据 | 结构性后果 |
|---|---|---|
| 没有工程骨架，靠脚本一把编译 | 无 `.csproj` / `.sln` / 测试 / CI；只有 `build_exe.ps1` 调 `Framework64\v4.0.30319\csc.exe` 递归编译所有 `.cs` | "验证"只能是"编出 exe + 开窗手点"；任何逻辑都无法被自动断言 |
| 版本号手抄多处 | `VERSION`（1.1.2）、`CHANGELOG.md` 标题、`Properties/AssemblyInfo.cs`（1.1.2.0）、`MainForm.Version` 常量、`README.md`「版本：1.1.2」 | 已经漂移：README 与 CHANGELOG 写"限位的 60% 作为横向滚动阈值"，而工作区代码是 `EditorContentMaxWidth * 40 / 100` |
| 文档事后补写 | `ARCHITECTURE.md` 由 Codex 于 2026-06-23 依据**当时的单文件源码**生成；1.1.0 拆分后它引用的 `KeyboardMacroTool.cs:245`、`:1025` 等行号全部失效；README 的「配置文件」段至今列着已不存在的 `process/` 与 `keyboard_macro_tool.py` | 文档自诞生起就在描述过去，接手时不可信 |
| 交付靠手工快照 | `KeyboardMacroTool_HistoryVersions/` 五个快照只含 exe + README + VERSION.md（**无源码**）；0.1.0–0.5.5 二十多个版本**既无提交也无 tag**；git 历史起点是 `b4c0322`（v1.0.0，2026-06-23） | 早期实现不可考；无法回答"这段逻辑为什么这么写" |

**一句话**：这套工作流缺少"可重复的验证"。所有质量判断只能靠人眼与手感，于是每次修 bug 都是一次**试探**——这正是同一个吞键问题从 0.3.2 修到 0.5.3、反复五次的土壤。

---

## 二、结构层：六个具体形状，把上层的欠账变成硬故障

### ① 钩子装在 UI 线程上 —— "漏触发"的结构性根因

**证据**
- `KeyboardMacroTool.cs:75`：`MainForm()` 构造函数里执行 `_engine = new HotkeyEngine(this); _engine.Start();`
- `Core/HotkeyEngine.cs:21`：`SetWindowsHookEx` 在**调用线程**（即 UI 线程）上安装低级键盘钩子。

**机制**（据微软文档 [LowLevelMouseProc](https://learn.microsoft.com/en-us/windows/win32/winmsg/lowlevelmouseproc)，键盘钩子同理）
- 低级钩子运行在安装它的线程上，该线程必须有消息循环；
- 回调必须在 `LowLevelHooksTimeout`（`HKCU\Control Panel\Desktop`，Windows 10 1709+ 上限 1000ms）内处理完；
- **超时后"钩子会被静默摘除且不会被告知，程序无法得知钩子是否已被移除"**；
- 文档明确建议：低级钩子应"跑在专用线程上、把工作丢给工作线程后立刻返回"。

**后果**：界面每卡顿一次（弹窗、保存配置、布局重算、托盘双击、PowerShell 状态刷新），热键就在裸奔；一旦超时，钩子消失而程序毫不知情 → 长期挂着会漏触发，且永不自我恢复。

### ② 回调里做重活

**证据**（`Core/HotkeyEngine.cs`）
- `:44` 每次 keydown `new HashSet<Keys>(_pressed)`；
- `:72` 每次 `_form.Macros.ToList()`；
- `:82` / `:101` **每个宏、每次击键**都调用 `HotkeyParser.Parse` / `ParseSequence`（分配 `HashSet` + LINQ）；
- `:38` 每次事件 `SyncPhysical()`，用 `GetAsyncKeyState` 轮询所有已按键。

**后果**：宏越多回调越慢，被摘除的概率越高；同时直接造成"占用与响应不理想"的体感。

### ③ 吞键状态机与物理态自查混在回调里

**证据**（`Core/HotkeyEngine.cs:14 / 50 / 62 / 66-68`）：被吞的 keydown 记入 `_suppressedDown`，其 keyup 必须成对吞掉；`_pressed` 又用 `GetAsyncKeyState` 做物理态校准。

**后果**：只要丢一个 keyup（钩子被摘除、窗口切换、睡眠恢复），Ctrl/Shift 就会在前台程序里"按着不放" → **卡键**。这条状态既没有恢复路径，也没有日志。

### ④ 单进程，UI 即命脉

**证据**：`KeyboardMacroTool.cs:76` 关闭窗口只是 `HideToTray()`，只有 `_reallyExit` 才真退出；引擎生命周期绑死在 `Form` 上。

**后果**：UI 一卡，热键全停；UI 一崩，宏全停。

### ⑤ 894 行单文件 Form 巨类

**证据**：`KeyboardMacroTool.cs` 共 894 行，UI 构建、宏编辑、列表操作、动作执行、鼠标录制、配置读写、托盘、布局全在一个类；`HotkeyEngine` 判定时要回访 `_form.Macros` / `_form.MacrosActive` / `_form.HandleKeyboardEvent`。

**后果**：核心判定无法脱离窗体做单元测试，只能整机手测。

### ⑥ 配置写入不安全

**证据**
- `KeyboardMacroTool.cs:863`：`LoadConfig` 用 `catch { Macros = new List<Macro>(); }` 静默降级为空列表；
- `KeyboardMacroTool.cs:867`：`SaveConfig` 直接 `File.WriteAllText` 覆盖原文件。

**后果**：文件一旦解析失败，界面里的**下一次保存就会把宏全部清空**，且没有任何提示或日志。

---

## 三、功能/稳定性层：三条体感，逐条落到结构上

| 体感 | 结构原因 | 证据 |
|---|---|---|
| 长期挂着漏触发 | 钩子被静默摘除，且无存活探测、无重装、无日志 | `HotkeyEngine.cs:21-22` 只有 `Start`/`Dispose`，没有看门狗 |
| 按键卡住 | 吞键状态机 + 物理态漂移 + 无恢复机制 | `HotkeyEngine.cs:50-54`、`66-68` |
| 开机启动与托盘别扭 | 自启写的是 `"...exe" --minimized`（`KeyboardMacroTool.cs:109`），但 **`Program.Main` 从未解析 `args`**（`Program.cs:12`）→ `--minimized` 是死参数，每次开机都弹窗；托盘逻辑又与 `FormClosing` / `_reallyExit` 缠在一起 | 全仓库 grep `minimized` 只有 `KeyboardMacroTool.cs:109` 一处 |
| 占用与响应 | 每次击键都在钩子线程分配对象并遍历全部宏 | 见 ② |

---

## 四、结论

不是"某几个功能没写好"，而是**缺一层能把稳定性变成可验证事实的结构**：

1. 钩子没有独立宿主线程，也没有存活探测与自愈；
2. 判定逻辑没有可测边界（与 UI 焊死）；
3. 输入状态没有恢复路径；
4. 故障没有日志与计数，事后无从判读。

工作流层面缺少工程骨架与回归网，使这些问题只能靠"再修一版"来试探。

## 五、本次复盘推导出的硬要求（新结构必须满足）

| # | 要求 | 对应根因 |
|---|---|---|
| R1 | 钩子必须跑在自己的线程与消息循环上，回调只做常数级工作 | ① ② |
| R2 | 必须有存活探测（Raw Input 交叉验证）与自动重装，并把重装变成**可见事件** | ① |
| R3 | 输入状态机必须单线程化、可整体重置（重装/睡眠恢复/会话解锁后清状态） | ③ |
| R4 | 热键解析、触发判定、序列状态机、配置迁移必须是**纯逻辑**，可单元测试 | ⑤ |
| R5 | 承载热键的进程必须与界面解耦：界面崩溃/卡死不影响宏 | ④ |
| R6 | 配置写入必须原子化，解析失败必须保留原文件并报错，绝不静默清空 | ⑥ |
| R7 | 故障必须留下证据：滚动日志 + 关键计数 + 可导出的运行摘要 | ① ③ ④ |
| R8 | 新增功能必须能独立添加、独立失败，不牵动核心 | ⑤ |

## 六、保留项（旧实现的哪些决定仍然正确）

- 全局低级键盘钩子仍是唯一能"吞掉原热键"的机制（Raw Input 只能观察，不能拦截），所以钩子不能丢；
- 纯代码构建 UI（无 designer 文件）、中文界面、`ProgramData` 全局配置、托盘常驻、`SendInput` 模拟输入等产品决策继续沿用；
- 配置文件里的宏语义（全按 / 顺序、非完全匹配、屏蔽原键、七种动作语义）是需要平移保留的领域知识。
