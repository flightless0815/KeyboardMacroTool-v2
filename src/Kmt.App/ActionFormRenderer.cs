using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Kmt.Contracts;
using Kmt.Contracts.Actions;

namespace Kmt.App;

/// <summary>
/// **按动作描述渲染参数表单**（M3a 的核心：界面不认识任何具体动作）。
///
/// 界面这边只有八种字段类型（见 <see cref="ActionFieldType"/>），每种对应一个控件；
/// 具体动作有哪些字段、叫什么名字、什么类型、是否必填、有什么约束，全部来自引擎下发的
/// <see cref="ActionDescriptor"/> —— 所以插件新增一个动作，界面不需要改一行代码。
///
/// 三条约定：
///  1. **值按类型写回**：文本写文本、整数写整数、布尔写布尔（<see cref="ActionParameters"/>
///     的类型化写入），不再出现"数字在配置里是字符串"这种事；
///  2. **必填拦截保存，格式只提示**：缺必填项不让保存（并聚焦到那个字段）；
///     正则这类软问题只提示 —— 引擎执行前还会用插件的 Validate 再兜一次底；
///  3. **不认识的动作只读**：动作不在目录里（插件没装/没迁移）时，参数**原样保留**并只读展示，
///     绝不在保存时把它清空 —— 那是丢用户数据。
/// </summary>
internal sealed class ActionFormRenderer
{
    /// <summary>一个字段的三件套：把值灌进控件、把控件里的值写回参数包、以及读出来做校验。</summary>
    private sealed record FieldBinding(
        ActionFieldDescriptor Field,
        Action<ActionParameters> Load,
        Action<ActionParameters> Store,
        Func<string> ReadText,
        Control FocusTarget);

    private readonly IHotkeyRecordingHost _recordingHost;
    private readonly Action _onChanged;
    private readonly TableLayoutPanel _grid;
    private readonly List<FieldBinding> _bindings = new();
    private readonly List<HotkeyRecorder> _recorders = new();
    private readonly List<string> _warnings = new();
    private Control? _firstFocus;

    private bool _binding;

