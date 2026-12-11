using System.Drawing;
using System.Text;
using System.Windows.Forms;
using Kmt.App;
using Kmt.Core.Config;

namespace Kmt.Stability.Harness;

/// <summary>
/// 界面布局的**自动检查**：把真正的 <see cref="MainForm"/> 建起来（离屏显示，不连引擎），
/// 让 WinForms 完成一次布局，然后把整棵控件树走一遍，报三类问题：
///
///   1. 可见控件尺寸为 0（"控件丢了"）；
///   2. 同一容器里的可见兄弟控件**互相重叠**（"字符被模块遮挡"）；
///   3. 可见控件超出父容器的可视区域（"内容被切掉"）。
///
/// 为什么值得单独做：这类问题的唯一传统验证方式是"人打开看一眼"，而人在截图里能发现的只是最明显的几处；
/// 而且它**只有真人点击才能回归** —— 写这段检查的直接原因就是一次真实事故：
/// 手工 Dock 堆叠让"名称"那一行整个没进控件树、标签压在输入框上，界面看起来像坏了。
/// </summary>
internal static class LayoutCheck
{
    public static int Run(string configDirectory)
    {
        string directory = Path.Combine(configDirectory, "layout-check");
        Directory.CreateDirectory(directory);

        var violations = new List<string>();
        MainForm? form = null;

        var thread = new Thread(() =>
        {
            try
            {
                // 不用 ApplicationConfiguration.Initialize()：Harness 引用 Kmt.App 之后，
                // 这个由源生成器产生的类型会和 Kmt.App 里同名的那个冲突（CS0436）。
                // 这里只需要同样的三件事，显式写出来更清楚。
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetHighDpiMode(HighDpiMode.SystemAware);

                form = new MainForm("layout-check", "(none)", directory);
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(-4000, -4000);   // 离屏：不打扰正在用电脑的人
                form.ShowInTaskbar = false;
                form.Show();

                // 让布局与"载入后再刷新"两条路径都跑一遍（真实使用里后者才是最终形态）。
                Application.DoEvents();

                // 造一份文档灌进草稿：没有数据时很多控件是禁用的，检查会漏掉它们。
                PopulateWithFixture(form);
                Application.DoEvents();

                Console.WriteLine($"  [信息] 窗口 {form.ClientSize.Width}×{form.ClientSize.Height}，" +
                                  $"DPI {form.DeviceDpi}，缩放 {form.DeviceDpi / 96.0:F2}×");
                Inspect(form, violations);

                // 第二遍：把窗口收到最小尺寸再查一遍。高 DPI 下"窗口变小"是最容易暴露压栏的场合
                // （最小栏宽加起来超过窗口宽度时，某一栏会被压到几乎为零）。
                int before = violations.Count;
                form.ClientSize = new Size(form.MinimumSize.Width, form.MinimumSize.Height);
                Application.DoEvents();

                var small = new List<string>();
                Inspect(form, small);
                Console.WriteLine($"  [信息] 最小窗口 {form.ClientSize.Width}×{form.ClientSize.Height}：" +
                                  (small.Count == 0 ? "无问题" : $"{small.Count} 处问题"));
                violations.AddRange(small.Select(v => "（最小窗口）" + v));

                if (violations.Count == before) violations.Clear();

                if (Environment.GetEnvironmentVariable("KMT_DUMP_LAYOUT") == "1") DumpLayout(form);

                // 模态对话框也要查：它们不在主窗体的控件树里，早先正是因此漏掉了
                // "输入框弹窗在 200% 缩放下标题被切、按钮跑出窗体" 这类问题。
                CheckDialog(violations);

                // 动作参数表单（M3a）：**八种字段类型每一种都要真渲染一遍**。
                // 这块界面完全由插件描述驱动，布局问题只能在真实渲染里发现
                // （控件高度、换行提示、多行文本框、带按钮的行都是实测踩过的坑）。
                CheckActionForm(violations);

                // 事件列表：逐条增量插进来，最新在最上、按上限截断。
                // 这条链坏掉过（每来一条事件就整表重建 → 辅助功能(UIA)遍历时拿到"没挂在 ListView
                // 上的项"，界面弹出 .NET 默认崩溃框），而它是"按一次键就来一条"的热路径，必须有回归。
                CheckEventList(form, violations);

                // 「开机自启动」选项：只读检查（**绝不写注册表** —— 这是使用者的机器状态）。
                CheckAutostartOption(form, violations);

                // 两条实测反馈过的缺陷的回归：选择不得重建列表、匹配框输入不得被刷新吃掉。
                CheckDraftRefreshRules(form, violations);

                // 中间栏的多选与"右栏到底在编辑哪一条"：Ctrl 点、全选、反选、批量启停全在这里钉住。
                CheckMiddleListSelection(form, violations);

                // 拖动重排的落点换算（屏幕坐标 → 插入下标）：这条链只有真人拖鼠标才走得到。
                CheckDropIndex(form, violations);

                // 分组的两个入口：右栏下拉要有候选（已有的分组名不许"找不到"），
                // 右键「设置分组…」在多选之后必须作用于整批。
                CheckGroupEditing(form, violations);

                // 全局「启用宏」开关（M3b）：顶栏那个勾选框必须在，且默认勾上（引擎默认就是启用）。
                CheckMacrosActiveToggle(form, violations);

                // 「选择进程」对话框：只构造不显示是它的接口的一部分，这里把它真的显示出来查布局，
                // 并顺手钉住三条行为（默认只列有窗口的程序 / 搜索只过滤不增行 / 列头排序单调）。
                CheckProcessPicker(form, violations);

                // 定时刷新不得覆盖未保存的草稿。这条规则坏掉的表现是"我做什么操作都留不下来"
                // （实测：每 5 秒一次的刷新把编辑框里的内容还原回引擎那份）。
                CheckRule(violations, !MainForm.ShouldReloadDraft(isDirty: true, baseRevision: 5, engineRevision: 6, force: false),
                    "有未保存改动时，定时刷新不得重新载入文档");
                CheckRule(violations, !MainForm.ShouldReloadDraft(isDirty: false, baseRevision: 5, engineRevision: 5, force: false),
                    "修订号没变时不必重新载入");
                CheckRule(violations, MainForm.ShouldReloadDraft(isDirty: false, baseRevision: 5, engineRevision: 6, force: false),
                    "没有未保存改动、且引擎那边确实变了 → 应当重新载入");
                CheckRule(violations, MainForm.ShouldReloadDraft(isDirty: true, baseRevision: 5, engineRevision: 5, force: true),
                    "显式重新载入（用户确认过）时允许覆盖草稿");
            }
            catch (Exception ex)
            {
                violations.Add($"布局检查自身失败：{ex.GetType().Name} {ex.Message}");
            }
            finally
            {
                try { form?.Close(); } catch { /* 收尾失败不影响结论 */ }
                Application.ExitThread();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (!thread.Join(TimeSpan.FromSeconds(30)))
        {
            Console.WriteLine("  [失败] 布局检查超时（30 秒）");
            return 1;
        }

        if (violations.Count == 0)
        {
            Console.WriteLine("  [OK]   三栏界面无重叠、无零尺寸、无越界（已检查全部可见控件）");
            Console.WriteLine("LAYOUT CHECK: PASS");
            return 0;
        }

        Console.WriteLine($"  [失败] 发现 {violations.Count} 处布局问题：");
        foreach (string violation in violations.Take(40)) Console.WriteLine("        " + violation);
        if (violations.Count > 40) Console.WriteLine($"        （另有 {violations.Count - 40} 处未列出）");

        Console.WriteLine("LAYOUT CHECK: FAIL");
        return 1;
    }

    /// <summary>
    /// 事件列表的增量路径：逐条插进 <c>Theme.EventRows + 5</c> 条事件，最新一条必须在最上面，
    /// 条数按上限截断。
    ///
    /// 为什么值得一条回归：这里原来是"每来一条事件就清表重建"，而触发事件是按一次键就来一条 ——
    /// 清表把所有项从 ListView 上摘下来重挂，Windows 辅助功能(UIA)遍历时拿到"没挂在 ListView 上的项"
    /// 就会抛「ListViewItem 未附加到 ListView 时，无法获取 accessibility 对象」，界面直接弹崩溃框
    /// （实测遇到过）。判据落在"顺序 + 上限"上：增量写错了这两条最先坏。
    /// </summary>
    private static void CheckEventList(MainForm form, List<string> violations)
    {
        var paneField = typeof(MainForm).GetField("_statusPane", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var listField = typeof(StatusPane).GetField("_events", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        if (paneField?.GetValue(form) is not StatusPane pane || listField?.GetValue(pane) is not ListView list)
        {
            CheckRule(violations, false, "拿不到界面的事件列表（_statusPane/_events 改名了？这条回归需要同步更新）");
            return;
        }

        int total = Theme.EventRows + 5;
        var first = new DateTimeOffset(2026, 9, 16, 10, 0, 0, TimeSpan.FromHours(8));

        // 先插两条"触发事件"：默认不勾「包含触发事件」，它们**不该**进列表（过滤器要有效）。
        for (int i = 0; i < 2; i++)
        {
            pane.AddEvent(new Kmt.Contracts.EventMessage(i, i * 1000, first.AddSeconds(i), Kmt.Contracts.IpcEventKinds.Trigger,
                System.Text.Json.JsonSerializer.SerializeToElement(new { macroName = "m" + i })));
        }

        CheckRule(violations, list.Items.Count == 0, "默认不显示触发事件（过滤器没生效的话这里会先红）");

        for (int i = 0; i < total; i++)
        {
            pane.AddEvent(new Kmt.Contracts.EventMessage(i, i * 1000, first.AddSeconds(i), Kmt.Contracts.IpcEventKinds.ActionFailed,
                System.Text.Json.JsonSerializer.SerializeToElement(new { macroName = "m" + i })));
        }

        Application.DoEvents();

        CheckRule(violations, list.Items.Count == Theme.EventRows,
            $"事件列表应当按上限截断（上限 {Theme.EventRows}，实际 {list.Items.Count}）");
        CheckRule(violations, list.Items.Count > 0 && list.Items[0].SubItems[0].Text == first.AddSeconds(total - 1).ToString("HH:mm:ss"),
            "最新的事件必须在最上面（增量插入的位置写错会先坏在这里）");
        CheckRule(violations, list.Items.Count == 0 || list.Items[list.Items.Count - 1].SubItems[0].Text
                == first.AddSeconds(total - Theme.EventRows).ToString("HH:mm:ss"),
            "最旧的一条应当是被挤出去之后剩下的那条");
    }

    /// <summary>
    /// 「选择进程」对话框：离屏显示 + 布局检查 + 三条行为判据。
    ///
    /// 为什么单独查：它是新加的对话框，而"对话框不在检查范围里"这件事曾经让一个布局缺陷
    /// （200% DPI 下标题被切、按钮跑出窗体）漏了两轮 —— 所以凡是对话框都要能被这样构造出来查。
    /// 排序那一条只能查纯函数：<c>ColumnClick</c> 是用户点击才抛的事件，从外部触发不了。
    /// </summary>
    private static void CheckProcessPicker(Control dpiSource, List<string> violations)
    {
        using Form dialog = ProcessPicker.Create(out ListView list, out TextBox search, out CheckBox all,
            out _, out Button ok, out Button cancel, dpiSource);

        dialog.StartPosition = FormStartPosition.Manual;
        dialog.Location = new Point(-4000, -4000);
        dialog.Show();
        Application.DoEvents();

        Console.WriteLine($"  [信息] 选择进程对话框 {dialog.ClientSize.Width}×{dialog.ClientSize.Height}，" +
                          $"默认列出 {list.Items.Count} 个有窗口的进程");

        Inspect(dialog, violations);

        CheckRule(violations, dialog.AcceptButton == ok && dialog.CancelButton == cancel,
            "「选择进程」：回车=添加、Esc=取消");
        CheckRule(violations, all.Checked == false, "默认不勾「显示全部进程」（先给最相关的那一屏）");
        CheckRule(violations, list.Items.Count > 0,
            "「选择进程」至少列出当前有可见窗口的程序（一个都没有说明枚举坏了）");

        int total = list.Items.Count;
        if (total > 0)
        {
            // 搜索：拿第一行进程名的前几个字符当关键词，验证"只过滤不增行"且每一行都命中
            string first = list.Items[0].Text;
            string needle = first.Length > 3 ? first[..3] : first;
            search.Text = needle;
            Application.DoEvents();

            int filtered = list.Items.Count;
            CheckRule(violations, filtered >= 1 && filtered <= total,
                $"搜索只应当过滤、不增行（{total} → {filtered}）");
            CheckRule(violations, list.Items.Cast<ListViewItem>().All(item =>
                    item.Text.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                    item.SubItems[1].Text.Contains(needle, StringComparison.OrdinalIgnoreCase)),
                "过滤后的每一行都应当命中关键词（进程名或窗口标题）");

            search.Text = "";
            Application.DoEvents();
            CheckRule(violations, list.Items.Count == total, "清空搜索后应当恢复全部行");
        }

        // 排序：直接查纯函数（升序与降序必须互为反向，同值时按名称兜底）
        CheckRule(violations, ProcessPicker.CompareRows("a", "", 5, "b", "", 10, 2, ascending: true) < 0,
            "按 PID 升序：PID 5 应当排在 PID 10 前面");
        CheckRule(violations, ProcessPicker.CompareRows("a", "", 5, "b", "", 10, 2, ascending: false) > 0,
            "按 PID 降序：PID 5 应当排在 PID 10 后面");

        // 标题与进程名的顺序**故意相反**：这样"按标题排序"如果退化成按名称排序就会被抓住
        CheckRule(violations, ProcessPicker.CompareRows("a", "z", 1, "b", "y", 2, 1, ascending: true) > 0,
            "按窗口标题排序应当看标题（z 在 y 后面），而不是退回按进程名排");
        CheckRule(violations, ProcessPicker.CompareRows("a", "同", 1, "b", "同", 2, 1, ascending: false) > 0,
            "标题相同时按进程名兜底（排序必须稳定）");

        dialog.Close();
    }

    /// <summary>
    /// 两条**实测反馈过的缺陷**的回归：
    ///  · 中间栏选条目会闪 —— 根因是"每次选择都整表重建"，所以判据是"同一行必须还是那个 ListViewItem 实例"；
    ///  · 匹配框输入一定字符后被清空 —— 根因是任何一次刷新都用文档值重写它，所以判据是
    ///    "打完字之后，选条目 + 走一遍轻刷新（前台变化路径），文本必须原样还在"。
    ///
    /// 判据故意落在"对象实例"与"文本相等"这种可观测事实上，而不是"有没有调用某个方法"：
    /// 这样以后重写实现也不会把回归测成假绿。
    /// </summary>
    private static void CheckDraftRefreshRules(MainForm form, List<string> violations)
    {
        if (GetPrivate(form, "_draft") is not ConfigDraft draft ||
            GetPrivate(form, "_presetPane") is not PresetPane presetPane ||
            GetPrivate(form, "_listPane") is not MacroListPane listPane ||
            GetPrivate(presetPane, "_matchBox") is not TextBox matchBox ||
            GetPrivate(presetPane, "_applyMatch") is not Button apply ||
            GetPrivate(listPane, "_list") is not ListView list)
        {
            CheckRule(violations, false, "拿不到界面的草稿/匹配框/列表（字段改名了？这条回归需要同步更新）");
            return;
        }

        // 换到"有匹配名单"的那个应用套（默认套不参与匹配，匹配框与按钮都是禁用的）
        AppSetEntry? app = draft.Document.Presets.SelectMany(p => p.Apps).FirstOrDefault(a => !a.IsDefault);
        if (app is null)
        {
            CheckRule(violations, false, "夹具里应当有一个非默认应用套");
            return;
        }

        draft.SelectAppSet(app.Id);
        Application.DoEvents();

        Console.WriteLine($"  [信息] 刷新规则检查：应用套 {app.Id}（匹配=[{string.Join(", ", app.Match)}]）");

        // 1) 选择变化不得重建列表
        if (list.Items.Count > 1 && list.Items[1].Tag is string nextMacroId)
        {
            ListViewItem before = list.Items[0];
            draft.SelectMacro(nextMacroId);
            Application.DoEvents();

            CheckRule(violations, list.Items.Count > 0 && ReferenceEquals(list.Items[0], before),
                "选择变化不得重建中间列表（同一行必须还是那个 ListViewItem 实例，否则就是整表重画）");
        }

        // 2) 输入期间的任何刷新都不得改写匹配框
        const string typed = "CADAPP, notepad";
        int textChanges = 0;
        void CountChange(object? _, EventArgs __) => textChanges++;
        matchBox.TextChanged += CountChange;
        matchBox.Text = typed;
        string afterWrite = matchBox.Text;          // 提交/刷新之前先看一眼：写入本身有没有被吞掉
        matchBox.TextChanged -= CountChange;

        Application.DoEvents();

        // 失败时把现场一起打出来：这条断言曾经间歇性地红，红的时候"为什么"必须留在输出里。
        bool dirty = presetPane.HasUncommittedInput;
        bool binding = GetPrivate(presetPane, "_binding") as bool? ?? false;
        CheckRule(violations, dirty,
            $"打字之后应当被记为「有未提交输入」（dirty={dirty}，_binding={binding}，" +
            $"选中套={draft.SelectedAppSetId ?? "(空)"}，写入后=\"{afterWrite}\"，TextChanged={textChanges} 次，" +
            $"此刻框内=\"{matchBox.Text}\"）");

        // 先只走"轻刷新"（前台窗口变化那条路径）：文本必须**一字不改**地留着
        InvokePrivate(form, "UpdateStatus");
        Application.DoEvents();

        CheckRule(violations, matchBox.Text == typed,
            $"前台事件的刷新不得改写匹配框（期望 \"{typed}\"，实际 \"{matchBox.Text}\"）");

        // 再切条目：按边界约定这时会自动提交，所以放行的是"规范化后的值"，
        // 但**用户打进去的东西一个都不能丢**。
        draft.SelectMacro("m-a2");
        Application.DoEvents();

        CheckRule(violations, matchBox.Text.Contains("notepad", StringComparison.OrdinalIgnoreCase),
            $"切换条目会提交未提交输入，但输入不能丢（实际 \"{matchBox.Text}\"）");
        CheckRule(violations, draft.Document.Presets.SelectMany(p => p.Apps)
                .Any(a => string.Equals(a.Id, app.Id, StringComparison.OrdinalIgnoreCase) &&
                          a.Match.Contains("notepad", StringComparer.OrdinalIgnoreCase)),
            "切换条目时应当把未提交输入提交到它所属的应用套");

        // 3) 提交：点「保存匹配」把输入写进文档（去目录、去 .exe、去重由 PresetEditor 负责）
        matchBox.Text = "CADAPP, notepad, C:\\Tools\\a.exe";
        Application.DoEvents();
        apply.PerformClick();
        Application.DoEvents();

        // 收尾：输入应当落进文档。**每次都从当前文档里重新取那个应用套** ——
        // 曾经抓着开头拿到的 AppSetEntry 引用不放，界面一旦重载文档它就成了过期对象，
        // 断言于是随机变红（实测踩过）。
        AppSetEntry? current = draft.Document.Presets.SelectMany(p => p.Apps)
            .FirstOrDefault(a => string.Equals(a.Id, app.Id, StringComparison.OrdinalIgnoreCase));

        CheckRule(violations, current is not null, "提交之后那个应用套仍应当存在于文档里");
        CheckRule(violations, !presetPane.HasUncommittedInput, "提交之后不应再显示「有未提交输入」");
        CheckRule(violations, current is not null &&
                              current.Match.Contains("notepad", StringComparer.OrdinalIgnoreCase) &&
                              current.Match.Contains("CADAPP", StringComparer.OrdinalIgnoreCase) &&
                              current.Match.Contains("a", StringComparer.OrdinalIgnoreCase),
            $"「保存匹配」应当把输入写进应用套（去目录、去 .exe；实际 [{string.Join(", ", current?.Match ?? new List<string>())}]）");

        // 4) 切走再切回来必须还能看见刚存下的匹配（使用者实测反馈过"切回来就没了"）
        string defaultAppSetId = draft.Document.Presets[0].Apps.First(a => a.IsDefault).Id;
        draft.SelectAppSet(defaultAppSetId);
        Application.DoEvents();
        draft.SelectAppSet(app.Id);
        Application.DoEvents();
        CheckRule(violations, matchBox.Text.Contains("notepad", StringComparison.OrdinalIgnoreCase),
            $"切到 default 再切回来应当还能看见匹配（实际 \"{matchBox.Text}\"）");

        // 5) **把框清空后离开，不得清空匹配名单**：自动提交只当"这次编辑不算"，
        //    破坏性地清掉名单会让前台程序再也匹配不上（实测踩过这条路）。
        string matchBefore = string.Join(",", current?.Match ?? new List<string>());
        matchBox.Text = "";
        Application.DoEvents();
        draft.SelectMacro("m-a2");
        Application.DoEvents();

        AppSetEntry? afterClear = draft.Document.Presets.SelectMany(p => p.Apps)
            .FirstOrDefault(a => string.Equals(a.Id, app.Id, StringComparison.OrdinalIgnoreCase));
        CheckRule(violations, string.Join(",", afterClear?.Match ?? new List<string>()) == matchBefore,
            "清空匹配框后离开不应当清空名单（要清空必须显式点「保存匹配」）");
        CheckRule(violations, matchBox.Text.Contains("notepad", StringComparison.OrdinalIgnoreCase),
            "被当作「取消编辑」之后，框里应当恢复成文档里的值");

        // 6) default 应用套不参与匹配：那里的输入不该被记成"待提交"（提交也会被引擎丢掉）
        draft.SelectAppSet(defaultAppSetId);
        Application.DoEvents();
        matchBox.Text = "should-not-stick";
        Application.DoEvents();
        CheckRule(violations, !presetPane.HasUncommittedInput,
            "default 应用套下的匹配输入不该被记成待提交（它不参与匹配）");
        matchBox.Text = "";
        Application.DoEvents();

        // 7) **保存前必须能把它收进文档**：`MainForm.Save()` 第一条判断就是 `IsDirty`，
        //    而匹配框里的字原本只活在控件里 → "改了匹配按 Ctrl+S"会被判成"没有需要保存的改动"，
        //    静默什么都不存（使用者实测：Ctrl+S 之后重载，匹配不翼而飞）。
        draft.AcceptSaved(draft.BaseRevision);      // 先把前面几步的改动抹平
        CheckRule(violations, !draft.IsDirty, "抹平之后应当没有未保存改动（这条回归的前提）");

        draft.SelectAppSet(app.Id);
        Application.DoEvents();
        matchBox.Text = "java";
        Application.DoEvents();
        CheckRule(violations, !draft.IsDirty, "只改匹配框时，文档本身还没变（所以 Save 会提前返回——这就是那个洞）");

        bool flushed = presetPane.CommitPendingEdits();
        CheckRule(violations, flushed && draft.IsDirty,
            "保存前的提交必须把匹配框的内容收进文档（否则 Ctrl+S 会静默什么都不存）");

        // 8) 列头排序是**纯视图**：排序后行集合不变、`#` 列恒等于落盘顺序（它跟着行走，不是行号）。
        //    夹具里一个应用套只有一条宏，排不出顺序来，先加两条。
        draft.SelectAppSet(app.Id);
        Application.DoEvents();
        draft.AddMacro("zzz 排在最后");
        draft.AddMacro("aaa 排在最前");
        Application.DoEvents();

        string[] IdsOf() => list.Items.Cast<ListViewItem>().Select(item => (string)item.Tag!).ToArray();

        bool HashColumnMatchesStoredOrder()
        {
            var stored = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            AppSetEntry? selected = draft.SelectedAppSet;
            if (selected is null) return false;

            for (int i = 0; i < selected.Macros.Count; i++) stored[selected.Macros[i].Id] = i;

            return list.Items.Cast<ListViewItem>().All(item =>
                stored.TryGetValue((string)item.Tag!, out int index) &&
                item.SubItems[0].Text == (index + 1).ToString());
        }

        string[] beforeSort = IdsOf();
        CheckRule(violations, beforeSort.Length >= 3, $"夹具应当至少 3 条宏才排得出顺序（实际 {beforeSort.Length}）");
        CheckRule(violations, HashColumnMatchesStoredOrder(), "`#` 列应当等于落盘顺序（未排序时）");

        listPane.SortByColumn(2);   // 按名称（ColumnClick 从外部触发不了，所以走这个入口）
        Application.DoEvents();

        string[] afterSort = IdsOf();
        CheckRule(violations, afterSort.Length == beforeSort.Length && !afterSort.Except(beforeSort).Any(),
            "视图排序不得增删行（只是换顺序）");

        // 名称在第 3 格（0=#, 1=启用, 2=名称）
        string[] names = list.Items.Cast<ListViewItem>().Select(item => item.SubItems[2].Text).ToArray();
        CheckRule(violations, names.SequenceEqual(names.OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)),
            $"按名称排序后应当真的按名称升序（实际 {string.Join(" | ", names)}）");
        CheckRule(violations, HashColumnMatchesStoredOrder(), "`#` 列在排序时也必须等于落盘顺序（它跟着行走）");

        listPane.ClearViewSort();
        Application.DoEvents();
        CheckRule(violations, IdsOf().SequenceEqual(beforeSort), "清除排序应当回到落盘顺序");

        // 9) 拖动重排的门槛（使用者定的三条）：搜索为空 + 分组过滤＝全部 + 勾选「仅当前应用套」。
        //    门槛的意义是"可见行恰好等于当前应用套的全部宏、且顺序就是落盘顺序"，
        //    只有这样落点才能唯一换算成配置数组里的位置。
        if (GetPrivate(listPane, "_search") is not TextBox searchBox ||
            GetPrivate(listPane, "_currentOnly") is not CheckBox currentOnly ||
            GetPrivate(listPane, "_summary") is not Label summary)
        {
            CheckRule(violations, false, "拿不到列表的搜索框/仅当前应用套/摘要行（字段改名了？）");
            return;
        }

        CheckRule(violations, listPane.CanReorder(), "默认状态应当满足拖动门槛（搜索空 + 分组全部 + 勾选仅当前应用套）");

        searchBox.Text = "zzz";
        Application.DoEvents();
        CheckRule(violations, !listPane.CanReorder(), "有搜索词时不得允许拖动（可见行不是全集）");
        CheckRule(violations, summary.Text.Contains("拖动排序需要", StringComparison.Ordinal),
            "门槛不满足时摘要行要写明缺哪个条件");

        searchBox.Text = "";
        Application.DoEvents();
        CheckRule(violations, listPane.CanReorder(), "清空搜索后应当恢复可拖动");

        currentOnly.Checked = false;
        Application.DoEvents();
        CheckRule(violations, !listPane.CanReorder(),
            "未勾选「仅当前应用套」时不得允许拖动（列表会混着别的应用套的宏，跨套顺序无意义）");

        currentOnly.Checked = true;
        Application.DoEvents();

        // 10) 右键菜单：项的形状 + "空白处只放行 新建/全选/反选"。
        //     Opening 是保护方法、外部raise不了，所以直接 Show 一次再读 Enabled（离屏窗体，随即关掉）。
        if (GetPrivate(listPane, "_menu") is not ContextMenuStrip menu)
        {
            CheckRule(violations, false, "拿不到列表的右键菜单（字段改名了？）");
            return;
        }

        string[] menuTexts = menu.Items.OfType<ToolStripMenuItem>().Select(item => item.Text ?? "").ToArray();
        string[] expectedMenu =
        {
            "新建", "复制", "删除", "全选（可见）", "反选（可见）", "启用选中", "停用选中",
            "设置分组…", "上移", "下移", "置顶", "置底",
        };

        CheckRule(violations, expectedMenu.All(text => menuTexts.Contains(text)),
            $"右键菜单应当包含约定的各项（实际 {string.Join("/", menuTexts)}）");

        var onRowField = typeof(MacroListPane).GetField("_menuOnRow",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        void OpenMenu(bool onRow)
        {
            onRowField?.SetValue(listPane, onRow);
            menu.Show(list, new Point(0, 0));
            Application.DoEvents();
        }

        ToolStripMenuItem ItemOf(string text) => menu.Items.OfType<ToolStripMenuItem>().First(item => item.Text == text);

        // 选中必须走界面同一条路（draft.SelectMacro）：直接改 ListViewItem.Selected 时
        // 界面事件不被采纳，随后的同步会把选中清掉 —— 断言就会看错现场。
        // 注意多选语义：draft.SelectMacro 只搬**焦点**、不再取消别的选中行，所以先把选中集合清掉
        // 再选第一条 —— 普通单击在控件里留下的正是这个状态（不先清就会留着上一步选中的那些）。
        list.SelectedItems.Clear();
        draft.SelectMacro((string)list.Items[0].Tag!);
        Application.DoEvents();
        CheckRule(violations, list.SelectedItems.Count == 1,
            $"夹具应当选中一条宏（实际 {list.SelectedItems.Count} 条）");

        OpenMenu(onRow: true);
        bool menuOnRowNow = onRowField?.GetValue(listPane) as bool? ?? false;
        CheckRule(violations, ItemOf("复制").Enabled && ItemOf("删除").Enabled && ItemOf("上移").Enabled,
            $"点在行上时，需要行的菜单项应当可用（_menuOnRow={menuOnRowNow}，" +
            $"选中={list.SelectedItems.Count} 条，复制.Enabled={ItemOf("复制").Enabled}）");
        CheckRule(violations, ItemOf("新建").Enabled && ItemOf("全选（可见）").Enabled,
            "新建/全选与选中状态无关，任何情况下都应当可用");
        menu.Close();

        list.SelectedItems.Clear();
        OpenMenu(onRow: false);
        CheckRule(violations, !ItemOf("复制").Enabled && !ItemOf("删除").Enabled && !ItemOf("置顶").Enabled,
            "空白处右键（没有选中行）时，需要行的菜单项应当禁用");
        CheckRule(violations, ItemOf("新建").Enabled && ItemOf("反选（可见）").Enabled,
            "空白处右键时 新建/反选 仍应当可用");
        menu.Close();

        // **收尾必须把草稿标成"已保存"**：这一段是真的在改文档，留下未保存改动的话，
        // 关窗时 MainForm 会弹"有 N 项改动未保存"的确认框 —— 而这是离屏窗体，
        // 模态框照样会显示在**用户的屏幕上**，并且把检查线程卡在对话框里直到看门狗超时。
        // （实测踩过：连跑几次验收，使用者屏幕上一次又一次冒出这个框。）
        draft.AcceptSaved(draft.BaseRevision);

        CheckRule(violations, !draft.IsDirty,
            "刷新规则检查收尾后不得留下未保存改动（否则关窗会弹确认框，还会卡住检查线程）");
    }

    /// <summary>
    /// 中间列表的**多选**与"右栏在编辑哪一条"（焦点行）。
    ///
    /// 为什么值得一套回归：列表本来就开着 MultiSelect，坏的是"选择变化"这一环 ——
    /// 任何一次刷新都会把"不是焦点行的选中行"取消掉，于是 Ctrl 点第二条、全选（可见）、反选（可见）、
    /// 批量启停全部当场塌成 0~1 条。而这些操作**只有真人用鼠标点才走得到**，
    /// 没有这套检查就只能靠人肉复现（使用者反馈的正是"中间栏选不中第二条"）。
    ///
    /// 判据落在两个可观测事实上：控件里的**选中集合**，以及右栏**绑定的那条宏**（`_bound`）——
    /// 不依赖任何内部调用顺序，实现重写了也不会把回归测成假绿。
    /// </summary>
    private static void CheckMiddleListSelection(MainForm form, List<string> violations)
    {
        if (GetPrivate(form, "_draft") is not ConfigDraft draft ||
            GetPrivate(form, "_listPane") is not MacroListPane listPane ||
            GetPrivate(form, "_editorPane") is not MacroEditorPane editorPane ||
            GetPrivate(listPane, "_list") is not ListView list ||
            GetPrivate(listPane, "_summary") is not Label summary)
        {
            CheckRule(violations, false, "拿不到草稿/列表/右栏/摘要行（字段改名了？这条回归需要同步更新）");
            return;
        }

        var onRowField = typeof(MacroListPane).GetField("_menuOnRow",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var menuField = typeof(MacroListPane).GetField("_menu",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        if (menuField?.GetValue(listPane) is not ContextMenuStrip menu)
        {
            CheckRule(violations, false, "拿不到列表的右键菜单（字段改名了？这条回归需要同步更新）");
            return;
        }

        // 前提：一个含 ≥3 条宏的应用套 + 与真人打开界面时一致的过滤状态
        // （搜索为空、分组＝全部、勾选「仅当前应用套」）。
        AppSetEntry? app = draft.Document.Presets.SelectMany(p => p.Apps)
            .FirstOrDefault(a => !a.IsDefault && a.Macros.Count >= 3);

        if (app is null)
        {
            CheckRule(violations, false, "夹具里应当有一个含 ≥3 条宏的非默认应用套（多选检查的前提）");
            return;
        }

        draft.SelectAppSet(app.Id);
        Application.DoEvents();

        while (list.Items.Count < 3)
        {
            draft.AddMacro($"多选夹具 {list.Items.Count + 1}");
            Application.DoEvents();
        }

        if (GetPrivate(listPane, "_search") is TextBox searchBox) searchBox.Text = "";
        if (GetPrivate(listPane, "_currentOnly") is CheckBox currentOnly) currentOnly.Checked = true;
        if (GetPrivate(listPane, "_groupFilter") is ComboBox groupFilter) groupFilter.SelectedIndex = 0;
        listPane.ClearViewSort();
        Application.DoEvents();

        Console.WriteLine($"  [信息] 多选检查：应用套 {app.Id}，可见 {list.Items.Count} 条，" +
                          $"门槛满足={listPane.CanReorder()}，选中 {list.SelectedItems.Count} 条");

        // 一律按 id 取值：文档对象会被界面改（启停），抓着 AppSetEntry 的引用做断言会随时变成过期对象。
        MacroEntry? MacroOf(string id) => draft.Document.Presets.SelectMany(p => p.Apps)
            .SelectMany(a => a.Macros)
            .FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

        string IdOf(int index) => (string)list.Items[index].Tag!;
        MacroEntry? BoundMacro() => GetPrivate(editorPane, "_bound") as MacroEntry;

        // 普通单击：控件里留下的状态是"只有这一行被选中"。直接改控件的选中集合
        // （而不是 draft.SelectMacro）才是**真的**在模拟点击 —— 界面必须自己把事件接住。
        void ClickRow(int index)
        {
            list.SelectedItems.Clear();
            list.Items[index].Selected = true;
            Application.DoEvents();
        }

        // 需要选中行的右键菜单项只在 Opening 里被放开，所以先按真人那样把菜单弹一次。
        void OpenRowMenu()
        {
            onRowField?.SetValue(listPane, true);
            menu.Show(list, new Point(0, 0));
            Application.DoEvents();
        }

        ToolStripMenuItem ItemOf(string text) => menu.Items.OfType<ToolStripMenuItem>().First(item => item.Text == text);

        // 1) Ctrl 点第二条 = "再加一条"：两条都得留着，右栏（焦点）跟着**最后点的那一行**。
        ClickRow(0);
        string first = IdOf(0);
        string second = IdOf(1);

        list.Items[1].Selected = true;      // Ctrl+点击之后控件的状态：第一条仍选中、第二条也选中
        Application.DoEvents();

        CheckRule(violations, list.SelectedItems.Count == 2,
            $"Ctrl 点第二条之后两行都应当保持选中（实际 {list.SelectedItems.Count} 条）");
        CheckRule(violations, list.SelectedItems.Cast<ListViewItem>().Any(item => (string)item.Tag! == first),
            "选中第二条不得把第一条取消掉（这正是「选不中第二条」的根因）");
        CheckRule(violations, string.Equals(draft.SelectedMacroId, second, StringComparison.OrdinalIgnoreCase),
            $"右栏应当加载最后点的那一行（期望 {second}，实际 {draft.SelectedMacroId ?? "(空)"}）");
        CheckRule(violations, BoundMacro() is { } bound && string.Equals(bound.Id, second, StringComparison.OrdinalIgnoreCase),
            "多选时右栏必须显示焦点行，不能被清空");

        // 2) Ctrl 点掉**焦点行**：焦点让给仍然选中的那一行；一条都不剩才清空右栏。
        list.Items[1].Selected = false;
        Application.DoEvents();

        CheckRule(violations, list.SelectedItems.Count == 1 &&
                              string.Equals(draft.SelectedMacroId, first, StringComparison.OrdinalIgnoreCase),
            $"取消焦点行之后，焦点应当让给仍然选中的那一行（实际 {draft.SelectedMacroId ?? "(空)"}）");
        CheckRule(violations, BoundMacro() is { } handedOver && string.Equals(handedOver.Id, first, StringComparison.OrdinalIgnoreCase),
            "让位之后右栏应当显示新的焦点行（不能变空）");

        list.Items[0].Selected = false;
        Application.DoEvents();

        CheckRule(violations, list.SelectedItems.Count == 0 && draft.SelectedMacroId is null,
            "取消最后一条选中行之后，焦点应当没有（右栏清空）");
        CheckRule(violations, BoundMacro() is null, "一条都不选中时右栏必须清空");

        // 3) 全选（可见）：全部选中，右栏**保持原来那条**（焦点行还选着就不该被拽走）。
        ClickRow(0);
        string focusBefore = IdOf(0);
        string focusName = MacroOf(focusBefore)?.Name ?? "";

        ItemOf("全选（可见）").PerformClick();
        Application.DoEvents();

        CheckRule(violations, list.SelectedItems.Count == list.Items.Count && list.Items.Count >= 3,
            $"全选（可见）应当选中全部可见行（实际 {list.SelectedItems.Count}/{list.Items.Count}）");
        CheckRule(violations, string.Equals(draft.SelectedMacroId, focusBefore, StringComparison.OrdinalIgnoreCase),
            $"全选之后右栏应当仍是原来那条（期望 {focusBefore}，实际 {draft.SelectedMacroId ?? "(空)"}）");
        CheckRule(violations, summary.Text.Contains("已选中", StringComparison.Ordinal) &&
                              summary.Text.Contains(focusName, StringComparison.Ordinal),
            $"多选时摘要行要写明「已选中 N 条；右侧编辑：<宏名>」（实际 \"{summary.Text}\"）");
        CheckRule(violations, BoundMacro() is { } stillBound && string.Equals(stillBound.Id, focusBefore, StringComparison.OrdinalIgnoreCase),
            "全选之后右栏绑定的必须还是原来那条（批量操作不换编辑对象）");

        // 4) 反选（可见）：焦点行被反选掉 → 退到**第一条可见选中行**（不是"什么都不选"）。
        ClickRow(0);
        ItemOf("反选（可见）").PerformClick();
        Application.DoEvents();

        CheckRule(violations, list.SelectedItems.Count == list.Items.Count - 1,
            $"反选（可见）只该把可见行取反（实际选中 {list.SelectedItems.Count}/{list.Items.Count}）");
        CheckRule(violations, string.Equals(draft.SelectedMacroId, IdOf(1), StringComparison.OrdinalIgnoreCase),
            $"焦点行被反选掉之后应当退到第一条可见选中行（期望 {IdOf(1)}，实际 {draft.SelectedMacroId ?? "(空)"}）");

        // 5) 批量启停作用在**整批选中行**上：两条都要变，没选中的那条不许动。
        //    先把三条都置成停用（这本身就是一次批量操作），再只选前两条 —— 这样"没被选中的那条"
        //    一定停在停用状态，"它没被改到"才是一个真的判据。
        ItemOf("全选（可见）").PerformClick();
        Application.DoEvents();

        OpenRowMenu();
        ItemOf("停用选中").PerformClick();
        Application.DoEvents();

        CheckRule(violations, list.Items.Cast<ListViewItem>().All(item => !item.Checked) && list.Items.Count >= 3,
            $"批量「停用选中」应当让全部选中行的勾都清掉（实际还有 {list.Items.Cast<ListViewItem>().Count(i => i.Checked)} 条勾着）");

        ClickRow(0);
        list.Items[1].Selected = true;
        Application.DoEvents();

        string rowA = IdOf(0);
        string rowB = IdOf(1);
        string rowC = IdOf(2);

        OpenRowMenu();
        ItemOf("启用选中").PerformClick();
        Application.DoEvents();

        CheckRule(violations, MacroOf(rowA)?.Enabled == true && MacroOf(rowB)?.Enabled == true,
            "批量「启用选中」应当作用在全部选中行上（两条都要变）");
        CheckRule(violations, MacroOf(rowC)?.Enabled == false, "没被选中的那条不应当被批量操作改到");
        CheckRule(violations, list.Items[0].Checked && list.Items[1].Checked && !list.Items[2].Checked,
            "列表里的勾要跟着批量启停一起变（否则界面显示的状态是错的）");

        OpenRowMenu();
        ItemOf("停用选中").PerformClick();
        Application.DoEvents();

        CheckRule(violations, MacroOf(rowA)?.Enabled == false && MacroOf(rowB)?.Enabled == false,
            "批量「停用选中」应当作用在全部选中行上（两条都要变）");
        CheckRule(violations, !list.Items[0].Checked && !list.Items[1].Checked && !list.Items[2].Checked,
            "批量停用之后列表里的勾也要跟着清掉");

        menu.Close();

        // 6) 上一条提交落下来的规则：新建的宏把热键打成**多步顺序宏** →
        //    「允许非完全匹配」必须跟着模型自动取消勾选（否则用户以为默认值没生效）。
        MacroEntry? fresh = draft.AddMacro("多步顺序宏（回归）");
        Application.DoEvents();

        if (fresh is null ||
            GetPrivate(editorPane, "_mode") is not ComboBox mode ||
            GetPrivate(editorPane, "_hotkey") is not TextBox hotkeyBox ||
            GetPrivate(editorPane, "_partial") is not CheckBox partial)
        {
            CheckRule(violations, false, "拿不到右栏的触发方式/热键/非完全匹配控件（字段改名了？）");
            return;
        }

        mode.SelectedIndex = 1;                    // 顺序按下触发
        Application.DoEvents();

        CheckRule(violations, partial.Checked, "前提：新建宏默认是宽松（勾着「允许非完全匹配」）");

        hotkeyBox.Text = "ctrl+k+enter";           // 相当于用户在热键框里把多步热键打完
        Application.DoEvents();

        CheckRule(violations, !partial.Checked,
            "首次把热键打成多步顺序宏时，界面上的「允许非完全匹配」必须跟着模型变成未勾选");
        CheckRule(violations, MacroOf(fresh.Id)?.Trigger?.PartialMatch == false,
            "多步顺序宏的 partialMatch 在文档里也必须是 false（界面显示与模型不能两套）");

        // **收尾必须把草稿标成"已保存"**：这一段真的在改文档（启停 + 新建），留下未保存改动的话，
        // 关窗时 MainForm 会弹确认框 —— 离屏窗体的模态框照样会出现在使用者的屏幕上并卡住检查线程。
        draft.AcceptSaved(draft.BaseRevision);
        CheckRule(violations, !draft.IsDirty,
            "多选检查收尾后不得留下未保存改动（否则关窗会弹确认框，还会卡住检查线程）");
    }

    /// <summary>
    /// 拖动重排的**落点换算**：屏幕坐标 → "插到第几行之前"。
    ///
    /// 为什么必须自动查：这条链唯一的真实入口是"用户按住鼠标拖"（DragOver/DragDrop），
    /// 从外部触发不了，所以"怎么拖都掉到最后一行"这种缺陷只能靠人肉拖才发现。
    /// 根因是拿 <c>DragEventArgs.Y</c>（屏幕坐标）去比 <c>ListViewItem.Bounds</c>（客户区坐标），
    /// 判据永远不成立、循环一路走到底返回 <c>Items.Count</c> —— 插入线也跟着永远画在最后一行下面。
    ///
    /// 判据落在"给定屏幕点 → 落点下标"上：换算写错、上下半判据写反、边界写错，都会先坏在这里。
    /// </summary>
    private static void CheckDropIndex(MainForm form, List<string> violations)
    {
        if (GetPrivate(form, "_draft") is not ConfigDraft draft ||
            GetPrivate(form, "_listPane") is not MacroListPane listPane ||
            GetPrivate(listPane, "_list") is not ListView list ||
            GetPrivate(listPane, "_summary") is not Label summary)
        {
            CheckRule(violations, false, "拿不到列表/摘要行（字段改名了？这条回归需要同步更新）");
            return;
        }

        // 前提：≥3 条宏、且满足拖动门槛（搜索空 + 分组全部 + 勾选仅当前应用套）
        AppSetEntry? app = draft.Document.Presets.SelectMany(p => p.Apps)
            .FirstOrDefault(a => !a.IsDefault && a.Macros.Count >= 3);

        if (app is null)
        {
            CheckRule(violations, false, "夹具里应当有一个含 ≥3 条宏的非默认应用套（落点检查的前提）");
            return;
        }

        draft.SelectAppSet(app.Id);
        Application.DoEvents();

        if (GetPrivate(listPane, "_search") is TextBox searchBox) searchBox.Text = "";
        if (GetPrivate(listPane, "_currentOnly") is CheckBox currentOnly) currentOnly.Checked = true;
        if (GetPrivate(listPane, "_groupFilter") is ComboBox groupFilter) groupFilter.SelectedIndex = 0;
        listPane.ClearViewSort();
        Application.DoEvents();

        if (list.Items.Count < 3 || !listPane.CanReorder())
        {
            CheckRule(violations, false,
                $"落点检查的前提不成立（可见 {list.Items.Count} 行，门槛满足={listPane.CanReorder()}）");
            return;
        }

        Console.WriteLine($"  [信息] 落点检查：应用套 {app.Id}，可见 {list.Items.Count} 行，" +
                          $"行高 {list.Items[0].Bounds.Height}px");

        int MiddleClientY(int row) => list.Items[row].Bounds.Top + list.Items[row].Bounds.Height / 2;
        Point ScreenAt(int clientY) => list.PointToScreen(new Point(4, clientY));

        // 1) 落在第 k 行的中线上 = "插到第 k 行之前"
        for (int row = 0; row < Math.Min(3, list.Items.Count); row++)
        {
            int index = listPane.DropIndexFromScreenPoint(ScreenAt(MiddleClientY(row)));
            CheckRule(violations, index == row,
                $"屏幕点落在第 {row + 1} 行的中线上 → 落点应当是 {row}（实际 {index}）");
        }

        // 落点必须**可变**：旧缺陷的表现就是它恒等于行数（"怎么拖都掉到最后一行"）。
        CheckRule(violations, listPane.DropIndexFromScreenPoint(ScreenAt(MiddleClientY(0))) != list.Items.Count,
            "第 1 行中线上的落点绝不能等于行数 —— 那正是「永远插到最后一行」的旧缺陷");

        // 2) 第一行上方 → 0；最后一行下方 → 行数（两者都是边界，写反了往上一拖就会掉到最前/最后）
        int above = listPane.DropIndexFromScreenPoint(ScreenAt(Math.Max(0, list.Items[0].Bounds.Top - 1)));
        CheckRule(violations, above == 0, $"第一行上方 → 落点应当是 0（实际 {above}）");

        int count = list.Items.Count;
        int below = listPane.DropIndexFromScreenPoint(ScreenAt(list.Items[count - 1].Bounds.Bottom + 1));
        CheckRule(violations, below == count, $"最后一行下方 → 落点应当是 {count}（实际 {below}）");

        // 没有排序时，落盘下标就等于行号（这一条是"排序时才需要换算"的对照）
        int plainTarget = listPane.StoredDropTargetFromScreenPoint(ScreenAt(MiddleClientY(1)));
        CheckRule(violations, plainTarget == 1,
            $"没有排序时落盘下标就等于行号（丢在第 2 行前 → 1，实际 {plainTarget}）");

        // 3) 视图排序生效时**照样能拖**（使用者复验时纠正过）：落点按"丢在哪一行前面"换算成
        //    那一行的**落盘位置**，而不是把行号当配置下标用。
        listPane.SortByColumn(2);
        Application.DoEvents();

        CheckRule(violations, listPane.CanReorder(),
            "有视图排序时仍然允许拖动（落点按「丢在哪一行前面」换算成落盘位置，不该整条禁用）");

        int hintAt = summary.Text.IndexOf("拖动排序需要", StringComparison.Ordinal);
        string hint = hintAt < 0 ? "" : summary.Text[hintAt..];
        CheckRule(violations, hint.Length == 0,
            $"门槛满足时摘要行不该再提示拖动条件（实际 \"{hint}\"）");

        // 排序生效后，视图顺序 ≠ 落盘顺序：落点必须换算成"那一行的落盘位置"，而不是行号。
        Dictionary<string, int> storedIndex = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < app.Macros.Count; i++) storedIndex[app.Macros[i].Id] = i;

        int sortedChecks = 0;
        for (int row = 0; row < Math.Min(3, list.Items.Count); row++)
        {
            if (list.Items[row].Tag is not string rowId || !storedIndex.TryGetValue(rowId, out int stored)) continue;

            int target = listPane.StoredDropTargetFromScreenPoint(ScreenAt(MiddleClientY(row)));
            CheckRule(violations, target == stored,
                $"排序生效时，丢在第 {row + 1} 行（配置里的第 {stored + 1} 条）前 → 落盘下标应当是 {stored}（实际 {target}）");
            sortedChecks++;
        }

        CheckRule(violations, sortedChecks > 0, "排序生效时的落点换算至少要检查一行");

        int sortedEnd = listPane.StoredDropTargetFromScreenPoint(ScreenAt(list.Items[count - 1].Bounds.Bottom + 1));
        CheckRule(violations, sortedEnd == int.MaxValue,
            $"排序生效时拖到列表末尾 → 交给 MoveMacros 的应当是「放到最后」（实际 {sortedEnd}）");

        listPane.ClearViewSort();
        Application.DoEvents();

        CheckRule(violations, listPane.CanReorder(), "清掉视图排序之后应当仍可拖动");
        CheckRule(violations, !summary.Text.Contains("拖动排序需要", StringComparison.Ordinal),
            $"门槛满足时摘要行不该再提示拖动条件（实际 \"{summary.Text}\"）");
    }

    /// <summary>
    /// 分组的两个入口（使用者反馈）：
    ///  · 右栏的"分组"本来就是可编辑的下拉框，但**从来没人往里填过候选** —— 已经建好的分组
    ///    （例如 open_app）在里面找不到，只能手打；打错一个字符就多出一个"看起来一样"的分组，
    ///    而按分组的过滤与整组启停全是字符串精确比较；
    ///  · 右键「设置分组…」在多选之后只改了焦点那一条，其余选中行原地不动 ——
    ///    它属于批量操作（和 启用/停用/删除/移动 同类），必须作用于整批。
    /// </summary>
    private static void CheckGroupEditing(MainForm form, List<string> violations)
    {
        if (GetPrivate(form, "_draft") is not ConfigDraft draft ||
            GetPrivate(form, "_listPane") is not MacroListPane listPane ||
            GetPrivate(form, "_editorPane") is not MacroEditorPane editorPane ||
            GetPrivate(listPane, "_list") is not ListView list)
        {
            CheckRule(violations, false, "拿不到草稿/列表/右栏（字段改名了？这条回归需要同步更新）");
            return;
        }

        if (GetPrivate(editorPane, "_group") is not ComboBox groupBox)
        {
            CheckRule(violations, false, "拿不到右栏的分组下拉框（字段改名了？这条回归需要同步更新）");
            return;
        }

        // 1) 下拉候选＝整份配置用过的分组名（跨应用套）。夹具里 appset-a-default 的 m-a1 是 typing、
        //    appset-a-sw 的 m-a2 是 sw —— 选中前者时两个名字都该在候选里。
        draft.SelectAppSet("appset-a-default");
        Application.DoEvents();
        draft.SelectMacro("m-a1");
        Application.DoEvents();

        List<string> choices = groupBox.Items.Cast<object>().Select(item => item as string ?? "").ToList();
        string choicesText = "[" + string.Join("、", choices) + "]";

        CheckRule(violations, choices.Contains("typing"),
            $"分组下拉必须列出已经用过的分组名（期望含 typing，实际 {choicesText}）");
        CheckRule(violations, choices.Contains("sw"),
            $"分组名跨应用套复用是常态，另一个应用套的 sw 也该在候选里（实际 {choicesText}）");
        CheckRule(violations, groupBox.DropDownStyle == ComboBoxStyle.DropDown,
            "分组框必须保持可编辑：下拉只是候选，新的分组名要能直接打进去");

        // 2) 多选之后「设置分组…」作用于整批（走不弹框的入口，模态框会把检查线程卡住）
        AppSetEntry? app = draft.Document.Presets.SelectMany(p => p.Apps)
            .FirstOrDefault(a => !a.IsDefault && a.Macros.Count >= 3);

        if (app is null)
        {
            CheckRule(violations, false, "夹具里应当有一个含 ≥3 条宏的非默认应用套（批量分组检查的前提）");
            return;
        }

        draft.SelectAppSet(app.Id);
        Application.DoEvents();
        while (list.Items.Count < 3)
        {
            draft.AddMacro($"分组夹具 {list.Items.Count + 1}");
            Application.DoEvents();
        }

        // 选前两条，第三条当对照：批量操作不许波及没被选中的行。
        list.SelectedItems.Clear();
        list.Items[0].Selected = true;
        list.Items[1].Selected = true;
        list.Items[2].Selected = false;
        Application.DoEvents();

        string rowA = (string)list.Items[0].Tag!;
        string rowB = (string)list.Items[1].Tag!;
        string rowC = (string)list.Items[2].Tag!;

        MacroEntry? Of(string id) => draft.Document.Presets.SelectMany(p => p.Apps).SelectMany(a => a.Macros)
            .FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

        int changed = listPane.ApplyGroupToSelection("批量组");
        Application.DoEvents();

        CheckRule(violations, changed == 2, $"选中的两条都该被改到（实际改动 {changed} 条）");
        CheckRule(violations, Of(rowA)?.Group == "批量组" && Of(rowB)?.Group == "批量组",
            $"选中行的分组都要变成「批量组」（实际 {Of(rowA)?.Group ?? "(空)"} / {Of(rowB)?.Group ?? "(空)"}）");
        CheckRule(violations, Of(rowC)?.Group != "批量组",
            $"没被选中的那条不许被批量分组改到（实际 {Of(rowC)?.Group ?? "(空)"}）");

        int cleared = listPane.ApplyGroupToSelection("");
        Application.DoEvents();

        CheckRule(violations, cleared == 2 &&
                               string.IsNullOrEmpty(Of(rowA)?.Group ?? "") &&
                               string.IsNullOrEmpty(Of(rowB)?.Group ?? ""),
            "留空＝不分组，同样作用于整批");

        // 收尾必须把草稿标成"已保存"：这一段真的在改文档，留着未保存改动会在关窗时弹模态框，
        // 而那是离屏窗体 —— 框会显示在**使用者的屏幕上**并把检查线程卡到看门狗超时。
        draft.AcceptSaved(draft.BaseRevision);
        CheckRule(violations, !draft.IsDirty, "分组检查收尾后不得留下未保存改动（否则关窗会弹确认框）");
    }

    /// <summary>
    /// 顶栏的全局「启用宏」开关（M3b）。
    ///
    /// 为什么值得单独钉：它**不属于配置**（只影响本次引擎会话、重启恢复启用），所以它既不能出现在
    /// 「未保存改动」的计数里，也不能跟着文档一起被存盘。这里只断言控件存在、默认勾上、文案对得上；
    /// "点它 → 真的改引擎状态"在 `harness ipc` 的 inproc 用例里验（那里有真引擎）。
    /// </summary>
    private static void CheckMacrosActiveToggle(MainForm form, List<string> violations)
    {
        if (GetPrivate(form, "_macrosActive") is not CheckBox toggle)
        {
            CheckRule(violations, false, "拿不到顶栏的「启用宏」勾选框（字段改名了？这条回归需要同步更新）");
            return;
        }

        CheckRule(violations, toggle.Text.Contains("启用宏", StringComparison.Ordinal),
            $"勾选框文案应当是「启用宏」（实际 \"{toggle.Text}\"）");
        CheckRule(violations, toggle.Checked,
            "默认必须是勾上的：引擎每次启动都是「启用」，界面不能一上来就显示成暂停");
        CheckRule(violations, toggle.Visible, "勾选框必须是可见的（顶栏里）");
    }

    private static object? GetPrivate(object target, string field) =>
        target.GetType().GetField(field, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?.GetValue(target);

    private static void InvokePrivate(object target, string method) =>
        target.GetType().GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?.Invoke(target, null);

    /// <summary>
    /// 「开机自启动」选项：复选框存在、状态与**注册表实际值**一致、命令拼装正确。
    ///
    /// 这里**只读**：注册表是使用者机器的状态，自测绝不写它（勾选/取消由使用者真机验证）。
    /// 顺带断言"检查前后注册表值没变"—— 免得以后有人在检查里顺手加了写入却没意识到后果。
    /// </summary>
    private static void CheckAutostartOption(MainForm form, List<string> violations)
    {
        if (GetPrivate(form, "_statusPane") is not StatusPane pane ||
            GetPrivate(pane, "_autostart") is not CheckBox box ||
            GetPrivate(pane, "_autostartHint") is not Label hint)
        {
            CheckRule(violations, false, "拿不到「开机自启动」复选框或其提示（字段改名了？）");
            return;
        }

        string name = AutostartEntry.NameFor(pane.Profile);
        string? before = AutostartEntry.Read(name);

        // 1) 复选框状态必须以注册表实际值为准（不缓存）
        pane.BindSettings();
        Application.DoEvents();

        CheckRule(violations, box.Checked == (before is not null),
            $"复选框状态应当等于注册表实际值（注册表={(before is null ? "无此条目" : "有条目")}，勾选={box.Checked}）");
        CheckRule(violations, hint.Text.Contains("将启动", StringComparison.Ordinal) ||
                              hint.Text.Contains("已启用", StringComparison.Ordinal),
            $"提示行应当写明「将启动 / 已启用」什么（实际 \"{hint.Text}\"）");

        // 2) 命令拼装：引号、参数顺序、`--config-dir` 的省略分支
        string withDir = AutostartEntry.BuildCommand(@"C:\a b\Kmt.Engine.exe", "default", @"D:\cfg dir");
        CheckRule(violations, withDir == "\"C:\\a b\\Kmt.Engine.exe\" --allow-swallow --profile default --config-dir \"D:\\cfg dir\"",
            $"带配置目录的命令行应当是引号包裹的形式（实际 {withDir}）");

        string withoutDir = AutostartEntry.BuildCommand(@"C:\a b\Kmt.Engine.exe", "soak", null);
        CheckRule(violations, withoutDir == "\"C:\\a b\\Kmt.Engine.exe\" --allow-swallow --profile soak",
            $"没有配置目录时不应当捏造一个（实际 {withoutDir}）");
        CheckRule(violations, withoutDir.Contains("--allow-swallow", StringComparison.Ordinal),
            "自启动命令必须带 --allow-swallow（不带的话改键与 leader 抢占会静默失效）");

        // 3) 条目名：默认实例用 KMT，其它实例用 KMT.<实例名>（多实例互不覆盖）
        CheckRule(violations, AutostartEntry.NameFor("default") == "KMT" &&
                              AutostartEntry.NameFor("soak") == "KMT.soak",
            "条目名规则：默认实例 KMT，其它实例 KMT.<实例名>");

        // 4) 只读纪律：检查前后注册表值必须一致
        CheckRule(violations, AutostartEntry.Read(name) == before,
            "自测不得改动注册表（检查前后应当完全一致）");

        // 5) 旧版本残留的分类（纯函数）：当前条目不碰，已知旧名/指向别的副本/幽灵记录都要认得出来
        const string currentName = "KMT";
        const string currentExe = @"D:\Tools\KeyboardMacroTool-0.1.2\Kmt.Engine.exe";

        CheckRule(violations, AutostartEntry.LegacyReason(currentName, $"\"{currentExe}\" --allow-swallow", currentName, currentExe) is null,
            "当前实例自己的条目绝不能被当成旧版本残留");
        CheckRule(violations, AutostartEntry.LegacyReason("KeyboardMacroTool", "\"C:\\old\\KeyboardMacroTool.exe\"", currentName, currentExe) is not null,
            "v1 的 KeyboardMacroTool 应当被判为旧版本残留");
        CheckRule(violations, AutostartEntry.LegacyReason("KmtEngineSoak", "\"x\"", currentName, currentExe) is not null,
            "挂机时代的 KmtEngineSoak 应当被判为旧版本残留");
        CheckRule(violations, AutostartEntry.LegacyReason("KMT.old",
                "\"D:\\Tools\\KeyboardMacroTool-0.1.0\\Kmt.Engine.exe\" --allow-swallow", currentName, currentExe) is not null,
            "指向别的引擎副本的条目应当被判为残留（那条会静默启动失败）");
        CheckRule(violations, AutostartEntry.LegacyReason("KMT.old", null, currentName, currentExe) is not null,
            "只有启用状态、没有命令的幽灵记录应当被判为残留");
        CheckRule(violations, AutostartEntry.LegacyReason(currentName, null, currentName, currentExe) is null,
            "与当前条目同名的记录属于当前实例，不在这项清理的范围里");
        CheckRule(violations, AutostartEntry.LegacyReason("SomeOtherApp", "\"C:\\app\\other.exe\" --foo", currentName, currentExe) is null,
            "与自己无关的自启动项绝不能碰");

        // 实测踩到过：StartupApproved 里躺着 15 条**别的软件**留下的启用状态（OneDrive / 微信 / QQ…）。
        // 它们没有命令可看、名字是唯一判据 —— 一条都不能碰（这正是"预览"救下来的那次）。
        CheckRule(violations, AutostartEntry.LegacyReason("OneDrive", null, currentName, currentExe) is null &&
                              AutostartEntry.LegacyReason("Weixin", null, currentName, currentExe) is null &&
                              AutostartEntry.LegacyReason("SomeApp", null, currentName, currentExe) is null,
            "别的软件留下的启用状态记录绝不能当成我们的残留（本机实测有 15 条）");
    }

    /// <summary>给界面灌一份夹具文档：控件只有在有数据时才会真正展开。</summary>
    private static void PopulateWithFixture(MainForm form)
    {
        var field = typeof(MainForm).GetField("_draft", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        if (field?.GetValue(form) is not { } draft)
        {
            Console.WriteLine("  [警告] 拿不到界面的 ConfigDraft：本次只检查了空界面（结论会偏弱）");
            return;
        }

        // 注意这里必须**包装**成 Bridge，而不是把 draft 当 Bridge 用：
        // 早先写成了 `is not ConfigDraftBridge` 于是每次直接 return —— 夹具根本没灌进去，
        // 检查在空界面上跑，一路"PASS"却什么都没验证到。
        new ConfigDraftBridge(draft).Load();
    }

    /// <summary>用反射拿到 ConfigDraft 并灌数据（Harness 只做检查，不因此改动界面的可见 API）。</summary>
    private sealed class ConfigDraftBridge
    {
        private readonly object _draft;
        private readonly System.Reflection.MethodInfo _load;
        private readonly System.Reflection.MethodInfo _selectMacro;
        private readonly System.Text.Json.JsonElement _document;

        public ConfigDraftBridge(object draft)
        {
            _draft = draft;
            _load = draft.GetType().GetMethod("Load")!;
            _selectMacro = draft.GetType().GetMethod("SelectMacro")!;
            _document = System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                version = 3,
                generator = "layout-check",
                presets = new object[]
                {
                    new
                    {
                        id = "preset-a",
                        name = "Preset A (daily)",
                        apps = new object[]
                        {
                            new
                            {
                                id = "appset-a-default", name = "Default", isDefault = true, match = Array.Empty<string>(),
                                macros = new object[]
                                {
                                    new
                                    {
                                        id = "m-a1", name = "A default macro", enabled = true, group = "typing",
                                        trigger = new { mode = "all", hotkey = "ctrl+alt+f11", partialMatch = true },
                                        action = new { id = "text", parameters = new { text = "hello from preset A" } },
                                    },
                                },
                            },
                            new
                            {
                                id = "appset-a-sw", name = "CAD", isDefault = false, match = new[] { "CADAPP" },
                                macros = new object[]
                                {
                                    new
                                    {
                                        id = "m-a2", name = "A CAD macro", enabled = false, group = "sw",
                                        trigger = new { mode = "sequence", hotkey = "ctrl+k+enter", partialMatch = false },
                                        action = new { id = "open_app", parameters = new { path = "C:\\Windows\\notepad.exe" } },
                                    },
                                },
                            },
                        },
                    },
                },
                settings = new { activePresetId = "preset-a", foregroundPollMs = 300 },
            });
        }

        public void Load()
        {
            _load.Invoke(_draft, new object[] { _document, 1L });

            // 选中一条宏：编辑区只有"选中状态"下才会展开动作参数区，
            // 不选中就检查不到"隐藏的行有没有塌陷"（而那正是滚动条空白那次的根因）。
            _selectMacro.Invoke(_draft, new object?[] { "m-a1" });
        }
    }

    /// <summary>
    /// 把每个 TableLayoutPanel 的行高与子控件位置打出来（KMT_DUMP_LAYOUT=1 时启用）。
    /// 排查"某一行前面多出一大段空白"这类问题时，肉眼看到的和实际的行高对应不上，必须看数字。
    /// </summary>
    private static void DumpLayout(Control root)
    {
        foreach (Control child in root.Controls)
        {
            if (child is TableLayoutPanel grid && grid.RowCount > 0)
            {
                int[] heights = grid.GetRowHeights();
                Console.WriteLine($"  [dump] {Describe(child)} 尺寸 {grid.Width}×{grid.Height}，" +
                                  $"行高 [{string.Join(", ", heights)}]");

                var styles = new List<string>();
                for (int i = 0; i < grid.RowStyles.Count; i++)
                {
                    styles.Add($"{i}:{grid.RowStyles[i].SizeType.ToString()[..3]}{(int)grid.RowStyles[i].Height}");
                }

                Console.WriteLine($"  [dump]   行样式 [{string.Join(", ", styles)}]");

                foreach (Control item in grid.Controls)
                {
                    Console.WriteLine($"         {Describe(item),-70} 行 {grid.GetRow(item),2} 列 {grid.GetColumn(item)} " +
                                      $"跨列 {grid.GetColumnSpan(item)} 可见 {(item.Visible ? "是" : "否")} 边界 {item.Bounds}");
                }
            }

            DumpLayout(child);
        }
    }

    /// <summary>
    /// 检查"新建/改名"用的输入框弹窗。用最长的文案构造，因为最容易出问题的就是长文案 + 窄窗体。
    /// </summary>
    private static void CheckDialog(List<string> violations)
    {
        using Form dialog = Prompt.Create("新建宏配置", "名称（例如：日常 / 游戏 / 直播）", "新建配置", out TextBox input);

        dialog.StartPosition = FormStartPosition.Manual;
        dialog.Location = new Point(-4000, -4000);
        dialog.Show();
        Application.DoEvents();

        Console.WriteLine($"  [信息] 输入框弹窗 {dialog.ClientSize.Width}×{dialog.ClientSize.Height}");
        Inspect(dialog, violations);

        if (!input.Focused && dialog.ActiveControl != input)
        {
            violations.Add("输入框弹窗的默认焦点不在文本框上（打开后应当能直接输入）");
        }

        dialog.Close();
    }

    /// <summary>
    /// 动作参数表单的布局与规则检查（M3a）：八种字段类型各渲染一遍，再渲染"动作不在目录里"的只读视图。
    ///
    /// 为什么单独做：这块界面**完全由插件描述驱动**（字段数量、类型、提示文字都不确定），
    /// 靠人肉点开每一种动作核对不现实；而布局一旦坏了（多行文本框压住提示、带按钮的行超宽），
    /// 用户看到的就是"这个动作没法编辑"。同一处顺便钉住三条规则：必填拦保存、
    /// 参数只读时原样保留、以及"目录为空只在连上引擎时提示一次"。
    /// </summary>
    private static void CheckActionForm(List<string> violations)
    {
        var catalog = new Kmt.Contracts.Actions.ActionCatalogSnapshot(
            Kmt.Contracts.Actions.ActionContract.Version,
            @"C:\app\plugins",
            new[]
            {
                new Kmt.Contracts.Actions.ActionDescriptor("layout.all", "八种字段",
                    "每种字段类型各一个，用来把渲染器整条路径走一遍", true, new[]
                    {
                        new Kmt.Contracts.Actions.ActionFieldDescriptor("text", "单行文本",
                            Kmt.Contracts.Actions.ActionFieldType.Text, Required: true, Group: "基本", Hint: "一行字"),
                        new Kmt.Contracts.Actions.ActionFieldDescriptor("multiline", "多行文本",
                            Kmt.Contracts.Actions.ActionFieldType.MultilineText,
                            Hint: "会换行的提示文字应当完整显示，不能被输入框压住"),
                        new Kmt.Contracts.Actions.ActionFieldDescriptor("number", "整数",
                            Kmt.Contracts.Actions.ActionFieldType.Integer, Min: 1, Max: 5000,
                            DefaultValue: Kmt.Contracts.Actions.ActionJson.Of(300)),
                        new Kmt.Contracts.Actions.ActionFieldDescriptor("flag", "布尔",
                            Kmt.Contracts.Actions.ActionFieldType.Boolean),
                        new Kmt.Contracts.Actions.ActionFieldDescriptor("choice", "枚举",
                            Kmt.Contracts.Actions.ActionFieldType.Enum, Choices: new[] { "screen", "window", "virtual" }),
                        new Kmt.Contracts.Actions.ActionFieldDescriptor("hotkey", "热键",
                            Kmt.Contracts.Actions.ActionFieldType.Hotkey, Required: true,
                            Hint: "点右边的按钮录制；录制走引擎的键盘钩子"),
                        new Kmt.Contracts.Actions.ActionFieldDescriptor("color", "颜色",
                            Kmt.Contracts.Actions.ActionFieldType.Color, Hint: "#00ff66"),
                        new Kmt.Contracts.Actions.ActionFieldDescriptor("file", "文件路径",
                            Kmt.Contracts.Actions.ActionFieldType.FilePath),
                    }),
            },
            new[]
            {
                new Kmt.Contracts.Actions.PluginDescriptor("layout", @"C:\app\plugins\layout.dll", "SHA256-LAYOUT",
                    Kmt.Contracts.Actions.ActionContract.Version, null, new[] { "layout.all" }),
            });

        var pane = new MacroEditorPane(new ConfigDraft(), new SilentRecordingHost())
        {
            Dock = DockStyle.Fill,
        };

        int notices = 0;
        pane.SetCatalog(catalog, connected: true, notify: _ => notices++);
        CheckRule(violations, notices == 0, "目录不为空时不该弹「未找到动作插件」");

        // 目录为空：连上引擎 → 提示一次；重复刷新 → 不再提示；没连引擎 → 一次都不提示。
        var emptyCatalog = new Kmt.Contracts.Actions.ActionCatalogSnapshot(
            Kmt.Contracts.Actions.ActionContract.Version, @"C:\app\plugins",
            Array.Empty<Kmt.Contracts.Actions.ActionDescriptor>(),
            Array.Empty<Kmt.Contracts.Actions.PluginDescriptor>());
        var emptyPane = new MacroEditorPane(new ConfigDraft(), new SilentRecordingHost())
        {
            Dock = DockStyle.Fill,
        };
        int emptyNotices = 0;
        emptyPane.SetCatalog(null, connected: false, notify: _ => emptyNotices++);
        emptyPane.SetCatalog(emptyCatalog, connected: true, notify: _ => emptyNotices++);
        emptyPane.SetCatalog(emptyCatalog, connected: true, notify: _ => emptyNotices++);
        CheckRule(violations, emptyNotices == 1,
            $"「未找到动作插件」应当只在连上引擎且目录确实为空时提示一次（实际 {emptyNotices} 次）");

        var parameters = new Kmt.Contracts.Actions.ActionParameters();
        parameters.Set("text", "hello");
        parameters.Set("multiline", "第一行\n第二行");
        parameters.Set("number", 300);
        parameters.Set("flag", true);
        parameters.Set("choice", "window");
        parameters.Set("hotkey", "ctrl+alt+f10");
        parameters.Set("color", "#00ff66");
        parameters.Set("file", @"C:\Windows\notepad.exe");

        using var form = new Form
        {
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-4000, -4000),
            ClientSize = new Size(1000, 1500),
            ShowInTaskbar = false,
        };

        form.Controls.Add(pane);
        form.Show();
        Application.DoEvents();

        pane.Bind(Macro("m-layout", "layout.all", parameters));
        Application.DoEvents();

        var local = new List<string>();
        Inspect(form, local);
        foreach (string violation in local) violations.Add("（动作参数表单）" + violation);

        // 缺必填项（热键为空）→ 必须拦住保存，并指出聚焦到哪个控件。
        var missing = new Kmt.Contracts.Actions.ActionParameters();
        missing.Set("text", "hello");
        pane.Bind(Macro("m-missing", "layout.all", missing));
        Application.DoEvents();
        bool accepted = pane.ValidateForSave(out string? fieldError, out Control? focus);
        CheckRule(violations, !accepted && fieldError is not null && focus is not null,
            $"缺必填项时必须拦住保存并聚焦该字段（实际 accepted={accepted}, error={fieldError ?? "(无)"}）");

        // 动作不在目录里 → 只读展示，且参数**原样保留**（保存时绝不清空用户数据）。
        var unknown = new Kmt.Contracts.Actions.ActionParameters();
        unknown.Set("legacyKey", "legacy-value");
        unknown.Set("launches", "[{\"Path\":\"C:\\\\old.exe\",\"Args\":\"\"}]");
        Kmt.Core.Config.MacroEntry unknownMacro = Macro("m-unknown", "not.in.catalog", unknown);
        pane.Bind(unknownMacro);
        pane.ValidateForSave(out _, out _);
        Application.DoEvents();

        bool preserved = unknownMacro.Action!.Parameters.GetString("legacyKey") == "legacy-value" &&
                         unknownMacro.Action.Parameters.GetString("launches").Contains("old.exe", StringComparison.Ordinal);
        CheckRule(violations, preserved, "动作不在目录里时，参数必须只读展示并原样保留（不得被清空）");

        // "只读展示"要看得见：参数值必须真的出现在界面上（否则用户无从核对到底保留了什么）。
        CheckRule(violations, HasVisibleText(pane, "legacy-value"),
            "动作不在目录里时，界面必须把参数值显示出来（只写一句「信息不可用」不算只读展示）");
        CheckRule(violations, HasVisibleText(pane, "old.exe"),
            "动作不在目录里时，转义 JSON 形态的参数也要显示出来");

        var unknownLayout = new List<string>();
        Inspect(form, unknownLayout);
        CheckRule(violations, unknownLayout.Count == 0,
            $"未知动作的只读视图也有布局问题：{string.Join("；", unknownLayout.Take(3))}");

        form.Close();
    }

    private static Kmt.Core.Config.MacroEntry Macro(string id, string actionId, Kmt.Contracts.Actions.ActionParameters parameters) =>
        new()
        {
            Id = id,
            Name = id,
            Enabled = true,
            Trigger = new Kmt.Core.Config.TriggerEntry { Mode = "all", Hotkey = "ctrl+alt+f10", PartialMatch = true },
            Action = new Kmt.Core.Config.ActionEntry { Id = actionId, Parameters = parameters },
        };

    /// <summary>控件树里有没有某个可见控件显示了这段文字（"只读展示"是不是真的展示出来了）。</summary>
    private static bool HasVisibleText(Control root, string needle)
    {
        foreach (Control child in root.Controls)
        {
            if (child.Visible && child.Text.Contains(needle, StringComparison.Ordinal)) return true;
            if (HasVisibleText(child, needle)) return true;
        }

        return false;
    }

    /// <summary>布局检查里不接引擎的录制宿主：录制按钮会被点，但检查里只构造不点击。</summary>
    private sealed class SilentRecordingHost : IHotkeyRecordingHost
    {
        public bool CanRecord(out string? reason)
        {
            reason = "布局检查不接引擎";
            return false;
        }

        public void BeginRecording(Action<Kmt.Contracts.HotkeyRecordingMessage?> completed) => completed(null);

        public void CancelRecording()
        {
        }

        public void ShowRecordingHint(string message)
        {
        }
    }

    private static void CheckRule(List<string> violations, bool condition, string what)    {
        if (!condition) violations.Add("规则不成立：" + what);
    }

    private static void Inspect(Control root, List<string> violations)
    {
        foreach (Control child in root.Controls)
        {
            if (!child.Visible) continue;

            string path = Describe(child);

            if (child.Width <= 0 || child.Height <= 0)
            {
                // 空的 AutoSize 标签宽度就是 0（状态栏在没数据前就是这样），那不是缺陷。
                bool emptyPlaceholder = child is Label { AutoSize: true } label && label.Text.Length == 0;

                if (!emptyPlaceholder)
                {
                    violations.Add($"{path} 尺寸为 0（{child.Width}×{child.Height}）—— 控件没被摆出来");
                }
            }

            // 诊断（只打印、不算违规）：任何一个 AutoScroll 容器的"内容高度 vs 可视高度 + 滚动条"。
            // 专门用来暴露"内容比可视区高、却因为行高被算少而连滚动条都没出现"的那一类 ——
            // 实测症状是最后一行被挤掉一半且滚不上来（那一行文字换行成了三行，行高却按单行报）。
            if (child is ScrollableControl { AutoScroll: true } scroller && scroller.Controls.Count > 0)
            {
                int contentHeight = scroller.DisplayRectangle.Height;
                bool reachable = contentHeight <= scroller.ClientSize.Height + 2 || scroller.VerticalScroll.Visible;

                Console.WriteLine($"  [INFO] {path} 内容 {contentHeight}px / 可视 {scroller.ClientSize.Height}px，" +
                                  $"纵向滚动条：{(scroller.VerticalScroll.Visible ? "有" : "无")}" +
                                  (reachable ? "" : "  ← 内容超出且无滚动条，最后几行滚不到！"));
            }

            // 网格里"某一行高得离谱"：AutoSize 行的高度本该由内容决定，
            // 若它比该行最高的控件还高出好几倍，说明测量时列宽/内容还没确定好 —— 实测见过一行 738px
            // 而实际内容只要 42px（症状就是"最后一项前面多了一大段空白"）。
            if (child is TableLayoutPanel grid && grid.RowCount > 0)
            {
                int[] heights = grid.GetRowHeights();

                for (int row = 0; row < grid.RowCount && row < heights.Length; row++)
                {
                    if (row < grid.RowStyles.Count && grid.RowStyles[row].SizeType != SizeType.AutoSize) continue;

                    int tallest = 0;
                    bool hasVisibleChild = false;

                    foreach (Control item in grid.Controls)
                    {
                        if (grid.GetRow(item) != row || !item.Visible) continue;

                        hasVisibleChild = true;
                        tallest = Math.Max(tallest, item.GetPreferredSize(new Size(Math.Max(item.Width, 1), 0)).Height);
                    }

                    // 不变量：**没有可见子控件的行必须是 0 高**。
                    // 违反它的典型症状是"某项被隐藏了，滚动条却没缩短、下面留一大片空白"
                    // （AutoScroll 的滚动范围按行高算，空行也照样计入）。
                    if (!hasVisibleChild && heights[row] > 2)
                    {
                        violations.Add($"{Describe(grid)} 第 {row} 行没有可见控件，却仍占 {heights[row]}px " +
                                       "—— 空行会把滚动范围撑长（表现为下方大片空白）");
                    }

                    // 绝对行的高度必须就是设定的高度：被拉伸说明"多余空间被塞进了这一行"，
                    // 而那正是"某个区域下面一大片空白"的另一种成因（实测最后一行 96px 被拉到 2300px）。
                    if (hasVisibleChild && row < grid.RowStyles.Count &&
                        grid.RowStyles[row].SizeType == SizeType.Absolute)
                    {
                        int declared = (int)grid.RowStyles[row].Height;
                        if (heights[row] > declared + 4)
                        {
                            violations.Add($"{Describe(grid)} 第 {row} 行设定 {declared}px，实际却被撑到 " +
                                           $"{heights[row]}px —— 多出来的空间就是看到的那片空白");
                        }
                    }

                    if (hasVisibleChild && tallest > 0 && heights[row] > tallest * 3 + 20)
                    {
                        violations.Add($"{Describe(grid)} 第 {row} 行高 {heights[row]}px，" +
                                       $"而该行最高的控件只需要 {tallest}px —— 这一行会留出大片空白");
                    }
                }

                // 诊断（只打印、不算违规）：AutoScroll 网格的"内容高度 vs 可视高度 + 滚动条"。
                // 专门用来暴露"内容比可视区高、却因为行高被算少而连滚动条都没出现"的那一类 ——
                // 实测症状是最后一行被挤掉一半且滚不上来（那一行文字换行成了三行，行高却按单行报）。
                if (grid is ScrollableControl { AutoScroll: true })
                {
                    int contentHeight = grid.Padding.Vertical;
                    foreach (int height in heights) contentHeight += height;

                    bool reachable = contentHeight <= grid.ClientSize.Height || grid.VerticalScroll.Visible;

                    Console.WriteLine($"  [INFO] {Describe(grid)} 内容 {contentHeight}px / 可视 {grid.ClientSize.Height}px，" +
                                      $"纵向滚动条：{(grid.VerticalScroll.Visible ? "有" : "无")}" +
                                      (reachable ? "" : "  ← 内容超出且无滚动条，最后几行滚不到！"));
                }

                // 诊断：逐行打印高度与控件（"某几行为什么把面板撑高"只看总数是查不出来的）。
                if (Environment.GetEnvironmentVariable("KMT_LAYOUT_ROWS") == "1")
                {
                    for (int row = 0; row < grid.RowCount && row < heights.Length; row++)
                    {
                        string what = string.Join(" | ", grid.Controls.Cast<Control>()
                            .Where(control => grid.GetRow(control) == row)
                            .Select(control => control switch
                            {
                                Label label => $"Label(\"{Trim(label.Text, 20)}\") {label.Width}×{label.Height}",
                                Button button => $"Button(\"{Trim(button.Text, 12)}\") {button.Width}×{button.Height}",
                                NumericUpDown spin => $"Spin {spin.Width}×{spin.Height}",
                                CheckBox check => $"Check(\"{Trim(check.Text, 14)}\") {check.Width}×{check.Height}",
                                _ => $"{control.GetType().Name} {control.Width}×{control.Height}",
                            }));

                        Console.WriteLine($"  [ROW ] {Describe(grid)} 第 {row} 行 = {heights[row]}px ：{what}");
                    }
                }
            }

            // 控件自己的高度装不下它的文字 —— 这正是"有一行字没有修正过来"那次漏掉的一类：
            // 标签的 Bounds 完全正常（在父容器里、也不与谁重叠），只是文字被切掉了半截。
            if (!child.AutoSize && child is Label or Button or CheckBox or RadioButton && child.Text.Length > 0)
            {
                Size preferred = child.GetPreferredSize(new Size(child.Width, 0));
                if (preferred.Height > child.Height + 2)
                {
                    violations.Add($"{path} 高度不够：文字需要 {preferred.Height}px，控件只有 {child.Height}px" +
                                   $"（DPI 缩放后写死的高度会切掉文字）");
                }
            }

            // 超出父容器可视区域（容差 2 像素：边框/描边会差一两个像素；SplitterPanel 由 WinForms 自己管，
            // 它的边界本来就会伸到分隔条下面，不该算问题）
            if (child is not SplitterPanel)
            {
                const int tolerance = 2;
                int parentWidth = root.ClientSize.Width;
                int parentHeight = root.ClientSize.Height;

                bool outside = child.Left < -tolerance || child.Top < -tolerance ||
                               child.Right > parentWidth + tolerance || child.Bottom > parentHeight + tolerance;

                if (outside && root is not ScrollableControl { AutoScroll: true })
                {
                    violations.Add($"{path} 超出父容器（控件 {child.Bounds}，父容器 {parentWidth}×{parentHeight}）");
                }
            }

            // 同一容器内的可见兄弟控件重叠
            foreach (Control other in root.Controls)
            {
                if (ReferenceEquals(child, other) || !other.Visible) continue;
                if (string.CompareOrdinal(child.Name, other.Name) >= 0) continue;   // 每对只报一次

                Rectangle a = child.Bounds;
                Rectangle b = other.Bounds;
                Rectangle overlap = Rectangle.Intersect(a, b);

                if (overlap.Width > 4 && overlap.Height > 4)
                {
                    violations.Add($"{Describe(other)} 与 {path} 重叠（交集 {overlap.Width}×{overlap.Height}）");
                }
            }

            Inspect(child, violations);
        }
    }

    private static string Describe(Control control)
    {
        var stack = new Stack<string>();
        Control? current = control;

        while (current is not null && current.Parent is not null)
        {
            stack.Push($"{current.GetType().Name}{(string.IsNullOrEmpty(current.Name) ? "" : $"#{current.Name}")}" +
                       (string.IsNullOrEmpty(current.Text) ? "" : $"(\"{Trim(current.Text)}\")"));
            current = current.Parent;
        }

        return string.Join(" / ", stack);
    }

    private static string Trim(string text)
    {
        string flat = text.Replace("\r", " ").Replace("\n", " ");
        return flat.Length <= 20 ? flat : flat[..20] + "…";
    }

    private static string Trim(string text, int max)
    {
        string flat = text.Replace("\r", " ").Replace("\n", " ");
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}
