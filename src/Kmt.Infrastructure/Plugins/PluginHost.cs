using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Kmt.Contracts.Actions;

namespace Kmt.Infrastructure.Plugins;

/// <summary>一个插件程序集里加载成功的模块：它的动作、以及每个动作的描述（界面渲染用）。</summary>
public sealed record LoadedPlugin(
    string ModuleId,
    string AssemblyPath,
    string Sha256,
    int ContractVersion,
    string? Error,
    IReadOnlyList<LoadedAction> Actions)
{
    public bool Loaded => Error is null;
}

/// <summary>一个可用动作：插件实现 + 它的自我介绍 + 它属于哪个插件（熔断按插件计）。</summary>
public sealed record LoadedAction(string PluginId, IMacroAction Action, ActionDescriptor Descriptor);

/// <param name="Plugins">每个程序集的加载结果（成功与失败都在里面，界面要能说清"哪个没起来、为什么"）。</param>
/// <param name="Actions">所有可用动作（按 id 去重，先加载的优先）。</param>
public sealed record PluginHostResult(IReadOnlyList<LoadedPlugin> Plugins, IReadOnlyList<LoadedAction> Actions)
{
    public static PluginHostResult Empty { get; } = new(Array.Empty<LoadedPlugin>(), Array.Empty<LoadedAction>());
}

/// <summary>
/// 动作插件宿主：扫程序目录下 <c>plugins\*.dll</c>，每个程序集用**独立的 collectible 加载上下文**载入。
///
/// 三条硬规则（都来自 ADR 0003 与 M3a 边界）：
///  1. **契约解析到宿主副本**：<c>Kmt.Contracts</c> 必须用宿主那一份，否则插件里的 <see cref="IPluginModule"/>
///     与宿主的不是同一个类型，`is IPluginModule` 永远为 false（这是最经典的插件坑）；
///  2. **坏插件不拖垮引擎**：版本不匹配 / 不是 .NET 程序集 / 构造抛异常 / 描述抛异常 → 记下来、跳过，
///     其余插件照常加载，引擎照常运行；
///  3. **留痕**：记录程序集路径与 SHA256（出现问题时第一件事就是确认"跑的是哪一份插件"）。
///
/// 只从**程序目录**加载（M3a 决策）：安装/更新插件通常需要管理员权限，换来的是不存在
/// "用户目录里的 DLL 被临时替换"这种更隐蔽的风险。
/// </summary>
public sealed class PluginHost : IDisposable
{
    private readonly List<PluginLoadContext> _contexts = new();
    private readonly Action<string>? _log;
    private bool _disposed;

    public PluginHost(string pluginsDirectory, Action<string>? log = null)
    {
        // 边界上规范化一次：插件程序集要走 AssemblyLoadContext.LoadFromAssemblyPath，它**只收绝对路径**。
        // 传相对路径时它的报错是 "Path ... is not an absolute path"，而那行错误只出现在"每条插件都加载
        // 失败"的日志里 —— 看起来像插件全坏了，实际只是目录参数写法不同。这里挡在门口。
        PluginsDirectory = string.IsNullOrWhiteSpace(pluginsDirectory)
            ? pluginsDirectory
            : Path.GetFullPath(pluginsDirectory);
        _log = log;
    }

    public string PluginsDirectory { get; }

    /// <summary>程序目录下默认的插件目录。</summary>
    public static string DefaultDirectory => Path.Combine(AppContext.BaseDirectory, "plugins");

