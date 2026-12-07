using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Kmt.Contracts;
using Kmt.Core.Config;
using Kmt.Infrastructure.Diagnostics;

namespace Kmt.Engine;

/// <summary>
/// 托盘交互：引擎没有主窗口，托盘就是用户确认"程序还活着"的唯一入口。
/// 除了显示存活状态与计数，它还把"钩子曾被系统摘除并已自动恢复"这件事变成可见提示 ——
/// 否则这类故障是静默的，用户只会感觉"热键偶尔失灵"。
///
/// M2b 起它还承担**切换顶层宏配置**：这是"不开界面也能换一套宏"的入口，
/// 与界面下拉框走的是同一条引擎写入路径（<c>SelectPreset</c>），所以不会出现"托盘换了、界面没换"。
/// </summary>
internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly EngineHost _host;
    private readonly NotifyIcon _icon;
    private readonly System.Windows.Forms.Timer? _autoExitTimer;

    /// <summary>顶层宏配置子菜单（每次展开时按当前文档重建）。</summary>
    private readonly ToolStripMenuItem _presetMenu = new("宏配置");

    /// <summary>全局「启用宏」开关（M3b）：勾选态跟着引擎状态走，点它＝切一次开关。</summary>
    private readonly ToolStripMenuItem _macrosActiveItem = new("启用宏（只在本会话内有效）")
    {
        CheckOnClick = false,
    };

    /// <summary>仅用于把线程池线程上的回调切回 UI 线程（关机事件）。</summary>
    private readonly Control _marshaler = new();
    private StatusSnapshot? _lastStatus;
    private bool _disposed;

    /// <summary>退出原因，写进累计挂机记录（正常退出 / 系统关机 / 达到时长）。</summary>
    public string ExitReason { get; private set; } = "托盘退出";

    /// <summary>上一次弹"钩子被摘除"气泡的时刻与被抑制的次数（见 OnHookReinstalled 的限流说明）。</summary>
    private DateTime _lastReinstallNoticeUtc = DateTime.MinValue;
    private int _suppressedReinstallNotices;

    public TrayApplicationContext(EngineHost host, int runSeconds)
    {
        _host = host;

        _presetMenu.DropDownOpening += (_, _) => BuildPresetMenu();

        // 勾选态在展开时按引擎状态对齐（三条入口——热键/界面/托盘——永远显示同一个事实）。
        _macrosActiveItem.DropDownOpening += (_, _) => _macrosActiveItem.Checked = _host.MacrosActive;
        _macrosActiveItem.Click += (_, _) => _host.ToggleMacrosActive("托盘菜单");

        var menu = new ContextMenuStrip();
        menu.Items.Add("状态摘要", null, (_, _) => ShowSummary());
        menu.Items.Add("打开宏配置界面", null, (_, _) => OpenUserInterface());
        menu.Items.Add(_presetMenu);
        menu.Items.Add(_macrosActiveItem);
        menu.Items.Add("打开日志目录", null, (_, _) => OpenLogDirectory());
        menu.Items.Add("重新加载配置", null, (_, _) => ReloadConfig());
        menu.Items.Add("重启", null, (_, _) => Restart());
        menu.Items.Add("以管理员身份重启（会弹 UAC）", null, (_, _) => RestartElevated());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出引擎", null, (_, _) => ExitEngine());

        _icon = new NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "KMT 引擎启动中…",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.DoubleClick += (_, _) => ShowSummary();

        host.StatusWritten += OnStatusWritten;
        host.HookReinstalled += OnHookReinstalled;

        // 系统关机/注销时在 UI 线程上优雅退出：否则每次重启都会留下一场"未正常结束"的会话。
        // 事件在线程池线程上触发，所以用一个隐藏 Control 做线程切换。
        _ = _marshaler.Handle;
        host.SystemShutdownRequested += shutdownReason =>
        {
            try
            {
                ExitReason = shutdownReason;
                _marshaler.BeginInvoke(new Action(ExitEngine));
            }
            catch
            {
                // 关机过程中来不及处理也不影响系统关机
            }
        };

        // 不再单独定时写状态文件：引擎自身的状态定时器已经在写，重复写只会让两个线程无谓地争同一个文件。
        // 托盘文本由 StatusWritten 事件驱动刷新。

        // IPC 的 Shutdown：落账已经由引擎在请求线程上做完，这里只负责让消息循环退出（托盘消失）。
        host.StopRequested += stopReason =>
        {
            try
            {
                ExitReason = stopReason;
                _marshaler.BeginInvoke(new Action(ExitEngine));
            }
            catch
            {
                // 引擎已经停了，界面退不退都不影响宏的收尾
            }
        };

        if (runSeconds > 0)
        {
            _autoExitTimer = new System.Windows.Forms.Timer { Interval = runSeconds * 1000 };
            _autoExitTimer.Tick += (_, _) =>
            {
                _autoExitTimer!.Stop();
                ExitReason = "达到指定运行时长";
                ExitEngine();
            };
            _autoExitTimer.Start();
        }

        _host.WriteStatusFile();
    }

    private void OnStatusWritten(StatusSnapshot snapshot)
    {
        _lastStatus = snapshot;
        UpdateTooltip(snapshot);
    }

    private void UpdateTooltip(StatusSnapshot status)
    {
        if (_disposed) return;

        string uptime = TimeSpan.FromSeconds(status.UptimeSeconds) is var t
            ? $"{(t.TotalHours >= 1 ? $"{(int)t.TotalHours}h{t.Minutes:D2}m" : $"{t.Minutes}m{t.Seconds:D2}s")}"
            : "";

        // NotifyIcon.Text 有长度上限（63 字符），保持简短。
        string text = $"KMT 引擎 · 运行 {uptime} · 触发 {status.TriggersFired} · 重装 {status.HookReinstalls}";
        if (!status.ConfigHealthy) text = "KMT 引擎 · 配置异常，只读模式";
        else if (!status.HookInstalled) text = "KMT 引擎 · 钩子未安装";

        _icon.Text = text.Length > 63 ? text[..63] : text;
    }

    /// <summary>
    /// 钩子被摘除并自愈时的气泡提示。
    ///
    /// 限流：自愈本身要立即执行（那是功能），但**提示**不能每次弹 —— 实测出现过十几秒一次的连续重装，
    /// 气泡会把屏幕刷爆、反而掩盖了"到底发生了什么"。所以 60 秒内只弹一次，并把这段时间里被抑制的
    /// 次数写进提示文本；计数与日志不受影响，判读仍以日志和状态文件为准。
    /// </summary>
    private void OnHookReinstalled(string reason)
    {
        try
        {
            var now = DateTime.UtcNow;
            _suppressedReinstallNotices++;

            if (now - _lastReinstallNoticeUtc < TimeSpan.FromSeconds(60)) return;

            int suppressed = _suppressedReinstallNotices - 1;
            _lastReinstallNoticeUtc = now;
            _suppressedReinstallNotices = 0;

            _icon.BalloonTipTitle = "热键钩子已被系统摘除，现已自动恢复";
            _icon.BalloonTipText = reason +
                (suppressed > 0 ? $"（最近 60 秒内另有 {suppressed} 次未再提示）" : "") +
                "。若频繁出现，请查看日志中的 HOOK_REINSTALLED 行。";
            _icon.BalloonTipIcon = ToolTipIcon.Warning;
            _icon.ShowBalloonTip(8000);
        }
        catch
        {
            // 气泡提示失败不影响引擎
        }
    }

    private void ShowSummary()
    {
        string text = _host.BuildReport();
        MessageBox.Show(text, "KMT 引擎状态", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>
    /// 每次展开菜单时按**当前**文档重建顶层列表。
    ///
    /// 为什么不在启动时建一次：配置可能被界面保存、被别的客户端写入、被手工编辑后重载；
    /// 一次性菜单最后一定会变成"点了一个已经不存在的配置"。重建的成本只是几项 ToolStripItem。
    /// </summary>
    private void BuildPresetMenu()
    {
        _presetMenu.DropDownItems.Clear();

        PresetDocument? document = _host.Document;
        if (document is null || document.Presets.Count == 0)
        {
            _presetMenu.DropDownItems.Add(new ToolStripMenuItem("（配置不可用）") { Enabled = false });
            return;
        }

        string? activeId = _host.ActivePreset?.Id;

        _presetMenu.DropDownItems.Add(new ToolStripMenuItem(
            $"当前：{_host.ActivePreset?.Name ?? "(无)"} / {_host.ActiveAppSetName}" +
            (_host.LockedAppSetId is null ? "（自动）" : "（手动锁定）"))
        {
            Enabled = false,
        });
        _presetMenu.DropDownItems.Add(new ToolStripSeparator());

        foreach (PresetEntry preset in document.Presets)
        {
            var item = new ToolStripMenuItem(preset.Name)
            {
                Checked = string.Equals(preset.Id, activeId, StringComparison.OrdinalIgnoreCase),
                CheckOnClick = false,
            };

            string id = preset.Id;
            string name = preset.Name;
            item.Click += (_, _) => SwitchPreset(id, name);
            _presetMenu.DropDownItems.Add(item);
        }

        _presetMenu.DropDownItems.Add(new ToolStripSeparator());

        var automatic = new ToolStripMenuItem("恢复自动切换应用套")
        {
            Enabled = _host.LockedAppSetId is not null,
        };
        automatic.Click += (_, _) => SelectAppSet(null, "已恢复自动切换应用套");
        _presetMenu.DropDownItems.Add(automatic);

        PresetEntry? active = _host.ActivePreset;
        if (active is not null)
        {
            foreach (AppSetEntry app in active.Apps)
            {
                string id = app.Id;
                string name = app.Name;
                var item = new ToolStripMenuItem($"应用套：{name}")
                {
                    Checked = string.Equals(id, _host.LockedAppSetId, StringComparison.OrdinalIgnoreCase),
                    CheckOnClick = false,
                };
                item.Click += (_, _) => SelectAppSet(id, $"应用套已锁定为「{name}」");
                _presetMenu.DropDownItems.Add(item);
            }
        }
    }

    private void SwitchPreset(string presetId, string presetName)
    {
        try
        {
            if (_host.SelectPreset(new SelectPresetMessage(presetId)) is SwitchResultMessage { Applied: false } failure)
            {
                MessageBox.Show("切换宏配置失败：" + (failure.Error ?? "未知原因"), "KMT 引擎",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            Notify($"已切换到「{presetName}」", $"当前应用套：{_host.ActiveAppSetName}", ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            MessageBox.Show("切换宏配置失败：" + ex.Message, "KMT 引擎", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void SelectAppSet(string? appSetId, string successText)
    {
        try
        {
            if (_host.SelectAppSet(new SelectAppSetMessage(appSetId)) is SwitchResultMessage { Applied: false } failure)
            {
                MessageBox.Show("切换应用套失败：" + (failure.Error ?? "未知原因"), "KMT 引擎",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            Notify(successText, $"当前应用套：{_host.ActiveAppSetName}", ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            MessageBox.Show("切换应用套失败：" + ex.Message, "KMT 引擎", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>
    /// 打开宏配置界面（M2b 的 Kmt.App）。
    ///
    /// 约定：界面与引擎放在同一个目录（`dist\` 或 `src\Kmt.Engine\bin\...`），所以按引擎自身路径找；
    /// 找不到就明说"还没装"，而不是静默失败 —— 用户会以为是程序坏了。
    /// </summary>
    private void OpenUserInterface()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Kmt.App.exe");

        if (!File.Exists(path))
        {
            MessageBox.Show(
                "找不到宏配置界面（Kmt.App.exe）。\n\n" +
                "它应当和 Kmt.Engine.exe 在同一个目录里：\n" + AppContext.BaseDirectory,
                "KMT 引擎", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("启动宏配置界面失败：" + ex.Message, "KMT 引擎", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void Notify(string title, string text, ToolTipIcon icon)
    {
        try
        {
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = text;
            _icon.BalloonTipIcon = icon;
            _icon.ShowBalloonTip(4000);
        }
        catch
        {
            // 气泡失败不影响功能
        }
    }

    private void OpenLogDirectory()
    {
        try
        {
            Directory.CreateDirectory(_host.LogDirectory);
            Process.Start(new ProcessStartInfo { FileName = _host.LogDirectory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打开日志目录失败：" + ex.Message, "KMT 引擎", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ReloadConfig()
    {
        try
        {
            _host.ReloadConfig();
            MessageBox.Show("配置已重新加载。", "KMT 引擎", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("重新加载配置失败：" + ex.Message, "KMT 引擎", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>
    /// 「重启」（0.1.5.2）：给"吞键偶尔失效、重新装载才好"这类极偶发情况准备的备用开关。
    ///
    /// 不弹确认框、不弹 UAC —— 它就是在"宏忽然不吞键了"的时候点一下的东西，
    /// 让使用者先走一道确认对话框等于把这个开关变成负担。
    /// 重启后仍是**当前权限**、原参数（profile / config-dir / allow-swallow 都不会丢）。
    /// </summary>
    private void Restart()
    {
        if (!TryCollectRestartTarget(out string exe, out string[] arguments)) return;

        if (!ElevatedRestart.TryRestart(exe, arguments, Environment.ProcessId, elevated: false, out string error))
        {
            Notify("无法重启", error, ToolTipIcon.Error);
            return;
        }

        ExitEngine();
    }

    /// <summary>
    /// 拿"重启要用的 exe 与参数"：两条重启入口共用（少一处就可能有一处忘了带参数）。
    /// </summary>
    private bool TryCollectRestartTarget(out string exe, out string[] arguments)
    {
        exe = Environment.ProcessPath ?? "";
        arguments = Array.Empty<string>();

        if (exe.Length == 0)
        {
            Notify("无法重启", "拿不到引擎可执行文件路径", ToolTipIcon.Error);
            return false;
        }

        string[] current = Environment.GetCommandLineArgs();
        arguments = current.Length > 1 ? current[1..] : Array.Empty<string>();
        return true;
    }

    /// <summary>
    /// 「以管理员身份重启」（0.1.5.1）：先确认 —— 取消 UAC 的结果是"没有引擎在跑"；
    /// 确认后由 helper 等本进程退出，再以管理员身份启动同一个 exe（原参数原样带过去）。
    /// 提权能解决"启动需提权的程序"与"对提权窗口注入/吞键"，但**解决不了 UAC 安全桌面期间的输入**。
    /// </summary>
    private void RestartElevated()
    {
        if (!TryCollectRestartTarget(out string exe, out string[] arguments)) return;

        DialogResult answer = MessageBox.Show(
            "将以管理员身份重启引擎（会弹一次 UAC）。\n\n" +
            "· 提权后 plugins\\ 里的插件也以管理员身份运行（见 docs\\ELEVATED-MODE.md）\n" +
            "· 从 0.1.5.2 起，提权引擎启动的程序默认仍降回普通权限（要管理员在动作里勾选）\n" +
            "· UAC 安全桌面（凭据提示）期间的按键仍然看不到 —— 提权也解决不了这一条\n" +
            "· 如果取消 UAC，引擎会保持已退出状态（需要手动再启动一次）\n\n" +
            "继续吗？",
            "KMT 引擎", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);

        if (answer != DialogResult.OK) return;

        if (!ElevatedRestart.TryRestartElevated(exe, arguments, Environment.ProcessId, out string error))
        {
            Notify("无法以管理员身份重启", error, ToolTipIcon.Error);
            return;
        }

        ExitEngine();
    }

    private void ExitEngine()
    {
        _autoExitTimer?.Stop();
        _icon.Visible = false;

        _host.Stop(ExitReason);

        _icon.Dispose();
        ExitThread();
    }

    private static Icon LoadIcon()
    {
        try
        {
            return Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        }
        catch
        {
            return SystemIcons.Application;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            _autoExitTimer?.Dispose();
            _icon.Dispose();
            _marshaler.Dispose();
        }

        base.Dispose(disposing);
    }
}
