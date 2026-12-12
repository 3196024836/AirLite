using System.Text.Json.Nodes;
using Airlite.Guard;
using Airlite.Guard.Wfp;

namespace Airlite.GuardUnit;

internal static class Release071Tests
{
    private static void CheckLegacyPolicies(string root, Action<string, bool> check)
    {
        void Upgrade(string name, string oldDefault, string expected, params string[] modes)
        {
            string dir = Path.Combine(root, name);
            WorkspaceStore old = new(dir);
            JsonObject settings = new() { ["defaultExitPolicy"] = oldDefault, ["subscriptionRefreshHours"] = 17 };
            File.WriteAllText(Path.Combine(dir, "settings.json"), settings.ToJsonString());
            JsonArray items = [];
            foreach (string mode in modes)
            {
                JsonObject account = old.Create(new JsonObject { ["name"] = "旧账号" + items.Count });
                account["exitPolicy"] = mode;
                string file = Path.Combine(old.ConfigDirectoryOf(account["id"]!.ToString()), "workspace.json");
                File.WriteAllText(file, account.ToJsonString());
                items.Add(new JsonObject { ["workspace"] = account });
            }

            GuardPolicy policy = new() { DataDir = dir };
            GuardCore Boot() => new(policy, false, false, PortPlan.For(policy, service: false));
            string manual = expected == "fixed-ip" ? "variable" : "fixed-ip";
            using (GuardCore core = Boot())
            {
                check("首次启动按原账号合并：" + name, core.Settings.ExitPolicy == expected &&
                    core.Workspaces.List().Count == modes.Length &&
                    core.Workspaces.List().All(w => w!["exitPolicy"]!.ToString() == expected) &&
                    core.Settings.Get()["subscriptionRefreshHours"]!.GetValue<int>() == 17);
                core.Settings.Set(new JsonObject { ["defaultExitPolicy"] = manual });
            }
            using (GuardCore next = Boot())
            {
                check("手动切换重启不回退：" + name, next.Settings.ExitPolicy == manual);
                JsonObject backup = new() { ["format"] = "airlite-backup/1", ["workspaces"] = items, ["settings"] = settings };
                check("旧备份合并：" + name, Backup.Check(backup).Settings["defaultExitPolicy"]!.ToString() == expected);
                backup["settings"] = next.Settings.Get();
                check("新版备份保留用户改选：" + name, Backup.Check(backup).Settings["defaultExitPolicy"]!.ToString() == manual);
            }
        }

        Upgrade("mixed-country", "fixed-ip", "variable", "fixed-ip", "same-country");
        Upgrade("mixed-asn", "fixed-ip", "variable", "same-asn", "fixed-ip");
        Upgrade("fixed", "same-country", "fixed-ip", "fixed-ip", "fixed-ip");
        Upgrade("empty", "fixed-ip", "fixed-ip");
    }

    public static void Run(Action<string, bool> Check, bool includeRemoval = false)
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads", "airlite-071-check", "logic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        if (includeRemoval)
        {
            Log.Init(Path.Combine(root, "logs"));
            LineTests.SourceRemoval(Check, root);
        }
        CheckLegacyPolicies(root, Check);
        SettingsStore settings = new(root, new PortPlan(PortPlan.DevEntrance, PortPlan.DevRelayPort, []));
        WorkspaceStore store = new(root) { ExitMode = () => settings.ExitPolicy };
        JsonObject acc = store.Create(new JsonObject { ["name"] = "本地测试", ["exitPolicy"] = "fixed-ip" }, settings.Get());
        string id = acc["id"]!.ToString();
        Check("新装默认可变，账号不能覆盖全局", acc["exitPolicy"]!.ToString() == "variable");
        store.Bind(id, new("192.0.2.1", "US", "AS1", "test"));
        ExitInfo rotated = new("192.0.2.2", "JP", "AS2", "test");
        foreach (string mode in new[] { "fixed-ip", "variable" })
        {
            settings.Set(new JsonObject { ["defaultExitPolicy"] = mode });
            JsonObject loaded = store.Get(id);
            Check("旧账号立即同步全局 " + mode, loaded["exitPolicy"]!.ToString() == mode &&
                store.List().Single()!["exitPolicy"]!.ToString() == mode && loaded["expectedExit"]!["ip"]!.ToString() == "192.0.2.1");
            Check("已绑定账号换出口：" + mode, WorkspaceStore.DecideExit(loaded, rotated).Verdict ==
                (mode == "fixed-ip" ? WorkspaceStore.ExitVerdict.Lock : WorkspaceStore.ExitVerdict.Pass));
        }
        bool invalid = false;
        try { settings.Set(new JsonObject { ["defaultExitPolicy"] = "unknown" }); }
        catch (InvalidDataException) { invalid = true; }
        Check("拒绝未知策略且保留原值", invalid && settings.ExitPolicy == "variable");
        string? blocker = GuardCore.EnableBlocker(acc, new HashSet<string>(), false);
        Check("未关联不是网页登录失败", GuardCore.AccountLight(acc, false, blocker, false, false, true) is ("yellow", "login", _));
        acc["claudeLast"] = new JsonObject { ["passed"] = false };
        Check("检测失败优先于未关联", GuardCore.AccountLight(acc, false, blocker, false, false, true) is ("red", "recheck", _));
        Check("重测期间不能沿用绿灯", GuardCore.AccountLight(acc, true, null, false, true, true).Light == "yellow");
        Check("安全事件优先于重测", GuardCore.AccountLight(acc, true, null, true, true, true) is ("red", "ack", _));