    public PluginHostResult Load()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PluginHost));

        if (!Directory.Exists(PluginsDirectory))
        {
            _log?.Invoke($"插件目录不存在：{PluginsDirectory}（本次没有任何动作插件，动作参数将不可编辑）");
            return PluginHostResult.Empty;
        }

        var plugins = new List<LoadedPlugin>();
        var actions = new List<LoadedAction>();
        var seenActionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string path in Directory.GetFiles(PluginsDirectory, "*.dll").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            string fileName = Path.GetFileName(path);
            string sha256 = ComputeSha256(path);
            PluginLoadContext? context = null;

            try
            {
                context = new PluginLoadContext(path);
                _contexts.Add(context);

                Assembly assembly = context.LoadFromAssemblyPath(path);
                IReadOnlyList<Type> modules = FindModules(assembly);

                if (modules.Count == 0)
                {
                    plugins.Add(new LoadedPlugin(fileName, path, sha256, 0,
                        "程序集里没有 IPluginModule 实现（它不是动作插件）", Array.Empty<LoadedAction>()));
                    _log?.Invoke($"跳过插件 {fileName}：没有 IPluginModule 实现");
                    continue;
                }

                foreach (Type moduleType in modules)
                {
                    LoadModule(moduleType, fileName, path, sha256, plugins, actions, seenActionIds);
                }
            }
            catch (Exception ex)
            {
                // 加载失败（不是 .NET 程序集、依赖缺失、静态构造抛异常……）：记下来，继续下一个。
                // 同样取 GetBaseException：反射/加载把真实原因包了一层，只取外层等于没写原因。
                string message = ex.GetBaseException().Message;
                plugins.Add(new LoadedPlugin(fileName, path, sha256, 0,
                    $"{ex.GetBaseException().GetType().Name}：{message}", Array.Empty<LoadedAction>()));
                _log?.Invoke($"插件 {fileName} 加载失败：{ex.GetBaseException().GetType().Name} {message}");
            }
        }

        _log?.Invoke($"插件加载完成：{plugins.Count(p => p.Loaded)} 个可用 / {plugins.Count(p => !p.Loaded)} 个失败，" +
                     $"动作 {actions.Count} 个（目录 {PluginsDirectory}）");

        return new PluginHostResult(plugins, actions);
    }

    private void LoadModule(
        Type moduleType,
        string fileName,
        string path,
        string sha256,
        List<LoadedPlugin> plugins,
        List<LoadedAction> actions,
        HashSet<string> seenActionIds)
    {
        try
        {
            if (Activator.CreateInstance(moduleType) is not IPluginModule module)
            {
                plugins.Add(new LoadedPlugin(fileName, path, sha256, 0, "模块无法实例化（缺少无参构造）", Array.Empty<LoadedAction>()));
                return;
            }

            int contractVersion = module.ContractVersion;
            if (contractVersion != ActionContract.Version)
            {
                plugins.Add(new LoadedPlugin(fileName, path, sha256, contractVersion,
                    $"契约版本 {contractVersion} 与宿主 {ActionContract.Version} 不一致：已跳过（不崩，也不执行它的动作）",
                    Array.Empty<LoadedAction>()));
                _log?.Invoke($"跳过插件 {fileName}：契约版本 {contractVersion} ≠ {ActionContract.Version}");
                return;
            }

            var loaded = new List<LoadedAction>();
            var descriptors = new List<ActionDescriptor>();

            foreach (IMacroAction action in module.CreateActions())
            {
                ActionDescriptor descriptor;
                try
                {
                    descriptor = action.Describe();
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"插件 {fileName} 的动作描述失败（已跳过该动作）：{ex.GetType().Name} {ex.Message}");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(descriptor.Id))
                {
                    _log?.Invoke($"插件 {fileName} 声明了一个没有 id 的动作（已跳过）");
                    continue;
                }

                if (!seenActionIds.Add(descriptor.Id))
                {
                    _log?.Invoke($"动作 id 重复：{descriptor.Id}（后加载的插件 {fileName} 的这一个被忽略）");
                    continue;
                }

                loaded.Add(new LoadedAction(module.Id ?? fileName, action, descriptor));
                descriptors.Add(descriptor);
                actions.Add(new LoadedAction(module.Id ?? fileName, action, descriptor));
            }

            plugins.Add(new LoadedPlugin(module.Id ?? fileName, path, sha256, contractVersion, null, loaded));
            _log?.Invoke($"插件 {fileName}（{module.Id}）已加载：动作 {loaded.Count} 个" +
                         (loaded.Count == 0 ? "（它没有声明任何动作）" : $"（{string.Join("、", descriptors.Select(d => d.Id))}）"));
        }
        catch (Exception ex)
        {
            // 注意用 GetBaseException：反射调用会把真实异常包在 TargetInvocationException 里，
            // 只取 ex.Message 会得到"Exception has been thrown by the target of an invocation."
            // 这种对排查毫无用处的文本（而这段文本正是界面要显示给用户的原因）。
            string message = ex.GetBaseException().Message;
            plugins.Add(new LoadedPlugin(fileName, path, sha256, 0, $"CreateActions 抛异常：{message}", Array.Empty<LoadedAction>()));
            _log?.Invoke($"插件 {fileName} 的 CreateActions 抛异常（已跳过）：{ex.GetBaseException().GetType().Name} {message}");
        }
    }

    private static IReadOnlyList<Type> FindModules(Assembly assembly)
    {
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            // 部分类型加载失败是常态（依赖不齐），能用的那几个仍然要用
            types = ex.Types.Where(type => type is not null).Cast<Type>().ToArray();
        }

        return types
            .Where(type => type is { IsAbstract: false, IsInterface: false } &&
                           typeof(IPluginModule).IsAssignableFrom(type))
            .ToList();
    }

    private static string ComputeSha256(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch
        {
            return "";
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (PluginLoadContext context in _contexts)
        {
            try
            {
                context.Unload();
            }
            catch
            {
                // 卸载失败（插件还有引用）不影响进程退出
            }
        }

        _contexts.Clear();
    }
}

/// <summary>
/// 插件的加载上下文：**契约解析到宿主副本**，其余依赖走插件自己目录。
/// collectible 是为了引擎退出/重载时能把插件卸载掉（否则插件程序集永远钉在进程里）。
/// </summary>
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private static readonly string ContractAssemblyName = typeof(IPluginModule).Assembly.GetName().Name!;
    private readonly AssemblyDependencyResolver _resolver;

    public PluginLoadContext(string pluginPath)
        : base($"Kmt.Plugin:{Path.GetFileNameWithoutExtension(pluginPath)}", isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(pluginPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // 契约必须与宿主共用同一份：插件里的 IPluginModule 与宿主的必须是同一个类型。
        if (string.Equals(assemblyName.Name, ContractAssemblyName, StringComparison.OrdinalIgnoreCase))
        {
            return typeof(IPluginModule).Assembly;
        }

        string? path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is null ? null : LoadFromAssemblyPath(path);
    }
}
