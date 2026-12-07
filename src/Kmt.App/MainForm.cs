using System.Windows.Forms;
using Kmt.Contracts;
using Kmt.Contracts.Actions;
using Kmt.Core.Config;

namespace Kmt.App;

/// <summary>
/// 主窗体：三栏骨架 + 顶栏 + 状态区。
///
/// 两条硬性纪律（都是被真实"界面假死"换来的）：
///  1. **界面线程绝不阻塞在 IPC 上**：连接、刷新、保存、切换全部丢到后台线程，结果再切回来。
///     引擎慢一点、管道卡一下，界面也只是"数据晚点到"，而不是点不动。
///  2. **程序化地改控件不能触发用户意图**：下拉框/列表/树在刷新时被赋值会触发
///     SelectedIndexChanged/ItemChecked，如果不挡住，刷新就会变成"替用户做了一次切换" ——
///     实测症状是"界面一打开就自己改写配置、并把手动锁定解除掉，还来回打转"。
///
/// 编辑规则在 <see cref="ConfigDraft"/>（Core 的 PresetEditor），协议在 <see cref="EngineConnection"/>，
/// 各栏只管自己那块 UI —— 旧版把 894 行揉进一个 Form，判定逻辑与控件焊死、无法单测。
/// </summary>
internal sealed class MainForm : Form, IHotkeyRecordingHost
{
    private readonly ConfigDraft _draft = new();
    private readonly EngineConnection _engine;

    private readonly PresetPane _presetPane;
    private readonly MacroListPane _listPane;
    private readonly MacroEditorPane _editorPane;
    private readonly StatusPane _statusPane;

