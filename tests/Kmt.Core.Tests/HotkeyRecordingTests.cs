using Kmt.Core.Input;
using Kmt.Core.Keys;

namespace Kmt.Core.Tests;

/// <summary>
/// 录制热键的状态机。规则由使用者定义：
/// **按下修饰键开始录 → 按按下顺序记下所有键 → 全部松开才结束**。
/// 原来的界面录制（WinForms KeyDown）第一个普通键就结束，所以多键序列永远录不出来。
/// </summary>
internal static class HotkeyRecordingTests
{
    private const int KeyM = 0x4D;
    private const int KeyC = 0x43;
    private const int KeyT = 0x54;
    private const int KeyP = 0x50;
    private const int KeyN = 0x4E;

    private static HotkeyRecordingSession Started(long nowMs = 0)
    {
        var session = new HotkeyRecordingSession();
        session.Start(nowMs);
        return session;
    }

    /// <summary>按下一个键，返回是否被吞。</summary>
    private static bool Down(HotkeyRecordingSession session, int vk, long nowMs) =>
        session.OnKey(vk, isDown: true, nowMs, out _, out _);

    private static bool Up(HotkeyRecordingSession session, int vk, long nowMs) =>
        session.OnKey(vk, isDown: false, nowMs, out _, out _);

    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("录制：真实配置的 leader 序列 —— 按住 win+Lshift+copilot，依次敲 m、c，全部松开才结束", () =>
        {
            var session = Started();

            Assert.True(Down(session, KeyCatalog.VkLWin, 10), "录制期间按键一律吞掉（否则会弹出开始菜单）");
            Assert.True(Down(session, KeyCatalog.VkLShift, 20), "普通修饰键在录制期间同样被吞");
            Assert.True(Down(session, KeyCatalog.VkF23, 30), "Copilot 键在录制期间必须被吞（否则会弹出 Copilot）");
            Assert.True(session.IsActive, "还没松开：继续录");

            Assert.True(Down(session, KeyM, 40), "步骤键照常吞");
            Assert.True(session.IsActive, "敲了第一步也不算结束 —— 这正是旧录制做不到的地方");

            Down(session, KeyC, 50);

            Assert.True(Up(session, KeyCatalog.VkLWin, 60), "录制期间松开也要吞");
            Assert.True(session.IsActive, "还有键按着，不能结束");
            Up(session, KeyM, 61);
            Assert.True(session.IsActive, "仍有键按着");

            Up(session, KeyCatalog.VkLShift, 62);
            Up(session, KeyCatalog.VkF23, 63);
            session.OnKey(KeyC, isDown: false, 64, out HotkeyRecordingEnd? ended, out int[]? keys);

            Assert.Equal(HotkeyRecordingEnd.Completed, ended, "全部松开才结束");
            Assert.True(keys is { Length: 5 }, "要回传按下的键（供界面显示）");
            Assert.Equal("Lshift+win+copilot+m+c", session.Text, "文本必须能被解析回同一个触发条件（0.2.1：左右原样保留）");
        });

        yield return new TestCase("录制：重复键如实记下（顺序触发要它；全按触发在解析时天然折叠）", () =>
        {
            var session = new HotkeyRecordingSession();
            session.Start(0);

            Down(session, KeyCatalog.VkF23, 10);
            Down(session, KeyP, 20);
            Up(session, KeyP, 30);
            Down(session, KeyN, 40);
            Up(session, KeyN, 50);
            Down(session, KeyP, 60);
            Up(session, KeyP, 70);

            session.OnKey(KeyCatalog.VkF23, isDown: false, 80, out HotkeyRecordingEnd? ended, out _);

            Assert.Equal(HotkeyRecordingEnd.Completed, ended, "全部松开 → 完成");
            Assert.Equal("copilot+p+n+p", session.Text,
                "录到什么就是什么：去重会让 copilot+p+n+p 这类顺序宏永远触发不了（全按触发在解析时自己折叠）");
        });

