using Kmt.Core.Input;

namespace Kmt.Core.Tests;

/// <summary>
/// 按住登记表（"按住穿透"动作的配对规则）。
///
/// 这组用例钉住的是**配对**这件事：按下时登记、触发键任意一个抬起时结束、与记录无关的抬起照原样放行、
/// 兜底时全部取回。真机验证"按住 Ralt 期间系统看到 Rctrl 按住"的代价极高，
/// 所以配对规则必须在单元测试里可重复地跑。
/// </summary>
internal static class TriggerHoldTests
{
    private const int VkRAlt = 0xA5;
    private const int VkRCtrl = 0xA3;
    private const int VkA = 0x41;

    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("按住：登记后处于按住状态；同一个宏重复登记被拒（系统会重复发按下）", () =>
        {
            var registry = new TriggerHoldRegistry(4);

            Assert.True(registry.TryBegin(0, new[] { VkRAlt }, swallowUps: true), "第一次登记应当成功");
            Assert.True(registry.IsHeld(0), "登记后处于按住状态");
            Assert.True(!registry.TryBegin(0, new[] { VkRAlt }, swallowUps: true),
                "同一条宏重复登记应当被拒（按住不放时系统会重复发按下，那不是新的一次触发）");
            Assert.True(registry.Count == 1, "重复登记不应增加记录数");
        });

        yield return new TestCase("按住：触发键抬起时结束记录，并带回「要不要吞掉这次抬起」", () =>
        {
            var registry = new TriggerHoldRegistry(4);
            registry.TryBegin(0, new[] { VkRAlt }, swallowUps: true);

            bool ended = registry.TryEnd(VkRAlt, out int macroIndex, out bool swallowUp);
            Assert.True(ended, "触发键抬起应当结束记录");
            Assert.True(macroIndex == 0, "带回的是那条宏的下标");
            Assert.True(swallowUp, "按下被吞了，抬起也必须一起吞（否则系统收到一个没有按下的抬起）");
            Assert.True(!registry.IsHeld(0), "结束后不再处于按住状态");
        });

        yield return new TestCase("按住：没吞下按下的宏，抬起也不吞（避免留下抬不起来的键）", () =>
        {
            var registry = new TriggerHoldRegistry(4);
            registry.TryBegin(0, new[] { VkRAlt }, swallowUps: false);

            registry.TryEnd(VkRAlt, out _, out bool swallowUp);
            Assert.True(!swallowUp, "按下没有吞，抬起就不能吞");
        });

        yield return new TestCase("按住：与任何按住记录无关的键抬起 → 放行（不吞、也不结束别人的记录）", () =>
        {
            var registry = new TriggerHoldRegistry(4);
            registry.TryBegin(0, new[] { VkRAlt }, swallowUps: true);

            Assert.True(!registry.TryEnd(VkA, out int macroIndex, out _), "A 的抬起与这条记录无关");
            Assert.True(macroIndex == -1, "没结束任何记录时下标为 -1");
            Assert.True(registry.IsHeld(0), "记录仍然在");
        });

        yield return new TestCase("按住：组合键——先松开哪个键都算结束（少一个键就不是那个组合了）", () =>
        {
            // ctrl+alt+m 这类组合：三个键任一抬起都结束
            var registry = new TriggerHoldRegistry(4);
            int[] chord = { 0x11, 0x12, 0x4D };
            registry.TryBegin(3, chord, swallowUps: true);

            Assert.True(registry.TryEnd(0x12, out int macroIndex, out _), "松开中间的 alt 也算结束");
            Assert.True(macroIndex == 3, "结束的是那条组合宏");
            Assert.True(registry.Count == 0, "记录已清空");
        });

        yield return new TestCase("按住：多条记录互不串味（删除用「最后一个顶上」，顺序无意义但不能串）", () =>
        {
            var registry = new TriggerHoldRegistry(4);
            registry.TryBegin(1, new[] { VkRAlt }, swallowUps: true);
            registry.TryBegin(2, new[] { VkA }, swallowUps: false);
            registry.TryBegin(3, new[] { 0x5B }, swallowUps: true);

            Assert.True(registry.TryEnd(VkA, out int first, out bool firstSwallow) && first == 2 && !firstSwallow,
                "先结束的是下标 2 那条（且它不吞抬起）");
            Assert.True(registry.IsHeld(1) && registry.IsHeld(3), "另外两条不受影响");
            Assert.True(registry.Count == 2, "记录数减一");
        });

        yield return new TestCase("按住：兜底取回（配置重载/停止/钩子失效）——全部取出并清空，容量不足也不越界", () =>
        {
            var registry = new TriggerHoldRegistry(4);
            registry.TryBegin(5, new[] { VkRAlt }, swallowUps: true);
            registry.TryBegin(7, new[] { VkA }, swallowUps: true);

            var into = new int[1];
            int taken = registry.Drain(into);
            Assert.True(taken == 1, "目标数组只有 1 格时只取 1 条（不越界）");
            Assert.True(into[0] == 5, "取到的是第一条");
            Assert.True(registry.Count == 0, "取回后登记表清空（剩下的也不再认为按住了）");
        });

        yield return new TestCase("按住：容量上限不抛异常（同时按住的宏数超过容量时只记前几条）", () =>
        {
            var registry = new TriggerHoldRegistry(1);
            Assert.True(registry.TryBegin(0, new[] { VkRAlt }, swallowUps: true), "第一条进得去");
            Assert.True(!registry.TryBegin(1, new[] { VkA }, swallowUps: true), "容量满了返回 false，而不是抛异常");
            Assert.True(registry.Count == 1, "记录数没有变");
        });
    }
}