        WfpRules Rules(int count) => new(new GuardPolicy
        {
            Reservations = [new PortReservation(ProgramRole.Mihomo, 6900, 6949)],
            Programs = Enumerable.Range(0, count + 1).SelectMany(slot => new[]
            {
                new ManagedProgram(ProgramRole.Browser, Path.Combine(root, slot.ToString(), "msedgewebview2.exe"), null, slot),
                new ManagedProgram(ProgramRole.Mihomo, Path.Combine(root, slot.ToString(), "mihomo.exe"), null, slot),
            }).ToList(),
        });
        var all = Rules(8).Specs;
        Check("八槽规则标识唯一", all.Select(s => s.Key).Distinct().Count() == all.Count && all.Select(s => s.Name).Distinct().Count() == all.Count);
        Check("扩容不替换原有规则", Rules(1).Specs.All(s => all.Any(t => s.Key == t.Key && s.Flags == t.Flags && s.Layer == t.Layer && s.Permit == t.Permit)));
        Check("旧国家和 ASN 模式迁移到可变，固定不变", SettingsStore.NormalizePolicy("same-country") == "variable"
            && SettingsStore.NormalizePolicy("same-asn") == "variable" && SettingsStore.NormalizePolicy("fixed-ip") == "fixed-ip");
        JsonObject sample = new() { ["state"] = "passed", ["exit"] = new JsonObject { ["ip"] = "192.0.2.1" } };
        Check("原通过记录缺稳定性采样，固定模式不可用", LineStore.CheckForMode(sample, "fixed-ip")["state"]!.ToString() == "pending");
        Check("原通过记录可变模式仍有效", LineStore.CheckForMode(sample, "variable")["state"]!.ToString() == "passed");
        sample["stableIp"] = true;
        Check("有稳定性证据才可选固定", LineStore.CheckForMode(sample, "fixed-ip")["state"]!.ToString() == "passed");
        sample["state"] = "failed";
        sample["unstable"] = true;
        Check("不稳定节点固定失败，切为可变需完整检测而不冒充通过", LineStore.CheckForMode(sample, "fixed-ip")["state"]!.ToString() == "failed"
            && LineStore.CheckForMode(sample, "variable")["state"]!.ToString() == "pending");
        bool rejected = false;
        try { ExitChecker.RequireStable("192.0.2.1", "192.0.2.2"); }
        catch (ExitMismatchException) { rejected = true; }
        Check("固定模式第三次请求 IP 变化即拒绝", rejected);
        ExitInfo candidate = new("192.0.2.2", "US", "AS1", "test");
        JsonObject locked = new() { ["exitPolicy"] = "fixed-ip", ["expectedExit"] = new JsonObject { ["ip"] = "192.0.2.1" } };
        Check("固定 IP 未确认仍拒绝", WorkspaceStore.DecideExit(locked, candidate).Verdict == WorkspaceStore.ExitVerdict.Lock);
        Check("确认只允许复检同一个出口，不提前落盘", WorkspaceStore.DecideExit(locked, candidate, candidate).Verdict == WorkspaceStore.ExitVerdict.Rebind
            && locked["expectedExit"]!["ip"]!.GetValue<string>() == "192.0.2.1");
        Check("确认后再次变化仍拒绝", new[] { candidate with { Ip = "192.0.2.3" }, candidate with { Country = "CA" }, candidate with { Asn = "AS2" } }
            .All(changed => WorkspaceStore.DecideExit(locked, changed, candidate).Verdict == WorkspaceStore.ExitVerdict.Lock));

    }
}
