// Migration.cs — 从 AirLock 迁移（05 §6.1、§6.4）：只读预览 → 确认写入 → 读回核对 → 清理；反代切换与回退包。
// AirLock 的文件只读：先读进内存算哈希，之后再读一次核对没变；不写、不启动 AirLock。

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>AirLock 迁移向导的 Guard 端。</summary>
internal sealed class Migration
{
    private const int TicketMinutes = 30; // 票据有效期
    private const long MaxZipBytes = 512L << 20; // 备份 zip 上限
    private const long MaxEntryBytes = 32L << 20; // zip 内单个文件上限
    private const string SubscriptionName = "sub:airlock"; // [内部名] 保管库里订阅的名字
    private const string LineSource = "airlock"; // 线路来源名
    private const string DefaultLanguage = "en-US"; // AirLock 的语言
    private const string DefaultTimezone = "America/Los_Angeles"; // AirLock 的时区
    private static readonly string[] HostFiles = ["config.json", "app-settings.json", "accounts-last.json"]; // 宿主上读的文件

    private readonly GuardCore core; // Guard 核心
    private readonly object gate = new(); // 票据锁
    private readonly Dictionary<string, Plan> plans = []; // 票据 → 预览计划（只在内存）

    /// <summary>创建。</summary>
    /// <param name="core">Guard 核心。</param>
    public Migration(GuardCore core) => this.core = core;

