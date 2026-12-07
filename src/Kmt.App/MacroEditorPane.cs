using System.Text.Json;
using System.Windows.Forms;
using Kmt.Contracts;
using Kmt.Contracts.Actions;
using Kmt.Core.Config;

namespace Kmt.App;

/// <summary>
/// 右栏：选中宏的编辑区。
///
/// **M3a 起，动作参数区不再按动作写死**：它只有一块表单宿主，内容由
/// <see cref="ActionFormRenderer"/> 按引擎下发的 <see cref="ActionDescriptor"/> 渲染。
/// 界面因此不认识任何具体动作（旧版这里有六个面板 + 一张硬编码的动作名表，
/// 加一个动作就要改三处界面代码）。
///
/// 热键/触发方式/开关这些**触发条件**仍然由编辑区自己画：它们是引擎的通用概念，
/// 不是插件的东西 —— 插件只描述"动作有哪些参数"。
///
/// 布局：外层 Panel 负责滚动，网格按内容自撑高度（Dock=Top + AutoSize）。
/// 反过来做（网格 Dock=Fill + AutoScroll）会让最后一个绝对行被拉伸去填满可视区 ——
/// 实测那行会从 96px 变成 2300px，表现就是"参数区只剩一行、滚动条却还很长、下面一大片空白"。
///
/// 所有改动只写草稿，顶栏的"未保存 N 项"与 Ctrl+S 才是提交动作。
/// </summary>
internal sealed class MacroEditorPane : Panel
{
    private readonly ConfigDraft _draft;

    private readonly Label _header = new() { AutoSize = true, Font = Theme.TitleFont };
    private readonly TextBox _name = new();
    private readonly ComboBox _group = new() { DropDownStyle = ComboBoxStyle.DropDown };
    private readonly ComboBox _action = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _mode = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _hotkey = new();
    private readonly Button _recordHotkey = new() { Text = "录制热键", AutoSize = true, Margin = new Padding(6, 0, 0, 0) };
    private readonly CheckBox _enabled = new() { Text = "启用", AutoSize = true, Checked = true };
    private readonly CheckBox _partial = new() { Text = "允许非完全匹配", AutoSize = true, Checked = true };
    private readonly CheckBox _blockOriginal = new() { Text = "屏蔽原热键", AutoSize = true };

    /// <summary>动作参数区：只读占位 / schema 表单都挂在这里。</summary>
    private readonly Panel _actionHost = new() { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };

    private readonly Label _actionNote = new() { AutoSize = false, ForeColor = Theme.Muted };

    private readonly ActionFormRenderer _renderer;
    private readonly HotkeyRecorder _hotkeyRecorder;
    private readonly IHotkeyRecordingHost _recordingHost;

    // AutoSize=false + 固定行高：会换行的标签放在 AutoSize 行里时，网格会在"列宽还没确定"时测量它，
    // 把它当成要换行几十行（实测那一行被撑到 2046px）。锁定行高、让它在自己格子里换行即可。
    private readonly Label _hotkeyHint = new() { AutoSize = false, ForeColor = Theme.Muted };

    private readonly Panel _scrollHost = new() { Dock = DockStyle.Fill, AutoScroll = true };

    private readonly TableLayoutPanel _grid = new()
    {
        Dock = DockStyle.Top,
        ColumnCount = 1,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        GrowStyle = TableLayoutPanelGrowStyle.AddRows,
    };

    private ActionCatalogSnapshot? _catalog;
    private bool _binding;
    private bool _catalogEmptyNotified;

    /// <summary>当前绑定到界面上的那条宏（保存前校验以它为准，而不是"草稿里选中的那条"）。</summary>
    private MacroEntry? _bound;

    public MacroEditorPane(ConfigDraft draft, IHotkeyRecordingHost recordingHost)
    {
        _draft = draft;
        _recordingHost = recordingHost;
        Dock = DockStyle.Fill;
        Padding = Theme.PanePadding;

        _mode.Items.AddRange(new object[] { "全按触发", "顺序按下触发" });

        _renderer = new ActionFormRenderer(recordingHost, () => ApplyMacro(_ => { }));

        Build();

        // 热键录制同样走引擎的键盘钩子（界面收不到 Win 组合与 Copilot 键）。
        _hotkeyRecorder = HotkeyRecorder.Attach(_hotkey, _recordHotkey, recordingHost,
            text => ApplyHotkey(text));
    }

