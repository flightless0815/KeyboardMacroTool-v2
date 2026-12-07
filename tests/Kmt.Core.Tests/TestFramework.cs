using System.Diagnostics;

namespace Kmt.Core.Tests;

/// <summary>一个测试用例：名字 + 可执行体。</summary>
internal sealed record TestCase(string Name, Action Body);

/// <summary>
/// 极简断言：本机 NuGet 不可达，无法使用 xunit / NUnit / MSTest，因此自制。
/// 断言失败一律抛 <see cref="AssertionException"/>，由 <see cref="TestRunner"/> 收集。
/// </summary>
internal sealed class AssertionException(string message) : Exception(message);

internal static class Assert
{
    public static void True(bool condition, string because)
    {
        if (!condition) throw new AssertionException($"期望为真，但为假：{because}");
    }

    public static void False(bool condition, string because)
    {
        if (condition) throw new AssertionException($"期望为假，但为真：{because}");
    }

    public static void Equal<T>(T expected, T actual, string because)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertionException($"{because}：期望 <{Format(expected)}>，实际 <{Format(actual)}>");
    }

    public static void NotEqual<T>(T unexpected, T actual, string because)
    {
        if (EqualityComparer<T>.Default.Equals(unexpected, actual))
            throw new AssertionException($"{because}：不应等于 <{Format(unexpected)}>");
    }

    public static void SequenceEqual<T>(IEnumerable<T> expected, IEnumerable<T> actual, string because)
    {
        var e = expected.ToArray();
        var a = actual.ToArray();
        if (!e.SequenceEqual(a))
            throw new AssertionException($"{because}：期望 <[{string.Join(", ", e.Select(Format))}]>，实际 <[{string.Join(", ", a.Select(Format))}]>");
    }

    public static void Throws<TException>(Action body, string because) where TException : Exception
    {
        try
        {
            body();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new AssertionException($"{because}：期望抛 {typeof(TException).Name}，实际抛 {ex.GetType().Name}");
        }
        throw new AssertionException($"{because}：期望抛 {typeof(TException).Name}，但没有抛异常");
    }

    private static string Format<T>(T value) => value?.ToString() ?? "(null)";
}

/// <summary>测试执行器：跑完所有用例，打印结果，返回进程退出码。</summary>
internal static class TestRunner
{
    public static int Run(IReadOnlyList<TestCase> cases)
    {
        var failures = new List<(string Name, Exception Error)>();
        var sw = Stopwatch.StartNew();

        foreach (var test in cases)
        {
            try
            {
                test.Body();
                Console.WriteLine($"  PASS  {test.Name}");
            }
            catch (Exception ex)
            {
                failures.Add((test.Name, ex));
                Console.WriteLine($"  FAIL  {test.Name}");
                Console.WriteLine($"        {ex.Message}");
            }
        }

        sw.Stop();
        Console.WriteLine();
        Console.WriteLine($"用例 {cases.Count} 个，失败 {failures.Count} 个，用时 {sw.ElapsedMilliseconds} ms");

        if (failures.Count == 0) return 0;

        Console.WriteLine();
        Console.WriteLine("失败详情：");
        foreach (var (name, error) in failures)
        {
            Console.WriteLine($"  - {name}");
            Console.WriteLine($"    {error}");
        }
        return 1;
    }
}
