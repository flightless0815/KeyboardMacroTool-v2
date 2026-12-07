using Kmt.Contracts.Actions;
using Kmt.Infrastructure.Plugins;

namespace Kmt.Infrastructure.Actions;

/// <summary>
/// 引擎侧的动作目录：当前可用的动作 + 每个插件的加载结果。
///
/// 它是**界面渲染动作界面的唯一输入源**（经 IPC 的 <c>GetActions</c>/<c>Actions</c> 下发）：
/// 界面不认识任何具体动作，只认识这份目录里的字段描述。
/// </summary>
public sealed class ActionCatalog
{
    private readonly Dictionary<string, LoadedAction> _byId;

    public ActionCatalog(string pluginsDirectory, IReadOnlyList<LoadedAction> actions, IReadOnlyList<PluginDescriptor> plugins)
    {
        PluginsDirectory = pluginsDirectory;
        Actions = actions;
        Plugins = plugins;

        _byId = new Dictionary<string, LoadedAction>(StringComparer.OrdinalIgnoreCase);
        foreach (LoadedAction action in actions)
        {
            _byId[action.Descriptor.Id] = action;
        }
    }

    public string PluginsDirectory { get; }

    public IReadOnlyList<LoadedAction> Actions { get; }

    public IReadOnlyList<PluginDescriptor> Plugins { get; }

    /// <summary>目录里一个动作都没有（插件目录为空或全部加载失败）—— 界面据此弹一次提示。</summary>
    public bool IsEmpty => Actions.Count == 0;

    public int FailedPluginCount => Plugins.Count(plugin => !plugin.Loaded);

    public ActionDescriptor? Find(string? actionId) =>
        actionId is not null && _byId.TryGetValue(actionId, out LoadedAction? action) ? action.Descriptor : null;

    public IMacroAction? FindAction(string? actionId) =>
        actionId is not null && _byId.TryGetValue(actionId, out LoadedAction? action) ? action.Action : null;

    public string? PluginIdOf(string? actionId) =>
        actionId is not null && _byId.TryGetValue(actionId, out LoadedAction? action) ? action.PluginId : null;

    public ActionCatalogSnapshot ToSnapshot() => new(
        ActionContract.Version,
        PluginsDirectory,
        Actions.Select(action => action.Descriptor).ToList(),
        Plugins);

    public static ActionCatalog Empty(string pluginsDirectory) =>
        new(pluginsDirectory, Array.Empty<LoadedAction>(), Array.Empty<PluginDescriptor>());
}