    public ActionFormRenderer(IHotkeyRecordingHost recordingHost, Action onChanged)
    {
        _recordingHost = recordingHost;
        _onChanged = onChanged;

        _grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            GrowStyle = TableLayoutPanelGrowStyle.AddRows,
            Margin = new Padding(0),
        };
        _grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
    }

    /// <summary>渲染后的控件（挂进编辑区）。</summary>
    public Control View => _grid;

    /// <summary>当前渲染的是哪个动作（null = 还没渲染任何动作，或动作不在目录里）。</summary>
    public string? ActionId { get; private set; }

    /// <summary>必填项之外的提示（格式类），显示在参数区下方；**不**阻止保存。</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>字段数量与类型都随描述变化，所以每次换动作都重建控件。</summary>
    public void Build(ActionDescriptor? descriptor, ActionParameters parameters)
    {
        Clear();
        ActionId = descriptor?.Id;

        if (descriptor is null)
        {
            // 动作不在目录里（插件没装 / 这个动作还没迁成插件）：**参数只读展示、保存时原样保留**。
            // 只写一句"信息不可用"是不够的 —— 用户至少要能看到里面到底存着什么，
            // 否则"参数会保留"这句话无从验证，也没法手工抄下来。
            BuildReadOnly(parameters);
            return;
        }

        if (descriptor.Fields.Count == 0)
        {
            AddNote("（这个动作没有参数）");
        }

        foreach (ActionFieldDescriptor field in descriptor.Fields) AddField(field, parameters);

        if (!string.IsNullOrWhiteSpace(descriptor.Description)) AddNote(descriptor.Description!);

        Load(parameters);
        _firstFocus = _bindings.Count > 0 ? _bindings[0].FocusTarget : null;
    }

    /// <summary>
    /// 只读视图：把参数包按原样列出来（键 + 值的 JSON 形态）。
    /// **不绑定任何控件**，所以 <see cref="Store"/> 不会动它 —— 这正是"原样保留"的实现方式。
    /// </summary>
    private void BuildReadOnly(ActionParameters parameters)
    {
        AddNote("（界面不认识这个动作：参数只读展示，保存时原样保留）");

        if (parameters.Count == 0)
        {
            AddNote("（这条宏的参数是空的）");
            return;
        }

        foreach (var (key, value) in parameters.SortedForWrite())
        {
            AddRow(new Label
            {
                Text = key,
                AutoSize = true,
                Margin = new Padding(0, 6, 0, 2),
            });

            bool longValue = value.GetRawText().Length > 60;
            AddRow(new TextBox
            {
                Text = Describe(value),
                ReadOnly = true,
                Dock = DockStyle.Fill,
                BackColor = SystemColors.Control,
                Multiline = longValue,
                ScrollBars = longValue ? ScrollBars.Vertical : ScrollBars.None,
            }, longValue ? Theme.Scale(_grid, 60) : 0);
        }
    }

    /// <summary>把 JSON 值写成人能读的一行（字符串去掉引号，其余给原始 JSON）。</summary>
    private static string Describe(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => value.GetRawText(),
    };

    /// <summary>把参数包里的值刷进控件（切换宏/外部改动后调用）。</summary>
    public void Load(ActionParameters parameters)
    {
        _binding = true;   // 程序化赋值不能触发"用户改了东西"
        try
        {
            foreach (FieldBinding binding in _bindings) binding.Load(parameters);
        }
        finally
        {
            _binding = false;
        }

        Revalidate();
    }

    /// <summary>把控件里的值写回参数包（类型化）。</summary>
    public void Store(ActionParameters target)
    {
        foreach (FieldBinding binding in _bindings) binding.Store(target);
    }

    /// <summary>
    /// 保存前校验：必填项缺失 → 拦住保存并给出要聚焦的控件；
    /// 格式类问题只记进 <see cref="Warnings"/>（引擎执行前还会用插件的 Validate 兜底）。
    /// </summary>
    public bool Validate(ActionParameters parameters, out string? error, out Control? focus)
    {
        Store(parameters);

        foreach (FieldBinding binding in _bindings)
        {
            if (!binding.Field.Required) continue;
            if (binding.ReadText().Length > 0) continue;

            error = $"「{binding.Field.Label}」是必填项，不能为空";
            focus = binding.FocusTarget;
            return false;
        }

        Revalidate();
        error = null;
        focus = null;
        return true;
    }

    /// <summary>引擎回报的录制结果：交给正在录的那个热键字段。返回 true 表示确实有字段在录。</summary>
    public bool OnHotkeyRecorded(JsonElement payload)
    {
        HotkeyRecorder? active = _recorders.FirstOrDefault(recorder => recorder.IsRecording);
        if (active is null) return false;

        string reason = ReadString(payload, "reason") ?? "";
        if (reason == HotkeyRecordingReasons.Completed)
        {
            active.Complete(ReadString(payload, "text") ?? "", DescribeKeys(payload));
        }
        else
        {
            active.Fail(reason, ReadString(payload, "message"));
        }

        return true;
    }

    /// <summary>放弃正在进行的录制（切宏、断开连接、关界面）。</summary>
    public void CancelRecording()
    {
        foreach (HotkeyRecorder recorder in _recorders) recorder.CancelIfRecording();
    }

    /// <summary>聚焦到第一个字段（切换宏之后）。</summary>
    public void FocusFirst() => _firstFocus?.Focus();

    public void Clear()
    {
        CancelRecording();
        _bindings.Clear();
        _recorders.Clear();
        _warnings.Clear();
        ActionId = null;
        _firstFocus = null;

        _grid.SuspendLayout();
        _grid.Controls.Clear();
        _grid.RowStyles.Clear();
        _grid.RowCount = 0;
        _grid.ResumeLayout();
    }

    // ---------------- 字段 → 控件 ----------------

    private void AddField(ActionFieldDescriptor field, ActionParameters parameters)
    {
        // 标签行：必填项带 *，并写明字段 key（配置里就是这个键，排查时对得上）
        AddRow(new Label
        {
            Text = (field.Required ? "* " : "") + field.Label + $"（{field.Key}）",
            AutoSize = true,
            Margin = new Padding(0, 6, 0, 2),
        });

        Control control = field.Type switch
        {
            ActionFieldType.MultilineText => AddMultiline(field, parameters),
            ActionFieldType.Integer => AddInteger(field, parameters),
            ActionFieldType.Boolean => AddBoolean(field, parameters),
            ActionFieldType.Enum => AddEnum(field, parameters),
            ActionFieldType.Hotkey => AddHotkey(field, parameters),
            ActionFieldType.Color => AddColor(field, parameters),
            ActionFieldType.FilePath => AddFilePath(field, parameters),
            _ => AddText(field, parameters),
        };

        AddRow(control, field.Type == ActionFieldType.MultilineText ? Theme.Scale(control, 70) : 0);

        if (!string.IsNullOrWhiteSpace(field.Hint))
        {
            AddRow(new Label
            {
                Text = field.Hint!,
                AutoSize = false,
                ForeColor = Theme.Muted,
                Height = Theme.Scale(_grid, 34),
            });
        }
    }

    private TextBox AddText(ActionFieldDescriptor field, ActionParameters parameters)
    {
        var box = new TextBox { Dock = DockStyle.Fill };
        if (field.MaxLength is { } max && max > 0) box.MaxLength = max;

        Bind(field, box,
            load: (target, value) => value.Text = target.GetString(field.Key),
            store: (target, value) => target.Set(field.Key, value.Text));

        return box;
    }

    private TextBox AddMultiline(ActionFieldDescriptor field, ActionParameters parameters)
    {
        var box = new TextBox { Multiline = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill };

        Bind(field, box,
            load: (target, value) => value.Text = target.GetString(field.Key),
            store: (target, value) => target.Set(field.Key, value.Text));

        return box;
    }

    private NumericUpDown AddInteger(ActionFieldDescriptor field, ActionParameters parameters)
    {
        // NumericUpDown 的取值区间是 decimal：把描述里的约束夹到安全范围内
        decimal min = (decimal)Math.Clamp(field.Min ?? -1_000_000_000, -1_000_000_000, 1_000_000_000);
        decimal max = (decimal)Math.Clamp(field.Max ?? 1_000_000_000, -1_000_000_000, 1_000_000_000);
        if (max < min) max = min;

        var box = new NumericUpDown { Minimum = min, Maximum = max, Dock = DockStyle.Fill };

        Bind(field, box,
            load: (target, value) =>
            {
                int current = target.GetInt(field.Key, (int)Math.Clamp(min, int.MinValue, int.MaxValue));
                value.Value = Math.Clamp(current, min, max);
            },
            store: (target, value) => target.Set(field.Key, (int)value.Value));

        return box;
    }

    private CheckBox AddBoolean(ActionFieldDescriptor field, ActionParameters parameters)
    {
        var check = new CheckBox { AutoSize = true };

        Bind(field, check,
            load: (target, value) => value.Checked = target.GetBool(field.Key),
            store: (target, value) => target.Set(field.Key, value.Checked));

        return check;
    }

    private ComboBox AddEnum(ActionFieldDescriptor field, ActionParameters parameters)
    {
        var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };

        var choices = new List<string>(field.Choices ?? Array.Empty<string>());
        string current = parameters.GetString(field.Key);
        if (current.Length > 0 && !choices.Contains(current, StringComparer.Ordinal)) choices.Add(current);
        combo.Items.AddRange(choices.Cast<object>().ToArray());

        Bind(field, combo,
            load: (target, value) =>
            {
                string text = target.GetString(field.Key);
                int index = value.Items.IndexOf(text);
                value.SelectedIndex = index >= 0 ? index : (value.Items.Count > 0 ? 0 : -1);
            },
            store: (target, value) =>
            {
                if (value.SelectedItem is string selected) target.Set(field.Key, selected);
            });

        return combo;
    }

    private Control AddHotkey(ActionFieldDescriptor field, ActionParameters parameters)
    {
        var box = new TextBox { Dock = DockStyle.Fill };
        var record = new Button { Text = "录制热键", AutoSize = true, Margin = new Padding(6, 0, 0, 0) };

        // 热键字段的录制同样走引擎的键盘钩子（界面收不到 Win 组合与 Copilot 键）。
        HotkeyRecorder recorder = HotkeyRecorder.Attach(box, record, _recordingHost, _ => NotifyChanged());
        _recorders.Add(recorder);

        Bind(field, box,
            load: (target, value) => value.Text = target.GetString(field.Key),
            store: (target, value) => target.Set(field.Key, value.Text));

        return Row(box, record);
    }

    private Control AddColor(ActionFieldDescriptor field, ActionParameters parameters)
    {
        var box = new TextBox { Dock = DockStyle.Fill };
        var pick = new Button { Text = "取色…", AutoSize = true, Margin = new Padding(6, 0, 0, 0) };

        pick.Click += (_, _) =>
        {
            using var dialog = new ColorDialog { FullOpen = true };
            if (TryParseColor(box.Text, out System.Drawing.Color color)) dialog.Color = color;
            if (dialog.ShowDialog(_grid) != DialogResult.OK) return;

            box.Text = $"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
        };

        Bind(field, box,
            load: (target, value) => value.Text = target.GetString(field.Key),
            store: (target, value) => target.Set(field.Key, value.Text));

        return Row(box, pick);
    }

    private Control AddFilePath(ActionFieldDescriptor field, ActionParameters parameters)
    {
        var box = new TextBox { Dock = DockStyle.Fill };
        var browse = new Button { Text = "浏览…", AutoSize = true, Margin = new Padding(6, 0, 0, 0) };

        browse.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { CheckFileExists = false, FileName = box.Text };
            if (dialog.ShowDialog(_grid) != DialogResult.OK) return;

            box.Text = dialog.FileName;
        };

        Bind(field, box,
            load: (target, value) => value.Text = target.GetString(field.Key),
            store: (target, value) => target.Set(field.Key, value.Text));

        return Row(box, browse);
    }

    /// <summary>把一个控件接到一个字段上：赋值、写回、校验读值、以及"用户改了"通知。</summary>
    private void Bind<TControl>(
        ActionFieldDescriptor field,
        TControl control,
        Action<ActionParameters, TControl> load,
        Action<ActionParameters, TControl> store) where TControl : Control
    {
        switch (control)
        {
            case CheckBox check:
                check.CheckedChanged += (_, _) => NotifyChanged();
                break;
            case ComboBox combo:
                combo.SelectedIndexChanged += (_, _) => NotifyChanged();
                break;
            case NumericUpDown numeric:
                numeric.ValueChanged += (_, _) => NotifyChanged();
                break;
            default:
                control.TextChanged += (_, _) => NotifyChanged();
                break;
        }

        _bindings.Add(new FieldBinding(
            field,
            parameters => load(parameters, control),
            parameters => store(parameters, control),
            () => ReadCurrent(control),
            control));
    }

    /// <summary>控件当前值的文本形态（只用于"必填是否为空"这类判断与提示）。</summary>
    private static string ReadCurrent(Control control) => control switch
    {
        CheckBox => "true",     // 布尔永远"有值"：必填对布尔没有意义
        NumericUpDown numeric => numeric.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ComboBox combo => combo.SelectedItem as string ?? "",
        _ => control.Text,
    };

    private void NotifyChanged()
    {
        if (_binding) return;
        _onChanged();
    }

    /// <summary>格式类提示（**不**阻止保存）：Pattern 不匹配这类软问题。</summary>
    private void Revalidate()
    {
        _warnings.Clear();

        foreach (FieldBinding binding in _bindings)
        {
            string value = binding.ReadText();
            if (value.Length == 0) continue;

            if (!string.IsNullOrEmpty(binding.Field.Pattern))
            {
                try
                {
                    if (!Regex.IsMatch(value, binding.Field.Pattern!))
                    {
                        _warnings.Add($"「{binding.Field.Label}」的格式看起来不对（要求：{binding.Field.Pattern}）");
                    }
                }
                catch (ArgumentException)
                {
                    // 插件写了个非法正则：不能因此让界面炸掉，也不能算成用户的问题。
                    _warnings.Add($"「{binding.Field.Label}」的格式规则无效（插件里写的正则解析不了）");
                }
            }
        }
    }

    private static bool TryParseColor(string? text, out System.Drawing.Color color)
    {
        color = System.Drawing.Color.Empty;
        if (string.IsNullOrWhiteSpace(text)) return false;

        string value = text.Trim().TrimStart('#');
        if (value.Length != 6) return false;

        try
        {
            color = System.Drawing.Color.FromArgb(
                Convert.ToInt32(value.Substring(0, 2), 16),
                Convert.ToInt32(value.Substring(2, 2), 16),
                Convert.ToInt32(value.Substring(4, 2), 16));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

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

    private static string? ReadString(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object &&
        payload.TryGetProperty(name, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private void AddNote(string text) => AddRow(new Label
    {
        Text = text,
        AutoSize = false,
        ForeColor = Theme.Muted,
        Height = Theme.Scale(_grid, 30),
    });

    private static Control Row(params Control[] controls)
    {
        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = controls.Length,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0),
        };

        for (int i = 0; i < controls.Length; i++)
        {
            bool last = i == controls.Length - 1 && controls.Length > 1;
            row.ColumnStyles.Add(new ColumnStyle(last ? SizeType.AutoSize : SizeType.Percent, last ? 0 : 100f / controls.Length));
            controls[i].Dock = DockStyle.Fill;
            row.Controls.Add(controls[i], i, 0);
        }

        return row;
    }

    private void AddRow(Control control, int height = 0)
    {
        int row = _grid.RowCount;
        _grid.RowCount = row + 1;
        _grid.RowStyles.Add(height > 0 ? new RowStyle(SizeType.Absolute, height) : new RowStyle(SizeType.AutoSize));
        control.Dock = DockStyle.Fill;
        _grid.Controls.Add(control, 0, row);
    }
}
