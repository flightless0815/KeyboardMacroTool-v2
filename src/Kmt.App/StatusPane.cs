using System.Diagnostics;
using System.Windows.Forms;
using Kmt.Contracts;
using Kmt.Core.Config;
using Kmt.Core.Diagnostics;

namespace Kmt.App;

/// <summary>
/// 底部：状态行 + 最近事件 + 高级/诊断折叠区。
///
/// 三件事放在一起的理由：它们都是"运行时观察"，而不是配置编辑 —— 用户排查问题时
/// （前台没切过来、热键没反应、配置被谁改了）会连着看这三块。
/// </summary>
internal sealed class StatusPane : UserControl
{
    private readonly ConfigDraft _draft;

    private readonly Label _connection = new() { AutoSize = true };
    private readonly Label _revision = new() { AutoSize = true };
    private readonly Label _preset = new() { AutoSize = true };
    private readonly Label _foreground = new() { AutoSize = true };
    private readonly Label _hook = new() { AutoSize = true };
    private readonly Label _counters = new() { AutoSize = true };
    private readonly Label _eventsTitle = new() { Text = "最近事件", AutoSize = true, Font = Theme.TitleFont };

    /// <summary>
    /// 即时提示行（录制热键的状态与结果都显示在这里）。
    /// 文本永不置空：空标签是零尺寸控件，会被离屏布局检查判为"控件没被摆出来"。
    /// </summary>
    private readonly Label _hint = new() { AutoSize = true, ForeColor = Theme.Muted, Text = ReadyHint };

    private const string ReadyHint = "就绪";

