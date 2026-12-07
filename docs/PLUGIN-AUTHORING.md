# 写一个动作插件

动作的实现与它的参数界面**都由插件提供**：插件声明字段，界面按声明渲染（ADR 0007）。
所以"加一个动作"= 写一个程序集放进 `plugins\`，**不需要改引擎、也不需要改界面**。

参考实现（随包发货的插件**一个 DLL 一个功能**，每个恰好一个动作）：
`src\Kmt.Plugins.Web`（**最小的完整插件**，动作 `open_url`，照着它改最省事）、
`src\Kmt.Plugins.Text` / `src\Kmt.Plugins.OpenApp` / `src\Kmt.Plugins.KeyMap`（原来的三个内置动作）、
`src\Kmt.Plugins.Shell` 与 `src\Kmt.Plugins.WindowTopmost`
（会用宿主扩展能力的两个例子：自带超时预算 / 自己开窗口）。

> 打包发给别人的那份里，`plugins\README.md` 是同一件事的简版（怎么建工程、怎么确认加载、常见失败原因），
> `plugins\_template\` 是**未编译的工程模板**（就地改、直接 `dotnet build` 就能出 DLL），本文是完整版；
> 三份都会随包发出。

---

## 一、最小可用的插件

```csharp
// MyPlugin.cs —— 只引用 Kmt.Contracts
using Kmt.Contracts.Actions;

public sealed class MyModule : IPluginModule
{
    public int ContractVersion => ActionContract.Version;   // 必须与宿主一致，否则被跳过（不崩）
    public string Id => "my-plugin";                        // 出现在日志与界面的"插件"统计里

    public IEnumerable<IMacroAction> CreateActions() => new IMacroAction[] { new OpenUrlAction() };
}

internal sealed class OpenUrlAction : IMacroAction
{
    public ActionDescriptor Describe() => new(
        "open_url",                       // 动作 id：配置里存的就是它（全局唯一）
        "打开网址",                        // 界面上显示的名字
        "用默认浏览器打开一个网址",          // 说明（显示在参数区下方）
        AllowTryRun: false,               // 会真的产生效果？那就别让人"试运行"
        new[]
        {
            new ActionFieldDescriptor("url", "网址", ActionFieldType.Text,
                Required: true, Group: "目标", Hint: "例如 https://example.com",
                Pattern: @"^\s*https?://", MaxLength: 2000),
        });

    public ActionValidation Validate(ActionParameters p) =>
        p.GetString("url").Trim().Length == 0 ? ActionValidation.Invalid("网址不能为空") : ActionValidation.Valid;

    public ActionParameters? Normalize(ActionParameters p) => null;   // 没有历史字段要归并

    public Task ExecuteAsync(IActionContext context, ActionParameters p, CancellationToken token)
    {
        context.Launch(p.GetString("url").Trim(), "");
        return Task.CompletedTask;
    }
}
```

`csproj` 三件事：

```xml
<PropertyGroup>
  <TargetFramework>net8.0</TargetFramework>          <!-- 不必带 -windows -->
  <EnableDynamicLoading>true</EnableDynamicLoading>  <!-- 生成 deps.json，便于依赖解析 -->
</PropertyGroup>
<ItemGroup>
  <ProjectReference Include="..\Kmt.Contracts\Kmt.Contracts.csproj" />
</ItemGroup>
```

**只允许引用 `Kmt.Contracts`。** 它给你的是"宿主允许你做的事"（`IActionContext`），
不需要也不应该引用 `Kmt.Infrastructure`、更不该自己 P/Invoke：输入注入的签名标记、
SendInput 结构体尺寸校验这些坑由宿主统一处理，绕过它等于同时绕过"超时/熔断/失败隔离"。

## 二、宿主给插件的能力（`IActionContext`）

| 能力 | 说明 |
|---|---|
| `TypeText(string)` | 以 Unicode 方式输入文本（不占剪贴板） |
| `SendKeys(string)` | **敲一下**一段热键（文本形如 `ctrl+alt+f10`，由宿主解析后注入） |
| `KeyDown(string)` / `KeyUp(string)` | **按住/抬起单个按键**（可以是不带别的键的修饰键，如 `Rctrl`）。用于按住穿透这类跨时刻的语义，必须成对 |
| `Launch(path, args)` | 启动程序（也可打开 URL/文件夹） |
| `DataDirectory` | 引擎**实际在用**的配置目录（默认 `%ProgramData%\KeyboardMacroTool`，可能被 `--config-dir` 改过）。要留日志/中间文件就写在这里，别自己拼 `%ProgramData%`。`powershell` 插件就是用它把执行记录写成 `<配置目录>\powershell_last.log` |
| `Log(string)` | 写一行引擎日志（排查"这个动作到底跑没跑"；别刷屏） |
| `IsTryRun` | 这次执行是不是"试运行"。试运行**绝不能留下持久副作用**（没有触发键松开这一环） |
| `CancellationToken` | 超时或引擎停止时取消，插件应尽快返回 |

### 需要"按住"的语义：`ITriggerReleaseAction`

动作契约是一次性执行，表达不了"先按下、以后还要抬起"。这类动作额外实现
`ITriggerReleaseAction`：

```csharp
internal sealed class HoldAction : IMacroAction, ITriggerReleaseAction
{
    public bool WantsTriggerRelease(ActionParameters p) => p.GetBool("hold");   // 按参数判断

