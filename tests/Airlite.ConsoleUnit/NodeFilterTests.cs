using System.Text.Json.Nodes;

using AirLite.Gui;

/// <summary>节点筛选和延迟文字的测试：策略组永远不可选，只有合格的固定节点可选，超时写“超时”。</summary>
internal static class NodeFilterTests
{
    /// <summary>跑全部检查。</summary>
    /// <param name="check">登记一项检查（名字、是否通过、失败说明）。</param>
    public static void Run(Action<string, bool, string> check)
    {
        JsonObject Node(string name, string type, string state) => new()
        {
            ["id"] = name, ["name"] = name, ["type"] = type, ["check"] = new JsonObject { ["state"] = state },
        }; // 造一个节点
        string[] groups = ["select", "url-test", "fallback", "load-balance", "relay", "direct", "reject", ""]; // 策略组类型
        bool anyGroup = groups.Any(t => NodeFilter.IsChoosable(Node("n", t, "passed"))); // 策略组被当成可选
        check("策略组类型一律不可选（哪怕标了合格）", !anyGroup, "");
        check("名字像策略组的伪节点不可选", !NodeFilter.IsChoosable(Node("♻️ 自动选择", "ss", "passed")) && !NodeFilter.IsChoosable(Node("🔯 故障转移", "vless", "passed")), "");
        check("只有合格的固定节点可选", NodeFilter.IsChoosable(Node("hk-1", "vless", "passed")), "");
        check("待检测、检测中、未通过都不可选", new[] { "pending", "running", "failed" }.All(s => !NodeFilter.IsChoosable(Node("hk-1", "vless", s))), "");
        check("没有 check 字段按待检测", NodeFilter.State(new JsonObject { ["id"] = "x", ["type"] = "ss", ["name"] = "x" }) == "pending", "");
        List<JsonObject> pick = NodeFilter.Choosable([Node("a", "ss", "passed"), Node("b", "select", "passed"), Node("c", "ss", "failed")]); // 可选列表
        check("可选列表只留合格的固定节点", pick.Count == 1 && pick[0].S("id") == "a", "");
        string[] verdictStates = ["passed", "failed", "running", "pending"]; // 全部节点状态
        bool verdictRule = verdictStates.All(s => NodeFilter.Verdict(s, "x") is var (text, level)
            && (level == "bad") == (s == "failed") && text.StartsWith("原因：") == (s == "failed")); // 只有没过才标红、才叫“原因”
        check("节点详情结论：只有未通过才标红写“原因”（合格的不标红）", verdictRule, string.Join(" | ", verdictStates.Select(s => NodeFilter.Verdict(s, "x"))));
        check("延迟：通显示毫秒", NodeFilter.Latency(true, 87, "") == ("87 ms", "ok") && NodeFilter.Latency(true, 300, "").Level == "warn", "");
        check("延迟：不到 1 毫秒显示 <1 ms，不显示像没连上的 0 ms",
            NodeFilter.Latency(true, 0, "") == ("<1 ms", "ok") && NodeFilter.Latency(true, 0.4, "").Text == "<1 ms" && NodeFilter.Latency(true, 0.6, "").Text == "1 ms", "");
        for (int seed = 0; seed < 2000; seed++)
        {
            double randomMs = new Random(seed).NextDouble() * (seed % 2 == 0 ? 2 : 5000); // 随机延迟：一半落在 0–2 毫秒（本机、局域网）
            string shown = NodeFilter.Latency(true, randomMs, "").Text; // 显示文字
            check("延迟属性：能连上就不显示 0 ms", shown != "0 ms" && shown.EndsWith(" ms"), $"{randomMs} → {shown}");
        }
        check("延迟：超时显示“超时”", NodeFilter.Latency(false, 0, "3 秒内连不上") == ("超时", "bad"), "");
        check("延迟：其它失败显示“不通”", NodeFilter.Latency(false, 0, "连接被拒绝") == ("不通", "bad"), "");
        check("延迟：UDP 节点不测", NodeFilter.Latency(null, 0, "UDP 不做连通测试").Text == "UDP 不测", "");

        string[] types = ["ss", "vless", "trojan", "select", "url-test", "fallback", "direct"]; // 随机类型（混策略组）
        string[] states = ["passed", "failed", "pending", "running"]; // 随机检测状态
        for (int seed = 0; seed < 2000; seed++)
        {
            Random random = new(seed); // 本组随机源
            List<JsonObject> all = []; // 本组节点
            Dictionary<string, string> latency = []; // 本组已测到的延迟（只测了一部分）
            int count = random.Next(0, 12); // 节点数
            for (int i = 0; i < count; i++)
            {
                JsonObject node = Node($"n{i}", types[random.Next(types.Length)], states[random.Next(states.Length)]); // 一个节点
                node["udp"] = random.Next(2) == 0;
                if (random.Next(2) == 0)
                {
                    node["check"]!["score"] = random.Next(0, 101);
                }

                if (random.Next(3) > 0)
                {
                    latency[$"n{i}"] = NodeFilter.Latency(random.Next(4) > 0, random.NextDouble() * 400, "").Text;
                }

                all.Add(node);
            }

            List<(string Id, string Name, string Detail)> choices = NodeFilter.Choices(all, latency); // 候选
            List<string> expected = all.Where(NodeFilter.IsChoosable).Select(n => n.S("id")).ToList(); // 应列出的
            bool sameSet = choices.Select(c => c.Id).SequenceEqual(expected); // 候选 = 合格固定节点（顺序不变）
            bool allLatency = choices.All(c => c.Detail.EndsWith(latency.TryGetValue(c.Id, out string? t) ? " · " + t : " · " + NodeFilter.LatencyPending)); // 每项都带延迟
            bool allScore = choices.All(c => all.First(n => n.S("id") == c.Id).O("check")?.S("score") is not { Length: > 0 } s || c.Detail.Contains($" · {s} 分 · ")); // 有分数就显示
            check("选节点属性：只列合格固定节点，每项带延迟和分数", sameSet && allLatency && allScore,
                $"seed {seed}：期望 [{string.Join(",", expected)}]，实际 [{string.Join(" | ", choices)}]");
        }
    }
}
