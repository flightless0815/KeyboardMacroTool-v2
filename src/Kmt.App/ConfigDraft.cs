using System.Text.Json;
using Kmt.Core.Config;

namespace Kmt.App;

/// <summary>
/// 界面的编辑草稿：一份**内存里的 v3 文档** + 引擎给的那份基线 + 当前编辑位置。
///
/// 设计要点（对应 M2b 边界"显式保存"）：
///  - 所有编辑都改这份草稿，**不碰磁盘**；未保存项数由 <see cref="ConfigDiff"/> 与基线比较得出
///    （于是"改了又改回来"会自动不计数，而不是靠一个容易算错的脏标记）；
///  - 保存 = 把整份草稿 + <see cref="BaseRevision"/> 提交给引擎（整档替换 + 乐观并发）；
///  - 引擎那边被改动时（`revision` 变大），基线过期 → 界面提示"已被外部改动"，由用户决定重载或覆盖。
/// </summary>
internal sealed class ConfigDraft
{
    private PresetDocument _working = new();
    private PresetDocument? _baseline;

    /// <summary>文档结构变了（增删条目）：列表与树需要重建。</summary>
    public event Action? StructureChanged;

    /// <summary>
    /// 只换了"当前选中的是哪一条"，文档本身没变。
    ///
    /// 为什么必须与 <see cref="StructureChanged"/> 分开：两者混用时的表现是"点一条宏，中间列表、
    /// 左树、状态栏设置区全部重建一遍"—— 列表是全清全加，于是每次选择都闪一下（实测反馈）。
    /// 选择变化只需要重画**右侧配置栏**与列表选中态。
    /// </summary>
    public event Action? SelectionChanged;

    /// <summary>只是字段被改了（输入框里的字）：只需要刷新"未保存"提示，不要重建控件（否则会抢焦点）。</summary>
    public event Action? FieldEdited;

    public PresetDocument Document => _working;

    /// <summary>引擎那份文档对应的修订号（保存时作为 baseRevision 提交）。</summary>
    public long BaseRevision { get; private set; }

    /// <summary>引擎最新的修订号（由状态刷新写入）；与 <see cref="BaseRevision"/> 不等表示磁盘已被别人改过。</summary>
    public long EngineRevision { get; private set; }

    public bool Loaded { get; private set; }

    /// <summary>当前编辑位置：顶层 / 应用套 / 宏。删除条目后可能失效，用 <see cref="EnsureSelection"/> 收敛。</summary>
    public string? SelectedPresetId { get; private set; }

    public string? SelectedAppSetId { get; private set; }

    public string? SelectedMacroId { get; private set; }

    /// <summary>搜索与过滤（界面状态，不属于配置）。</summary>
    public string SearchText { get; set; } = "";

    public bool CurrentAppSetOnly { get; set; } = true;

    public string GroupFilter { get; set; } = "";

    /// <summary>未保存的改动（内容与基线比较），界面的"未保存 N 项"与保存提示都用它。</summary>
    public IReadOnlyList<ConfigChange> PendingChanges =>
        _baseline is null ? Array.Empty<ConfigChange>() : ConfigDiff.Compare(_baseline, _working);

    public int DirtyCount => PendingChanges.Count;

    public bool IsDirty => DirtyCount > 0;

    /// <summary>引擎那份文档是否已经过期（磁盘被别的客户端/托盘/手工编辑改过）。</summary>
    public bool BaselineOutdated => Loaded && EngineRevision != BaseRevision;

    public PresetEntry? SelectedPreset =>
        SelectedPresetId is null ? _working.Presets.FirstOrDefault() : _working.FindPreset(SelectedPresetId);

    public AppSetEntry? SelectedAppSet
    {
        get
        {
            PresetEntry? preset = SelectedPreset;
            if (preset is null) return null;

            AppSetEntry? app = PresetEditor.FindAppSet(preset, SelectedAppSetId);
            return app ?? preset.DefaultAppSet();
        }
    }

