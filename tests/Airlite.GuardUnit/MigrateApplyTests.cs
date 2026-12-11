using System.Text.Json.Nodes;

using AirLite.Gui;

using Airlite.Guard;

namespace Airlite.GuardUnit;

/// <summary>
/// 从旧版导入的“导入订阅”“导入线路节点”两个开关：控制台拼的请求经管道（JSON 文本）到 Guard 解析后，
/// 要写的部分必须和开关一致；没带开关的老请求行为不变（都导）；开关值不是 true/false 一律拒绝。
/// </summary>
internal static class MigrateApplyTests
{
    /// <summary>跑全部检查。</summary>
    /// <param name="check">登记一项检查。</param>
    public static void Run(Action<string, bool> check)
    {
        Wire(JsonNode.Parse("""{"cmd":"migrate.apply","ticket":"t"}""")!.AsObject(), out Migration.ApplyParts old);
        check("导入开关：老请求（不带开关）订阅和节点都导，和加开关前一样", old == new Migration.ApplyParts(true, true));

        Random random = new(5150); // 固定种子
        int bad = 0; // 不一致的组数
        for (int round = 0; round < 4000; round++)
        {
            bool sub = random.Next(2) == 0, nodes = random.Next(2) == 0; // 开关
            string ticket = Convert.ToHexString(BitConverter.GetBytes(random.NextInt64())); // 票据
            string[] emails = Enumerable.Range(0, random.Next(0, 8)).Select(i => $"u{random.Next()}+{i}@x.test").ToArray(); // 邮箱
            JsonObject wire = Wire(MigrateApply.Request(ticket, emails, sub, nodes), out Migration.ApplyParts parts); // 过管道后的请求
            bool same = parts == new Migration.ApplyParts(sub, nodes)
                && wire["ticket"]!.GetValue<string>() == ticket
                && wire["emails"]!.AsArray().Select(e => e!.GetValue<string>()).SequenceEqual(emails);
            bad += same ? 0 : 1;
        }

        check("导入开关：4000 组随机开关和邮箱，控制台请求经 JSON 文本到 Guard 解析，要写的部分 = 开关、票据和邮箱原样", bad == 0);

        string[] wrong = ["\"true\"", "\"false\"", "1", "0", "{}", "[]", "[true]", "\"\""]; // 不是布尔的值
        List<string> accepted = []; // 不该收却收了的
        foreach (string key in new[] { "skipSubscription", "skipNodes" })
        {
            foreach (string value in wrong)
            {
                JsonObject request = JsonNode.Parse($$"""{"cmd":"migrate.apply","ticket":"t","{{key}}":{{value}}}""")!.AsObject(); // 请求
                try
                {
                    Migration.ApplyParts.From(request);
                    accepted.Add($"{key}={value}");
                }
                catch (InvalidDataException)
                {
                }
            }
        }

        check("导入开关：值不是 true/false（字符串、数字、对象、数组）一律拒绝" + string.Join(",", accepted), accepted.Count == 0);

        bool words = true; // 确认框只列真会写的
        foreach (bool sub in new[] { true, false })
        {
            foreach (bool nodes in new[] { true, false })
            {
                string text = MigrateApply.Question(6, sub, nodes); // 确认框
                words &= text.Contains("订阅进保管库") == sub && text.Contains("节点进线路") == nodes
                    && text.Contains("6 个账号") && text.Contains("自己选") == !nodes;
            }
        }

        check("导入开关：确认框只列会写的（关掉的订阅、节点不出现，不导节点时提示自己选线路）", words);
    }

    /// <summary>模拟管道：请求转成 JSON 文本再解析，交给 Guard 读开关。</summary>
    /// <param name="request">控制台的请求。</param>
    /// <param name="parts">Guard 读出的要写的部分。</param>
    /// <returns>Guard 收到的请求。</returns>
    private static JsonObject Wire(JsonObject request, out Migration.ApplyParts parts)
    {
        JsonObject received = JsonNode.Parse(request.ToJsonString())!.AsObject(); // Guard 收到的
        parts = Migration.ApplyParts.From(received);
        return received;
    }
}
