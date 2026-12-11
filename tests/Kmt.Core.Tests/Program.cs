namespace Kmt.Core.Tests;

/// <summary>
/// 零依赖测试入口。随着 Kmt.Core 落地，各测试类的用例会被注册到这里。
/// 退出码 0 = 全部通过；非 0 = 有用例失败（可直接用于脚本与验收）。
/// </summary>
internal static class Program
{
    private static int Main()
    {
        Console.WriteLine("Kmt.Core 测试");
        Console.WriteLine();

        var cases = new List<TestCase>();
        cases.AddRange(KeyCatalogTests.Cases());
        cases.AddRange(HotkeyParserTests.Cases());
        cases.AddRange(HotkeyTextTests.Cases());
        cases.AddRange(TriggerEngineTests.Cases());
        cases.AddRange(TriggerEngineTests.AllModeLeaderCases());
        cases.AddRange(ContainedTriggerTests.Cases());
        cases.AddRange(LeaderSwallowTests.Cases());
        cases.AddRange(LeaderHoldTests.Cases());
        cases.AddRange(TriggerHoldTests.Cases());
        cases.AddRange(HotkeyRecordingTests.Cases());
        cases.AddRange(ConfigMigrationTests.Cases());
        cases.AddRange(DuplicateTriggerTests.Cases());
        cases.AddRange(MacroReorderTests.Cases());
        cases.AddRange(PresetMigrationTests.Cases());
        cases.AddRange(PresetResolverTests.Cases());
        cases.AddRange(ConfigDiffTests.Cases());
        cases.AddRange(LogPolicyTests.Cases());
        cases.AddRange(PresetFileLayoutTests.Cases());
        cases.AddRange(PresetEditorTests.Cases());
        cases.AddRange(ChannelLivenessTests.Cases());
        cases.AddRange(ActionContractTests.Cases());
        cases.AddRange(IpcContractTests.Cases());
        cases.AddRange(IpcClientTests.Cases());

        return TestRunner.Run(cases);
    }
}