    /// <summary>「测试动作」被点了：把当前动作 id 与已填参数交给主窗口去试运行。</summary>
    public event Action<string, ActionParameters>? TestRequested;

    private void Build()
    {
        _actionHost.Controls.Add(_renderer.View);
        _renderer.View.Dock = DockStyle.Top;

        AddRow(Label("名称"));
        AddRow(_name);

        AddRow(Label("分组（可空；单层，用于组织与组级启停。下拉里是这份配置用过的分组名，也可以直接打新的）"));
        AddRow(_group);

        AddRow(Label("动作"));
        AddRow(_action);

        AddRow(Label("触发方式"));
        AddRow(_mode);

        AddRow(Label("热键"));
        AddRow(RowOf(_hotkey, _recordHotkey));

        AddRow(CheckRow(_enabled, _partial, _blockOriginal));

        AddRow(Label("动作参数（字段由插件声明）"));
        AddRow(_actionHost);

        AddRow(_actionNote, 40);

        var testAction = new Button { Text = "测试动作", AutoSize = true };
        var tip = new ToolTip();
        tip.SetToolTip(testAction, "让引擎试运行一次这个动作（不写配置、不改宏状态），结果会显示在状态栏。");
        testAction.Click += (_, _) =>
        {
            if (_draft.SelectedMacro is not { } macro) return;

            var parameters = new ActionParameters();
            _renderer.Store(parameters);
            TestRequested?.Invoke(macro.Action?.Id ?? "", parameters);
        };
        AddRow(RowOf(testAction));

        AddRow(_hotkeyHint, 48);

        _scrollHost.Controls.Add(_grid);
        Controls.Add(_scrollHost);

        // ---- 事件 ----
        _name.TextChanged += (_, _) => ApplyMacro(m => m.Name = _name.Text);
        _group.TextChanged += (_, _) => ApplyMacro(m => m.Group = _group.Text);
        _hotkey.TextChanged += (_, _) => ApplyHotkey(_hotkey.Text);

        _mode.SelectedIndexChanged += (_, _) =>
        {
            if (_binding) return;
            ApplyMacro(m => m.Trigger!.Mode = _mode.SelectedIndex == 1 ? "sequence" : "all");
        };

        _action.SelectedIndexChanged += (_, _) =>
        {
            if (_binding) return;

            string id = ActionIdAt(_action.SelectedIndex);
            ApplyMacro(m => m.Action!.Id = id);
            Bind(_draft.SelectedMacro);
        };

        _enabled.CheckedChanged += (_, _) => ApplyMacro(m => m.Enabled = _enabled.Checked);
        _partial.CheckedChanged += (_, _) => ApplyMacro(m => m.Trigger!.PartialMatch = _partial.Checked);
        _blockOriginal.CheckedChanged += (_, _) => ApplyMacro(m => m.Trigger!.BlockOriginal = _blockOriginal.Checked);

        _draft.StructureChanged += () => Bind(_draft.SelectedMacro);

        // 换选中的宏时只重绑右栏（文档没变），所以走"选择变化"这条轻事件。
        _draft.SelectionChanged += () => Bind(_draft.SelectedMacro);
    }

    /// <summary>
    /// 引擎下发的动作目录（界面渲染动作界面的**唯一**输入）。
    /// 目录为空时动作参数只读，其余功能照常 —— 而且只在"确实连上了引擎"时提示一次。
    /// </summary>
    public void SetCatalog(ActionCatalogSnapshot? catalog, bool connected, Action<string>? notify)
    {
        bool changed = catalog?.Actions.Count != _catalog?.Actions.Count ||
                       catalog?.Plugins.Count != _catalog?.Plugins.Count;
        _catalog = catalog;

        if (changed) Bind(_draft.SelectedMacro);

        if (!connected || catalog is null || !catalog.IsEmpty) return;
        if (_catalogEmptyNotified) return;

        _catalogEmptyNotified = true;
        notify?.Invoke(
            "未找到动作插件，动作参数暂不可编辑，其余功能正常使用。\n\n" +
            $"插件目录：{catalog.PluginsDirectory}\n" +
            "把动作插件（Kmt.Plugins.*.dll）放进这个目录后重启引擎即可。");
    }

