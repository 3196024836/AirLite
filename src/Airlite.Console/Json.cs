using System.Globalization;
using System.Text.Json.Nodes;

namespace AirLite.Gui;

/// <summary>读 JSON 的小扩展：缺字段时给空值，不抛异常。</summary>
internal static class JsonExt
{
    /// <summary>取字符串字段。</summary>
    /// <param name="node">对象节点。</param>
    /// <param name="key">字段名。</param>
    /// <returns>字符串；缺失返回空串。</returns>
    public static string S(this JsonNode? node, string key) => (node as JsonObject)?[key]?.ToString() ?? "";

    /// <summary>取整数字段。</summary>
    /// <param name="node">对象节点。</param>
    /// <param name="key">字段名。</param>
    /// <param name="fallback">缺失或不是数字时的值。</param>
    /// <returns>整数。</returns>
    public static int I(this JsonNode? node, string key, int fallback = 0)
    {
        return int.TryParse((node as JsonObject)?[key]?.ToString(), CultureInfo.InvariantCulture, out int value) ? value : fallback;
    }

    /// <summary>取布尔字段。</summary>
    /// <param name="node">对象节点。</param>
    /// <param name="key">字段名。</param>
    /// <returns>true/false；缺失为 false。</returns>
    public static bool B(this JsonNode? node, string key) =>
        string.Equals((node as JsonObject)?[key]?.ToString(), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>取子对象；缺失或为 null 返回 null。</summary>
    /// <param name="node">对象节点。</param>
    /// <param name="key">字段名。</param>
    /// <returns>子对象。</returns>
    public static JsonObject? O(this JsonNode? node, string key) => (node as JsonObject)?[key] as JsonObject;

    /// <summary>取 items 之类的数组字段的对象元素。</summary>
    /// <param name="node">对象节点。</param>
    /// <param name="key">数组字段名。</param>
    /// <returns>元素列表；缺失返回空。</returns>
    public static List<JsonObject> Arr(this JsonNode? node, string key)
    {
        List<JsonObject> list = []; // 结果
        if ((node as JsonObject)?[key] is JsonArray array)
        {
            foreach (JsonNode? item in array)
            {
                if (item is JsonObject obj)
                {
                    list.Add(obj);
                }
            }
        }

        return list;
    }

    /// <summary>取字符串数组字段（如 problems）。</summary>
    /// <param name="node">对象节点。</param>
    /// <param name="key">数组字段名。</param>
    /// <returns>字符串列表；缺失返回空。</returns>
    public static List<string> Texts(this JsonNode? node, string key) =>
        (node as JsonObject)?[key] is JsonArray array ? array.Select(i => i?.ToString() ?? "").Where(s => s.Length > 0).ToList() : [];
}
