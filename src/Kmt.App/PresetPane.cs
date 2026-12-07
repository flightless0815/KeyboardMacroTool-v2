using System.Windows.Forms;
using Kmt.Core.Config;

namespace Kmt.App;

/// <summary>
/// 左栏：顶层宏配置（可增删改名）与其下的应用套。
///
/// 一个容易混淆但必须分清的区分：
///   · 树里的**选中项** = 正在编辑哪一份配置（可以不等于正在生效的那份 ——
///     用户会想"先把游戏那套的宏配好，但别切过去"）；
///   · 打勾标记 = 引擎**当前生效**的顶层（切换生效在顶栏下拉框里，或托盘菜单里）。
/// 把两者混成一个概念，就必然出现"我只想看看另一套的宏，结果热键全换了"。
/// </summary>
internal sealed class PresetPane : UserControl
{
    private readonly ConfigDraft _draft;
    private readonly TreeView _tree = new()
    {
        Dock = DockStyle.Fill,
        HideSelection = false,
        FullRowSelect = true,
        ShowLines = false,
    };

    private readonly Button _addPreset = new() { Text = "新建配置", AutoSize = true };
    private readonly Button _rename = new() { Text = "改名", AutoSize = true };
    private readonly Button _remove = new() { Text = "删除", AutoSize = true };
    private readonly Button _addAppSet = new() { Text = "添加应用套", AutoSize = true };
    private readonly Button _removeAppSet = new() { Text = "删除应用套", AutoSize = true };
    private readonly Button _makeDefault = new() { Text = "设为默认", AutoSize = true };
    private readonly TextBox _matchBox = new() { Dock = DockStyle.Top };
    private readonly Button _applyMatch = new() { Text = "保存匹配", AutoSize = true };
    private readonly Button _pickProcess = new() { Text = "选择进程…", AutoSize = true };
    // AutoSize：写死高度在高 DPI 下会把提示文字切掉半截。
    private readonly Label _matchHint = new() { AutoSize = true, Dock = DockStyle.Top, ForeColor = Theme.Muted };

    private bool _binding;

    /// <summary>
    /// 匹配框里有**尚未提交**的输入（用户正在打字）。
    ///
    /// 为什么需要它：这个框的内容归文档所有，而刷新路径很多（前台窗口一变、定时刷新发现外部改动、
    /// 动作目录刷新……都会走到 <see cref="UpdateMatchBox"/>）—— 没有这个标记时，任何一次刷新都会
    /// 用文档里的值把用户正在打的字整段覆盖掉（实测反馈："输入一定字符后会被清空"，
    /// 而且**不需要失焦**，因为前台变化事件照样会到）。
    /// </summary>
    private bool _matchDirty;

    /// <summary>未提交输入所属的预设/应用套：提交必须落在**当时**编辑的那一个上。</summary>
    private string? _matchDirtyPresetId;
    private string? _matchDirtyAppSetId;