    /// <summary>把当前选中的宏绑定到各字段；没有选中时提示"未选中"。</summary>
    public void Bind(MacroEntry? macro)
    {
        _bound = macro;
        _binding = true;
        try
        {
            bool has = macro is not null;
            foreach (Control control in _grid.Controls) control.Enabled = has;

            _header.Text = has ? $"编辑：{macro!.Name}" : "未选中宏（在中间列表里选一条，或点「新建」）";

            if (!has)
            {
                _action.Items.Clear();
                _renderer.Clear();
                _actionNote.Text = "";
                return;
            }

            _name.Text = macro!.Name;
            _group.Text = macro.Group ?? "";
            RefreshGroupChoices(macro.Group ?? "");
            _hotkey.Text = macro.Trigger?.Hotkey ?? "";
            _mode.SelectedIndex = (macro.Trigger?.Mode ?? "all") == "sequence" ? 1 : 0;
            _enabled.Checked = macro.Enabled;
            _partial.Checked = macro.Trigger?.PartialMatch ?? true;
            _blockOriginal.Checked = macro.Trigger?.BlockOriginal ?? false;

            string actionId = macro.Action?.Id ?? "";
            FillActionCombo(actionId);
            _action.SelectedIndex = Math.Max(0, IndexOfAction(actionId));

            ActionDescriptor? descriptor = _catalog?.Find(actionId);
            if (descriptor is null)
            {
                // 动作不在目录里（插件没装/没迁移）：**只读展示原始参数**，保存时原样保留。
                _renderer.Build(null, macro.Action?.Parameters ?? new ActionParameters());
                _actionNote.ForeColor = Theme.Warning;
                _actionNote.Text = _catalog is null
                    ? "未连接引擎：动作参数暂不可编辑（参数会原样保留）。"
                    : $"动作「{actionId}」不在当前动作目录里（插件未安装或该动作尚未迁移）：" +
                      "参数只读展示、保存时原样保留，其余功能照常。";
            }
            else
            {
                _renderer.Build(descriptor, macro.Action?.Parameters ?? new ActionParameters());
                _actionNote.ForeColor = Theme.Muted;
                _actionNote.Text = descriptor.AllowTryRun
                    ? "这个动作支持「测试动作」（试运行一次，不写配置）。"
                    : "这个动作不支持试运行（它会真的产生效果，例如启动程序）。";
            }

            string hotkey = macro.Trigger?.Hotkey ?? "";
            string? error = null;
            bool valid = hotkey.Length == 0 || HotkeyRecorder.TryValidate(hotkey, macro.Trigger?.Mode ?? "all", out error);
            _hotkeyHint.ForeColor = valid ? Theme.Muted : Theme.Error;
            _hotkeyHint.Text = valid
                ? "热键写法：修饰键在前，用 + 连接（ctrl+alt+f10）；顺序触发时普通键按先后依次按下。"
                : "热键无法解析：" + error;
        }
        finally
        {
            _binding = false;
        }
    }

    /// <summary>
    /// 保存前校验：必填项缺失就拦住保存（并把焦点移到那个字段）。
    /// 参数只读的动作（不在目录里）不参与校验 —— 它的内容我们看不懂，也不该拦。
    /// </summary>
    public bool ValidateForSave(out string? error, out Control? focus)
    {
        error = null;
        focus = null;

        // 以"正在显示的那条宏"为准（<see cref="Bind"/> 记下来的）。真实使用里它就是草稿选中的那条，
        // 但以显示内容为准更诚实：校验的必须是用户眼睛看到的这一份。
        MacroEntry? macro = _bound ?? _draft.SelectedMacro;
        if (macro is null) return true;

        ActionDescriptor? descriptor = _catalog?.Find(macro.Action?.Id);
        if (descriptor is null) return true;

        bool ok = _renderer.Validate(macro.Action!.Parameters, out error, out focus);
        _actionNote.Text = ok
            ? _renderer.Warnings.Count > 0 ? string.Join("；", _renderer.Warnings) : _actionNote.Text
            : error;

        if (!ok) _actionNote.ForeColor = Theme.Error;
        return ok;
    }

