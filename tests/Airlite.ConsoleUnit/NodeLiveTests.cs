using System.Text.Json.Nodes;

using AirLite.Gui;

/// <summary>订阅页「完整检测」每个节点显示逻辑的属性测试：随机的检测记录和检测进度下，不变量恒成立。</summary>
internal static class NodeLiveTests
{
    /// <summary>跑全部检查。</summary>
    /// <param name="check">登记一项检查（名字、是否通过、失败说明）。</param>
    public static void Run(Action<string, bool, string> check)
    {
        string[] checkStates = ["passed", "failed", "pending", "running", "", "bogus"]; // 记录状态（含脏值）
        string[] stepStates = ["ok", "running", "fail", "undetermined", "wait", "", "bogus"]; // 步骤状态
        string[] itemStates = ["ok", "fail", "unknown", "pending", "", "bogus"]; // 七项状态
        Random random = new(20261213); // 固定种子
        T Pick<T>(T[] from) => from[random.Next(from.Length)];
        JsonArray Steps() => new(NetCheckView.BaseSteps.Where(_ => random.Next(5) > 0)
            .Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["state"] = Pick(stepStates), ["detail"] = random.Next(2) == 0 ? "" : "d" }).ToArray());
        JsonArray Items() => new(NetCheckView.ClaudeItems.Where(_ => random.Next(4) > 0)
            .Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["state"] = Pick(itemStates), ["evidence"] = random.Next(2) == 0 ? "" : "e", ["need"] = random.Next(2) == 0 ? "" : "n" }).ToArray());

        int bad = 0; // 反例数
        string example = ""; // 第一个反例
        for (int round = 0; round < 3000; round++)
        {
            List<JsonObject> nodes = Enumerable.Range(0, random.Next(0, 12)).Select(i => new JsonObject
            {
                ["id"] = "n" + i, ["name"] = "节点" + i, ["type"] = "vmess",
                ["check"] = random.Next(4) == 0 ? null : new JsonObject
                {
                    ["state"] = Pick(checkStates), ["score"] = random.Next(2) == 0 ? "" : "80",
                    ["reason"] = random.Next(2) == 0 ? "" : "r",
                    ["steps"] = random.Next(3) == 0 ? null : Steps(), ["items"] = random.Next(3) == 0 ? null : Items(),
                },
            }).ToList(); // 随机节点
            List<string> ids = nodes.Select(n => n.S("id")).ToList(); // 全部 id
            JsonObject? status = random.Next(4) == 0 ? null : new JsonObject
            {
                ["running"] = random.Next(2) == 0, ["done"] = random.Next(-2, 15), ["total"] = random.Next(0, 13),
                ["queued"] = new JsonArray(ids.Where(_ => random.Next(3) == 0).Select(x => (JsonNode)x).ToArray()),
                ["active"] = new JsonArray(ids.Where(_ => random.Next(4) == 0).Select(x => (JsonNode)x).ToArray()),
                ["live"] = new JsonObject(ids.Where(_ => random.Next(2) == 0).Select(x => KeyValuePair.Create(x, (JsonNode?)new JsonObject { ["attempt"] = random.Next(1, 3), ["steps"] = Steps() }))),
            };

            List<string> broken = []; // 本轮违反的不变量
            foreach (JsonObject node in nodes)
            {
                NodeLive.Row row = NodeLive.Of(node, status); // 被测
                if (row.Steps.Length != 5 || row.Items.Length != 7)
                {
                    broken.Add("行数");
                }

                if (row.Phase == NodeLive.Failed && row.Note.Length == 0)
                {
                    broken.Add("没过但没原因");
                }

                if (row.Phase == NodeLive.Passed && row.Steps.Any(s => s.State != "ok"))
                {
                    broken.Add("通过但有步骤没绿");
                }

                if (row.Phase == NodeLive.Running && (!row.Word.StartsWith("检测中") || row.Note.Length == 0))
                {
                    broken.Add("检测中没说第几步");
                }

                if (row.Phase is NodeLive.Running or NodeLive.Queued && row.Items.Any(i => i.State != "wait"))
                {
                    broken.Add("正在测却显示旧七项");
                }

                if (row.Phase == NodeLive.Failed && row.Steps.Concat(row.Items).Any(r => r.State == "wait"))
                {
                    broken.Add("没过的节点还有行写着等待");
                }

                if (row.Phase != NodeLive.Failed && row.Steps.Concat(row.Items).Any(r => r.State == NetCheckView.Skip))
                {
                    broken.Add("没结束却有行写没测到");
                }

                if (row.Items.Any(i => i.State == "fail" && i.Note.Length == 0))
                {
                    broken.Add("没过的项没说原因");
                }
            }

            NodeLive.Progress sum = NodeLive.Sum(nodes, status); // 总进度
            if (sum.Passed + sum.Failed + sum.Queued + sum.Active + sum.Untested != nodes.Count)
            {
                broken.Add("总数不守恒");
            }

            if (sum.Done < 0 || sum.Done > sum.Total)
            {
                broken.Add("进度越界");
            }

            if (broken.Count > 0)
            {
                bad++;
                example = example.Length > 0 ? example : $"第 {round} 轮：{string.Join("、", broken)}";
            }
        }

        check("完整检测：3000 组随机输入下 5 步 + 7 项、没过必有原因、通过必全绿、检测中说第几步、计数守恒、进度不越界", bad == 0, example);

        // 具体场景：AirLock 节点纯净度不够
        JsonObject failed = new()
        {
            ["id"] = "us1", ["name"] = "US 1",
            ["check"] = new JsonObject
            {
                ["state"] = "failed", ["reason"] = "纯净度不够",
                ["items"] = new JsonArray(
                    new JsonObject { ["id"] = "score", ["state"] = "fail", ["evidence"] = "45", ["need"] = "≥ 70" },
                    new JsonObject { ["id"] = "timezone", ["state"] = "fail", ["evidence"] = "Asia/Shanghai", ["need"] = "America/Los_Angeles" }),
            },
        };
        NodeLive.Row row1 = NodeLive.Of(failed, null); // 没过
        check("完整检测：没过的原因写出哪一项、实测和要求、还有几项", row1.Note == "纯净度：实测 45　·　要求 ≥ 70（另有 1 项没过）", row1.Note);
        JsonObject status1 = new() { ["running"] = true, ["done"] = 1, ["total"] = 3, ["queued"] = new JsonArray("q"), ["active"] = new JsonArray("us1"),
            ["live"] = new JsonObject { ["us1"] = new JsonObject { ["attempt"] = 2, ["steps"] = new JsonArray(new JsonObject { ["id"] = "rules", ["state"] = "ok" }, new JsonObject { ["id"] = "nic", ["state"] = "running" }) } } };
        NodeLive.Row row2 = NodeLive.Of(failed, status1); // 重测中
        check("完整检测：重测时显示第几步、第几次，不显示旧结论", row2.Phase == NodeLive.Running && row2.Word == "检测中 · 第 2/5 步（第 2 次）" && row2.Note.StartsWith("物理网卡"), row2.Word + "|" + row2.Note);
        NodeLive.Row row3 = NodeLive.Of(new JsonObject { ["id"] = "q" }, status1); // 排队
        check("完整检测：排队的节点显示排队中", row3.Phase == NodeLive.Queued && row3.Word == "排队中" && row3.Note == "等前面的节点测完", row3.Word + "|" + row3.Note);
        status1["waiting"] = "最多同时打开 2 个工作区";
        NodeLive.Row row4 = NodeLive.Of(new JsonObject { ["id"] = "q" }, status1); // 槽位满，排队卡住
        check("完整检测：排队卡住时写出 Guard 给的原因", row4.Note.Contains("最多同时打开 2 个工作区") && row4.Note.Contains("自动接着测"), row4.Note);
        JsonObject cut = new()
        {
            ["id"] = "cut",
            ["check"] = new JsonObject
            {
                ["state"] = "failed", ["reason"] = "检测没通过：请求没发出去（节点线路中断）",
                ["steps"] = new JsonArray(new JsonObject { ["id"] = "rules", ["state"] = "ok" }, new JsonObject { ["id"] = "exit", ["state"] = "fail", ["detail"] = "请求没发出去（节点线路中断）" }, new JsonObject { ["id"] = "claude", ["state"] = "pending" }),
            },
        };
        NodeLive.Row row5 = NodeLive.Of(cut, null); // 出口就断了
        check("完整检测：七项之前就卡住时，原因写卡在哪一步和 Guard 的说明", row5.Note == "出口核对：请求没发出去（节点线路中断）", row5.Note);
        Random rnd = new(20261212); // 实测里已带要求时不重复写要求
        string[] evid = ["", "45", "45 分（要求 ≥ 80）", "Asia/Shanghai", "泄露（要求 不泄露）"];
        string[] needs = ["", "≥ 80 分", "不泄露"];
        bool once = true;
        for (int i = 0; i < 500; i++)
        {
            string ev = evid[rnd.Next(evid.Length)], nd = needs[rnd.Next(needs.Length)]; // 随机组合
            string m = NetCheckView.Measure(ev, nd); // 说明
            int times = (m.Length - m.Replace("要求", "").Length) / 2; // “要求”出现几次
            once &= times <= 1 && (ev.Length == 0 || m.Contains(ev));
        }

        check("完整检测：实测·要求说明里“要求”最多一次、实测原文不丢", once, "");
        NodeLive.Progress sum1 = NodeLive.Sum([failed, new JsonObject { ["id"] = "q" }], null); // 没在测
        check("完整检测：不在测时进度为 0/0，没过 1、待测 1", !sum1.Running && sum1.Total == 0 && sum1.Failed == 1 && sum1.Untested == 1, sum1.ToString());
    }
}
