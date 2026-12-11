// MigrateApply.cs — “从旧版导入”确认写入的请求和确认话术（纯逻辑，GuardUnit 链接进去和 Guard 的解析对拍）。

using System.Text.Json.Nodes;

namespace AirLite.Gui;

/// <summary>migrate.apply 请求的拼法。</summary>
internal static class MigrateApply
{
    /// <summary>拼 migrate.apply 请求：两个开关关掉时带 skipSubscription / skipNodes = true。</summary>
    /// <param name="ticket">预览票据。</param>
    /// <param name="emails">要迁的邮箱。</param>
    /// <param name="importSubscription">导入订阅。</param>
    /// <param name="importNodes">导入线路节点。</param>
    /// <returns>请求。</returns>
    public static JsonObject Request(string ticket, IEnumerable<string> emails, bool importSubscription, bool importNodes) => new()
    {
        ["cmd"] = "migrate.apply",
        ["ticket"] = ticket,
        ["emails"] = new JsonArray(emails.Select(m => (JsonNode)JsonValue.Create(m)).ToArray()),
        ["skipSubscription"] = !importSubscription,
        ["skipNodes"] = !importNodes,
    };

    /// <summary>确认框文字：只列真的会写的东西。</summary>
    /// <param name="accounts">账号数。</param>
    /// <param name="importSubscription">导入订阅。</param>
    /// <param name="importNodes">导入线路节点。</param>
    /// <returns>文字。</returns>
    public static string Question(int accounts, bool importSubscription, bool importNodes)
    {
        List<string> parts = []; // 会写的东西
        if (importSubscription)
        {
            parts.Add("订阅进保管库");
        }

        if (importNodes)
        {
            parts.Add("节点进线路");
        }

        parts.Add($"{accounts} 个账号建账号");
        string tail = importNodes ? "" : "（不导节点时账号先不绑线路，导完订阅后自己选）"; // 补充说明
        return $"写入：{string.Join("、", parts)}{tail}。旧版不会被改动。继续？";
    }
}