    public Task ExecuteAsync(IActionContext context, ActionParameters p, CancellationToken token)
    {
        if (p.GetBool("hold") && !context.IsTryRun) context.KeyDown(p.GetString("key"));
        else context.SendKeys(p.GetString("key"));      // 试运行退化成敲一下，绝不留卡键
        return Task.CompletedTask;
    }

    public Task OnTriggerReleasedAsync(IActionContext context, ActionParameters p, CancellationToken token)
    {
        context.KeyUp(p.GetString("key"));              // 触发键松开时的收尾
        return Task.CompletedTask;
    }
}
```

宿主负责的部分：触发命中时登记"这条宏被按住"，触发键（组合键里任意一个）抬起时排队收尾并回调你；
**配置重载 / 引擎停止 / 钩子失效时还会兜底回调**（`ReleaseNow`）。
宿主**不认识**你的动作 id —— 它只认"这个动作要不要收尾回调"这个能力。

两条硬要求：

- **`WantsTriggerRelease` 必须只依赖参数**，而且要和 `ExecuteAsync` 里的判断一致
  （宿主在加载配置时就问它，钩子线程上不会再问）。
- **收尾必须幂等**：重复的 `KeyUp` 要无害（时序上可能多来一次）。收尾失败时宿主会写
  `release-exception`/`release-timeout` 事件，并在消息里点明"按住的东西可能还留在按下状态"。

### 需要更长的时间：`IActionTimeoutBudget`

宿主的超时是**全局**的（`settings.actionTimeoutMs`，默认 2 秒）。天生慢的动作（跑脚本、等外部程序）
可以额外实现这个接口，按参数声明本次需要多少毫秒：

```csharp
internal sealed class SlowAction : IMacroAction, IActionTimeoutBudget
{
    public int TimeoutMs(ActionParameters p) => Math.Clamp(p.GetInt("timeoutMs", 30_000), 1_000, 600_000);

    public Task ExecuteAsync(IActionContext context, ActionParameters p, CancellationToken token)
    {
        // 到了预算宿主会取消 token：在这里把子进程杀掉、把现场写进日志，然后正常返回。
        token.Register(() => TryKill(ChildProcess));
        ...
    }
}
```

- 宿主按 `max(全局超时, 声明值)` 执行**这一次**；`TimeoutMs` 必须**只依赖参数**，抛异常或不给正数
  就按"没有声明"处理（用全局超时）。
- **由动作自己声明的预算超时的，不计入插件熔断**（脚本慢不是插件故障）：日志与 `action_failed`
  事件照发，但失败计数不动。没声明预算、撞上全局超时的照旧计入。
- 取消时请把子进程/子任务收干净：宿主只负责取消与判定，收尾是插件的事。

## 三、字段类型 → 界面控件

| `ActionFieldType` | 控件 | 用到的约束 |
|---|---|---|
| `Text` | 单行文本框 | `MaxLength`、`Pattern` |
| `MultilineText` | 多行文本框（4 行高） | `Pattern` |
| `Integer` | 数字框 | `Min`/`Max`（越界值会被夹到安全范围） |
| `Boolean` | 复选框 | 必填对布尔无意义 |
| `Enum` | 下拉框 | `Choices`（配置里的值不在候选里时会补进去，不静默改值） |
| `Hotkey` | 文本框 + 「录制热键」 | 录制走引擎的键盘钩子（见 `docs/HOTKEY-INPUT.md`） |
| `Color` | 文本框 + 「取色…」 | 约定写成 `#rrggbb` |
| `FilePath` | 文本框 + 「浏览…」 | 只填路径，不校验存在性（插件自己判断） |

其余描述字段：`Key`（配置里的键名，界面会显示出来便于对照）、`Label`、`Group`、`Hint`（灰色提示，会换行）、
`Required`（**缺了会拦住保存**）、`DefaultValue`。

## 四、三条语义约定

1. **`Validate` 是真正的兜底**：界面按 `Required`/`Pattern` 做即时提示并拦必填，
   但**引擎在试运行与执行前都会再调用你的 `Validate`**；不通过就跳过该次并记日志，
   且**不计入插件失败数**（配置问题不是插件故障）。所以 `Required: true` 不等于"宿主替你校验"。
