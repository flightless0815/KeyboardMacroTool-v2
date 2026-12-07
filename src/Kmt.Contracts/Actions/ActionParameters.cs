using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kmt.Contracts.Actions;

/// <summary>
/// 动作参数：<c>键 → JSON 值</c> 的类型化参数包（M3a 起取代原来的"扁平字符串表"）。
///
/// 为什么是"类型化 JSON"而不是纯字符串：
///   · 人要看、要校对、要手改（这是配置文件的既定定位）—— 数组/对象写字符串时会出现四层反斜杠转义，
///     手改丢一个字符就静默坏掉；真 JSON 只有一层；
///   · 数字就是数字、布尔就是布尔，差异比对与编辑器校验才有意义；
///   · 插件参数天然结构化（"打开程序"的目标列表就是一串对象）。
///
/// 但**读取必须容错**：老配置（v1/v2/v3）里这些东西全是字符串（`"launches": "[{...}]"`），
/// 手改配置的人也会把 <c>3</c> 写成 <c>"3"</c>。所以所有 Get* 都接受字符串形态，
/// 解析不出来才退回默认值 —— 这一条是"配置文件可手改"的代价，也是它成立的前提。
///
/// 写盘时**按 key 排序**：同一份配置在界面改过、迁移过、手改过之后顺序一致，diff 才有意义。
/// </summary>
[JsonConverter(typeof(ActionParametersJsonConverter))]
public sealed class ActionParameters : IReadOnlyDictionary<string, JsonElement>
{
    private readonly Dictionary<string, JsonElement> _values;

    public ActionParameters() => _values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