    private readonly ListView _events = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        HeaderStyle = ColumnHeaderStyle.Nonclickable,
    };

    private readonly CheckBox _includeTriggers = new() { Text = "包含触发事件", AutoSize = true };
    private readonly Label _plugins = new() { AutoSize = true, ForeColor = Theme.Muted };
    private readonly Button _openPlugins = new() { Text = "打开插件目录", AutoSize = true };
    private readonly Button _openLogs = new() { Text = "打开日志目录", AutoSize = true };
    private readonly Button _refresh = new() { Text = "立即刷新", AutoSize = true };
    private readonly ToolTip _tips = new();

    private readonly GroupBox _advanced = new() { Text = "高级 / 诊断（随「保存」一起提交）", Dock = DockStyle.Fill };
    private readonly CheckBox _logVerbose = new() { Text = "详细日志（下次启动引擎生效）", AutoSize = true };
    private readonly CheckBox _logTriggers = new() { Text = "记录每次触发（立即生效）", AutoSize = true };

    /// <summary>
    /// 开机自启动。**它不属于配置**（写的是 HKCU 的 Run 键，勾选即生效、不进草稿），
    /// 文案里必须写明这一点 —— 否则会以为要按 Ctrl+S 才生效。
    /// </summary>
    private readonly CheckBox _autostart = new() { Text = "开机自动启动引擎（立即生效，不属于配置）", AutoSize = true };

    /// <summary>"将启动：&lt;exe&gt; &lt;参数&gt;" —— 陈旧路径正是踩过坑的地方，必须看得见。</summary>
    private readonly Label _autostartHint = new() { AutoSize = true, ForeColor = Theme.Muted };

    /// <summary>清理旧版本残留（v1 的 KeyboardMacroTool、挂机时代的 KmtEngineSoak、指向旧副本的条目）。</summary>
    private readonly Button _cleanAutostart = new() { Text = "清理旧版本自启动残留…", AutoSize = true };
    private readonly NumericUpDown _retainDays = new() { Minimum = 0, Maximum = 3650, Width = 70 };

    /// <summary>日志占用上限（MB，0 = 不按占用清理）。与「保留天数」并存，任一条超限即清理。</summary>
    private readonly NumericUpDown _logMaxMB = new() { Minimum = 0, Maximum = 20480, Width = 70 };

    /// <summary>
    /// 只读：日志占用（界面那份本地扫描，引擎那份从 status 带出来）。
    ///
    /// **AutoSize = false** 是刻意的：AutoSize 的标签在 TableLayoutPanel 里会按"不换行"的宽度报出单行高度，
    /// 而实际渲染时被父容器宽度挤成多行 —— 行高被算少，下面的行就被顶出可视区，而且因为"总高度算得下"
    /// 连滚动条都不出现（实测：这一行三行文字，把「前台探测间隔」压掉一半且滚不上来）。
    /// 所以这里自己按真实排版量高度（见 <see cref="SetLogUsageText"/>），窗口窄时行高会如实变高、滚动条也会出现。
    /// </summary>
    private readonly Label _logUsage = new() { AutoSize = false, ForeColor = Theme.Muted, Text = "日志占用 —" };
    private readonly NumericUpDown _traceKeys = new() { Minimum = 0, Maximum = 10000, Width = 70 };
    private readonly NumericUpDown _traceRaw = new() { Minimum = 0, Maximum = 10000, Width = 70 };
    private readonly NumericUpDown _pollMs = new() { Minimum = 100, Maximum = 5000, Increment = 50, Width = 80 };

    private readonly Queue<(DateTime At, string Kind, string Summary)> _recent = new();

    /// <summary>分界在 <see cref="OnHandleCreated"/> 里调；句柄可能在建它之前就被创建，所以必须可空。</summary>
    private readonly SplitContainer? _split;

    /// <summary>「高级 / 诊断」的网格（日志占用那一行要按它的实际宽度量高度）。</summary>
    private readonly TableLayoutPanel? _advancedGrid;
    private bool _binding;

    public StatusPane(ConfigDraft draft)
    {
        _draft = draft;
        Dock = DockStyle.Fill;
        Padding = new Padding(8, 4, 8, 8);

        _events.Columns.Add("时间", 80);
        _events.Columns.Add("类型", 150);
        _events.Columns.Add("内容", 800);

        var statusRow = new FlowLayoutPanel { Dock = DockStyle.Top, Height = Theme.Scale(this, 30), WrapContents = false };
        statusRow.Controls.AddRange(new Control[]
        {
            _connection, _revision, _preset, _foreground, _hook, _plugins, _counters, _openPlugins, _openLogs, _refresh,
        });

        var hintRow = new FlowLayoutPanel { Dock = DockStyle.Top, Height = Theme.Scale(this, 24), WrapContents = false };
        hintRow.Controls.Add(_hint);

        var eventHeader = new FlowLayoutPanel { Dock = DockStyle.Top, Height = Theme.Scale(this, 26), WrapContents = false };
        eventHeader.Controls.AddRange(new Control[] { _eventsTitle, _includeTriggers });
        var eventPanel = new Panel { Dock = DockStyle.Fill };
        eventPanel.Controls.Add(_events);
        eventPanel.Controls.Add(eventHeader);

        // 高级/诊断用网格排"标签 + 控件"。列的角色很关键：**标签列必须是 AutoSize**、输入列才是 Percent。
        // 反过来的话，AutoSize 行会在"列宽还没确定"时去测量标签，长标签被当成要换行几十行，
        // 行高直接涨到 700 多像素 —— 实测症状就是"最后一项前面多了一大段空白"。
        //
        // 4 列 = 两对"标签 + 数值"并能并排（日志两项 / 追踪两项各占一行），
        // 这样同样几项的高度从 552px 压到 ~420px，状态区（<see cref="Theme.StatusHeight"/> = 300）
        // 默认高度下基本不用滚；真塞不下时由网格自己滚动（AutoScroll 的滚动条就在右侧，看得见）。
        //
        // 列宽：标签 AutoSize、输入框 Absolute。**输入列不能用 Percent** —— 这类窄面板里 Percent 会把
        // 数值框压到 1px（实测上下箭头全被裁掉）；也正因为用了 Absolute，标签必须写短，
        // 「0 = 不清理」这类说明放进 tooltip，否则一行加起来会超过面板宽度。
        var advancedGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            ColumnCount = 4,
            Padding = new Padding(0, 2, 0, 2),
        };
        int inputWidth = Theme.Scale(this, 80);
        advancedGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        advancedGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, inputWidth + Theme.Scale(this, 14)));
        advancedGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        advancedGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, inputWidth + Theme.Scale(this, 14)));

        AddAdvancedPair(advancedGrid, "保留天数", _retainDays, "占用上限 MB", _logMaxMB, inputWidth);
        AddAdvanced(advancedGrid, _logUsage);
        AddAdvancedPair(advancedGrid, "按键追踪条数", _traceKeys, "Raw 追踪条数", _traceRaw, inputWidth);
        AddAdvancedPair(advancedGrid, "前台探测间隔 (ms)", _pollMs, null, null, inputWidth);
        AddAdvancedChecks(advancedGrid, _logVerbose, _logTriggers);
        AddAdvanced(advancedGrid, _autostart);
        AddAdvanced(advancedGrid, _autostartHint);
        AddAdvanced(advancedGrid, _cleanAutostart);

        _advancedGrid = advancedGrid;
        _logUsage.Height = TextRenderer.MeasureText("国Ag", _logUsage.Font).Height;
        _advancedGrid.SizeChanged += (_, _) => SetLogUsageText(_logUsage.Text);

        _advanced.Padding = new Padding(6, 20, 6, 6);
        _advanced.Controls.Clear();
        _advanced.Controls.Add(advancedGrid);

        // 最小尺寸与分界都等拿到真实宽度之后再设：构造期设会在默认的 150×100 上抛
        // "SplitterDistance 必须在 Panel1MinSize 和 Width - Panel2MinSize 之间"。
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
        };
        _split = split;
        split.Panel1.Controls.Add(eventPanel);
        split.Panel2.Controls.Add(_advanced);

        Controls.Add(split);
        Controls.Add(hintRow);     // 停靠顺序：先 statusRow（最上），再 hintRow，最后 Fill
        Controls.Add(statusRow);

        _tips.SetToolTip(_revision, "引擎配置修订号。保存成功会 +1；与界面基线不一致说明配置被别的客户端改过。");
        _tips.SetToolTip(_pollMs, "引擎多久核对一次前台窗口（100–5000 毫秒）。按键时另有一次即时核对，所以这个值只影响状态跟上的速度。");
        _tips.SetToolTip(_retainDays,
            "按天数清理：早于「今天 − N 天」的非当天日志文件会被删掉。0 = 不按天数清理。\n" +
            "与「日志占用上限」并存，任一条超限就清理。改完立即生效，最迟 30 秒内清理一次。");
        _tips.SetToolTip(_logMaxMB,
            "按占用清理：本进程独自的配额（引擎清 engine-*.log，界面清 app-*.log，共用这个阈值）。\n" +
            "0 = 不按占用清理。只删非当天的文件——当天那份正在写，永不删；它自己就超限时只在日志里记一条警告。");
        _tips.SetToolTip(_logUsage,
            "「上次清理」是各进程最近一次清理的结果。清理在后台进行，界面这份每秒刷新一次。");

        _includeTriggers.CheckedChanged += (_, _) => RebuildEvents();
        _openLogs.Click += (_, _) => OpenLogDirectory();
        _openPlugins.Click += (_, _) => OpenPluginDirectory();
        _refresh.Click += (_, _) => RefreshRequested?.Invoke();

        _logVerbose.CheckedChanged += (_, _) => EditSettings(s => s.LogVerbose = _logVerbose.Checked);
        _logTriggers.CheckedChanged += (_, _) => EditSettings(s => s.LogTriggers = _logTriggers.Checked);

        // 自启动**不进草稿**：勾选即写注册表（文案里已写明"不属于配置"）。
        _autostart.CheckedChanged += (_, _) => ToggleAutostart();
        _cleanAutostart.Click += (_, _) => CleanLegacyAutostart();

        _retainDays.ValueChanged += (_, _) => EditSettings(s => s.LogRetainDays = (int)_retainDays.Value);
        _logMaxMB.ValueChanged += (_, _) => EditSettings(s => s.LogMaxMB = (int)_logMaxMB.Value);
        _traceKeys.ValueChanged += (_, _) => EditSettings(s => s.TraceKeyCount = (int)_traceKeys.Value);
        _traceRaw.ValueChanged += (_, _) => EditSettings(s => s.TraceRawCount = (int)_traceRaw.Value);
        _pollMs.ValueChanged += (_, _) => EditSettings(s => s.ForegroundPollMs = (int)_pollMs.Value);

        _draft.StructureChanged += BindSettings;
    }

    /// <summary>
    /// 事件区与高级区的分界在控件拿到真实宽度之后再定：构造期设 SplitterDistance 会落在默认小尺寸上，
    /// 被夹成一个古怪的值（中栏被压扁那次的同一个坑）。
    /// </summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);

        // _split 可能还没赋值：句柄有可能在构造函数完成之前就被创建（父控件已经建好句柄时就是如此）。
        if (_split is null) return;

        try
        {
            _split.Panel1MinSize = 300;
            _split.Panel2MinSize = 320;

            if (_split.Width > _split.Panel1MinSize + _split.Panel2MinSize)
            {
                _split.SplitterDistance = Math.Max(_split.Panel1MinSize, _split.Width - 420);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("设置事件/高级区分界失败（不影响功能）：" + ex.Message);
        }
    }

    /// <summary>高级区一行：一个占满宽度的控件，或"标签 + 数值框"。</summary>
    private static void AddAdvanced(TableLayoutPanel grid, Control full)
    {
        int row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        full.Dock = DockStyle.Fill;
        full.Margin = new Padding(0, 2, 0, 2);

        // 按钮不要 AutoSize：AutoSize + Dock=Fill 在 AutoSize 行里会把这一行撑到 129px
        // （实测：一个按钮占了三行的高度，正好把最后一项挤出可视区）。
        if (full is Button button)
        {
            button.AutoSize = false;
            button.Height = Theme.Scale(grid, 24);
        }

        grid.Controls.Add(full, 0, row);
        grid.SetColumnSpan(full, 4);
    }

    /// <summary>
    /// 一行里放两组"标签 + 输入"（列 0/1 与 2/3）。右侧传 null 时整行只放左边一组。
    ///
    /// 为什么要并排：状态区高度是固定的（<see cref="Theme.StatusHeight"/>），一行一项时这几项加起来
    /// 552px，比可视区高出一倍多；两两并排后降到 ~350px，默认窗口高度下基本不用滚。
    /// </summary>
    private static void AddAdvancedPair(TableLayoutPanel grid, string label, Control input,
        string? rightLabel, Control? rightInput, int inputWidth)
    {
        int row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        AddAdvancedCell(grid, row, 0, label, input, inputWidth);

        if (rightLabel is not null && rightInput is not null)
        {
            AddAdvancedCell(grid, row, 2, rightLabel, rightInput, inputWidth);
        }
    }

    /// <summary>一行里放两个复选框（各占一对列）。</summary>
    private static void AddAdvancedChecks(TableLayoutPanel grid, CheckBox left, CheckBox right)
    {
        int row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        left.AutoSize = true;
        left.Anchor = AnchorStyles.Left;
        left.Margin = new Padding(0, 4, 12, 4);
        grid.Controls.Add(left, 0, row);
        grid.SetColumnSpan(left, 2);

        right.AutoSize = true;
        right.Anchor = AnchorStyles.Left;
        right.Margin = new Padding(0, 4, 8, 4);
        grid.Controls.Add(right, 2, row);
        grid.SetColumnSpan(right, 2);
    }

    private static void AddAdvancedCell(TableLayoutPanel grid, int row, int column, string label, Control input, int inputWidth)
    {
        var text = new Label
        {
            Text = label,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 8, 10, 0),
        };

        // 输入框给固定宽度并靠左：列已经是 Absolute，这里把宽度对齐同一口径即可。
        input.Width = inputWidth;
        input.Anchor = AnchorStyles.Left;
        input.Margin = new Padding(0, 4, 0, 4);

        grid.Controls.Add(text, column, row);
        grid.Controls.Add(input, column + 1, row);
    }

    /// <summary>用户点了「立即刷新」。</summary>
    public event Action? RefreshRequested;

    /// <summary>引擎状态缓存（由 MainForm 填）。</summary>
    public StateMessage? State { get; set; }

    public IpcConnectionState ConnectionState { get; set; } = IpcConnectionState.Disconnected;

    public string? ConnectionError { get; set; }

    public string? ActivePresetName { get; set; }

    public string? ActiveAppSetName { get; set; }

    public bool AppSetLocked { get; set; }

    public string? ForegroundProcess { get; set; }

    public int LaunchedCount { get; set; }

    /// <summary>引擎下发的动作目录（状态栏据此显示"动作 N 个 / 插件 M 个"并提供打开插件目录）。</summary>
    public Kmt.Contracts.Actions.ActionCatalogSnapshot? Catalog { get; set; }

    /// <summary>即时提示行（录制热键的状态与结果）。置空会显示"就绪"。</summary>
    public string? Hint { get; set; }

    public void RefreshStatus()
    {
        _hint.Text = string.IsNullOrWhiteSpace(Hint) ? ReadyHint : Hint;
        switch (ConnectionState)
        {
            case IpcConnectionState.Connected:
                _connection.Text = "● 已连接引擎";
                _connection.ForeColor = Theme.Ok;
                break;
            case IpcConnectionState.ReadOnly:
                _connection.Text = "● 已连接（只读：协议版本不一致，请升级界面/引擎）";
                _connection.ForeColor = Theme.Warning;
                break;
            default:
                _connection.Text = "● 未连接引擎" + (LaunchedCount > 0 ? $"（本界面已尝试启动 {LaunchedCount} 次）" : "");
                _connection.ForeColor = Theme.Error;
                break;
        }

        _revision.Text = State is null ? "修订号 —" : $"修订号 {State.Revision}";
        _preset.Text = $"生效：{ActivePresetName ?? "(无)"} / {ActiveAppSetName ?? "(无)"}{(AppSetLocked ? "（手动锁定）" : "（自动）")}";
        _foreground.Text = $"前台：{(string.IsNullOrEmpty(ForegroundProcess) ? "(未知)" : ForegroundProcess)}";
        _hook.Text = State is null
            ? "钩子 —"
            : State.NoHook ? "钩子：未装（--no-hook 实例）" : State.HookInstalled ? "钩子：已装" : "钩子：未装";
        _hook.ForeColor = State is null || State.NoHook || State.HookInstalled ? Theme.Muted : Theme.Error;
        _counters.Text = State is null
            ? ""
            : $"触发 {State.Counters.TriggersFired} · 重装 {State.Counters.HookReinstalls} · 按键 {State.Counters.KeyEvents} · 慢回调 {State.Counters.SlowCallbacks}";

        // 动作/插件统计：插件没装（动作 0 个）是界面必须说清楚的状态 —— 它决定了右栏能不能编辑参数。
        //
        // 两个数的关系（使用者问过"为什么 plugins\ 里 4 个、界面里 7 个"）：
        // **插件＝DLL 个数**（本工具一个 DLL 一个功能），**动作＝目录里的动作总数**；
        // 随包的六个插件各提供 1 个动作，再加引擎原生的 toggle_all（没有 DLL）—— 动作数 = 插件数 + 1。
        // 第三方插件可以一个 DLL 提供多个动作，那时这个关系就不再成立，所以两个数始终分开显示。
        _plugins.Text = Catalog is null
            ? "动作 —"
            : Catalog.IsEmpty
                ? "动作：0 个（未找到动作插件）"
                : $"动作 {Catalog.Actions.Count} · 插件 {Catalog.Plugins.Count(plugin => plugin.Loaded)}" +
                  (Catalog.FailedPluginCount > 0 ? $"（{Catalog.FailedPluginCount} 个失败）" : "");
        _plugins.ForeColor = Catalog is { IsEmpty: true } ? Theme.Warning : Theme.Muted;

        _tips.SetToolTip(_plugins, Catalog is null
            ? "还没拿到引擎下发的动作目录"
            : "「动作」＝动作目录里的动作总数（界面上「动作」下拉里能选的那些）；" +
              "「插件」＝plugins\\ 里加载成功的 DLL 个数（本工具一个 DLL 一个功能）。\n" +
              "随包的六个插件各提供 1 个动作，再加上引擎自带的「切换全局宏开关」（toggle_all 是原生动作、没有 DLL）—— " +
              "所以正常情况下动作数 = 插件数 + 1；第三方插件也可以一个 DLL 提供多个动作。\n" +
              $"当前目录里的动作：{string.Join("、", Catalog.Actions.Select(action => action.Id))}");
        _openPlugins.Enabled = Catalog is { PluginsDirectory.Length: > 0 } || State?.PluginsDirectory is { Length: > 0 };

        if (ConnectionError is { Length: > 0 } && ConnectionState == IpcConnectionState.Disconnected)
        {
            _connection.Text += "：" + ConnectionError;
        }

        _tips.SetToolTip(_connection, ConnectionError ?? "");

        // 日志占用 / 上次清理：引擎那份随状态更新，界面那份每秒也可能变（后台清理）。
        RefreshLogUsage();
    }

    /// <summary>引擎可执行文件路径（由主窗体填：界面自己启动引擎用的就是它）。</summary>
    public string? EngineExePath { get; set; }

    /// <summary>当前实例名（决定自启动条目名与 <c>--profile</c> 参数）。</summary>
    public string Profile { get; set; } = "default";

    /// <summary>界面正在用的配置目录（为空表示让引擎用默认目录）。</summary>
    public string? EngineConfigDirectory { get; set; }

    /// <summary>
    /// 把复选框状态对齐到**注册表的实际值**（不缓存、每次重读）。
    /// 程序化赋值在 <see cref="BindSettings"/> 的 _binding 保护下发生，不会反过来触发写入。
    /// </summary>
    private void RefreshAutostart()
    {
        string name = AutostartEntry.NameFor(Profile);
        string? installed = AutostartEntry.Read(name);

        _binding = true;
        try
        {
            _autostart.Checked = installed is not null;

            string exe = EngineExePath ?? "(未知：界面没拿到引擎路径)";
            string command = AutostartEntry.BuildCommand(exe, Profile, EngineConfigDirectory);

            // 只写结论、不贴路径：完整命令行放在 tooltip 里。
            // 贴出来会换行成三、四排（绝对路径很长），把整个高级区撑高一大截 —— 实测正是它让"前台探测间隔"滚不到。
            _autostartHint.Text = installed is null
                ? "将启动：勾选后写入当前用户的启动项"
                : installed == command
                    ? "已启用：指向当前这份"
                    : "已启用但指向别处（勾选一次会改指到当前这份）";

            _tips.SetToolTip(_autostart, installed is null
                ? "勾选后立即写入当前用户的启动项（不需要管理员）:\n" + command
                : "注册表里现在是:\n" + installed);
            _tips.SetToolTip(_autostartHint, installed ?? command);
        }
        finally
        {
            _binding = false;
        }
    }

    /// <summary>
    /// 勾选/取消自启动：**立即**写或删注册表。失败时说明原因并把复选框回滚到真实状态（不谎报）。
    /// </summary>
    private void ToggleAutostart()
    {
        if (_binding) return;

        string name = AutostartEntry.NameFor(Profile);
        string? before = AutostartEntry.Read(name);

        if (_autostart.Checked)
        {
            string exe = EngineExePath ?? "";
            if (exe.Length == 0 || !System.IO.File.Exists(exe))
            {
                ReportAutostartFailure("找不到引擎可执行文件：" + (exe.Length == 0 ? "(界面没拿到路径)" : exe));
                return;
            }

            string command = AutostartEntry.BuildCommand(exe, Profile, EngineConfigDirectory);
            if (!AutostartEntry.Write(name, command, out string? error))
            {
                ReportAutostartFailure("写入启动项失败：" + error);
                return;
            }

            // 同名条目原先指向别处（例如旧解压目录）→ 这次已经改指到当前这份，如实说明。
            SetStatusLine(before is not null && before != command
                ? $"开机自启动已更新为当前路径（{name}）"
                : $"已启用开机自启动（{name}）");

            AppLog.Info($"开机自启动已写入：{name} = {command}");
        }
        else
        {
            if (!AutostartEntry.Delete(name, out string? error))
            {
                ReportAutostartFailure("删除启动项失败：" + error);
                return;
            }

            SetStatusLine($"已关闭开机自启动（{name}）");
            AppLog.Info($"开机自启动已删除：{name}");
        }

        RefreshAutostart();
    }

    /// <summary>自启动失败：回滚复选框 + 状态行 + 一次说明性对话框（失败必须看得见）。</summary>
    private void ReportAutostartFailure(string message)
    {
        AppLog.Warn("自启动设置失败：" + message);
        SetStatusLine(message);

        MessageBox.Show(message + "\n\n（设置未生效，复选框已回到实际状态。）", "KMT",
            MessageBoxButtons.OK, MessageBoxIcon.Warning);

        RefreshAutostart();
    }

    /// <summary>
    /// 清理**旧版本**的自启动残留：先只读预览（列出条目与原因），确认后才逐条删除，并如实汇报结果。
    ///
    /// 为什么单独一个按钮：换一份解压目录之后，"上一版"的启动项会指向已经不存在的 exe（静默失败），
    /// 而 v1 / 挂机时代还各留下过一个名字。它们都不属于当前实例，界面不该擅自替你删，
    /// 但应该能**一键看清并清掉**。
    /// </summary>
    private void CleanLegacyAutostart()
    {
        string currentName = AutostartEntry.NameFor(Profile);
        string engineExe = EngineExePath ?? "";

        IReadOnlyList<AutostartEntry.LegacyEntry> legacy = AutostartEntry.FindLegacy(currentName, engineExe);

        if (legacy.Count == 0)
        {
            SetStatusLine("没有发现旧版本的自启动残留");
            MessageBox.Show($"没有发现旧版本的自启动残留。\n\n（当前实例的条目是 {currentName}，它不会被这项清理碰到。）",
                "KMT", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var lines = legacy
            .Select(entry => $"· {entry.Name} —— {entry.Reason}" +
                             (entry.Value is null ? "" : $"\n      {entry.Value}"))
            .ToList();

        DialogResult answer = MessageBox.Show(
            $"发现 {legacy.Count} 条旧版本的自启动残留：\n\n{string.Join("\n", lines)}\n\n" +
            $"「确定」= 删除上面这些（当前实例的 {currentName} 不动）\n「取消」= 什么都不做",
            "KMT", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);

        if (answer != DialogResult.OK) return;

        int deleted = 0;
        var failures = new List<string>();

        foreach (AutostartEntry.LegacyEntry entry in legacy)
        {
            if (AutostartEntry.DeleteByName(entry.Name, out string? error)) deleted++;
            else failures.Add($"{entry.Name}（{error}）");
        }

        string summary = failures.Count == 0
            ? $"已清理 {deleted} 条旧版本自启动残留"
            : $"已清理 {deleted} 条，{failures.Count} 条失败：{string.Join("；", failures)}";

        SetStatusLine(summary);
        AppLog.Info("清理旧版本自启动残留：" + summary);

        MessageBox.Show(summary, "KMT", MessageBoxButtons.OK,
            failures.Count == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);

        RefreshAutostart();
    }

    /// <summary>状态行那一句（MainForm 也用它；这里只负责"这一项自己的反馈"）。</summary>
    private void SetStatusLine(string text) => Hint = text;

    public void BindSettings()
    {
        if (!_draft.Loaded) return;

        _binding = true;
        try
        {
            SettingsEntry settings = _draft.Document.Settings;
            _logVerbose.Checked = settings.LogVerbose;
            _logTriggers.Checked = settings.LogTriggers;
            _retainDays.Value = Math.Clamp(settings.LogRetainDays, (int)_retainDays.Minimum, (int)_retainDays.Maximum);
            _logMaxMB.Value = Math.Clamp(settings.LogMaxMB, (int)_logMaxMB.Minimum, (int)_logMaxMB.Maximum);
            _traceKeys.Value = Math.Clamp(settings.TraceKeyCount, (int)_traceKeys.Minimum, (int)_traceKeys.Maximum);
            _traceRaw.Value = Math.Clamp(settings.TraceRawCount, (int)_traceRaw.Minimum, (int)_traceRaw.Maximum);
            _pollMs.Value = Math.Clamp(settings.ForegroundPollMs, (int)_pollMs.Minimum, (int)_pollMs.Maximum);
        }
        finally
        {
            _binding = false;
        }

        // 自启动不属于配置：它的状态以**注册表实际值**为准（每次绑定都重读，不缓存）。
        RefreshAutostart();

        // 绑定完就把日志占用行刷一遍：刚连上引擎时状态还没到，这行也要有内容（不能是空白标签）。
        RefreshLogUsage();
    }

    private void EditSettings(Action<SettingsEntry> edit)
    {
        if (_binding || !_draft.Loaded) return;
        _draft.Edit(document => edit(document.Settings));
        SyncLogPolicy();
    }

    /// <summary>
    /// 日志清理策略在界面这一侧的即时生效（0.2.1）：界面只清自己那份 app-*.log，
    /// 引擎那份由引擎在它那边应用（保存提交后引擎会当场清一次）。这里先按草稿值同步，
    /// 让用户改完"马上"看到占用数字变化，而不用等保存。
    /// </summary>
    private void SyncLogPolicy()
    {
        SettingsEntry settings = _draft.Document.Settings;
        AppLog.ApplyPolicy(LogCleanupPolicy.FromSettings(settings.LogRetainDays, settings.LogMaxMB));
        RefreshLogUsage();
    }

    /// <summary>
    /// 刷新那行只读的「日志占用」（引擎那份来自 status，界面那份本地扫描），并把上次清理的细节放进 tooltip。
    ///
    /// 正文只留一行短的：这行在「高级 / 诊断」里最容易把下方几行挤出去，而清理细节（时间/个数/释放字节）
    /// 属于"要的时候才看"，放 tooltip 更合适。
    /// </summary>
    private void RefreshLogUsage()
    {
        AppLogUsage mine = AppLog.Usage;
        string mineText = $"{LogCleanupPlanner.FormatBytes(mine.Bytes)} / {mine.Files} 个";
        string engineText = State is null
            ? "—"
            : $"{LogCleanupPlanner.FormatBytes(State.LogBytes)} / {State.LogFiles} 个";

        SetLogUsageText($"日志占用：引擎 {engineText} · 界面 {mineText}");

        string lastMine = mine.LastCleanupAt is { } at
            ? $"{at.LocalDateTime:MM-dd HH:mm} 删 {mine.LastDeleted} 个、释放 {LogCleanupPlanner.FormatBytes(mine.LastFreed)}"
            : "尚无记录";

        string lastEngine = State?.LogLastCleanupAt is { Length: > 0 } iso &&
                            DateTimeOffset.TryParse(iso, out DateTimeOffset engineAt)
            ? $"{engineAt.LocalDateTime:MM-dd HH:mm} 删 {State.LogLastCleanupDeleted} 个、" +
              $"释放 {LogCleanupPlanner.FormatBytes(State.LogLastCleanupFreedBytes)}"
            : "尚无记录";

        _tips.SetToolTip(_logUsage,
            $"上次清理：引擎 {lastEngine}；界面 {lastMine}\n" +
            "引擎只清 engine-*.log、界面只清 app-*.log，共用一个阈值；清理在后台进行，这里每秒刷新一次。");
    }

    /// <summary>
    /// 设置日志占用那行的文字，并**按真实排版**（含换行）把行高定下来。
    /// 不能交给 AutoSize：见 <see cref="_logUsage"/> 的注释（单行高度被报成三行文字，把下面几行顶出可视区）。
    /// </summary>
    private void SetLogUsageText(string text)
    {
        int lineHeight = TextRenderer.MeasureText("国Ag", _logUsage.Font).Height;
        int width = Math.Max(120, (_advancedGrid?.ClientSize.Width ?? 360) - 16);

        Size measured = TextRenderer.MeasureText(text, _logUsage.Font, new Size(width, 0),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);

        _logUsage.Text = text;
        _logUsage.Height = Math.Max(lineHeight, Math.Min(measured.Height, lineHeight * 4));

        _advancedGrid?.PerformLayout();
    }

    /// <summary>
    /// 记录一个引擎事件（保留最近 N 条）。
    ///
    /// **增量更新，不整表重建**：触发事件是"按一次键就有一条"，而整表重建（Clear + 重加 N 条）
    /// 会把所有列表项一起从 ListView 上摘下来重挂 —— Windows 的辅助功能(UIA)随时可能在遍历
    /// 这些项，摘下的那一瞬间它拿到的是"没挂在 ListView 上的项"，界面就弹
    /// 「ListViewItem 未附加到 ListView 时，无法获取 accessibility 对象」（实测遇到过）。
    /// 顺带这也便宜得多：来一条事件只动首尾两项。
    /// </summary>
    public void AddEvent(EventMessage evt)
    {
        string summary = Summarize(evt);
        _recent.Enqueue((evt.At.LocalDateTime, evt.Kind, summary));
        while (_recent.Count > Theme.EventRows) _recent.Dequeue();

        if (!_includeTriggers.Checked && evt.Kind == IpcEventKinds.Trigger) return;

        _events.BeginUpdate();
        try
        {
            _events.Items.Insert(0, CreateEventItem(evt.At.LocalDateTime, evt.Kind, summary));

            // 只从尾部删溢出的那几条（替代"整表跟着重建一遍"）
            while (_events.Items.Count > Theme.EventRows) _events.Items.RemoveAt(_events.Items.Count - 1);
        }
        finally
        {
            _events.EndUpdate();
        }
    }

    private static ListViewItem CreateEventItem(DateTime at, string kind, string summary)
    {
        var item = new ListViewItem(at.ToString("HH:mm:ss"));
        item.SubItems.Add(kind);
        item.SubItems.Add(summary);
        return item;
    }

    /// <summary>
    /// 整表重建：**只给"包含触发事件"这个过滤器切换用**（用户主动点、不是热路径）。
    /// 实时事件走 <see cref="AddEvent"/> 的增量路径。
    /// </summary>
    private void RebuildEvents()
    {
        _events.BeginUpdate();
        try
        {
            _events.Items.Clear();

            foreach (var (at, kind, summary) in _recent.Reverse())
            {
                if (!_includeTriggers.Checked && kind == IpcEventKinds.Trigger) continue;

                _events.Items.Add(CreateEventItem(at, kind, summary));
            }
        }
        finally
        {
            _events.EndUpdate();
        }
    }

    /// <summary>把事件负载压成一句人话（界面不该要求用户读 JSON）。</summary>
    private static string Summarize(EventMessage evt)
    {
        try
        {
            System.Text.Json.JsonElement payload = evt.Payload;

            return evt.Kind switch
            {
                IpcEventKinds.ForegroundChanged =>
                    $"前台 {Field(payload, "process")} → 应用套 {Field(payload, "appSetName")}" +
                    (payload.TryGetProperty("locked", out var locked) && locked.GetBoolean() ? "（手动锁定）" : ""),

                IpcEventKinds.AppSetSwitched =>
                    $"应用套 {Field(payload, "fromAppSetId")} → {Field(payload, "toAppSetName")}（{Reason(Field(payload, "reason"))}）",

                IpcEventKinds.PresetChanged => $"顶层切换为 {Field(payload, "presetName")}",

                IpcEventKinds.ConfigApplied =>
                    $"配置已应用（修订号 {Field(payload, "revision")}，改动 {Field(payload, "changeCount")} 项）",

                IpcEventKinds.ConfigReloaded => $"配置已重载（修订号 {Field(payload, "revision")}）",

                IpcEventKinds.HookReinstalled => $"钩子被系统摘除并已自愈：{Field(payload, "reason")}",

                IpcEventKinds.Trigger => $"宏 {Field(payload, "macroName")} 触发（键码 {Field(payload, "key")}）",

                IpcEventKinds.SlowCallback => $"回调耗时 {Field(payload, "micros")} 微秒（超阈值）",

                IpcEventKinds.EngineStopping => "引擎正在退出：" + Field(payload, "reason"),

                _ => payload.ValueKind == System.Text.Json.JsonValueKind.Object ? payload.GetRawText() : "",
            };
        }
        catch
        {
            return "";
        }
    }

    private static string Field(System.Text.Json.JsonElement payload, string name) =>
        payload.ValueKind == System.Text.Json.JsonValueKind.Object &&
        payload.TryGetProperty(name, out System.Text.Json.JsonElement value)
            ? value.ToString()
            : "";

    private static string Reason(string reason) => reason switch
    {
        "manual" => "手动",
        "auto" => "恢复自动",
        _ => "跟随前台",
    };

    private void OpenLogDirectory()
    {
        try
        {
            string directory = ConfigDirectoryOverride is { Length: > 0 } configured
                ? Path.Combine(configured, "logs")
                : Path.Combine(DefaultConfigDirectory(), "logs");
            if (!Directory.Exists(directory))
            {
                MessageBox.Show("日志目录还不存在：\n" + directory, "KMT", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打开日志目录失败：" + ex.Message, "KMT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>
    /// 打开插件目录。路径取自引擎下发的动作目录（或 State）—— 界面不猜路径：
    /// 引擎的插件目录可以由 <c>--plugins-dir</c> 指定，"猜"出来的目录只会让人放错地方。
    /// </summary>
    private void OpenPluginDirectory()
    {
        string? directory = Catalog?.PluginsDirectory is { Length: > 0 } fromCatalog
            ? fromCatalog
            : State?.PluginsDirectory;

        if (string.IsNullOrWhiteSpace(directory))
        {
            MessageBox.Show("还不知道插件目录：请先连接引擎（目录由引擎告知）。", "KMT",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            if (!Directory.Exists(directory))
            {
                MessageBox.Show("插件目录还不存在：\n" + directory + "\n\n（引擎会在没有插件时照常运行，只是动作参数不可编辑。）",
                    "KMT", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打开插件目录失败：" + ex.Message, "KMT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static string DefaultConfigDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "KeyboardMacroTool");

    /// <summary>引擎在握手时告诉界面的配置目录（界面据此打开日志目录，不必猜默认路径）。</summary>
    public string? ConfigDirectoryOverride { get; set; }
}