    private readonly ComboBox _activePreset = new() { Width = 220, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _activeAppSet = new() { Width = 220, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Button _save = new() { Text = "保存 (Ctrl+S)", AutoSize = true };
    private readonly Button _reload = new() { Text = "重新载入", AutoSize = true };

    /// <summary>
    /// 全局「启用宏」开关（M3b）。勾选态**跟着引擎走**（ApplyState 里对齐），点它＝让引擎切一次。
    /// 它不属于配置：只影响本次引擎会话，重启引擎后恢复启用（与 v1 的顶栏「启用宏」一致）。
    /// </summary>
    private readonly CheckBox _macrosActive = new()
    {
        Text = "启用宏",
        AutoSize = true,
        Padding = new Padding(12, 6, 0, 0),

        // 默认勾上＝引擎的默认状态（引擎每次启动都是"启用"）。连上引擎后 ApplyState 会按真实状态对齐。
        Checked = true,
    };

    /// <summary>正在按引擎状态对齐勾选框：期间不发 IPC（否则会自己触发自己）。</summary>
    private bool _syncingMacrosActive;
    private readonly Label _dirty = new() { AutoSize = true, Padding = new Padding(8, 6, 0, 0) };
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };

    /// <summary>引擎下发的动作目录（界面渲染动作界面的唯一输入）。</summary>
    private ActionCatalogSnapshot? _catalog;

    private bool _catalogEmptyNotified;

    private bool _binding;          // 正在程序化地改控件：忽略控件事件
    private int _busy;              // 后台通信进行中
    private int _refreshInFlight;
    private int _ticks;
    private bool _closing;

    public MainForm(string profile, string engineExePath, string? configDirectory = null)
    {
        AppLog.Init(configDirectory);

        Text = "键盘宏配置 — KMT";
        ClientSize = new Size(1180, 760);
        MinimumSize = new Size(900, 600);
        StartPosition = FormStartPosition.CenterScreen;

        _engine = new EngineConnection(profile, engineExePath, this, configDirectory);

        _presetPane = new PresetPane(_draft);
        _listPane = new MacroListPane(_draft);
        _editorPane = new MacroEditorPane(_draft, this);
        _editorPane.TestRequested += TryRunAction;
        _statusPane = new StatusPane(_draft)
        {
            // 自启动那一项要用：界面自己启动引擎时用的就是这三个值（引擎路径、实例名、配置目录）。
            EngineExePath = engineExePath,
            Profile = profile,
            EngineConfigDirectory = configDirectory,
        };

        var topBar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(8, 8, 8, 4) };
        topBar.Controls.Add(new Label { Text = "生效中的宏配置", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        topBar.Controls.Add(_activePreset);
        topBar.Controls.Add(new Label { Text = "应用套", AutoSize = true, Padding = new Padding(12, 6, 4, 0) });
        topBar.Controls.Add(_activeAppSet);
        topBar.Controls.Add(_macrosActive);
        topBar.Controls.Add(_save);
        topBar.Controls.Add(_reload);
        topBar.Controls.Add(_dirty);

        var tip = new ToolTip();
        tip.SetToolTip(_activePreset, "切换**正在生效**的宏配置（引擎立刻切，托盘菜单里也会跟着变）。左侧树里的选中项只是「正在编辑哪一份」。");
        tip.SetToolTip(_activeAppSet, "「自动」= 跟随前台软件；选一个应用套 = 手动锁定，直到切换宏配置或点回「自动」。");
        tip.SetToolTip(_macrosActive,
            "全局开关：取消勾选＝所有宏暂停判定（连原热键都不再吞），只有「切换全局宏开关」那条热键仍然有效，" +
            "用它可以把宏按回来。\n只在本会话内有效，**不写进配置**：重启引擎后恢复为启用。");

        // 分栏容器在构造期**不设**最小尺寸与分界：此时它们的尺寸还是默认的 150×100，
        // 设 "Panel1MinSize=320 + Panel2MinSize=320" 会当场抛
        // "SplitterDistance 必须在 Panel1MinSize 和 Width - Panel2MinSize 之间"，
        // 而设 SplitterDistance=250 会被夹成一个古怪的值（实测：中栏被压成一条）。
        // 统一等窗体有了真实尺寸，在 Shown 里按实际宽度摆。
        var outer = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
        var inner = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
        outer.Panel1.Controls.Add(_presetPane);
        inner.Panel1.Controls.Add(_listPane);
        inner.Panel2.Controls.Add(_editorPane);
        outer.Panel2.Controls.Add(inner);

        var statusHost = new Panel { Dock = DockStyle.Bottom, Height = Theme.Scale(this, Theme.StatusHeight) };
        statusHost.Controls.Add(_statusPane);

        Controls.Add(outer);
        Controls.Add(statusHost);
        Controls.Add(topBar);
        Theme.ApplyFont(this);

        // 分隔位置在窗体有了真实尺寸之后再设。
        // 构造期设会落在 SplitContainer 的默认小尺寸（150×100）上，被夹到一个古怪的值 ——
        // 实测症状是"中栏被压成一条、按钮挤到一起"。
        Shown += (_, _) =>
        {
            ApplyDpiSize(statusHost);
            ApplySplitterLayout(outer, inner);
            StartConnect();
        };

        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.S)
            {
                e.Handled = true;
                Save();
            }
            else if (e.KeyCode == Keys.F5)
            {
                e.Handled = true;
                Reload(confirm: true);
            }
        };

        FormClosing += OnFormClosing;
        _save.Click += (_, _) => Save();
        _reload.Click += (_, _) => Reload(confirm: true);
        _activePreset.SelectedIndexChanged += (_, _) => { if (!_binding) SwitchActivePreset(); };
        _activeAppSet.SelectedIndexChanged += (_, _) => { if (!_binding) SwitchActiveAppSet(); };
        _macrosActive.CheckedChanged += (_, _) => { if (!_syncingMacrosActive) SwitchMacrosActive(); };
        // 「立即刷新」只刷新状态栏与外部改动提示，**不重载文档**（重载会丢掉未保存的改动）。
        _statusPane.RefreshRequested += () => RequestStateRefresh("用户点了立即刷新");

        _draft.StructureChanged += () => { RefreshPanes(); UpdateDirtyLabel(); };

        // 只是换了选中项：只重绑右栏（各栏自己也订阅了这条事件去对齐选中态）。
        // 以前选择走的是结构变化事件，于是点一条宏会把中间列表、左树、状态栏设置区一起重建 ——
        // 表现就是"点一下闪一下"（实测反馈）。
        _draft.SelectionChanged += () => { _editorPane.Bind(_draft.SelectedMacro); UpdateDirtyLabel(); };

        _draft.FieldEdited += () => { UpdateDirtyLabel(); _listPane.RefreshSelectedRow(); };

        _engine.StateChanged += () =>
        {
            UpdateStatus();
            UpdateDirtyLabel();

            // 连接断了：录制不可能继续（引擎不在，键盘也不该再被吞），界面状态必须跟着回位。
            // 动作目录也一并失效：宁可显示"未连接引擎"，也不要拿一份过期目录假装还能编辑。
            if (_engine.State == IpcConnectionState.Disconnected)
            {
                _editorPane.CancelRecording();
                _catalog = null;
                _listPane.SetCatalog(null);
                _editorPane.SetCatalog(null, connected: false, notify: null);
                _statusPane.Catalog = null;
            }
        };
        _engine.EventReceived += OnEngineEvent;

        _tick.Tick += (_, _) => Tick();
        _tick.Start();
    }

    // ---------------- 后台执行 ----------------

