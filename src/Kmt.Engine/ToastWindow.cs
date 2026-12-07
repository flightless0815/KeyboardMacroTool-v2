using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Kmt.Engine;

/// <summary>
/// 右下角提示小窗（M3b）：全局宏开关被切换时给一眼反馈 —— 「宏已暂停」/「宏已启用」。
///
/// 三条硬要求（都来自边界）：
///  1. **绝不抢焦点**：`ShowWithoutActivation` + `WS_EX_NOACTIVATE` + `WS_EX_TRANSPARENT` + `WS_EX_TOOLWINDOW`
///     （不出现在 Alt+Tab 里），并且显示时不用任何会激活窗口的 API；
///  2. **出现在光标所在屏的右下角**：用 `Screen.FromPoint(Cursor.Position)`，多屏与 DPI 由它算；
///  3. **不能拖累引擎**：跑在**自己的 STA 线程**上（`--no-tray` 时引擎没有 UI 线程，这里必须有独立的），
///     线程起不来或窗口建不出来就静默失败 —— 调用方已经写了日志与状态字段，提示只是锦上添花。
///
/// 一个线程 + 一个常驻隐藏窗体：反复提示只改文字与位置，不反复建窗（那是每次按键都在建窗口）。
/// </summary>
internal sealed class ToastHost : IDisposable
{
    private const int ToastWidth = 260;
    private const int ToastHeight = 64;
    private const int VisibleMs = 1800;
    private const int FadeStepMs = 40;

    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private Thread? _thread;
    private ToastForm? _form;
    private bool _disposed;

    public ToastHost(Action<string>? log = null) => _log = log;

    /// <summary>弹一条提示（任何线程可调）。失败只记一行日志，绝不抛。</summary>
    public void Show(string title, string detail)
    {
        if (_disposed) return;

        try
        {
            ToastForm? form = EnsureForm();
            form?.ShowToast(title, detail);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"右下角提示窗未能显示（不影响宏）：{ex.Message}");
        }
    }

    private ToastForm? EnsureForm()
    {
        if (_form is { IsHandleCreated: true }) return _form;

        lock (_gate)
        {
            if (_disposed) return null;
            if (_form is { IsHandleCreated: true }) return _form;

            using var ready = new ManualResetEventSlim(false);

            _thread = new Thread(() =>
            {
                try
                {
                    Application.EnableVisualStyles();
                    _form = new ToastForm();
                    _ = _form.Handle;              // 先把句柄建出来，别的线程才能 BeginInvoke
                    ready.Set();
                    Application.Run(_form);
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"提示窗线程启动失败（不影响宏）：{ex.Message}");
                    ready.Set();
                }
            })
            {
                IsBackground = true,
                Name = "kmt-toast",
            };

            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();

            ready.Wait(TimeSpan.FromSeconds(2));
            return _form;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;

            ToastForm? form = _form;
            _form = null;

            try
            {
                if (form is { IsHandleCreated: true }) form.BeginInvoke(new Action(() => Application.ExitThread()));
            }
            catch
            {
                // 线程已经没了：什么都不用做。
            }
        }
    }

    /// <summary>常驻的隐藏小窗：`ShowToast` 只改文字与位置，然后计时隐藏。</summary>
    private sealed class ToastForm : Form
    {
        private readonly Label _title = new();
        private readonly Label _detail = new();
        private readonly System.Windows.Forms.Timer _hide = new();
        private readonly System.Windows.Forms.Timer _fade = new();

        public ToastForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.FromArgb(32, 32, 32);
            Size = new Size(ToastWidth, ToastHeight);
            Opacity = 0.94;

            _title.AutoSize = false;
            _title.Dock = DockStyle.Top;
            _title.Height = 30;
            _title.ForeColor = Color.White;
            _title.Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
            _title.TextAlign = ContentAlignment.MiddleLeft;
            _title.Padding = new Padding(12, 6, 12, 0);

            _detail.AutoSize = false;
            _detail.Dock = DockStyle.Fill;
            _detail.ForeColor = Color.FromArgb(210, 210, 210);
            _detail.Font = new Font("Microsoft YaHei UI", 8.5f);
            _detail.TextAlign = ContentAlignment.TopLeft;
            _detail.Padding = new Padding(12, 0, 12, 6);

            Controls.Add(_detail);
            Controls.Add(_title);

            _hide.Interval = VisibleMs;
            _hide.Tick += (_, _) =>
            {
                _hide.Stop();
                _fade.Start();
            };

            _fade.Interval = FadeStepMs;
            _fade.Tick += (_, _) =>
            {
                Opacity -= 0.08;
                if (Opacity > 0.05) return;

                _fade.Stop();
                Opacity = 0.94;
                Hide();
            };
        }

        /// <summary>不激活即可显示（WinForms 会据此用 SW_SHOWNOACTIVATE）。</summary>
        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= NativeToast.NOACTIVATE | NativeToast.TRANSPARENT | NativeToast.TOOLWINDOW;
                return parameters;
            }
        }

        public void ShowToast(string title, string detail)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => ShowToast(title, detail)));
                return;
            }

            _title.Text = title;
            _detail.Text = detail;

            Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(area.Right - ToastWidth - 16, area.Bottom - ToastHeight - 16);

            _fade.Stop();
            _hide.Stop();
            Opacity = 0.94;

            if (!Visible) Show();
            _hide.Start();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hide.Dispose();
                _fade.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>提示窗需要的两个扩展样式（只用来"不抢焦点、不进 Alt+Tab"）。</summary>
    private static class NativeToast
    {
        public const int NOACTIVATE = 0x08000000;
        public const int TRANSPARENT = 0x00000020;
        public const int TOOLWINDOW = 0x00000080;
    }
}