    public MacroEntry? SelectedMacro
    {
        get
        {
            AppSetEntry? app = SelectedAppSet;
            if (app is null || SelectedMacroId is null) return null;

            return app.Macros.FirstOrDefault(m => string.Equals(m.Id, SelectedMacroId, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// 载入引擎给的文档作为新基线（启动、保存成功、重新载入、外部改动后的重载都走这里）。
    /// 载入会**丢弃草稿**，所以调用方必须先处理未保存改动。
    /// </summary>
    public void Load(JsonElement document, long revision)
    {
        PresetDocument? parsed = PresetDocumentJson.Deserialize(document);
        if (parsed is null)
        {
            // 界面不该把"解析不了"变成空文档：那会让下一次保存把用户配置清掉。
            throw new InvalidOperationException("引擎返回的配置无法解析（版本号或结构不受支持）");
        }

        _working = parsed;
        _baseline = PresetDocumentJson.Deserialize(document);
        BaseRevision = revision;
        EngineRevision = revision;
        Loaded = true;

        EnsureSelection();
        StructureChanged?.Invoke();
    }

    /// <summary>保存成功后：引擎那边已经是新修订号，草稿成为新基线。</summary>
    public void AcceptSaved(long revision)
    {
        BaseRevision = revision;
        EngineRevision = revision;
        _baseline = PresetDocumentJson.Deserialize(PresetDocumentJson.ToJsonElement(_working));
        FieldEdited?.Invoke();
    }

    public void NoteEngineRevision(long revision)
    {
        EngineRevision = revision;
    }

    public JsonElement ToJsonElement() => PresetDocumentJson.ToJsonElement(_working);

    // ---------------- 选择 ----------------

    public void SelectPreset(string? presetId)
    {
        SelectedPresetId = presetId;
        SelectedAppSetId = null;
        SelectedMacroId = null;
        EnsureSelection();
        SelectionChanged?.Invoke();
    }

    public void SelectAppSet(string? appSetId)
    {
        SelectedAppSetId = appSetId;
        SelectedMacroId = null;
        EnsureSelection();
        SelectionChanged?.Invoke();
    }

    public void SelectMacro(string? macroId)
    {
        SelectedMacroId = macroId;
        SelectionChanged?.Invoke();
    }

    /// <summary>把选择收敛到仍然存在的条目上（删除之后必须调用，否则界面会指向已消失的对象）。</summary>
    public void EnsureSelection()
    {
        if (_working.Presets.Count == 0)
        {
            SelectedPresetId = SelectedAppSetId = SelectedMacroId = null;
            return;
        }

        if (SelectedPreset is null) SelectedPresetId = _working.Presets[0].Id;

        PresetEntry? preset = SelectedPreset!;
        AppSetEntry? app = PresetEditor.FindAppSet(preset, SelectedAppSetId);
        if (app is null)
        {
            app = preset.DefaultAppSet();
            SelectedAppSetId = app?.Id;
        }

        if (SelectedMacroId is not null && app is not null &&
            !app.Macros.Any(m => string.Equals(m.Id, SelectedMacroId, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedMacroId = null;
        }
    }

    // ---------------- 编辑入口（全部走 Core 的 PresetEditor，界面只是调用方） ----------------

    public PresetEntry AddPreset(string name)
    {
        PresetEntry preset = PresetEditor.AddPreset(_working, name);
        SelectedPresetId = preset.Id;
        SelectedAppSetId = preset.DefaultAppSet()?.Id;
        SelectedMacroId = null;
        RaiseStructure();
        return preset;
    }

    public void RemoveSelectedPreset()
    {
        if (SelectedPreset is null) return;
        if (!PresetEditor.RemovePreset(_working, SelectedPreset.Id)) return;

        SelectedPresetId = null;
        SelectedAppSetId = null;
        SelectedMacroId = null;
        EnsureSelection();
        RaiseStructure();
    }

    public void RenameSelectedPreset(string name)
    {
        if (SelectedPreset is null) return;
        PresetEditor.RenamePreset(_working, SelectedPreset.Id, name);
        RaiseStructure();
    }

    public AppSetEntry? AddAppSet(string name)
    {
        if (SelectedPreset is null) return null;

        AppSetEntry? app = PresetEditor.AddAppSet(_working, SelectedPreset.Id, name);
        if (app is not null)
        {
            SelectedAppSetId = app.Id;
            SelectedMacroId = null;
            RaiseStructure();
        }

        return app;
    }

    public void RemoveSelectedAppSet()
    {
        if (SelectedPreset is null || SelectedAppSet is null) return;
        if (!PresetEditor.RemoveAppSet(_working, SelectedPreset.Id, SelectedAppSet.Id)) return;

        SelectedAppSetId = null;
        SelectedMacroId = null;
        EnsureSelection();
        RaiseStructure();
    }

    public void RenameSelectedAppSet(string name)
    {
        if (SelectedPreset is null || SelectedAppSet is null) return;
        PresetEditor.RenameAppSet(_working, SelectedPreset.Id, SelectedAppSet.Id, name);
        RaiseStructure();
    }

    public void SetSelectedAppSetDefault()
    {
        if (SelectedPreset is null || SelectedAppSet is null) return;
        PresetEditor.SetDefaultAppSet(_working, SelectedPreset.Id, SelectedAppSet.Id);
        RaiseStructure();
    }

    public void SetSelectedAppSetMatch(IEnumerable<string> processNames)
    {
        if (SelectedPreset is null || SelectedAppSet is null) return;
        PresetEditor.SetAppSetMatch(_working, SelectedPreset.Id, SelectedAppSet.Id, processNames);
        RaiseStructure();
    }

    /// <summary>
    /// 指定目标的匹配提交：给"未提交输入"用 —— 用户打完字可能先切走了条目，
    /// 那份输入属于**当时**那个应用套，不能按现在的选中项写。
    /// </summary>
    public void SetAppSetMatch(string presetId, string appSetId, IEnumerable<string> processNames)
    {
        if (!PresetEditor.SetAppSetMatch(_working, presetId, appSetId, processNames)) return;
        RaiseStructure();
    }

    /// <summary>
    /// 把给定的宏移动到目标下标之前（列表拖动重排用）。返回实际移动的条数。
    /// 顺序在运行期有意义（触发条件完全相同时取列表靠前者），所以只改顺序、不做归一化。
    /// </summary>
    public int MoveMacros(IReadOnlyList<string> macroIds, int targetIndex)
    {
        if (SelectedPreset is null || SelectedAppSet is null || macroIds.Count == 0) return 0;

        int moved = PresetEditor.MoveMacros(_working, SelectedPreset.Id, SelectedAppSet.Id, macroIds, targetIndex);
        if (moved > 0) RaiseStructure();
        return moved;
    }

    public MacroEntry? AddMacro(string? name = null)
    {
        if (SelectedPreset is null || SelectedAppSet is null) return null;

        MacroEntry? macro = PresetEditor.AddMacro(_working, SelectedPreset.Id, SelectedAppSet.Id, name);
        if (macro is not null)
        {
            SelectedMacroId = macro.Id;
            RaiseStructure();
        }

        return macro;
    }

    public void DuplicateSelectedMacro()
    {
        if (SelectedPreset is null || SelectedAppSet is null || SelectedMacro is null) return;

        MacroEntry? copy = PresetEditor.DuplicateMacro(_working, SelectedPreset.Id, SelectedAppSet.Id, SelectedMacro.Id);
        if (copy is not null)
        {
            SelectedMacroId = copy.Id;
            RaiseStructure();
        }
    }

    public void RemoveSelectedMacro()
    {
        if (SelectedPreset is null || SelectedAppSet is null || SelectedMacro is null) return;

        string id = SelectedMacro.Id;
        if (!PresetEditor.RemoveMacro(_working, SelectedPreset.Id, SelectedAppSet.Id, id)) return;

        SelectedMacroId = null;
        EnsureSelection();
        RaiseStructure();
    }

    public void SetMacroEnabled(string macroId, bool enabled)
    {
        MacroEntry? macro = FindMacro(macroId);
        if (macro is null || macro.Enabled == enabled) return;

        macro.Enabled = enabled;
        RaiseStructure();
    }

    public void SetGroupEnabled(string group, bool enabled)
    {
        if (SelectedPreset is null || SelectedAppSet is null) return;
        if (PresetEditor.SetGroupEnabled(_working, SelectedPreset.Id, SelectedAppSet.Id, group, enabled) == 0) return;

        RaiseStructure();
    }

    /// <summary>给一批宏设置分组（空串＝不分组）：返回真正被改动的条数。
    ///
    /// 与 <see cref="SetMacroEnabled"/> 一样走结构刷新：分组下拉/分组过滤器都跟着重建。</summary>
    public int SetMacroGroup(IReadOnlyList<string> macroIds, string? group)
    {
        if (SelectedPreset is null || SelectedAppSet is null || macroIds.Count == 0) return 0;

        int changed = PresetEditor.SetMacroGroup(_working, SelectedPreset.Id, SelectedAppSet.Id, macroIds, group);
        if (changed == 0) return 0;

        RaiseStructure();
        return changed;
    }

    /// <summary>整个文档里出现过的分组名（右栏"分组"下拉的来源，见 <see cref="PresetEditor.AllGroups"/>）。</summary>
    public IReadOnlyList<string> AllGroups() => PresetEditor.AllGroups(_working);

    public MacroEntry? FindMacro(string macroId) =>
        SelectedPreset?.Apps.SelectMany(a => a.Macros)
            .FirstOrDefault(m => string.Equals(m.Id, macroId, StringComparison.OrdinalIgnoreCase));

    /// <summary>只改字段（不触发列表重建，避免输入时被抢焦点）。</summary>
    public void Edit(Action<PresetDocument> edit)
    {
        edit(_working);
        FieldEdited?.Invoke();
    }

    /// <summary>当前应用套里要显示的宏（考虑搜索与"仅当前应用套"）。</summary>
    public IReadOnlyList<MacroEntry> VisibleMacros()
    {
        PresetEntry? preset = SelectedPreset;
        if (preset is null) return Array.Empty<MacroEntry>();

        string? appSetId = CurrentAppSetOnly ? SelectedAppSet?.Id : null;
        IReadOnlyList<MacroEntry> macros = PresetEditor.Search(preset, appSetId, SearchText);

        if (!string.IsNullOrEmpty(GroupFilter))
        {
            macros = macros.Where(m => string.Equals(m.Group ?? "", GroupFilter, StringComparison.Ordinal)).ToList();
        }

        return macros;
    }

    private void RaiseStructure()
    {
        EnsureSelection();
        StructureChanged?.Invoke();
    }
}