    /// <summary>把一次与引擎的通信放到后台线程，结果切回界面线程处理。界面线程因此永不阻塞。</summary>
    private void RunInBackground<T>(string what, Func<T> work, Action<T> done)
    {
        if (_closing) return;

        _busy++;
        UpdateBusyIndicator();

        Task.Run(() =>
        {
            T result;
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                AppLog.Error($"{what} 抛出异常", ex);
                result = default!;
            }

            try
            {
                if (!_closing && IsHandleCreated) BeginInvoke(new Action(() =>
                {
                    _busy--;
                    UpdateBusyIndicator();
                    try { done(result); }
                    catch (Exception ex) { AppLog.Error($"{what} 的结果处理抛出异常", ex); }
                }));
            }
            catch
            {
                // 界面已经关了
            }
        });
    }

    private void UpdateBusyIndicator()
    {
        _save.Enabled = _busy == 0;
        _reload.Enabled = _busy == 0;
        _macrosActive.Enabled = _busy == 0 && _engine.State == IpcConnectionState.Connected;

        // 忙碌一结束必须把顶栏文字落定（实测缺陷：启动时"连接引擎""读动作目录""拉状态"
        // 三条后台通信并发，_busy 从 2→1→0；最后一个完成的是"读动作目录"，而它的完成回调
        // 只调本方法、不调 UpdateDirtyLabel —— 于是顶栏那行"正在与引擎通信…"一直留在灰色，
        // 直到下一次 5 秒定时刷新走到 ApplyState 才变成"已保存"。
        // 表现是"界面打开后要四五秒才显示已连接"，而实际连接只有约 0.1 秒。
        UpdateDirtyLabel();
    }

    /// <summary>
    /// 顶栏「启用宏」被点：把新状态发给引擎（**只改运行期状态，不写配置**）。
    /// 引擎拒绝或断线时，把勾选框掰回引擎/本地那一份 —— 界面绝不能显示一个不存在的状态。
    /// </summary>
    private void SwitchMacrosActive()
    {
        bool wanted = _macrosActive.Checked;
        bool? applied = _engine.SetMacrosActive(wanted, "界面：顶栏勾选框");

        if (applied is null && _engine.State == IpcConnectionState.Connected)
        {
            SetStatus("引擎拒绝了这次开关切换（见界面日志）", Theme.Error);
        }

        SyncMacrosActive(applied ?? !wanted);
        SetStatus(applied == true
            ? (wanted ? "全局宏开关：已启用（只在本会话内有效）" : "全局宏开关：已暂停 —— 只有「切换全局宏开关」那条热键仍然有效")
            : "全局宏开关：未连接引擎，界面保持原状态", applied == true ? Theme.Muted : Theme.Warning);
    }

    /// <summary>把勾选框对齐到引擎的真实状态（期间不发 IPC）。</summary>
    private void SyncMacrosActive(bool active)
    {
        if (_macrosActive.Checked == active) return;

        _syncingMacrosActive = true;
        try { _macrosActive.Checked = active; }
        finally { _syncingMacrosActive = false; }
    }

    /// <summary>
    /// 窗口尺寸也按 DPI 缩放。
    ///
    /// 为什么必须做：控件会随 DPI 变大（200% 时按钮高 41px、文本框高 38px），而 ClientSize 写死的
    /// 1180×760 是**物理像素** —— 在高 DPI 下相当于把设计空间砍掉一半，于是最小栏宽加起来超过窗口宽度，
    /// SplitContainer 只能把中栏压到 180px 宽（实测），看起来就是"控件互相压住"。
    /// </summary>
    private void ApplyDpiSize(Control statusHost)
    {
        int dpi = DeviceDpi <= 0 ? 96 : DeviceDpi;
        if (dpi == 96) return;

        int width = Theme.Scale(this, 1180);
        int height = Theme.Scale(this, 760);

        // 还要受屏幕工作区限制：200% 缩放下"设计 1180×760"会变成 2360×1520，
        // 在 2560×1440 的屏幕上比屏幕还高 —— 窗口比屏幕大不是"更宽敞"，而是底部永远看不见。
        Rectangle work = Screen.FromControl(this).WorkingArea;
        width = Math.Min(width, work.Width - Theme.Scale(this, 40));
        height = Math.Min(height, work.Height - Theme.Scale(this, 40));

        ClientSize = new Size(width, height);
        MinimumSize = new Size(
            Math.Min(Theme.Scale(this, 900), width),
            Math.Min(Theme.Scale(this, 600), height));
        statusHost.Height = Theme.Scale(this, Theme.StatusHeight);
        AppLog.Info($"按 DPI 调整窗口：{ClientSize.Width}×{ClientSize.Height}（DPI {dpi}）");
    }

    /// <summary>把三栏的宽度摆正（只在窗体已经有真实尺寸时调用，且整体兜底）。</summary>
    private void ApplySplitterLayout(SplitContainer outer, SplitContainer inner)
    {
        try
        {
            // 先定最小尺寸，再定分界：顺序反了会在"容器还很小"时抛 InvalidOperationException。
            // 最小栏宽也要随窗口收敛：高 DPI + 小窗口时"设计最小宽"加起来可能超过窗口宽度，
            // 那时 SplitContainer 会把某一栏压到几乎为零（实测中栏只剩 180px）。
            int sidebarMin = Math.Min(Theme.Scale(this, 180), Math.Max(60, outer.Width / 4));
            int editorMin = Math.Min(Theme.Scale(this, 320), Math.Max(60, inner.Width / 4));

            outer.Panel1MinSize = sidebarMin;
            outer.Panel2MinSize = Math.Min(Theme.Scale(this, 420), Math.Max(sidebarMin + 60, outer.Width - sidebarMin));
            inner.Panel1MinSize = editorMin;
            inner.Panel2MinSize = Math.Min(Theme.Scale(this, 320), Math.Max(editorMin + 60, inner.Width - editorMin));

            int sidebar = Math.Clamp(Theme.Scale(this, Theme.SidebarWidth), outer.Panel1MinSize,
                Math.Max(outer.Panel1MinSize, outer.Width - outer.Panel2MinSize));
            outer.SplitterDistance = sidebar;

            int editor = Math.Clamp(Theme.Scale(this, Theme.EditorWidth), inner.Panel2MinSize,
                Math.Max(inner.Panel2MinSize, inner.Width - inner.Panel1MinSize));
            inner.SplitterDistance = Math.Max(inner.Panel1MinSize, inner.Width - editor);

            AppLog.Info($"三栏布局：窗口 {Width}px，左 {sidebar}px，编辑区 {editor}px");
        }
        catch (Exception ex)
        {
            AppLog.Warn("设置三栏布局失败（保持默认宽度，不影响功能）：" + ex.Message);
        }
    }

    private void StartConnect()
    {
        RunInBackground("连接引擎", () => _engine.EnsureConnected(launchIfMissing: true), connected =>
        {
            if (connected)
            {
                // 动作目录只能在连上之后拉：界面渲染动作参数完全靠它。
                RequestCatalogRefresh("连接成功");
                RequestStateRefresh("连接成功");
            }
            else
            {
                // 引擎刚被拉起来时需要几秒才能监听管道：交给定时器重试，不要在这里睡等。
                UpdateStatus();
                UpdateDirtyLabel();
            }
        });
    }

    /// <summary>
    /// 拉一次引擎状态并（在允许时）重新载入文档。
    ///
    /// <paramref name="force"/> = false 时**绝不覆盖未保存的草稿**：这条规则是必须的，
    /// 否则每 5 秒的定时刷新会把用户正在改的东西一遍遍冲掉 ——
    /// 表现就是"我做什么操作都留不下来"（实测过：编辑框里的内容 5 秒后被还原）。
    /// </summary>
    private void RequestStateRefresh(string reason, bool force = false)
    {
        if (_closing) return;
        if (Interlocked.Exchange(ref _refreshInFlight, 1) == 1) return;

        RunInBackground("刷新状态", () => _engine.LoadState(), state =>
        {
            Interlocked.Exchange(ref _refreshInFlight, 0);
            if (state is null)
            {
                AppLog.Warn($"刷新状态失败（{reason}）：{_engine.LastError}");
                UpdateStatus();
                return;
            }

            ApplyState(state, reason, force);
        });
    }

    /// <summary>
    /// 是否可以拿引擎那份文档覆盖当前草稿。
    /// 抽成静态纯函数是为了能被自动检查钉死（这条规则一旦坏了，界面上表现为"改什么都留不住"）。
    /// </summary>
    internal static bool ShouldReloadDraft(bool isDirty, long baseRevision, long engineRevision, bool force)
    {
        if (force) return true;
        if (isDirty) return false;                                  // 有未保存改动：只提示，不覆盖
        return engineRevision != baseRevision;                      // 没改动：只在引擎那边真的变了才载入
    }

    /// <summary>引擎状态 → 界面。**所有程序化赋值都在 _binding 保护下**，避免"刷新变成切换"。</summary>
    private void ApplyState(StateMessage state, string reason, bool force = false)
    {
        _draft.NoteEngineRevision(state.Revision);

        // 全局开关不属于配置：任何一次状态刷新都先把它对齐（热键/托盘改的也要在这里显示出来）。
        SyncMacrosActive(state.MacrosActive);
        _macrosActive.Enabled = _engine.State == IpcConnectionState.Connected;

        // "有未提交的输入"同样算不能覆盖：匹配框里正在打的字不属于文档，覆盖掉就等于吃掉它。
        // （这条是实测反馈"输入一定字符后会被清空"的另一半：定时刷新/外部改动也会走到这里。）
        bool pendingInput = _presetPane.HasUncommittedInput;

        if (!ShouldReloadDraft(_draft.IsDirty || pendingInput, _draft.BaseRevision, state.Revision, force))
        {
            // 不载入文档，但状态栏的数字要新鲜（前台进程、计数、当前应用套都来自这里）。
            _statusPane.State = state;
            RefreshActiveCombos();
            UpdateDirtyLabel();
            UpdateStatus();
            AppLog.Info($"跳过重新载入（{reason}）：未保存 {_draft.DirtyCount} 项" +
                        (pendingInput ? "，且匹配框有未提交输入" : "") +
                        $"，引擎修订号 {state.Revision}，界面基线 {_draft.BaseRevision}");
            return;
        }

        try
        {
            _draft.Load(state.Macros, state.Revision);
        }
        catch (Exception ex)
        {
            // 不能弹模态框：用户会以为界面卡死。写日志 + 状态栏提示，界面保持可用。
            AppLog.Error("无法解析引擎返回的配置", ex);
            SetStatus("引擎返回的配置无法解析（见界面日志）：" + ex.Message, Theme.Error);
            return;
        }

        _statusPane.ConfigDirectoryOverride = _engine.Handshake?.ConfigDirectory;
        RefreshActiveCombos();
        RefreshPanes();
        UpdateDirtyLabel();
        UpdateStatus();
        AppLog.Info($"界面已载入配置（{reason}）：修订号 {state.Revision}，顶层 {_draft.Document.Presets.Count} 个");
    }

    private void Tick()
    {
        if (_closing) return;

        _ticks++;

        // 未连接时每 3 秒试着连一次（在后台线程上，界面不受影响）。
        if (_engine.State == IpcConnectionState.Disconnected)
        {
            if (_ticks % 3 == 0) StartConnect();
            return;
        }

        // 已连接：每 5 秒问一次状态，用于发现"配置被别的窗口/托盘改过"。
        // 注意这里走的是**不覆盖草稿**的路径（force=false）：定时刷新绝不能冲掉用户正在改的东西。
        if (_ticks % 5 == 0) RequestStateRefresh("定时刷新");
    }

    private void SetStatus(string text, Color color)
    {
        _dirty.Text = text;
        _dirty.ForeColor = color;
    }

    // ---------------- 状态与组合框 ----------------

    private void UpdateStatus()
    {
        _statusPane.State = _engine.LastState;
        _statusPane.ConnectionState = _engine.State;
        _statusPane.ConnectionError = _engine.LastError;
        _statusPane.LaunchedCount = _engine.LaunchedCount;

        PresetEntry? active = _draft.Document.ActivePreset();
        _statusPane.ActivePresetName = active?.Name;
        _statusPane.ActiveAppSetName = _engine.LastState?.ActiveAppSetName;
        _statusPane.AppSetLocked = _engine.LastState?.AppSetLocked ?? false;
        _statusPane.ForegroundProcess = _engine.LastState?.ForegroundProcess;

        _presetPane.ActivePresetId = _engine.LastState?.ActivePresetId ?? active?.Id;
        // 只更新"✔ 生效中"这个标记，不重建整棵树：UpdateStatus 在每次前台窗口变化时都会被调用，
        // 重建树既闪又没必要（而且它会顺带用文档值覆盖匹配框 —— 见 PresetPane 里的未提交输入）。
        _presetPane.SyncActivePreset();
        _statusPane.RefreshStatus();
    }

    private void RefreshActiveCombos()
    {
        // 顶栏的两个下拉代表"引擎正在生效的东西"，与左侧树的编辑选择是两件事。
        string? activePresetId = _engine.LastState?.ActivePresetId ?? _draft.Document.ActivePreset()?.Id;
        bool locked = _engine.LastState?.AppSetLocked ?? false;
        string? lockedName = _engine.LastState?.ActiveAppSetName;

        _binding = true;
        try
        {
            _activePreset.Items.Clear();
            foreach (PresetEntry preset in _draft.Document.Presets) _activePreset.Items.Add(preset.Name);
            _activePreset.SelectedIndex = IndexOfPreset(activePresetId);

            _activeAppSet.Items.Clear();
            _activeAppSet.Items.Add("自动（跟随前台）");

            PresetEntry? active = _draft.Document.FindPreset(activePresetId) ?? _draft.Document.ActivePreset();
            if (active is not null)
            {
                foreach (AppSetEntry app in active.Apps) _activeAppSet.Items.Add(app.Name);
            }

            int index = 0;
            if (locked && lockedName is not null)
            {
                int found = _activeAppSet.Items.IndexOf(lockedName);
                if (found > 0) index = found;
            }

            _activeAppSet.SelectedIndex = index;
        }
        finally
        {
            _binding = false;
        }
    }

    private int IndexOfPreset(string? presetId)
    {
        if (presetId is null) return _activePreset.Items.Count > 0 ? 0 : -1;

        for (int i = 0; i < _draft.Document.Presets.Count; i++)
        {
            if (string.Equals(_draft.Document.Presets[i].Id, presetId, StringComparison.OrdinalIgnoreCase)) return i;
        }

        return _activePreset.Items.Count > 0 ? 0 : -1;
    }

    private void RefreshPanes()
    {
        _presetPane.RefreshView();
        _listPane.RefreshView();
        _editorPane.Bind(_draft.SelectedMacro);
        _statusPane.BindSettings();
        UpdateBusyIndicator();
    }

    // ---------------- 动作目录（界面不认识任何具体动作，全部来自引擎） ----------------

    /// <summary>
    /// 拉一次动作目录并交给各栏。**只在连接成功之后拉**：
    /// 目录为空（插件没装）与"引擎都没连上"是两件完全不同的事，界面必须分得清
    /// （前者提示"动作参数暂不可编辑"，后者只提示未连接）。
    /// </summary>
    private void RequestCatalogRefresh(string reason)
    {
        if (_closing) return;
        if (_engine.State == IpcConnectionState.Disconnected) return;

        RunInBackground("读取动作目录", () => _engine.GetActions(), catalog =>
        {
            if (catalog is null)
            {
                AppLog.Warn($"读取动作目录失败（{reason}）：{_engine.LastError}");
                return;
            }

            _catalog = catalog;
            AppLog.Info($"动作目录（{reason}）：动作 {catalog.Actions.Count} 个，插件 {catalog.Plugins.Count} 个" +
                        $"（失败 {catalog.FailedPluginCount} 个），目录 {catalog.PluginsDirectory}");

            _listPane.SetCatalog(catalog);
            _editorPane.SetCatalog(catalog, connected: true, notify: ShowCatalogEmptyNotice);
            _statusPane.Catalog = catalog;
            UpdateStatus();
        });
    }

    /// <summary>
    /// 目录为空的提示：**一次一界面**，而且只在确实连上了引擎、目录确实为空时弹。
    /// 措辞必须说清"其余功能照常"：用户看到"没有动作"最容易以为整个工具坏了。
    /// </summary>
    private void ShowCatalogEmptyNotice(string message)
    {
        if (_catalogEmptyNotified) return;
        _catalogEmptyNotified = true;

        AppLog.Warn("动作目录为空：" + message.Replace("\n", " "));
        SetStatus("未找到动作插件：动作参数暂不可编辑，其余功能正常使用", Theme.Warning);
        MessageBox.Show(message, "KMT", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>试运行：结果只显示，不写配置、不改宏状态。</summary>
    private void TryRunAction(string actionId, ActionParameters parameters)
    {
        if (actionId.Length == 0)
        {
            SetStatus("没有可测试的动作", Theme.Warning);
            return;
        }

        SetStatus($"正在测试动作「{actionId}」…", Theme.Muted);
        RunInBackground("试运行动作",
            () => _engine.TryRunAction(actionId, parameters, _draft.SelectedMacro?.Id),
            result =>
            {
                if (result is null)
                {
                    SetStatus("试运行失败（连接层）：" + (_engine.LastError ?? "未知原因"), Theme.Error);
                    return;
                }

                if (result.Ok)
                {
                    SetStatus($"试运行成功：{result.Message}（{result.ElapsedMs} 毫秒）", Theme.Ok);
                    return;
                }

                string suffix = result.TimedOut ? "（超时）" : result.Error is { Length: > 0 } code ? $"（{code}）" : "";
                SetStatus($"试运行失败{suffix}：{result.Message}", Theme.Error);
            });
    }

    private void UpdateDirtyLabel()
    {
        if (_busy > 0)
        {
            SetStatus("正在与引擎通信…", Theme.Muted);
            return;
        }

        if (!_draft.Loaded)
        {
            SetStatus(_engine.State == IpcConnectionState.Disconnected
                ? "未连接引擎：" + (_engine.LastError ?? "正在重试")
                : "尚未载入配置", Theme.Muted);
            return;
        }

        if (_draft.BaselineOutdated)
        {
            SetStatus($"配置已被外部改动（引擎修订号 {_draft.EngineRevision}，界面基线 {_draft.BaseRevision}）" +
                      (_draft.IsDirty ? $"，本界面另有 {_draft.DirtyCount} 项未保存" : ""), Theme.Warning);
            return;
        }

        SetStatus(_draft.IsDirty ? $"未保存 {_draft.DirtyCount} 项" : "已保存", _draft.IsDirty ? Theme.Dirty : Theme.Ok);
    }

    // ---------------- 切换（只在用户操作时触发） ----------------

    private void SwitchActivePreset()
    {
        if (!_draft.Loaded || _activePreset.SelectedIndex < 0 ||
            _activePreset.SelectedIndex >= _draft.Document.Presets.Count) return;

        string id = _draft.Document.Presets[_activePreset.SelectedIndex].Id;
        if (string.Equals(id, _engine.LastState?.ActivePresetId, StringComparison.OrdinalIgnoreCase)) return;

        if (!ConfirmDiscardForSwitch("切换生效的宏配置"))
        {
            RefreshActiveCombos();
            return;
        }

        AppLog.Info($"用户切换生效配置 → {id}");
        RunInBackground("切换生效配置", () => _engine.SelectPreset(id), result =>
        {
            if (result is { Applied: false })
            {
                MessageBox.Show("切换失败：" + (result.Error ?? "未知原因"), "KMT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                RefreshActiveCombos();
                return;
            }

            RequestStateRefresh("切换生效配置之后");
        });
    }

    private void SwitchActiveAppSet()
    {
        if (!_draft.Loaded || _activeAppSet.SelectedIndex < 0) return;

        string? appSetId = null;
        if (_activeAppSet.SelectedIndex > 0)
        {
            PresetEntry? active = _draft.Document.FindPreset(_engine.LastState?.ActivePresetId) ?? _draft.Document.ActivePreset();
            if (active is null || _activeAppSet.SelectedIndex - 1 >= active.Apps.Count)
            {
                RefreshActiveCombos();
                return;
            }

            appSetId = active.Apps[_activeAppSet.SelectedIndex - 1].Id;
        }

        AppLog.Info($"用户切换应用套 → {appSetId ?? "(自动)"}");
        RunInBackground("切换应用套", () => _engine.SelectAppSet(appSetId), result =>
        {
            if (result is { Applied: false })
            {
                MessageBox.Show("切换应用套失败：" + (result.Error ?? "未知原因"), "KMT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            UpdateStatus();
            RefreshActiveCombos();
        });
    }

    private bool ConfirmDiscardForSwitch(string what)
    {
        // 待提交的输入（例如匹配框里还没失焦的字）也算"未保存的改动"：
        // 先收进文档再判断，否则这里会一路返回"没有改动"，把用户刚打的东西悄悄丢掉。
        _presetPane.CommitPendingEdits();

        if (!_draft.IsDirty) return true;

        DialogResult answer = MessageBox.Show(
            $"当前有 {_draft.DirtyCount} 项未保存的改动。\n\n" +
            $"「是」= 先保存再{what}\n「否」= 放弃这些改动并{what}\n「取消」= 什么都不做",
            "KMT", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);

        if (answer == DialogResult.Cancel) return false;
        if (answer == DialogResult.Yes) return Save(interactive: true);

        // 「否」= 放弃改动：必须**真的**把草稿丢掉（按引擎那份重新载入）。
        // 只返回 true 是不够的：草稿还在，之后的每次刷新都会因为"脏"而被跳过，
        // 界面于是继续显示一份"用户以为已经放弃、其实还在"的内容。
        RequestStateRefresh("放弃未保存的改动", force: true);
        return true;
    }

    // ---------------- 保存与重载 ----------------

    private bool Save(bool interactive = true)
    {
        if (!_draft.Loaded)
        {
            if (interactive) MessageBox.Show("尚未载入配置，无法保存。", "KMT", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }

        // **先把界面上的待提交输入收进文档**（应用套匹配框就是这样一个：它的字只活在控件里，
        // 文档要等失焦才更新）。不收的话，"改了匹配 → Ctrl+S"会命中下面的 IsDirty 判断，
        // 静默返回"没有需要保存的改动"，什么都没存 —— 实测用户就是这么丢匹配的。
        _presetPane.CommitPendingEdits();

        if (!_draft.IsDirty)
        {
            SetStatus("没有需要保存的改动", Theme.Muted);
            return true;
        }

        // 必填项缺失 → 拦住保存并把焦点移到那个字段（格式类问题只提示，不拦）。
        // 引擎执行前还会用插件的 Validate 再兜一次底，所以这里拦的是"明显填不对"的情况。
        if (!_editorPane.ValidateForSave(out string? fieldError, out Control? focus))
        {
            focus?.Focus();
            string message = "有必填项没填：" + fieldError;
            SetStatus(message, Theme.Error);
            if (interactive) MessageBox.Show(message, "KMT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        AppLog.Info($"保存：修订号 {_draft.BaseRevision}，改动 {_draft.DirtyCount} 项");
        RunInBackground("保存",
            () => _engine.ApplyChanges(_draft.ToJsonElement(), _draft.BaseRevision, "界面保存"),
            applied => HandleSaveResult(applied, interactive));

        // 保存是异步的：这里返回"已提交"。真正失败会走 HandleSaveResult 提示用户。
        return true;
    }

    private void HandleSaveResult(ChangeAppliedMessage? applied, bool interactive)
    {
        if (applied is null)
        {
            string message = "保存失败（连接层）：" + (_engine.LastError ?? "未知原因");
            SetStatus(message, Theme.Error);
            if (interactive) MessageBox.Show(message, "KMT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (!applied.Applied)
        {
            HandleSaveRejected(applied);
            return;
        }

        _draft.AcceptSaved(applied.Revision);
        RequestStateRefresh("保存成功");

        string suffix = applied.Warnings.Count > 0 ? "\n\n提示：\n· " + string.Join("\n· ", applied.Warnings) : "";
        SetStatus($"已保存（修订号 {applied.Revision}，改动 {applied.Changes.Count} 项）{suffix}".Replace("\n", " "),
            Theme.Ok);

        // 触发条件完全相同的宏：**不拦保存**，但要如实告诉使用者（运行期只能取列表靠前的那条）。
        // 互相包含（前缀/子集）不算 —— 那是运行期"最长优先"负责的，属于功能。
        ReportDuplicateTriggers(interactive);
    }

    /// <summary>保存之后扫一遍"触发条件完全相同"的宏：状态行 + 一次对话框（列出是哪几条）。</summary>
    private void ReportDuplicateTriggers(bool interactive)
    {
        IReadOnlyList<TriggerConflict> conflicts = DuplicateTriggerScan.Find(_draft.Document);
        if (conflicts.Count == 0) return;

        var lines = conflicts
            .Select(conflict => $"· {conflict.Location}：{string.Join("、", conflict.MacroNames)}")
            .ToList();

        SetStatus($"有 {conflicts.Count} 组宏的触发条件完全相同（运行期只会有列表靠前的那条生效）", Theme.Warning);

        if (interactive)
        {
            MessageBox.Show(
                $"有 {conflicts.Count} 组宏的触发条件完全相同：\n\n{string.Join("\n", lines)}\n\n" +
                "同一个触发条件只能有一条宏生效（取列表靠前的那条）。\n" +
                "要么改掉重复的触发键，要么把不用的那条停用 —— 已经保存，这里只是提醒。",
                "KMT", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        AppLog.Warn("触发条件完全相同的宏：" + string.Join("；", lines));
    }

    private void HandleSaveRejected(ChangeAppliedMessage applied)
    {
        string error = applied.Error ?? "未知原因";
        bool stale = error.StartsWith(IpcErrorCodes.StaleRevision, StringComparison.Ordinal);

        if (stale)
        {
            DialogResult answer = MessageBox.Show(
                "保存被拒绝：配置已被别的窗口/托盘改过（引擎的修订号比界面基线新）。\n\n" +
                "「确定」= 重新载入引擎里的配置（**放弃本次未保存的改动**）\n「取消」= 保留当前改动，稍后自行处理",
                "KMT", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);

            if (answer == DialogResult.OK) Reload(confirm: false);
            return;
        }

        SetStatus("保存被拒绝：" + error, Theme.Error);
        MessageBox.Show("保存被拒绝：" + error, "KMT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void Reload(bool confirm)
    {
        if (confirm && !ConfirmDiscardForSwitch("重新载入")) return;

        RunInBackground("重新载入", () =>
        {
            ReloadResultMessage? result = _engine.ReloadFromDisk();
            return result;
        }, result =>
        {
            if (result is null)
            {
                SetStatus("重新载入失败：" + (_engine.LastError ?? "未知原因"), Theme.Error);
            }

            RequestStateRefresh("重新载入之后", force: true);
        });
    }

    // ---------------- 引擎事件 ----------------

    /// <summary>
    /// 录制热键的宿主实现（<see cref="IHotkeyRecordingHost"/>）。
    ///
    /// 关键纪律与其它 IPC 调用一致：**界面线程绝不阻塞** —— 请求丢到后台线程，结果切回来。
    /// </summary>
    bool IHotkeyRecordingHost.CanRecord(out string? reason)
    {
        reason = null;

        if (_engine.State == IpcConnectionState.Disconnected)
        {
            reason = "未连接引擎：录制热键要用引擎的键盘钩子（没有它收不到 Win 组合与 Copilot 键）";
            return false;
        }

        if (_engine.State == IpcConnectionState.ReadOnly)
        {
            reason = "当前是只读连接（协议版本不一致），不能录制";
            return false;
        }

        if (_engine.Handshake?.NoHook == true)
        {
            reason = "引擎以 --no-hook 启动：本次没有键盘钩子，录不到按键";
            return false;
        }

        return true;
    }

    void IHotkeyRecordingHost.BeginRecording(Action<HotkeyRecordingMessage?> completed) =>
        RunInBackground("开始录制热键", () => _engine.BeginHotkeyRecording(), completed);

    void IHotkeyRecordingHost.CancelRecording() =>
        RunInBackground("取消录制热键", () => _engine.CancelHotkeyRecording(), _ => { });

    void IHotkeyRecordingHost.ShowRecordingHint(string message)
    {
        _statusPane.Hint = message;
        _statusPane.RefreshStatus();
        AppLog.Info("录制提示：" + message);
    }

    private void OnEngineEvent(EventMessage evt)
    {
        _statusPane.AddEvent(evt);

        switch (evt.Kind)
        {
            case IpcEventKinds.HotkeyRecorded:
                _editorPane.OnHotkeyRecorded(evt.Payload);
                return;

            case IpcEventKinds.ActionsChanged:
                // 插件加载完成 / 配置重载后重新编译：目录可能变了，重新拉一次。
                RequestCatalogRefresh("引擎广播 actions_changed");
                return;

            case IpcEventKinds.ConfigApplied:
            {
                long revision = ReadRevision(evt);

                // 自己保存引发的事件不需要重载（保存路径已经刷新过）；别人改的才需要。
                if (revision > 0 && revision == _draft.BaseRevision) return;

                if (!_draft.IsDirty)
                {
                    AppLog.Info($"检测到外部改动（修订号 {revision}），自动重新载入");
                    RequestStateRefresh("外部改动", force: true);
                }
                else
                {
                    _draft.NoteEngineRevision(revision > 0 ? revision : _draft.EngineRevision);
                    UpdateDirtyLabel();
                }

                return;
            }

            case IpcEventKinds.PresetChanged:
            case IpcEventKinds.ForegroundChanged:
            case IpcEventKinds.AppSetSwitched:
                UpdateStatus();
                RefreshActiveCombos();
                return;
        }
    }

    private static long ReadRevision(EventMessage evt)
    {
        try
        {
            return evt.Payload.TryGetProperty("revision", out var value) && value.TryGetInt64(out long revision)
                ? revision
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    // ---------------- 关闭 ----------------

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        // 配置界面关掉不该影响宏：这里只确认未保存改动，不做任何"顺带退出引擎"的动作。
        // 先把界面上的待提交输入收进文档：否则"只改了匹配框、还没失焦就关窗"会算成 0 项改动，
        // 确认框根本不出现，那份输入也就没了（实测踩过这条路）。
        _presetPane.CommitPendingEdits();

        if (_draft.IsDirty && e.CloseReason == CloseReason.UserClosing)
        {
            DialogResult answer = MessageBox.Show(
                $"有 {_draft.DirtyCount} 项改动未保存，关闭界面会丢弃它们。\n\n" +
                "（引擎会继续运行，宏不受影响。）",
                "KMT", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);

            if (answer != DialogResult.OK)
            {
                e.Cancel = true;
                return;
            }
        }

        _closing = true;

        // 录制中关界面：必须让引擎也停，否则键盘会被一段永不结束的录制一直吃掉。
        // （引擎侧还有超时兜底，但界面主动收尾才是"立刻还回键盘"。）
        _editorPane.CancelRecording();

        AppLog.Info("界面关闭（引擎不受影响）");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closing = true;
            _tick.Stop();
            _tick.Dispose();
            _engine.Dispose();
        }

        base.Dispose(disposing);
    }
}
