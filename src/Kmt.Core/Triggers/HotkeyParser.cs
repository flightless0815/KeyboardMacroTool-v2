using Kmt.Core.Keys;

namespace Kmt.Core.Triggers;

/// <summary>
/// 热键文本 → <see cref="TriggerSpec"/> 的解析器。纯函数、无 Win32 依赖、可单测。
/// 语法与旧实现保持一致：以 <c>+</c> 连接，大小写不敏感，容忍全角冒号。
/// </summary>
public static class HotkeyParser
{
    /// <summary>解析失败时的错误信息（人可读）。</summary>
    public static bool TryParse(
        string? text,
        TriggerMode mode,
        bool partialMatch,
        bool swallowTriggerKey,
        int sequenceTimeoutMs,
        out TriggerSpec? spec,
        out string? error)
    {
        spec = null;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "热键为空";
            return false;
        }

        if (!TryParseKeys(text, out var keys, out error))
        {
            return false;
        }

        if (keys.Count == 0)
        {
            error = "热键为空";
            return false;
        }

        if (mode == TriggerMode.All)
        {
            spec = TriggerSpec.CreateAll(text, keys, partialMatch, swallowTriggerKey);
            return true;
        }

        var held = new List<int>();
        var steps = new List<int>();
        foreach (int key in keys)
        {
            if (KeyCatalog.IsModifier(key)) held.Add(key);
            else steps.Add(key);
        }

        if (steps.Count == 0)
        {
            error = "顺序触发的热键里没有可依次按下的普通键";
            return false;
        }

        spec = TriggerSpec.CreateSequence(text, held, steps, partialMatch, swallowTriggerKey, sequenceTimeoutMs);
        return true;
    }

    /// <summary>把文本解析为按键序列（保留顺序与重复）。</summary>
    public static bool TryParseKeys(string? text, out List<int> keys, out string? error)
    {
        keys = new List<int>();
        error = null;

        if (string.IsNullOrWhiteSpace(text)) return true;

        // 旧版将全角冒号视作分隔符，这里保留同样的容忍度。
        string normalized = text.Replace('\uff1a', '+');
        foreach (string raw in normalized.Split('+'))
        {
            string token = raw.Trim();
            if (token.Length == 0) continue;

            if (!KeyCatalog.TryParseToken(token, out int virtualKey))
            {
                error = "无法识别的按键：" + token;
                keys.Clear();
                return false;
            }

            keys.Add(virtualKey);
        }

        return true;
    }
}