        yield return new TestCase("录制：全按触发下重复按键也照样记下 —— 解析时才会折叠", () =>
        {
            var session = new HotkeyRecordingSession();
            session.Start(0);

            Down(session, KeyCatalog.VkLControl, 10);
            Down(session, KeyP, 20);
            Up(session, KeyP, 30);
            Down(session, KeyP, 40);
            Up(session, KeyP, 50);
            session.OnKey(KeyCatalog.VkLControl, isDown: false, 60, out HotkeyRecordingEnd? ended, out _);

            Assert.Equal(HotkeyRecordingEnd.Completed, ended, "全部松开 → 完成");
            // 录制不替使用者决定"这段是组合还是序列"：写出来的是他真实按下的东西。
            // 全按触发在解析时把重复折叠成一组键（见 HotkeyParser 的用例），所以这里保留不会出错。
            Assert.Equal("Lctrl+p+p", session.Text, "录到什么就是什么");
        });

        yield return new TestCase("录制：修饰键之外能记下 10 个按键（上限够用）", () =>
        {
            var session = new HotkeyRecordingSession();
            session.Start(0);

            Down(session, KeyCatalog.VkF23, 10);
            int[] steps = { 0x41, 0x53, 0x44, 0x46, 0x47, 0x48, 0x4A, 0x4B, 0x4C, 0x51 };
            long at = 20;
            foreach (int key in steps)
            {
                Down(session, key, at);
                Up(session, key, at + 5);
                at += 10;
            }

            session.OnKey(KeyCatalog.VkF23, isDown: false, at, out HotkeyRecordingEnd? ended, out int[]? keys);

            Assert.Equal(HotkeyRecordingEnd.Completed, ended, "全部松开 → 完成");
            Assert.Equal(11, keys!.Length, "1 个具体键 + 10 个步骤键都要记下来");
            Assert.Equal("copilot+a+s+d+f+g+h+j+k+l+q", session.Text, "10 个按键的热键必须完整");
        });

        yield return new TestCase("录制：只按修饰键就松开 → 不算热键", () =>
        {
            var session = Started();

            Down(session, KeyCatalog.VkLControl, 10);
            Down(session, KeyCatalog.VkLMenu, 20);
            Up(session, KeyCatalog.VkLControl, 30);
            session.OnKey(KeyCatalog.VkLMenu, isDown: false, 40, out HotkeyRecordingEnd? ended, out _);

            Assert.Equal(HotkeyRecordingEnd.ModifiersOnly, ended, "没有可触发的普通键，不能当热键");
            Assert.True(!session.IsActive, "这种情况下也要结束（并让界面提示重录）");
        });

        yield return new TestCase("录制：Esc 取消，且 Esc 不会被记进热键", () =>
        {
            var session = Started();

            Down(session, KeyCatalog.VkLControl, 10);
            bool swallow = session.OnKey(0x1B, isDown: true, 20, out HotkeyRecordingEnd? ended, out _);

            Assert.True(swallow, "Esc 也要吞（否则它会漏给当前窗口）");
            Assert.Equal(HotkeyRecordingEnd.Cancelled, ended, "Esc = 取消");
            Assert.True(!session.IsActive, "取消后不再吞键");
            Assert.Equal("Lctrl", session.Text, "Esc 不得进入热键文本");
        });

        yield return new TestCase("录制：一直没人按键 → 空等超时", () =>
        {
            var session = Started(nowMs: 0);

            Assert.True(session.Tick(1_000) is null, "才 1 秒，继续等");
            Assert.Equal(HotkeyRecordingEnd.TimedOut, session.Tick(60_000), "空等到上限必须自己结束（否则键盘一直被吃掉）");
            Assert.True(!session.IsActive, "超时后不再吞键");
        });

        yield return new TestCase("录制：整段拖太久 → 总时长上限", () =>
        {
            var session = new HotkeyRecordingSession();
            session.Start(nowMs: 0, totalTimeoutMs: 5_000, idleTimeoutMs: 60_000);

            Down(session, KeyCatalog.VkLControl, 1_000);   // 有按键活动，空等超时不适用
            Assert.True(session.Tick(4_000) is null, "还没到总上限");
            Assert.Equal(HotkeyRecordingEnd.TimedOut, session.Tick(6_000), "超过总上限必须结束");
        });

        yield return new TestCase("录制：未开始时任何按键都不归它管", () =>
        {
            var session = new HotkeyRecordingSession();

            Assert.False(session.OnKey(KeyT, true, 0, out _, out _), "没在录制就不该吞键");
        });

        yield return new TestCase("录制：一个键都没按到时，全部松开不会误判成\"只按了修饰键\"", () =>
        {
            var session = Started();

            Assert.True(Up(session, KeyT, 10), "无中生有的松开事件不该结束录制");
            Assert.True(session.IsActive, "仍在录制");
        });
    }
}