    /// <summary>只读预览。</summary>
    /// <param name="dir">AirLock 目录。</param>
    /// <param name="backup">备份 zip（空 = 最新 vm-*.zip）。</param>
    /// <returns>打码预览和票据。</returns>
    public JsonObject Preview(string dir, string? backup)
    {
        dir = Path.GetFullPath(dir);
        if (!File.Exists(Path.Combine(dir, "app-settings.json")))
        {
            throw new InvalidDataException("这个目录不像旧版的数据目录（没有 app-settings.json）");
        }

        backup = string.IsNullOrWhiteSpace(backup) ? LatestBackup(dir) : Path.GetFullPath(backup);
        Plan plan = new() { Ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(), Dir = dir, Backup = backup };
        Dictionary<string, byte[]> host = []; // 宿主文件内容
        foreach (string name in HostFiles)
        {
            string path = Path.Combine(dir, name); // 文件
            if (File.Exists(path))
            {
                host[name] = ReadSource(plan, path, MaxEntryBytes);
            }
        }

        JsonObject settings = ParseJson(host["app-settings.json"]).AsObject(); // 本机设置
        JsonObject last = host.TryGetValue("accounts-last.json", out byte[]? lastBytes) ? ParseJson(lastBytes).AsObject() : []; // 账号快照
        plan.SubscriptionUrl = settings["SubscriptionUrl"]?.GetValue<string>() is { Length: > 0 } sub ? sub.Trim() : null;
        Log.AddSecret(plan.SubscriptionUrl);
        JsonArray skipped = []; // 不迁的东西

        JsonArray stateAccounts = []; // 来宾账号表
        JsonArray discarded = []; // 废弃账号
        if (backup is not null)
        {
            byte[] zipBytes = ReadSource(plan, backup, MaxZipBytes); // 备份内容
            plan.BackupTime = BackupTime(backup);
            using ZipArchive zip = new(new MemoryStream(zipBytes), ZipArchiveMode.Read);
            stateAccounts = Entry(zip, "state/accounts.json") is { } a ? ParseJson(a).AsArray() : [];
            discarded = Entry(zip, "state/discarded.json") is { } d ? ParseJson(d).AsArray() : [];
            plan.Nodes = Entry(zip, "mihomo/nodes.json") is { } n ? ParseJson(n).AsArray() : [];
            foreach (ZipArchiveEntry entry in zip.Entries.Where(e => EntryPath(e).StartsWith("CPA/auths/", StringComparison.Ordinal)
                         && e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                JsonObject auth = ParseJson(ReadEntry(entry)).AsObject(); // 授权
                foreach (string field in new[] { "access_token", "refresh_token", "id_token" })
                {
                    Log.AddSecret(auth[field]?.GetValue<string>());
                }

                plan.Auths[EntryPath(entry)["CPA/auths/".Length..]] = auth;
            }
        }
        else
        {
            skipped.Add(Skip("账号表、节点、反代授权", "没找到 backups\\vm-*.zip，请先在 旧版里点「立即备份」"));
        }

        Dictionary<string, JsonObject> lastByEmail = (last["data"]?["accounts"] as JsonArray ?? [])
            .OfType<JsonObject>().Where(x => Text(x, "email") is { Length: > 0 })
            .GroupBy(x => Text(x, "email")!).ToDictionary(g => g.Key, g => g.First()); // 快照按邮箱
        JsonObject meta = settings["AccountMeta"] as JsonObject ?? []; // 付款信息
        HashSet<string> migrated = MigratedEmails(); // 已迁过的邮箱
        foreach (JsonObject account in stateAccounts.OfType<JsonObject>())
        {
            plan.Accounts.Add(Merge(account, lastByEmail.GetValueOrDefault(Text(account, "email") ?? ""), meta, false));
        }

        foreach (JsonObject account in discarded.OfType<JsonObject>())
        {
            plan.Accounts.Add(Merge(account, null, meta, true));
        }

        skipped.Add(Skip("保存的密码、扩展", "按 05 §2 不迁"));
        skipped.Add(Skip("浏览资料（Cookie 等）", "单独走「资料搬家」"));
        skipped.Add(Skip("来宾密码、CPA 管理 key、更新 key", "AirLite 不需要"));
        if (plan.Auths.Count > 0)
        {
            skipped.Add(Skip("反代授权", "本步不导入，等「反代切换」（要先停 旧版的反代）"));
        }

        plan.SourceUnchanged = SourceUnchanged(plan);
        if (!plan.SourceUnchanged)
        {
            throw new InvalidOperationException("读取期间 旧版的文件变了，请稍后重试");
        }

        lock (gate)
        {
            DropExpiredLocked();
            plans[plan.Ticket] = plan;
        }

        Log.Write($"迁移预览：账号 {plan.Accounts.Count}，节点 {plan.Nodes.Count}，授权 {plan.Auths.Count}，订阅 {(plan.SubscriptionUrl is null ? "无" : "有")}");
        return new JsonObject
        {
            ["ticket"] = plan.Ticket,
            ["expiresAt"] = plan.Created.AddMinutes(TicketMinutes).ToString("O"),
            ["source"] = new JsonObject
            {
                ["dir"] = dir,
                ["backup"] = backup,
                ["backupTime"] = plan.BackupTime?.ToString("O"),
                ["hashesOk"] = plan.SourceUnchanged,
                ["files"] = new JsonArray(plan.Hashes.Select(h => (JsonNode)new JsonObject
                {
                    ["name"] = Path.GetFileName(h.Key), ["sha256"] = h.Value,
                }).ToArray()),
            },
            ["subscription"] = new JsonObject
            {
                ["present"] = plan.SubscriptionUrl is not null,
                ["masked"] = plan.SubscriptionUrl is null ? null : Vault.Mask(plan.SubscriptionUrl),
            },
            ["nodes"] = new JsonArray(plan.Nodes.OfType<JsonObject>().Select(n => (JsonNode)new JsonObject
            {
                ["name"] = Text(n, "name"), ["type"] = Text(n, "type"),
            }).ToArray()),
            ["accounts"] = new JsonArray(plan.Accounts.Select(a =>
            {
                JsonObject view = a.DeepClone().AsObject(); // 给控制台看的
                view.Remove("proxyUrl");
                view["exists"] = migrated.Contains(Text(a, "email") ?? "");
                view["hasAuth"] = Text(a, "authFile") is { } file && plan.Auths.ContainsKey(file);
                return (JsonNode)view;
            }).ToArray()),
            ["auths"] = plan.Auths.Count,
            ["skipped"] = skipped,
        };
    }

    /// <summary>确认写入：订阅进保管库、节点进线路、每个账号建工作区；写完读回核对。</summary>
    /// <param name="ticket">预览票据。</param>
    /// <param name="emails">只迁这些邮箱（空 = 预览里所有未放弃的）。</param>
    /// <param name="parts">订阅、线路节点要不要一起写。</param>
    /// <param name="clientPid">发起方 PID（审计）。</param>
    /// <returns>逐项结果。</returns>
    public JsonObject Apply(string ticket, IReadOnlyCollection<string>? emails, ApplyParts parts, int clientPid)
    {
        Plan plan = Take(ticket);
        bool allOk = true; // 全部核对通过
        JsonObject vault = new() { ["name"] = SubscriptionName }; // 订阅结果
        if (!parts.Subscription)
        {
            vault["action"] = "off";
            vault["ok"] = true;
        }
        else if (plan.SubscriptionUrl is { } url)
        {
            bool same = core.Vault.Get(SubscriptionName) == url; // 已经写过
            if (!same)
            {
                core.Vault.Put(SubscriptionName, "subscription", url, "从旧版迁入的订阅链接", clientPid);
            }

            bool ok = core.Vault.Get(SubscriptionName) == url; // 读回核对
            vault["action"] = same ? "skipped" : "written";
            vault["ok"] = ok;
            allOk &= ok;
        }
        else
        {
            vault["action"] = "none";
            vault["ok"] = true;
        }

        Dictionary<string, string> nodeIds = []; // 节点名 → AirLite 节点 id
        JsonObject lines = new() { ["source"] = LineSource, ["action"] = parts.Nodes ? "none" : "off" }; // 线路结果
        if (parts.Nodes && plan.Nodes.Count > 0)
        {
            StringBuilder yaml = new("proxies:\n"); // Mihomo YAML（每个节点用 JSON 流式写法，YAML 能直接读）
            foreach (JsonNode? node in plan.Nodes)
            {
                yaml.Append("  - ").Append(node!.ToJsonString()).Append('\n');
            }

            JsonObject imported = core.Lines.Import(LineSource, null, yaml.ToString(), clientPid); // 导入结果
            string sourceId = imported["source"]!.GetValue<string>(); // 来源 id
            foreach (JsonObject n in core.Lines.List()["nodes"]!.AsArray().OfType<JsonObject>()
                         .Where(n => Text(n, "source") == sourceId))
            {
                nodeIds[Text(n, "name")!] = Text(n, "id")!;
            }

            JsonArray nodeChecks = []; // 逐个节点核对
            foreach (JsonObject source in plan.Nodes.OfType<JsonObject>())
            {
                string name = Text(source, "name") ?? ""; // 节点名
                bool ok = nodeIds.TryGetValue(name, out string? id) && SameNode(core.Lines.GetNode(id).Mihomo, source);
                nodeChecks.Add(new JsonObject { ["name"] = name, ["ok"] = ok });
                allOk &= ok;
            }

            lines["action"] = "written";
            lines["nodes"] = nodeIds.Count;
            lines["check"] = nodeChecks;
            lines["ok"] = nodeChecks.All(c => c!["ok"]!.GetValue<bool>());
        }

        HashSet<string> migrated = MigratedEmails(); // 已迁过的
        JsonArray workspaces = []; // 工作区结果
        foreach (JsonObject account in plan.Accounts)
        {
            string email = Text(account, "email") ?? ""; // 邮箱
            bool wanted = emails is { Count: > 0 } ? emails.Contains(email) : account["discarded"]?.GetValue<bool>() != true;
            if (!wanted)
            {
                continue;
            }

            if (migrated.Contains(email))
            {
                workspaces.Add(new JsonObject { ["email"] = email, ["action"] = "skipped", ["ok"] = true, ["why"] = "已迁过" });
                continue;
            }

            JsonObject result = CreateWorkspace(plan, account, nodeIds); // 建工作区并核对
            allOk &= result["ok"]!.GetValue<bool>();
            workspaces.Add(result);
            migrated.Add(email);
        }

        plan.SourceUnchanged = SourceUnchanged(plan);
        Log.Write($"迁移写入：工作区 {workspaces.Count}，节点 {nodeIds.Count}（{lines["action"]}），订阅 {vault["action"]}，核对 {(allOk ? "全部一致" : "有不一致")}");
        return new JsonObject
        {
            ["vault"] = vault,
            ["lines"] = lines,
            ["workspaces"] = workspaces,
            ["ok"] = allOk,
            ["sourceUnchanged"] = plan.SourceUnchanged,
        };
    }

    /// <summary>清理：丢掉票据和内存里的源数据，最后核对一次 AirLock 文件没变。</summary>
    /// <param name="ticket">票据。</param>
    /// <returns>结果。</returns>
    public JsonObject Discard(string ticket)
    {
        Plan? plan; // 计划
        lock (gate)
        {
            plans.Remove(ticket, out plan);
            DropExpiredLocked();
        }

        bool unchanged = plan is not null && SourceUnchanged(plan); // AirLock 文件没变
        plan?.Clear();
        return new JsonObject { ["discarded"] = plan is not null, ["sourceUnchanged"] = plan is null ? null : unchanged };
    }

    /// <summary>反代切换：把备份里的 CPA 授权导入反代，绑迁移来的工作区（05 §6.4）。</summary>
    /// <param name="ticket">停掉 AirLock 反代后重新备份、重新预览得到的票据。</param>
    /// <param name="clientKey">AirLock 的客户端 key（可空）。</param>
    /// <param name="clientPid">发起方 PID。</param>
    /// <returns>结果。</returns>
    public JsonObject RelayCutover(string ticket, string? clientKey, int clientPid)
    {
        Plan plan = Take(ticket);
        List<JsonObject> targets = MigratedWorkspaces(); // 迁移来的工作区
        DateTime? applied = targets.Select(w => DateTime.TryParse(Text(w["migration"], "appliedAt"), out DateTime t) ? t : (DateTime?)null)
            .Where(t => t is not null).Min(); // 第一次写入时间
        if (applied is null)
        {
            throw new InvalidOperationException("还没有迁移来的工作区，先做「确认写入」");
        }

        if (plan.BackupTime is null || plan.BackupTime <= applied)
        {
            throw new InvalidOperationException("这份备份早于迁移写入；请先在 旧版里关反代，再备份一次、重新预览");
        }

        JsonArray imported = []; // 已导入
        JsonArray missing = []; // 找不到工作区的授权
        foreach ((string file, JsonObject auth) in plan.Auths)
        {
            string email = Text(auth, "email") ?? ""; // 授权邮箱
            JsonObject? workspace = targets.FirstOrDefault(w => Text(w["migration"], "authFile") == file)
                ?? targets.FirstOrDefault(w => string.Equals(Text(w, "email"), email, StringComparison.OrdinalIgnoreCase)); // 目标工作区
            if (workspace is null)
            {
                missing.Add(new JsonObject { ["email"] = email, ["file"] = file });
                continue;
            }

            string id = Text(workspace, "id")!; // 工作区 id
            core.Relay.Import(id, email.Length > 0 ? email : Path.GetFileNameWithoutExtension(file), auth);
            core.Workspaces.Update(id, new JsonObject { ["relay"] = new JsonObject { ["enabled"] = true } }, core.IsOpen(id));
            imported.Add(new JsonObject { ["email"] = email, ["workspace"] = id });
        }

        if (clientKey is { Length: > 0 })
        {
            core.Vault.Put(RelayHost.ClientKeyName, "api-key", clientKey.Trim(), "反代客户端 key（从旧版迁入）", clientPid);
            Log.AddSecret(clientKey.Trim());
        }

        JsonArray bound = core.Relay.Status()["accounts"] as JsonArray ?? []; // 读回反代账号表
        bool ok = imported.All(i => bound.OfType<JsonObject>().Any(a => Text(a, "workspace") == Text(i, "workspace")))
            && (clientKey is not { Length: > 0 } || core.Vault.Get(RelayHost.ClientKeyName) == clientKey.Trim()); // 核对
        Log.Write($"反代切换：导入 {imported.Count}，没找到工作区 {missing.Count}，核对 {(ok ? "一致" : "不一致")}");
        return new JsonObject
        {
            ["imported"] = imported,
            ["missing"] = missing,
            ["clientKey"] = clientKey is { Length: > 0 },
            ["ok"] = ok && missing.Count == 0,
        };
    }

    /// <summary>回退包：当前授权按 AirLock 格式还原 proxy_url、timezone、disabled，打成 ALP1 包。</summary>
    /// <returns>{bundle(base64), key(base64), count, files}。</returns>
    public JsonObject RelayRollback()
    {
        Dictionary<string, JsonObject> byId = MigratedWorkspaces().ToDictionary(w => Text(w, "id")!); // 迁移来的工作区
        using MemoryStream buffer = new(); // zip 明文
        JsonArray files = []; // 包里的文件
        using (ZipArchive zip = new(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, string workspaceId, JsonObject auth) in core.Relay.ExportAuths())
            {
                if (!byId.TryGetValue(workspaceId, out JsonObject? workspace))
                {
                    continue;
                }

                JsonNode? migration = workspace["migration"]; // 迁移记录
                auth["proxy_url"] = Text(migration, "proxyUrl");
                auth["timezone"] = Text(migration, "timezone") ?? DefaultTimezone;
                auth["disabled"] = migration?["disabled"]?.GetValue<bool>() ?? false;
                string file = Text(migration, "authFile") ?? name + ".json"; // AirLock 里的文件名
                using (Stream stream = zip.CreateEntry("auths/" + Path.GetFileName(file)).Open())
                {
                    stream.Write(Encoding.UTF8.GetBytes(auth.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })));
                }

                files.Add(Path.GetFileName(file));
            }
        }

        byte[] plain = buffer.ToArray(); // 明文
        byte[] key = RandomNumberGenerator.GetBytes(32); // 一次性 K
        try
        {
            byte[] sealedBundle = ProfileBundle.Seal(plain, key); // 密文
            Log.Write($"反代回退包：{files.Count} 个授权");
            return new JsonObject
            {
                ["bundle"] = Convert.ToBase64String(sealedBundle),
                ["key"] = Convert.ToBase64String(key),
                ["count"] = files.Count,
                ["files"] = files,
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(buffer.GetBuffer());
        }
    }

    /// <summary>为一个账号建工作区、写迁移记录，再读回逐项核对。</summary>
    /// <param name="plan">计划。</param>
    /// <param name="account">合并后的账号。</param>
    /// <param name="nodeIds">节点名 → id。</param>
    /// <returns>结果。</returns>
    private JsonObject CreateWorkspace(Plan plan, JsonObject account, Dictionary<string, string> nodeIds)
    {
        string email = Text(account, "email") ?? ""; // 邮箱
        string? nodeId = nodeIds.GetValueOrDefault(Text(account, "node") ?? ""); // 节点 id
        bool draft = account["draft"]?.GetValue<bool>() == true; // 草稿
        bool discarded = account["discarded"]?.GetValue<bool>() == true; // 已放弃
        JsonObject billing = account["billing"]?.DeepClone().AsObject() ?? []; // 付款信息
        JsonArray tags = ["airlock"]; // 标签
        if (draft)
        {
            tags.Add("draft");
        }

        JsonObject request = new()
        {
            ["name"] = email.Length > 40 ? email[..40] : email.Length > 0 ? email : "旧版账号",
            ["note"] = $"从旧版迁入（端口 {account["port"]}）",
            ["tags"] = tags,
            ["email"] = email,
            ["nodeId"] = nodeId,
            ["exitPolicy"] = core.Settings.ExitPolicy,
            ["language"] = DefaultLanguage,
            ["timezone"] = DefaultTimezone,
            ["homeUrl"] = "https://claude.ai/",
            ["relay"] = new JsonObject
            {
                ["enabled"] = false, // 反代切换前不开（05 §4 第一段）
                ["stop5h"] = Percent(account["stop5h"], 90),
                ["stop7d"] = Percent(account["stop7d"], 95),
            },
            ["billing"] = billing,
        }; // 新建请求
        string? authFile = Text(account, "authFile"); // 授权文件名
        JsonObject? auth = authFile is null ? null : plan.Auths.GetValueOrDefault(authFile); // 授权（只取非机密字段）
        JsonObject migration = new()
        {
            ["source"] = "airlock",
            ["port"] = account["port"]?.DeepClone(),
            ["authFile"] = authFile,
            ["proxyUrl"] = Text(auth, "proxy_url"),
            ["timezone"] = Text(auth, "timezone"),
            ["disabled"] = auth?["disabled"]?.GetValue<bool>() ?? false,
            ["paused"] = account["paused"]?.DeepClone(),
            ["manualOff"] = account["manualOff"]?.DeepClone(),
            ["backup"] = Path.GetFileName(plan.Backup),
            ["appliedAt"] = DateTime.Now.ToString("O"),
        }; // 迁移记录
        string id = Text(core.Workspaces.Create(request, core.Settings.Get()), "id")!; // 新工作区
        string? ip = discarded ? null : Text(account, "ip"); // 期望出口
        core.Workspaces.SetMigrated(id, ip, discarded, migration);

        JsonObject saved = core.Workspaces.Get(id); // 读回
        JsonArray checks = [];
        void Check(string field, string? expected, string? actual) => checks.Add(new JsonObject { ["field"] = field, ["ok"] = expected == actual });
        Check("email", email, Text(saved, "email"));
        Check("node", nodeId, Text(saved, "nodeId")); // 没节点可绑（跳过节点、或旧版节点表里没有）时两边都是 null
        Check("exitPolicy", core.Settings.ExitPolicy, Text(saved, "exitPolicy"));
        Check("expectedExit", ip, Text(saved["expectedExit"], "ip"));
        Check("language", DefaultLanguage, Text(saved, "language"));
        Check("timezone", DefaultTimezone, Text(saved, "timezone"));
        Check("stop5h", request["relay"]!["stop5h"]!.ToJsonString(), saved["relay"]?["stop5h"]?.ToJsonString());
        Check("stop7d", request["relay"]!["stop7d"]!.ToJsonString(), saved["relay"]?["stop7d"]?.ToJsonString());
        Check("billing", billing.ToJsonString(), saved["billing"]?.ToJsonString());
        Check("status", discarded ? "discarded" : "active", Text(saved, "status"));
        bool ok = checks.All(c => c!["ok"]!.GetValue<bool>()); // 全部一致
        return new JsonObject { ["email"] = email, ["id"] = id, ["action"] = "created", ["check"] = checks, ["ok"] = ok };
    }

    /// <summary>合并来宾账号表、宿主快照、付款信息。</summary>
    /// <param name="account">来宾账号（或废弃记录）。</param>
    /// <param name="last">宿主快照里的同一账号。</param>
    /// <param name="meta">AccountMeta。</param>
    /// <param name="discarded">是否废弃账号。</param>
    /// <returns>合并后的账号。</returns>
    private static JsonObject Merge(JsonObject account, JsonObject? last, JsonObject meta, bool discarded)
    {
        string email = Text(account, "email") ?? ""; // 邮箱
        JsonObject? info = meta[email] as JsonObject; // 付款信息
        JsonObject billing = new()
        {
            ["account"] = Text(info, "Google") ?? "",
            ["renewAt"] = Text(info, "RenewDate") ?? "",
            ["resets"] = info?["FullResets"]?.DeepClone() ?? 0,
            ["fableResets"] = info?["FableResets"]?.DeepClone() ?? 0,
            ["resetsExpireAt"] = DateText(Text(info, "FullResetExpire")),
            ["fableResetsExpireAt"] = DateText(Text(info, "FableResetExpire")),
        };
        return new JsonObject
        {
            ["email"] = email,
            ["node"] = Text(account, "node"),
            ["port"] = account["port"]?.DeepClone(),
            ["ip"] = Text(last, "ip"),
            ["status"] = discarded ? "discarded" : Text(last, "status") ?? "",
            ["stop5h"] = Percent(account["stop5h"], 90),
            ["stop7d"] = Percent(account["stop7d"], 95),
            ["paused"] = Text(account, "paused") is { Length: > 0 },
            ["manualOff"] = account["manualOff"]?.GetValue<bool>() == true,
            ["draft"] = account["draft"]?.GetValue<bool>() == true,
            ["discarded"] = discarded,
            ["billing"] = billing,
            ["authFile"] = Text(account, "file"),
        };
    }

    /// <summary>AirLock 的日期文本转 yyyy-MM-dd；空或认不出返回空串。</summary>
    /// <param name="text">原文。</param>
    /// <returns>yyyy-MM-dd 或空。</returns>
    private static string DateText(string? text) =>
        DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime date)
            ? date.ToString("yyyy-MM-dd") : "";

    /// <summary>节点核心字段一致（类型、地址、端口、名字）。</summary>
    private static bool SameNode(JsonObject saved, JsonObject source) =>
        new[] { "name", "type", "server", "port" }.All(k => saved[k]?.ToJsonString() == source[k]?.ToJsonString());

    /// <summary>已迁过的邮箱。</summary>
    private HashSet<string> MigratedEmails() =>
        MigratedWorkspaces().Select(w => Text(w, "email") ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>迁移来的工作区。</summary>
    private List<JsonObject> MigratedWorkspaces() =>
        core.Workspaces.List().OfType<JsonObject>().Where(w => Text(w["migration"], "source") == "airlock").ToList();

    /// <summary>取票据对应的计划。</summary>
    private Plan Take(string ticket)
    {
        lock (gate)
        {
            DropExpiredLocked();
            return plans.GetValueOrDefault(ticket) ?? throw new InvalidOperationException("预览已过期或不存在，请重新预览");
        }
    }

    /// <summary>丢掉过期票据（调用方持有 gate）。</summary>
    private void DropExpiredLocked()
    {
        foreach (string ticket in plans.Where(p => p.Value.Created.AddMinutes(TicketMinutes) < DateTime.Now).Select(p => p.Key).ToList())
        {
            plans[ticket].Clear();
            plans.Remove(ticket);
        }
    }

    /// <summary>只读读一个源文件，记下哈希。</summary>
    private static byte[] ReadSource(Plan plan, string path, long limit)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); // 只读打开
        if (stream.Length > limit)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} 太大");
        }

        byte[] bytes = new byte[stream.Length]; // 内容
        stream.ReadExactly(bytes);
        plan.Hashes[path] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return bytes;
    }

    /// <summary>再算一次哈希，核对 AirLock 文件没变。</summary>
    private static bool SourceUnchanged(Plan plan)
    {
        foreach ((string path, string hash) in plan.Hashes)
        {
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant() != hash)
                {
                    return false;
                }
            }
            catch (IOException)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>最新的 vm-*.zip。</summary>
    private static string? LatestBackup(string dir)
    {
        string folder = Path.Combine(dir, "backups"); // 备份目录
        return Directory.Exists(folder)
            ? Directory.GetFiles(folder, "vm-*.zip").OrderByDescending(f => f, StringComparer.Ordinal).FirstOrDefault()
            : null;
    }

    /// <summary>备份时间：文件名 vm-yyyyMMdd-HHmmss，读不出就用修改时间。</summary>
    private static DateTime BackupTime(string path)
    {
        string stem = Path.GetFileNameWithoutExtension(path); // 文件名
        return stem.Length >= 18 && DateTime.TryParseExact(stem[^15..], "yyyyMMdd-HHmmss", null,
            System.Globalization.DateTimeStyles.AssumeLocal, out DateTime time) ? time : File.GetLastWriteTime(path);
    }

    /// <summary>读 zip 里的一个文件（没有返回 null）。按统一成 / 的路径找。</summary>
    private static byte[]? Entry(ZipArchive zip, string name) =>
        zip.Entries.FirstOrDefault(e => EntryPath(e) == name) is { } entry ? ReadEntry(entry) : null;

    /// <summary>条目路径统一用 /：AirLock 的备份 zip 条目名用的是反斜杠（state\accounts.json）。</summary>
    private static string EntryPath(ZipArchiveEntry entry) => entry.FullName.Replace('\\', '/');

    /// <summary>读 zip 条目（限大小）。</summary>
    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxEntryBytes)
        {
            throw new InvalidDataException($"备份里的 {entry.FullName} 太大");
        }

        using Stream stream = entry.Open();
        using MemoryStream buffer = new();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>解析 JSON（去掉 UTF-8 BOM）。</summary>
    private static JsonNode ParseJson(byte[] bytes)
    {
        ReadOnlySpan<byte> span = bytes; // 内容
        if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            span = span[3..];
        }

        return JsonNode.Parse(span) ?? throw new InvalidDataException("JSON 为空");
    }

    /// <summary>取字符串字段（不是字符串返回 null）。</summary>
    private static string? Text(JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    /// <summary>阈值：AirLock 里可能是数字或字符串，非法时用默认值。</summary>
    private static int Percent(JsonNode? node, int fallback)
    {
        int value = node is JsonValue v ? v.TryGetValue(out int i) ? i : int.TryParse(v.ToString(), out int p) ? p : fallback : fallback; // 值
        return value is >= 1 and <= 100 ? value : fallback;
    }

    /// <summary>一条“不迁”说明。</summary>
    private static JsonObject Skip(string what, string why) => new() { ["what"] = what, ["why"] = why };

    /// <summary>确认写入时要不要带上订阅、线路节点（缺省都带，和加开关前一样）。</summary>
    /// <param name="Subscription">订阅链接写进保管库。</param>
    /// <param name="Nodes">节点导成线路（不导时工作区不绑线路，留给用户自己选）。</param>
    public readonly record struct ApplyParts(bool Subscription, bool Nodes)
    {
        /// <summary>从 migrate.apply 请求里读 skipSubscription、skipNodes：没写算不跳过；写了必须是 true/false。</summary>
        /// <param name="request">请求。</param>
        /// <returns>要写的部分。</returns>
        public static ApplyParts From(JsonObject request) => new(!SkipFlag(request, "skipSubscription"), !SkipFlag(request, "skipNodes"));

        /// <summary>读一个跳过开关。</summary>
        /// <param name="request">请求。</param>
        /// <param name="key">键。</param>
        /// <returns>要跳过。</returns>
        private static bool SkipFlag(JsonObject request, string key) => request[key] switch
        {
            null => false,
            JsonValue v when v.TryGetValue(out bool flag) => flag,
            _ => throw new InvalidDataException($"{key} 只能是 true 或 false"),
        };
    }

    /// <summary>一次预览的计划（只在内存）。</summary>
    private sealed class Plan
    {
        public string Ticket { get; init; } = ""; // 票据
        public DateTime Created { get; } = DateTime.Now; // 创建时间
        public string Dir { get; init; } = ""; // AirLock 目录
        public string? Backup { get; init; } // 备份 zip
        public DateTime? BackupTime { get; set; } // 备份时间
        public Dictionary<string, string> Hashes { get; } = []; // 源文件 → SHA-256
        public string? SubscriptionUrl { get; set; } // 订阅链接
        public JsonArray Nodes { get; set; } = []; // 节点定义
        public List<JsonObject> Accounts { get; } = []; // 账号
        public Dictionary<string, JsonObject> Auths { get; } = []; // 授权文件名 → 授权
        public bool SourceUnchanged { get; set; } // 源文件没变

        /// <summary>丢掉内存里的源数据（字符串无法清零，只去掉引用）。</summary>
        public void Clear()
        {
            SubscriptionUrl = null;
            Nodes = [];
            Accounts.Clear();
            Auths.Clear();
        }
    }
}