    public PresetPane(ConfigDraft draft)
    {
        _draft = draft;
        Dock = DockStyle.Fill;
        Padding = Theme.PanePadding;

        // 这行提示写在标签里会被窄栏切掉（200% 缩放下实测 777px 塞进 365px），所以标签只留短句，
// 完整说明放进工具提示。
        _matchHint.Text = "匹配的进程名（逗号分隔）";
        var matchTip = new ToolTip();
        matchTip.SetToolTip(_matchBox,
            "多个进程名用逗号分隔，例如：CADAPP, eda-pro。\n" +
            "不用写目录与 .exe（写了也会被去掉），大小写不敏感。\n\n" +
            "改完要按 Ctrl+S 保存，引擎才会用它切换应用套 —— 只改这里不保存的话，前台程序仍然不会被认出来。\n" +
            "（离开这个框会自动把内容收进草稿；想把名单清空，请清空后点「保存匹配」。）");
        matchTip.SetToolTip(_matchHint, "这些进程是前台时，自动切到这个应用套（default 应用套是兜底，不参与匹配）。");
        matchTip.SetToolTip(_applyMatch, "把上面的内容写进草稿（之后按 Ctrl+S 保存给引擎，立即生效）。");
        matchTip.SetToolTip(_pickProcess, "从正在运行的程序里挑（可搜索、可按列排序、可多选）—— 加进去的是进程名。");

        var header = new Label
        {
            Text = "宏配置（顶层）",
            Dock = DockStyle.Top,
            Height = Theme.Scale(this, 24),
            Font = Theme.TitleFont,
        };

        // 按钮排成三行、每行不换行：高 DPI 下按钮本身就很宽（"添加应用套 + 删除应用套 + 设为默认"
        // 合计 400 多像素），挤在一行会在最小窗口尺寸时被压出父容器。行数写死，行高按 DPI 缩放。
        var presetButtons = Row(_addPreset, _rename, _remove);
        var appSetButtons = Row(_addAppSet, _removeAppSet);
        var defaultButtons = Row(_makeDefault);

        // 四个元素：标题 / 提示 / 输入框 / 两个按钮一行。高度按 DPI 缩放，行数写死
        // （"选择进程…" 与 "保存匹配" 合计在 200% DPI 下也要放得下，所以用一行 FlowLayoutPanel）。
        var matchButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Margin = new Padding(0),
        };
        matchButtons.Controls.Add(_pickProcess);
        matchButtons.Controls.Add(_applyMatch);

        var matchPanel = new Panel { Dock = DockStyle.Bottom, Height = Theme.Scale(this, 132) };
        matchPanel.Controls.Add(matchButtons);
        matchPanel.Controls.Add(_matchBox);
        matchPanel.Controls.Add(_matchHint);
        _matchBox.Dock = DockStyle.Top;
        matchPanel.Controls.Add(new Label
        {
            Text = "应用套匹配",
            Dock = DockStyle.Top,
            Height = Theme.Scale(this, 22),
            Font = Theme.TitleFont,
        });

        // 顺序说明：Dock 的叠加顺序与 Controls.Add 的顺序相反，所以这里按"从上到下"倒着加。
        Controls.Add(_tree);
        Controls.Add(matchPanel);
        Controls.Add(defaultButtons);
        Controls.Add(appSetButtons);
        Controls.Add(presetButtons);
        Controls.Add(header);

        _tree.AfterSelect += (_, _) =>
        {
            if (_binding) return;
            OnTreeSelected();
        };

        _addPreset.Click += (_, _) => PromptNewPreset();
        _rename.Click += (_, _) => PromptRename();
        _remove.Click += (_, _) => RemoveSelected();
        _addAppSet.Click += (_, _) => PromptNewAppSet();
        _removeAppSet.Click += (_, _) => _draft.RemoveSelectedAppSet();
        _makeDefault.Click += (_, _) => _draft.SetSelectedAppSetDefault();
        _applyMatch.Click += (_, _) => ApplyMatch();
        _pickProcess.Click += (_, _) => PickProcesses();

        // 打字期间任何刷新都不许覆盖这个框；离开焦点或换条目时自动提交（见 CommitPendingMatch）。
        _matchBox.TextChanged += (_, _) =>
        {
            if (_binding) return;
            MarkMatchDirty();
        };
        _matchBox.Leave += (_, _) => CommitPendingMatch();

