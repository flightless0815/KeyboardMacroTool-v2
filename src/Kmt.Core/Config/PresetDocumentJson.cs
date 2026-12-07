using System.Text.Encodings.Web;
using System.Text.Json;

namespace Kmt.Core.Config;

/// <summary>
/// v3 文档的**唯一**序列化形态。
///
/// 为什么必须只有一处：落盘（引擎）、`GetState`（协议）、界面提交的 `ApplyChanges` 三者如果各用一套
/// 选项，就会出现"界面提交的 JSON 与磁盘上的 JSON 字段名/转义不同"，于是差异计算、版本比较、
/// 备份对比全部失真。这里把选项固定下来，其余各方都从这里取。
/// </summary>
public static class PresetDocumentJson
{
    /// <summary>写盘与上线共用的选项：缩进可读、中文不转义（配置是给人看与给人改的）。</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize(PresetDocument document) => JsonSerializer.Serialize(document, Options);

    public static JsonElement ToJsonElement(PresetDocument document) =>
        JsonSerializer.SerializeToElement(document, Options);

    /// <summary>
    /// 反序列化 + 归一化（不落盘）：界面的"草稿"与引擎的"提交前检查"都用它。
    /// 版本号由调用方先判定（<see cref="ConfigDocumentReader.Read"/>），这里只做对象转换。
    /// </summary>
    public static PresetDocument? Deserialize(JsonElement document)
    {
        if (document.ValueKind != JsonValueKind.Object) return null;

        try
        {
            return JsonSerializer.Deserialize<PresetDocument>(document.GetRawText(), Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
