using System.Text.Json.Nodes;

using AirLite.Gui;

/// <summary>账号「网络检测」显示逻辑的属性测试：随机的会话和上次结果下，不变量恒成立。</summary>
internal static class NetCheckTests
{
    /// <summary>跑全部检查。</summary>
    /// <param name="check">登记一项检查（名字、是否通过、失败说明）。</param>
    public static void Run(Action<string, bool, string> check)
    {
        string[] stepStates = ["ok", "running", "fail", "undetermined", "wait", "", "bogus"]; // 步骤状态（含脏值）
        string[] itemStates = ["ok", "fail", "unknown", "pending", "", "bogus"]; // 七项状态（含脏值）
        string[] sessionStates = ["Verifying", "Checking", "Open", "Locked", ""]; // 会话状态
        Random random = new(20261212); // 固定种子，失败可复现
        T Pick<T>(T[] from) => from[random.Next(from.Length)];
        JsonArray Steps() => new(NetCheckView.BaseSteps.Where(_ => random.Next(5) > 0)
            .Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["state"] = Pick(stepStates), ["detail"] = "d" }).ToArray()); // 随机缺步
        JsonArray Items() => new(NetCheckView.ClaudeItems.Where(_ => random.Next(5) > 0)
            .Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["state"] = Pick(itemStates), ["evidence"] = random.Next(2) == 0 ? "" : "e", ["need"] = random.Next(2) == 0 ? "" : "n" }).ToArray());

        int bad = 0; // 反例数
        string example = ""; // 第一个反例
        for (int round = 0; round < 5000; round++)
        {
            JsonObject? last = random.Next(4) == 0 ? null : new JsonObject
            {
                ["passed"] = random.Next(3) switch { 0 => true, 1 => false, _ => null },
                ["items"] = Items(), ["summary"] = "s",
                ["steps"] = random.Next(3) == 0 ? null : Steps(),
            }; // 上次结果（旧记录没有 steps）
            JsonObject? ready = random.Next(6) == 0 ? null : new JsonObject { ["claudeChecking"] = random.Next(4) == 0, ["claudeLast"] = last };
            JsonObject? session = random.Next(2) == 0 ? null : new JsonObject
            {
                ["state"] = Pick(sessionStates), ["steps"] = Steps(), ["claudeItems"] = Items(), ["reason"] = "r",
            };
            NetCheckView view = NetCheckView.Of(ready, session); // 被测
            string[] allowed = ["ok", "running", "fail", "undetermined", "wait", NetCheckView.Skip]; // 归一后的状态
            List<string> broken = []; // 本轮违反的不变量
            if (view.Steps.Length != 5 || view.Items.Length != 7)
            {
                broken.Add("行数");
            }

            if (view.Steps.Concat(view.Items).Any(r => !allowed.Contains(r.State)))
            {
                broken.Add("状态没归一");
            }

            if (view.Status == NetCheckView.Failed && view.Steps.Concat(view.Items).Any(r => r.State == "wait"))
            {
                broken.Add("检测已结束（没过）还有行写着等待");
            }

            if (view.Status != NetCheckView.Failed && view.Steps.Concat(view.Items).Any(r => r.State == NetCheckView.Skip))
            {
                broken.Add("没结束却有行写没测到");
            }

            if (view.Settled is < 0 or > 12)
            {
                broken.Add("计数越界");
            }

            if (view.Status == NetCheckView.Passed && view.Steps.Any(s => s.State != "ok"))
            {
                broken.Add("通过但有步骤没绿");
            }

            if (view.Status == NetCheckView.Running && view.Summary.Length == 0)
            {
                broken.Add("检测中没说在做哪步");
            }

            if (view.Items.Any(i => i.State == "fail" && i.Note.Length == 0))
            {
                broken.Add("没过的项没说原因");
            }

            if (view.Status != NetCheckView.Running && (session is null || session.S("state") is not ("Open" or "Locked" or "Verifying" or "Checking")) && last is not null && ready is not null && !ready.B("claudeChecking")
                && view.Status != (last["passed"] is JsonValue v ? v.GetValue<bool>() ? NetCheckView.Passed : NetCheckView.Failed : NetCheckView.Undetermined))
            {
                broken.Add("结论和 claudeLast.passed 不一致");
            }

            if (broken.Count > 0)
            {
                bad++;
                example = example.Length > 0 ? example : $"第 {round} 轮：{string.Join("、", broken)}；ready={ready?.ToJsonString()} session={session?.ToJsonString()}";
            }
        }

        check("网络检测：5000 组随机输入下 5 步 + 7 项、状态归一、计数 0..12、通过必全绿、没过必有原因、结论跟 claudeLast", bad == 0, example);

        // 具体场景
        JsonObject recorded = new()
        {
            ["claudeLast"] = new JsonObject
            {
                ["passed"] = false, ["summary"] = "纯净度不够",
                ["steps"] = new JsonArray(NetCheckView.BaseSteps.Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["state"] = s.Id == "claude" ? "running" : "ok", ["detail"] = s.Id == "claude" ? "正在打开检测页" : "" }).ToArray()),
                ["items"] = new JsonArray(new JsonObject { ["id"] = "score", ["state"] = "fail", ["evidence"] = "45", ["need"] = "≥ 70" }),
            },
        }; // Guard 记结果时 claude 步还在 running
        NetCheckView failed = NetCheckView.Of(recorded, null); // 没过
        check("网络检测：记下的 claude 步以结论为准（不会一直转圈）", failed.Steps[4].State == "fail" && failed.Status == NetCheckView.Failed, failed.Steps[4].State);
        check("网络检测：旧记录里 claude 步的「正在打开检测页」不再显示", failed.Steps[4].Note.Length == 0, failed.Steps[4].Note);
        check("网络检测：没过的项写出实测、要求和修法", failed.Items[1].Note.Contains("实测 45") && failed.Items[1].Note.Contains("要求 ≥ 70") && failed.Items[1].Note.Contains("换更干净的节点"), failed.Items[1].Note);
        check("网络检测：计数 = 4 步通过 + 1 步没过 + 1 项没过 = 6", failed.Settled == 6, failed.Settled.ToString());
        NetCheckView fresh = NetCheckView.Of(new JsonObject { ["claudeChecking"] = true, ["claudeLast"] = recorded["claudeLast"]!.DeepClone() }, null); // 刚点检测，会话还没起
        check("网络检测：刚开测不显示上次的旧结果", fresh.Status == NetCheckView.Running && fresh.Settled == 0, fresh.Settled.ToString());
        check("网络检测：从没测过是 None", NetCheckView.Of(new JsonObject(), null).Status == NetCheckView.None, "");
    }
}