        _draft.StructureChanged += RefreshView;
        _draft.SelectionChanged += OnSelectionChanged;
    }

    /// <summary>匹配框里是否有未提交的输入（MainForm 用它决定"要不要用引擎那份覆盖草稿"）。</summary>
    public bool HasUncommittedInput => _matchDirty;

    /// <summary>一行按钮：固定高度、不换行（换行会让停靠高度与实际行数不一致，按钮就会互相压住）。</summary>
    private FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = Theme.Scale(this, 30),
            WrapContents = false,
            Margin = new Padding(0),
        };

        row.Controls.AddRange(controls);
        return row;
    }

    public void RefreshView()
    {
        _binding = true;
        try
        {
            _tree.BeginUpdate();
            _tree.Nodes.Clear();

            string? activePresetId = ActivePresetId;

            foreach (PresetEntry preset in _draft.Document.Presets)
            {
                string title = preset.Name + (string.Equals(preset.Id, activePresetId, StringComparison.OrdinalIgnoreCase)
                    ? "  ✔ 生效中"
                    : "");

                var node = new TreeNode(title) { Tag = preset.Id, ToolTipText = preset.Id };
                foreach (AppSetEntry app in preset.Apps)
                {
                    string label = app.Name + (app.IsDefault ? "（默认）" : "");
                    node.Nodes.Add(new TreeNode(label) { Tag = app.Id, ToolTipText = app.Id });
                }

                _tree.Nodes.Add(node);
                if (string.Equals(preset.Id, _draft.SelectedPresetId, StringComparison.OrdinalIgnoreCase)) node.Expand();
            }

            SelectNode(_draft.SelectedMacroId is null ? _draft.SelectedAppSetId : _draft.SelectedAppSetId, _draft.SelectedPresetId);
        }
        finally
        {
            _tree.EndUpdate();
            _binding = false;
        }

        UpdateMatchBox();
    }

    /// <summary>引擎当前生效的顶层 id（由 MainForm 从状态缓存里填）。</summary>
    public string? ActivePresetId { get; set; }

    private void SelectNode(string? appSetId, string? presetId)
    {
        foreach (TreeNode presetNode in _tree.Nodes)
        {
            bool isSelectedPreset = string.Equals((string?)presetNode.Tag, presetId, StringComparison.OrdinalIgnoreCase);

            if (isSelectedPreset && appSetId is null)
            {
                _tree.SelectedNode = presetNode;
                return;
            }

            foreach (TreeNode appNode in presetNode.Nodes)
            {
                if (!isSelectedPreset) continue;

                if (string.Equals((string?)appNode.Tag, appSetId, StringComparison.OrdinalIgnoreCase))
                {
                    _tree.SelectedNode = appNode;
                    return;
                }
            }

            if (isSelectedPreset)
            {
                _tree.SelectedNode = presetNode;
                return;
            }
        }
    }

    private void OnTreeSelected()
    {
        TreeNode? node = _tree.SelectedNode;
        if (node is null) return;

        // 应用套节点是第二层（Parent 非空），顶层节点是根。
        if (node.Parent is null) _draft.SelectPreset((string?)node.Tag);
        else _draft.SelectAppSet((string?)node.Tag);
    }

    private void UpdateMatchBox()
    {
        AppSetEntry? app = _draft.SelectedAppSet;

        // 有未提交输入时**只更新可用状态，绝不改写文本**（改写就等于把用户正在打的字吃掉）。
        // 提交发生在失焦、切换条目、或点「保存匹配」时。
        if (!_matchDirty)
        {
            string text = app is null || app.IsDefault ? "" : string.Join(", ", app.Match);
            if (!string.Equals(_matchBox.Text, text, StringComparison.Ordinal))
            {
                // 程序化写入必须屏蔽 TextChanged：否则"从文档刷一遍"会被当成用户输入，
                // 把"未提交输入"的错误归属记下来（实测被回归测试抓到：提交因此落到空记录上）。
                bool wasBinding = _binding;
                _binding = true;
                try
                {
                    _matchBox.Text = text;
                }
                finally
                {
                    _binding = wasBinding;
                }
            }
        }

        _matchBox.Enabled = app is not null && !app.IsDefault;
        _applyMatch.Enabled = _matchBox.Enabled;
        _pickProcess.Enabled = _matchBox.Enabled;

        _removeAppSet.Enabled = app is not null && !app.IsDefault;
        _makeDefault.Enabled = app is not null && !app.IsDefault;
        _remove.Enabled = _draft.Document.Presets.Count > 1;
    }

    /// <summary>
    /// 解析"这次输入该提交到哪个应用套"。**只按 id 在文档里找**，不依赖
    /// <see cref="ConfigDraft.SelectedAppSet"/> / <c>SelectedPresetId</c> —— 那两个在解析不到时
    /// 会退回默认值（前者退回默认应用套、后者退回第一个顶层），拿它们判断会出现
    /// "明明选着非默认套，输入却被当成没发生"（实测被回归测试抓到）。
    /// 返回 null 表示这份输入没有归属（没选中 / 是 default 套 —— default 不参与匹配）。
    /// </summary>
    private (string PresetId, string AppSetId)? ResolveMatchTarget()
    {
        string? appSetId = _draft.SelectedAppSetId;
        if (string.IsNullOrEmpty(appSetId)) return null;

        foreach (PresetEntry preset in _draft.Document.Presets)
        {
            AppSetEntry? app = preset.Apps.FirstOrDefault(a =>
                string.Equals(a.Id, appSetId, StringComparison.OrdinalIgnoreCase));
            if (app is null) continue;

            return app.IsDefault ? null : (preset.Id, app.Id);
        }

        return null;
    }

    /// <summary>记下"这次输入属于哪个预设/应用套"，之后无论焦点走到哪里都能提交回正确的地方。</summary>
    private void MarkMatchDirty()
    {
        if (_matchDirty) return;

        if (ResolveMatchTarget() is not { } target) return;   // 没有归属的输入不记（记了也提交不出去）

        _matchDirty = true;
        _matchDirtyPresetId = target.PresetId;
        _matchDirtyAppSetId = target.AppSetId;
    }

    /// <summary>
    /// 把界面上的"待提交输入"收进文档 —— **保存之前必须调用**。
    ///
    /// 为什么：匹配框里的字只活在控件里，文档要等失焦/切条目才更新。而 `MainForm.Save()` 判"有没有
    /// 东西要存"用的是文档差异（`IsDirty`）—— 于是就出现"改了匹配、按 Ctrl+S、提示没有需要保存的改动、
    /// 重载之后匹配不翼而飞"（使用者实测反馈，日志里连一条保存记录都没有）。
    /// </summary>
    public bool CommitPendingEdits()
    {
        bool had = _matchDirty;
        CommitPendingMatch(allowEmpty: false);
        return had;
    }

    /// <summary>
    /// 把未提交的输入提交回它所属的应用套（失焦、切条目、点按钮、保存之前都走这里）。
    ///
    /// <paramref name="allowEmpty"/> = 允许用空内容覆盖（只有"点「保存匹配」"这一条走它）：
    /// 自动提交时框里是空的通常意味着"还没来得及打完"或者"控件状态不对"，
    /// 那时候清空匹配名单是**破坏性**的（实测：把原本好用的匹配清掉，前台就再也不换应用套了）。
    /// </summary>
    private void CommitPendingMatch(bool allowEmpty = false)
    {
        if (!_matchDirty) return;

        string presetId = _matchDirtyPresetId ?? "";
        string appSetId = _matchDirtyAppSetId ?? "";
        string[] names = ParseMatchNames(_matchBox.Text);

        if (names.Length == 0 && !allowEmpty)
        {
            // 自动提交时框里是空的 = "我把内容删了然后走开" → 当作**取消这次编辑**：
            // 把框恢复成文档里的值。绝不把它当成"清空匹配名单"（那是破坏性的：
            // 实测把原本好用的匹配清掉后，前台就再也不换应用套了）。
            _matchDirty = false;
            _matchDirtyPresetId = null;
            _matchDirtyAppSetId = null;
            UpdateMatchBox();
            return;
        }

        _matchDirty = false;
        _matchDirtyPresetId = null;
        _matchDirtyAppSetId = null;

        if (presetId.Length == 0 || appSetId.Length == 0) return;
        _draft.SetAppSetMatch(presetId, appSetId, names);
    }

    /// <summary>
    /// 「选择进程…」：把对话框里选中的进程名**追加**进匹配框并立即提交。
    ///
    /// 追加而不是替换：使用者多半是"再加一个程序"，替换会让原有名单悄悄消失。
    /// 交给 <see cref="Kmt.Core.Config.PresetEditor.SetAppSetMatch"/> 去规范化（去目录、去 .exe、去重）。
    /// </summary>
    private void PickProcesses()
    {
        if (!_matchBox.Enabled) return;

        IReadOnlyList<string>? picked = ProcessPicker.Pick(this);
        if (picked is null || picked.Count == 0) return;

        var names = new List<string>(ParseMatchNames(_matchBox.Text));
        foreach (string name in picked)
        {
            if (!names.Contains(name, StringComparer.OrdinalIgnoreCase)) names.Add(name);
        }

        // 先记下"这份输入属于当前这个应用套"，再改文本 —— 然后立刻提交：
        // 使用者点的是对话框的「添加」，不该再要求他去点「保存匹配」。
        MarkMatchDirty();
        _matchBox.Text = string.Join(", ", names);
        CommitPendingMatch();
    }

    private static string[] ParseMatchNames(string text) =>
        text.Split(new[] { ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries);

    private void ApplyMatch()
    {
        if (!_matchDirty)
        {
            // 没在编辑：按按钮 = 把当前框里的内容规范化后重新提交（保持老行为）
            _matchDirtyPresetId = _draft.SelectedPresetId;
            _matchDirtyAppSetId = _draft.SelectedAppSetId;
            _matchDirty = _matchDirtyPresetId is not null && _matchDirtyAppSetId is not null;
        }

        // 显式点按钮 = 允许用空内容清空名单（"我要它不再匹配任何程序"是有意的操作）
        CommitPendingMatch(allowEmpty: true);
    }

    /// <summary>选择变了：先把未提交输入交回原处，再对齐树的选中节点与按钮状态。</summary>
    private void OnSelectionChanged()
    {
        CommitPendingMatch();

        _binding = true;
        try
        {
            SelectNode(_draft.SelectedAppSetId, _draft.SelectedPresetId);
        }
        finally
        {
            _binding = false;
        }

        UpdateMatchBox();
    }

    /// <summary>
    /// 只更新树上"✔ 生效中"那个标记，不重建节点。
    /// 前台窗口一变就会走到这里（经 MainForm.UpdateStatus）—— 重建整棵树既闪又没必要。
    /// </summary>
    public void SyncActivePreset()
    {
        _binding = true;
        try
        {
            string? activePresetId = ActivePresetId;

            foreach (TreeNode node in _tree.Nodes)
            {
                if (node.Tag is not string presetId) continue;

                PresetEntry? preset = _draft.Document.Presets.FirstOrDefault(p =>
                    string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
                if (preset is null) continue;

                string title = preset.Name + (string.Equals(preset.Id, activePresetId, StringComparison.OrdinalIgnoreCase)
                    ? "  ✔ 生效中"
                    : "");

                if (!string.Equals(node.Text, title, StringComparison.Ordinal)) node.Text = title;
            }
        }
        finally
        {
            _binding = false;
        }
    }

    private void PromptNewPreset()
    {
        string? name = Prompt.Input("新建宏配置", "名称（例如：日常 / 游戏 / 直播）", "新建配置");
        if (name is not null) _draft.AddPreset(name);
    }

    private void PromptNewAppSet()
    {
        string? name = Prompt.Input("添加应用套", "应用套名称（例如：CAD / EDA）", "新建应用套");
        if (name is null) return;

        _draft.AddAppSet(name);
        _matchBox.Focus();
    }

    private void PromptRename()
    {
        PresetEntry? preset = _draft.SelectedPreset;
        if (preset is null) return;

        string? name = Prompt.Input("重命名", "新名称", preset.Name);
        if (name is not null) _draft.RenameSelectedPreset(name);
    }

    private void RemoveSelected()
    {
        PresetEntry? preset = _draft.SelectedPreset;
        if (preset is null) return;

        if (_draft.Document.Presets.Count <= 1)
        {
            MessageBox.Show("至少要保留一个宏配置。", "KMT", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        DialogResult answer = MessageBox.Show(
            $"删除宏配置「{preset.Name}」？它下面的应用套与宏会一起消失（保存后生效）。",
            "KMT", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);

        if (answer == DialogResult.OK) _draft.RemoveSelectedPreset();
    }
}