    public ActionParameters(IEnumerable<KeyValuePair<string, JsonElement>>? values)
    {
        _values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (values is null) return;

        foreach (var (key, value) in values)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            _values[key.Trim()] = value.Clone();
        }
    }

    /// <summary>从 JSON 对象读入（可能为 null / 非对象 → 空参数包）。</summary>
    public static ActionParameters FromJson(JsonElement? element)
    {
        var parameters = new ActionParameters();
        if (element is not { ValueKind: JsonValueKind.Object } obj) return parameters;

        foreach (JsonProperty property in obj.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(property.Name)) continue;
            parameters._values[property.Name.Trim()] = property.Value.Clone();
        }

        return parameters;
    }

    public bool Has(string key) => !string.IsNullOrWhiteSpace(key) && _values.ContainsKey(key);

    public JsonElement? Raw(string key) =>
        !string.IsNullOrWhiteSpace(key) && _values.TryGetValue(key, out JsonElement value) ? value : null;

    // ---------------- 读取（一律容错） ----------------

    /// <summary>字符串值；数字/布尔按字面写出，数组/对象给出紧凑 JSON（便于在只读视图里看原样）。</summary>
    public string GetString(string key, string fallback = "")
    {
        JsonElement? raw = Raw(key);
        if (raw is not { } value) return fallback;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? fallback,
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null or JsonValueKind.Undefined => fallback,
            _ => value.GetRawText(),
        };
    }

    /// <summary>整数值；字符串形态（含带小数点的）也能读。</summary>
    public int GetInt(string key, int fallback = 0)
    {
        JsonElement? raw = Raw(key);
        if (raw is not { } value) return fallback;

        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                if (value.TryGetInt32(out int exact)) return exact;
                return value.TryGetDouble(out double number) ? (int)number : fallback;

            case JsonValueKind.String:
                string text = (value.GetString() ?? "").Trim();
                if (int.TryParse(text, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out int parsed)) return parsed;
                return double.TryParse(text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double asDouble) ? (int)asDouble : fallback;

            default:
                return fallback;
        }
    }

    public bool GetBool(string key, bool fallback = false)
    {
        JsonElement? raw = Raw(key);
        if (raw is not { } value) return fallback;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => value.TryGetDouble(out double number) && Math.Abs(number) > double.Epsilon,
            JsonValueKind.String => (value.GetString() ?? "").Trim().ToLowerInvariant() switch
            {
                "true" or "1" or "yes" or "on" => true,
                "false" or "0" or "no" or "off" or "" => false,
                _ => fallback,
            },
            _ => fallback,
        };
    }

    /// <summary>
    /// 字符串列表。数组按元素读；**字符串形态也接受** —— 既支持老配置里的转义 JSON 数组，
    /// 也支持人手写的单个值（`"launches": "C:\Tools\a.exe"` 视作一项）。
    /// </summary>
    public IReadOnlyList<string> GetStringList(string key)
    {
        JsonElement? raw = Raw(key);
        if (raw is not { } value) return Array.Empty<string>();

        if (value.ValueKind == JsonValueKind.Array)
        {
            var items = new List<string>();
            foreach (JsonElement item in value.EnumerateArray())
            {
                string text = item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.GetRawText();
                if (text.Length > 0) items.Add(text);
            }

            return items;
        }

        if (value.ValueKind != JsonValueKind.String) return Array.Empty<string>();

        string raw2 = (value.GetString() ?? "").Trim();
        if (raw2.Length == 0) return Array.Empty<string>();

        if (raw2.StartsWith('[') && TryDeserialize<List<string>>(raw2, out List<string>? legacy) && legacy is not null)
        {
            return legacy.Where(item => item.Length > 0).ToList();
        }

        return new[] { raw2 };
    }

    /// <summary>结构化列表（老配置里是字符串包着的 JSON 数组，这里一并兼容）。</summary>
    public IReadOnlyList<T>? GetList<T>(string key)
    {
        JsonElement? raw = Raw(key);
        if (raw is not { } value) return null;

        if (value.ValueKind == JsonValueKind.Array)
        {
            try
            {
                return value.Deserialize<List<T>>();
            }
            catch (JsonException)
            {
                return null;
            }
        }

        if (value.ValueKind != JsonValueKind.String) return null;

        string text = (value.GetString() ?? "").Trim();
        if (text.Length == 0 || (text[0] != '[' && text[0] != '{')) return null;

        return TryDeserialize<List<T>>(text, out List<T>? legacy) ? legacy : null;
    }

    // ---------------- 写入（类型化） ----------------

    public void Set(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        if (string.IsNullOrEmpty(value))
        {
            _values.Remove(key.Trim());
            return;
        }

        _values[key.Trim()] = JsonSerializer.SerializeToElement(value);
    }

    public void Set(string key, int value)
    {
        if (!string.IsNullOrWhiteSpace(key)) _values[key.Trim()] = JsonSerializer.SerializeToElement(value);
    }

    public void Set(string key, bool value)
    {
        if (!string.IsNullOrWhiteSpace(key)) _values[key.Trim()] = JsonSerializer.SerializeToElement(value);
    }

    public void Set(string key, IEnumerable<string>? values)
    {
        if (string.IsNullOrWhiteSpace(key)) return;

        var list = values?.Where(item => !string.IsNullOrEmpty(item)).ToList() ?? new List<string>();
        if (list.Count == 0)
        {
            _values.Remove(key.Trim());
            return;
        }

        _values[key.Trim()] = JsonSerializer.SerializeToElement(list);
    }

    public void Set<T>(string key, IEnumerable<T>? values)
    {
        if (string.IsNullOrWhiteSpace(key)) return;

        var list = values?.ToList() ?? new List<T>();
        if (list.Count == 0)
        {
            _values.Remove(key.Trim());
            return;
        }

        _values[key.Trim()] = JsonSerializer.SerializeToElement(list);
    }

    public void SetRaw(string key, JsonElement value)
    {
        if (!string.IsNullOrWhiteSpace(key)) _values[key.Trim()] = value.Clone();
    }

    public bool Remove(string key) => !string.IsNullOrWhiteSpace(key) && _values.Remove(key.Trim());

    public ActionParameters Clone() => new(_values);

    /// <summary>写盘/上线的形状：**键按序数排序**（同一份内容的字节表示稳定，diff 才是信息）。</summary>
    public Dictionary<string, JsonElement> SortedForWrite() =>
        _values.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    private static bool TryDeserialize<T>(string json, out T? value)
    {
        try
        {
            value = JsonSerializer.Deserialize<T>(json);
            return value is not null;
        }
        catch (JsonException)
        {
            value = default;
            return false;
        }
    }

    // ---------------- IReadOnlyDictionary ----------------

    public IEnumerable<string> Keys => _values.Keys;

    public IEnumerable<JsonElement> Values => _values.Values;

    public int Count => _values.Count;

    public JsonElement this[string key]
    {
        get => _values[key];
        // 可写索引器只为"对象初始化器写法"（`Parameters = { ["text"] = … }`）方便；
        // 值仍然是 JsonElement（类型化），不是"随便塞个字符串进去"。
        set
        {
            if (!string.IsNullOrWhiteSpace(key)) _values[key.Trim()] = value.Clone();
        }
    }

    public bool ContainsKey(string key) => _values.ContainsKey(key);

    public bool TryGetValue(string key, out JsonElement value) => _values.TryGetValue(key, out value);

    public IEnumerator<KeyValuePair<string, JsonElement>> GetEnumerator() => _values.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// 参数包的 JSON 读写：写出去按键排序、值是真 JSON；读进来同时接受对象与（老配置的）字符串形态。
/// </summary>
internal sealed class ActionParametersJsonConverter : JsonConverter<ActionParameters>
{
    public override ActionParameters Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return new ActionParameters();
        }

        using var document = JsonDocument.ParseValue(ref reader);
        return ActionParameters.FromJson(document.RootElement);
    }

    public override void Write(Utf8JsonWriter writer, ActionParameters value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (key, element) in value.SortedForWrite())
        {
            writer.WritePropertyName(key);
            element.WriteTo(writer);
        }

        writer.WriteEndObject();
    }
}
