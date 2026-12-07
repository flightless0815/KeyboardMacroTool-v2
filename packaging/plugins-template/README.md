# 插件模板（未编译）

这个文件夹里是**源码**，不是插件：引擎只加载 `plugins\` 目录**根下**的 `*.dll`，
所以放在子文件夹里的模板永远不会被当成插件加载 —— 留在这里只是为了让你少写样板代码。

## 五分钟做一个自己的动作

```text
1. 就地改（或把整个 _template 文件夹复制到别处，改名成你的工程，例如 D:\code\Kmt.Plugins.MyThing）
2. 改 MyPlugin.csproj
   - 就地改：只改 RootNamespace / AssemblyName（Kmt.Contracts 已经指向安装目录，能直接编译）
   - 复制到别处：还要把 Kmt.Contracts 的 HintPath 改成你的实际路径；
     工程放进本仓库 src\ 下时用 csproj 末尾注释里的「方式 A」（ProjectReference）
3. 改 MyModule.cs：命名空间、插件 id、动作 id / 显示名 / 字段
4. 编译：
       dotnet build MyPlugin.csproj -c Release
   产物在 bin\Release\net8.0\你的工程名.dll（net8.0-windows 则在 ...\net8.0-windows\）
5. 把那个 DLL 复制到本目录的上一级（plugins\），重启引擎：
   - 引擎日志会打印 [PLUGIN] 插件 你的.dll（你的 id）已加载：动作 1 个（你的动作 id）
   - 界面的「动作」下拉里就会出现你的动作，参数表单按你声明的字段渲染
```

## 一个 DLL 一个功能

随包的六个插件就是照这个约定做的：`Kmt.Plugins.Text`（输入文本）、`Kmt.Plugins.OpenApp`（打开程序）、
`Kmt.Plugins.KeyMap`（按键映射）、`Kmt.Plugins.Web`（打开网址）、`Kmt.Plugins.Shell`（执行 PowerShell）、
`Kmt.Plugins.WindowTopmost`（窗口置顶）—— 每个 DLL 恰好一个动作（插件 id 用功能名，动作 id 是它写进配置里的名字）。

想改哪个功能就只动那一个工程；不想要哪个功能，删掉那一个 DLL 就行，其余功能不受影响。

## 踩坑提醒

- **契约版本**：`ContractVersion => ActionContract.Version` 照抄即可。版本不一致引擎会跳过并记日志（不崩）。
- **只引用 Kmt.Contracts**：引用宿主内部程序集（`Kmt.Engine` / `Kmt.Infrastructure` / `Kmt.Core`）
  会在加载时被拒 —— 那等于绕过契约。
- **动作 id 别改**：配置里存的是动作 id，改了等于把使用者的宏改坏。
- **别自己 P/Invoke 注入按键**：用 `IActionContext` 给的能力（签名标记、按键抬起兜底都由宿主处理）。
- **`AllowTryRun`**：会真的产生副作用的动作（启动程序、跑脚本）写 `false`，界面上就不给「试运行」按钮。

完整契约说明（字段类型全表、可选能力、失败处理）见上一级目录的 `PLUGIN-AUTHORING.md` 与 `README.md`。