2. **`Normalize` 只用于历史字段**：老配置里这个动作的旧字段（例如 `path`/`args`）在这里归并成新形状，
   返回 `null` 表示无需改动。引擎在加载配置后调用它，**只在内存生效**，落盘交给既有保存路径。
   验证方法：`ActionParameters` 的读取一律容错，所以旧值不会因为没归并而读不出来。
   它跑在**宏编译之前**（`c911bd6` 修的就是这个顺序）：你返回的那份参数，既是随后落盘的内容，
   也是**执行器真正会用的那一份**。顺序反了的话插件自己的 `ExecuteAsync` 会收到旧形状
   （表现是"触发了却什么也没发生"，见 `docs/M3A-ACCEPTANCE.md` §3.6）。
3. **`ExecuteAsync` 在专用执行线程上跑**：绝不在键盘钩子线程上，所以可以慢（默认超时 2 秒，
   见 `settings.actionTimeoutMs`）；但**不要忽略取消令牌**（忽略也不会拖住钩子，只会让那次执行被判超时）。

## 五、装上去、以及"为什么没加载"

把程序集放进**程序目录下的 `plugins\`**（`Kmt.Engine.exe` 旁边）。引擎只扫这一个目录 ——
这是有意的取舍：装/更新插件通常需要管理员权限，换来的是"用户目录里的 DLL 被临时替换"这类更隐蔽的风险不存在。
开发期可以用 `--plugins-dir <路径>` 临时指向别处。

放进去之后怎么确认它起来了：

| 看哪里 | 期望看到 |
|---|---|
| 引擎日志 | `[PLUGIN] 插件 MyPlugin.dll（my-plugin）已加载：动作 1 个（open_url）` |
| 引擎日志（失败时） | `[PLUGIN] 插件 MyPlugin.dll 加载失败：BadImageFormatException …` 之类，**带真实原因** |
| 状态文件/`report` | `动作/插件 : 7 个动作 · 4 个插件`（含失败个数；其中 1 个动作是引擎原生的 `toggle_all`，它没有程序集） |
| 界面状态栏 | `动作 7 · 插件 4`；右侧有「打开插件目录」 |
| 界面动作下拉 | 出现你的动作名；**看不到就说明它没加载**，先看日志 |

常见失败原因（每条都能在日志里看到具体原因）：

| 现象 | 原因 |
|---|---|
| `契约版本 N 与宿主 M 不一致：已跳过` | `ContractVersion` 不是 `ActionContract.Version` |
| `模块无法实例化（缺少无参构造）` | 模块类没有 public 无参构造函数 |
| `程序集里没有 IPluginModule 实现` | 类没实现接口，或类不是 public、或程序集放错了目录 |
| `BadImageFormatException` / 依赖缺失 | 目标框架不对（宿主是 net8.0-windows x64）、或带了宿主没有的依赖 |
| `CreateActions 抛异常：…` | `CreateActions` 里做了重活/依赖了不存在的资源；它应当只**构造**动作对象 |
| 动作 id 被忽略 | 与别的插件动作 **id 撞车**（日志会写"动作 id 重复"）—— id 是全局唯一的 |

**坏插件不会拖垮引擎**：上面任何一种失败都只影响那个插件（或那个动作），引擎照常运行、
其它插件照常工作、宏照常触发（只是那个动作不执行）。

## 六、几个坑（都是实测踩过的）

- **异常别指望宿主看到原始信息**：宿主用的是 `GetBaseException()`，所以你在构造里抛的
  `InvalidOperationException` 会如实显示 —— 但**别把异常吞掉换成返回 null**，那会让原因消失。
- **不要自己 P/Invoke 注入输入**：签名标记、`SendInput` 结构体尺寸、目标窗口权限（UIPI）这些
  由宿主统一处理；插件自己注入还绕过了"超时/熔断"。
- **`AllowTryRun=false` 该给谁**：会真的产生副作用的动作（启动程序、打开浏览器、发按键）给 `false`，
  界面会禁用「测试动作」并说明原因；纯计算/写日志的给 `true`。
- **参数是类型化 JSON**：`GetInt`/`GetBool`/`GetList<T>` 会容错读取（老配置里它们是字符串），
  写回时用 `Set` 的重载按类型写 —— 别自己拼 JSON 字符串。
- **动作 id 定了就别改**：配置里存的是 id，改了等于让所有引用了它的宏失效（那些宏会显示"不在目录里"，
  参数被原样保留，但不再执行）。

## 七、自测与验收

- 想让宿主自测覆盖你的插件：把 `tests\Kmt.TestPlugin` 当模板（一个 DLL 里放正常/版本不匹配/构造抛异常
  三种形态，宿主自测会逐条断言"坏插件被跳过、好插件照常"）。
- 新动作的**形状**（字段类型、必填、可否试运行）会被 `tools\run-tests.ps1` 里的
  `catalog` 自测覆盖到 —— 它是拿真实构建出来的插件程序集加载后断言的。
- 界面渲染不用你操心：八种字段类型各有一个布局检查用例；界面上"看不到你的动作"只可能是没加载成功。