    /// <summary>引擎回报的录制结果（事件 <c>hotkey_recorded</c>）：热键框或参数里的热键字段。</summary>
    public void OnHotkeyRecorded(JsonElement payload)
    {
        if (_hotkeyRecorder.IsRecording)
        {
            string reason = ReadString(payload, "reason") ?? "";
            if (reason == HotkeyRecordingReasons.Completed)
            {
                _hotkeyRecorder.Complete(ReadString(payload, "text") ?? "", DescribeKeys(payload));
            }
            else
            {
                _hotkeyRecorder.Fail(reason, ReadString(payload, "message"));
            }

            return;
        }

        _renderer.OnHotkeyRecorded(payload);
    }

    /// <summary>放弃录制（切宏、断开连接、关界面）：引擎那边也要停，否则键盘一直被吞。</summary>
    public void CancelRecording()
    {
        _hotkeyRecorder.CancelIfRecording();
        _renderer.CancelRecording();
    }

    // ---------------- 动作下拉框（内容来自目录，不再是硬编码表） ----------------

    private void FillActionCombo(string actionId)
    {
        _action.Items.Clear();

        if (_catalog is not null)
        {
            foreach (ActionDescriptor descriptor in _catalog.Actions)
            {
                _action.Items.Add($"{descriptor.DisplayName} ({descriptor.Id})");
            }

            // 当前动作不在目录里：仍然要能在下拉框里看到它（否则一绑定就被改成别的动作）。
            if (_catalog.Find(actionId) is null && actionId.Length > 0)
            {
                _action.Items.Add($"(不在目录里：{actionId})");
            }
        }
        else if (actionId.Length > 0)
        {
            _action.Items.Add($"(未连接引擎：{actionId})");
        }
    }

    private string ActionIdAt(int index)
    {
        if (index < 0) return "";

        if (_catalog is not null && index < _catalog.Actions.Count) return _catalog.Actions[index].Id;

        // 末尾那个"(不在目录里：xxx)"条目：把 id 原样留着，别把用户的动作改掉。
        string text = _action.Items[index] as string ?? "";
        int open = text.LastIndexOf('：');
        return open >= 0 && text.EndsWith(')') ? text[(open + 1)..^1] : "";
    }

    private int IndexOfAction(string actionId)
    {
        if (_catalog is null || actionId.Length == 0) return -1;

        for (int i = 0; i < _catalog.Actions.Count; i++)
        {
            if (string.Equals(_catalog.Actions[i].Id, actionId, StringComparison.OrdinalIgnoreCase)) return i;
        }

        return -1;
    }

    // ---------------- 布局小工具 ----------------

    /// <summary>
    /// 字段标题标签。**长标签必须自己换行**（AutoSize=false + 固定两行高）：
    /// AutoSize 的长标签会把自己的首选宽度变成整块网格的宽度 —— 网格是 Dock=Top + AutoSize，
    /// 于是它比编辑区还宽，所有兄弟控件跟着越界（实测：最小窗口下整栏横向溢出一片）。
    /// </summary>
    private Label Label(string text) => text.Length > 14
        ? new Label
        {
            Text = text,
            AutoSize = false,
            Height = Theme.Scale(this, 46),
            Margin = new Padding(0, 8, 0, 2),
        }
        : new Label
        {
            Text = text,
            AutoSize = true,
            Margin = new Padding(0, 8, 0, 2),
        };

    /// <summary>把一组控件横向排成一行（左边填满、右边按需要宽度）。</summary>
    private static TableLayoutPanel RowOf(params Control[] controls)
    {
        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = controls.Length,
            RowCount = 1,
            Margin = new Padding(0),
        };

