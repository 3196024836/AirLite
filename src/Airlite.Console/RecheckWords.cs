using System.Text.Json.Nodes;

namespace AirLite.Gui;

/// <summary>首页「重新检测」后的提示文字（纯函数，单元测试直接链接这个文件）。</summary>
internal static class RecheckWords
{
    /// <summary>按 claude.recheck 的响应写提示。started 是账号名（字符串）数组，skipped 是 { name, why } 对象数组。</summary>
    /// <param name="claude">claude.recheck 的响应。</param>
    /// <returns>提示文字。</returns>
    public static string Note(JsonNode? claude)
    {
        // started 的元素是字符串，不能用只收对象元素的 Arr 来数（会数成 0，误报“还没有账号”）。
        int started = claude.Texts("started").Count; // 开始检测的账号数
        JsonObject? skip = claude.Arr("skipped").FirstOrDefault(); // 第一个跳过的
        return started > 0 ? $"正在后台做 Claude 检测（{started} 个账号）"
            : skip is not null ? $"Claude 检测没做：{skip.S("name")}——{skip.S("why")}" : "还没有账号，Claude 检测没做";
    }
}
