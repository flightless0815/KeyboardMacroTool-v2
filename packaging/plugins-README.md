# 动作插件目录（怎么给自己加一个动作）

引擎启动时会扫描**这一个目录**下的 `plugins\*.dll`，每个 DLL 都是一个动作插件。
界面上「动作」下拉里能选的动作，全部来自这里（外加引擎自带的 `toggle_all`，它没有 DLL）。

当前装了六个插件（**一个 DLL 一个功能**）：

| DLL | 提供的动作 | 说明 |
|---|---|---|
| `Kmt.Plugins.Text.dll` | `text` | 输入一段文本（不占用剪贴板） |
| `Kmt.Plugins.OpenApp.dll` | `open_app` | 启动一个或多个程序 |
| `Kmt.Plugins.KeyMap.dll` | `key_map` | 把触发键映射成另一个按键（单击 / 按住穿透） |
| `Kmt.Plugins.Web.dll` | `open_url` | 用默认浏览器打开网址 |
| `Kmt.Plugins.Shell.dll` | `powershell` | 后台执行一段 PowerShell 脚本 |
| `Kmt.Plugins.WindowTopmost.dll` | `toggle_topmost` | 前台窗口置顶 + 彩色边框 |

装/更新插件：把 DLL 放进本目录，**重启引擎**即可（引擎只在启动时扫一次）。

每个插件恰好提供一个动作（插件 id 用功能名，动作 id 是它写进配置里的名字）：想加功能就加一个 DLL，
想去掉某个功能就删掉那一个 DLL，其余功能不受影响。

`_template\` 里是**未编译的插件工程模板**（工程文件 + 模块源码 + 自己的说明），照着改比从零写快得多。
它放在子文件夹里：引擎只扫本目录**根下**的 `*.dll`，所以模板永远不会被当成插件加载。

---

## 写一个自己的插件：最小可用的三步

最快的做法是直接改 `_template\`（里面已经是一个能编译的工程，附说明）；下面是它背后的最小代码。

插件只允许引用 **`Kmt.Contracts`**（宿主允许你做的事都在里面）。这样写出来的 DLL 放进本目录就能用。

**第 1 步：建一个 classlib 项目**（`net8.0` 就够；要自己开窗口才需要 `net8.0-windows` + WinForms）

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <EnableDynamicLoading>true</EnableDynamicLoading>   <!-- 生成 deps.json，便于依赖解析 -->
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\Kmt.Contracts\Kmt.Contracts.csproj" />
  </ItemGroup>
</Project>
```

**第 2 步：写模块与动作**（一个模块可以有多个动作；本工具的约定是一个 DLL 一个功能 = 一个动作）

```csharp
using Kmt.Contracts.Actions;

public sealed class MyModule : IPluginModule
{
    public int ContractVersion => ActionContract.Version;   // 必须与宿主一致，否则被跳过（不会崩）
    public string Id => "my-plugin";                       // 出现在日志与状态栏的插件统计里
    public IEnumerable<IMacroAction> CreateActions() => new IMacroAction[] { new MyAction() };
}

internal sealed class MyAction : IMacroAction
{
    public ActionDescriptor Describe() => new(
        "my_action",                 // 动作 id：配置里存的就是它，**全局唯一且定了就别改**
        "我的动作",                   // 界面上显示的名字
        "一句话说明",                 // 显示在参数区下方
        AllowTryRun: false,          // 会产生真实副作用就给 false（界面会禁用「测试动作」）
        new[]
        {
            new ActionFieldDescriptor("text", "内容", ActionFieldType.MultilineText,
                Required: true, Hint: "界面会按这个声明自动渲染控件"),
        });

    public ActionValidation Validate(ActionParameters p) =>
        p.GetString("text").Trim().Length == 0 ? ActionValidation.Invalid("内容不能为空") : ActionValidation.Valid;

    public ActionParameters? Normalize(ActionParameters p) => null;   // 没有历史字段要归并

    public Task ExecuteAsync(IActionContext context, ActionParameters p, CancellationToken token)
    {
        context.TypeText(p.GetString("text"));    // 宿主提供的能力：打字/发按键/启动程序/写日志…
        return Task.CompletedTask;
    }
}
```

`IActionContext` 给你的能力（宿主统一处理了注入签名、结构体尺寸、超时与熔断，所以**不要自己 P/Invoke 注入输入**）：
`TypeText` / `SendKeys` / `KeyDown`+`KeyUp`（按住穿透，需成对） / `Launch` / `DataDirectory`（引擎实际在用的配置目录，写日志用） / `Log` / `IsTryRun` / `CancellationToken`。

**第 3 步：编译、放进本目录、重启引擎**

```powershell
dotnet build -c Release
copy bin\Release\net8.0\MyPlugin.dll <引擎目录>\plugins\
```

---

## 确认它真的加载了

| 看哪里 | 期望看到 |
|---|---|
| 引擎日志（`<配置目录>\logs\engine-*.log`） | `[PLUGIN] 插件 MyPlugin.dll（my-plugin）已加载：动作 1 个（my_action）` |
| 界面状态栏 | `动作 N · 插件 M`（M 会 +1） |
| 界面「动作」下拉 | 出现 `我的动作`。**看不到就是没加载成功**，先看日志 |

常见失败原因（日志里都带真实原因）：

| 现象 | 原因 |
|---|---|
| `契约版本 N 与宿主 M 不一致：已跳过` | `ContractVersion` 不是 `ActionContract.Version` |
| `模块无法实例化（缺少无参构造）` | 模块类没有 public 无参构造函数 |
| `程序集里没有 IPluginModule 实现` | 类没实现接口 / 不是 public |
| `BadImageFormatException` / 依赖缺失 | 目标框架不对（宿主是 net8.0-windows x64），或带了宿主没有的依赖 |
| 动作 id 被忽略 | 与别的插件**动作 id 撞车**（id 全局唯一） |

**坏插件不会拖垮引擎**：上面任何一种失败都只影响那个插件，其它插件与所有宏照常工作。

---

## 界面是自动生成的，不用你写 UI

动作的参数界面由**你声明的字段**渲染，八种字段类型各有对应控件：

| 类型 | 控件 | 可用约束 |
|---|---|---|
| `Text` | 单行文本框 | `MaxLength`、`Pattern` |
| `MultilineText` | 多行文本框 | `Pattern` |
| `Integer` | 数字框 | `Min`/`Max` |
| `Boolean` | 复选框 | — |
| `Enum` | 下拉框 | `Choices` |
| `Hotkey` | 文本框 + 「录制热键」 | — |
| `Color` | 文本框 + 「取色…」 | 约定 `#rrggbb` |
| `FilePath` | 文本框 + 「浏览…」 | — |

另外两个可选能力：`ITriggerReleaseAction`（按住穿透这类跨时刻语义，宿主在触发键松开时回调你收尾）、
`IActionTimeoutBudget`（动作很慢时按参数声明自己的超时预算，宿主取 `max(全局, 声明)`；
**由你自己声明而超时的不计入熔断**）。

完整的写插件指引（字段约束、旧参数归并、加载排查、自测怎么写）见包根目录的
`PLUGIN-AUTHORING.md`；仓库里 `src\Kmt.Plugins.Web` 是最小的完整插件、`plugins\_template\` 是可直接改的模板。