        for (int i = 0; i < controls.Length; i++)
        {
            // 只有输入类控件才拉满宽度；按钮/标签保持自身尺寸（Dock=Fill 会把按钮也拉高，变成一块大板砖）。
            bool stretch = i == 0 && controls.Length > 1 && controls[i] is TextBox or ComboBox or ListBox;
            row.ColumnStyles.Add(new ColumnStyle(stretch ? SizeType.Percent : SizeType.AutoSize, stretch ? 100f : 0f));

            if (stretch)
            {
                controls[i].Dock = DockStyle.Fill;
            }
            else
            {
                controls[i].Dock = DockStyle.None;
                controls[i].Anchor = AnchorStyles.Left;
                controls[i].Margin = new Padding(0, 0, 6, 0);
            }

            row.Controls.Add(controls[i], i, 0);
        }

        return row;
    }

    private static FlowLayoutPanel CheckRow(params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = false,
            Margin = new Padding(0, 6, 0, 2),
        };

        row.Controls.AddRange(controls);
        return row;
    }

    private void AddRow(Control control, int height = 0)
    {
        int row = _grid.RowCount;
        _grid.RowCount = row + 1;
        _grid.RowStyles.Add(height > 0 ? new RowStyle(SizeType.Absolute, Theme.Scale(this, height)) : new RowStyle(SizeType.AutoSize));
        control.Dock = DockStyle.Fill;
        _grid.Controls.Add(control, 0, row);
    }

    // ---------------- 编辑 ----------------

    /// <summary>
    /// 重建"分组"下拉里的候选：**这份配置里用过的全部分组名**（跨应用套、去重、按名排序）。
    ///
    /// 控件本来就是 DropDown（可编辑）样式的 ComboBox，但从来没人往里填过东西 —— 于是下拉是空的，
    /// 使用者已经建好的分组（例如 open_app）在右栏里"找不到"，只能手打；打错一个字符就多出一个
    /// 看起来一样的分组，而按分组的过滤与整组启停全是字符串精确比较。候选只做参考，手输新名字照旧。
    /// </summary>
    private void RefreshGroupChoices(string current)
    {
        string[] groups = _draft.AllGroups().ToArray();

        // 正在编辑的这条的分组如果是个"还没别人用过"的名字，也放进候选里，免得看着像丢了。
        if (current.Length > 0 && !groups.Contains(current, StringComparer.Ordinal))
        {
            groups = groups.Append(current).OrderBy(g => g, StringComparer.Ordinal).ToArray();
        }

        if (groups.Length == _group.Items.Count &&
            groups.Select((g, i) => g == (_group.Items[i] as string)).All(same => same))
        {
            return;   // 内容没变就别动它（动 Items 会让下拉状态闪一下）
        }

        _group.Items.Clear();
        _group.Items.AddRange(groups);
    }

    /// <summary>
    /// 热键文本的唯一写入口（手动输入与录制都走这里）：顺带套用"**多步顺序宏默认严格**"这条默认值
    /// （见 <see cref="PresetEditor.SetHotkey"/>），并把"允许非完全匹配"那个勾的显示同步过来 ——
    /// 模型被改了而界面还显示旧值的话，用户会以为默认值没生效。
    /// </summary>
    private void ApplyHotkey(string text)
    {
        bool partial = true;

        ApplyMacro(m =>
        {
            PresetEditor.SetHotkey(m, text);
            partial = m.Trigger!.PartialMatch;
        });

        if (_binding || _partial.Checked == partial) return;

        _binding = true;
        try { _partial.Checked = partial; }
        finally { _binding = false; }
    }

    private void ApplyMacro(Action<MacroEntry> edit)
    {
        if (_binding) return;
        if (_draft.SelectedMacro is not { } macro) return;

        _draft.Edit(_ =>
        {
            edit(macro);

            // 动作参数由渲染器写回（值是按字段类型写的：文本/整数/布尔各归各的类型）。
            if (macro.Action is not null) _renderer.Store(macro.Action.Parameters);
        });
    }

    private static string? ReadString(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object &&
        payload.TryGetProperty(name, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string DescribeKeys(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("keys", out JsonElement keys) ||
            keys.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        var names = new List<string>();
        foreach (JsonElement key in keys.EnumerateArray())
        {
            if (key.ValueKind == JsonValueKind.String && key.GetString() is { Length: > 0 } name) names.Add(name);
        }

        return string.Join(" + ", names);
    }
}
