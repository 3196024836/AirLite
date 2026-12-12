using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>
/// 工作区（§3）分两处放：
/// 配置 Data\config\workspaces\&lt;id&gt;\：workspace.json、exit-history.jsonl（出口历史）。
/// Data\config 是私有目录（只有 SYSTEM 和 Guard 自身），普通用户进程改不了，只能经 Guard 管道修改（09 O1）。
/// 资料 Data\workspaces\&lt;id&gt;\：browser\（浏览器资料）、downloads\、mihomo\、events.jsonl（事件时间线，只用于展示），
/// 要给用户身份的浏览器和 Mihomo 读写。
/// 旧版把配置放在资料目录里：启动时一次性迁到配置目录，迁完记下标记；之后旧位置再出现的配置一律不认。
/// </summary>
internal sealed class WorkspaceStore
{
    private const string ConfigFile = "workspace.json"; // 配置文件名
    private const string HistoryFile = "exit-history.jsonl"; // 出口历史文件名
    private static readonly string[] Policies = ["fixed-ip", "variable"]; // 允许的出口策略
    private static readonly string[] TextFields = ["name", "color", "note", "email", "nodeId", "exitPolicy", "language", "timezone", "homeUrl"]; // 可改的文本字段

    private readonly string root; // Data\workspaces：资料（用户可写）
    private readonly string configRoot; // Data\config\workspaces：配置（只有 SYSTEM 和 Guard）
    private readonly object sync = new(); // 读写互斥

    internal Func<string>? ExitMode { get; init; }

    /// <summary>创建工作区库：建好私有配置目录，迁移旧位置的配置。</summary>
    /// <param name="dataDir">数据根目录。</param>
    public WorkspaceStore(string dataDir)
    {
        root = Path.Combine(dataDir, "workspaces");
        Directory.CreateDirectory(root);
        string config = Path.Combine(dataDir, "config"); // 私有配置根
        SecureStore.EnsurePrivateDirectory(config);
        configRoot = Path.Combine(config, "workspaces");
        Directory.CreateDirectory(configRoot);
        MigrateLegacy(Path.Combine(config, "workspaces.migrated"));
    }

    /// <summary>工作区资料目录（browser\、downloads\、mihomo\，用户可写）。</summary>
    /// <param name="id">工作区 id。</param>
    /// <returns>路径。</returns>
    public string DirectoryOf(string id)
    {
        ValidateId(id);
        return Path.Combine(root, id);
    }

    /// <summary>工作区配置目录（workspace.json、出口历史；只有 SYSTEM 和 Guard 能写）。</summary>
    /// <param name="id">工作区 id。</param>
    /// <returns>路径。</returns>
    public string ConfigDirectoryOf(string id)
    {
        ValidateId(id);
        return Path.Combine(configRoot, id);
    }

    /// <summary>
    /// 旧版配置（资料目录里的 workspace.json 和出口历史）一次性迁到配置目录。
    /// 只认 id 合法、内容能通过校验、且 id 和目录名一致的；不合格的原地留着、不加载、记日志。
    /// 迁完写标记：之后旧位置再出现的配置（同用户程序后放的）一律不认，只记日志。
    /// </summary>
    /// <param name="marker">迁移完成标记（在私有目录里）。</param>
    private void MigrateLegacy(string marker)
    {
        bool done = File.Exists(marker); // 已迁过
        foreach (string folder in Directory.EnumerateDirectories(root).Order())
        {
            string legacy = Path.Combine(folder, ConfigFile); // 旧位置的配置
            if (!File.Exists(legacy))
            {
                continue;
            }

            if (done)
            {
                Log.Write($"忽略旧位置的工作区配置（迁移已完成，旧位置的文件不再认）：{legacy}");
                continue;
            }

            string id = Path.GetFileName(folder); // 目录名即 id
            try
            {
                ValidateId(id);
                byte[] bytes = File.ReadAllBytes(legacy); // 原样内容
                JsonObject workspace = JsonNode.Parse(bytes)?.AsObject() ?? throw new InvalidDataException("不是 JSON 对象"); // 配置
                if (workspace["id"]?.GetValue<string>() != id)
                {
                    throw new InvalidDataException("配置里的 id 和目录名不一致");
                }

                Validate(Upgrade(workspace));
                string target = ConfigDirectoryOf(id); // 新位置
                Directory.CreateDirectory(target);
                string history = Path.Combine(folder, HistoryFile); // 旧出口历史
                if (File.Exists(history))
                {
                    SecureStore.WriteAtomic(Path.Combine(target, HistoryFile), File.ReadAllBytes(history));
                    File.Delete(history);
                }

                SecureStore.WriteAtomic(Path.Combine(target, ConfigFile), bytes);
                File.Delete(legacy);
                Log.Write($"工作区配置已迁到受保护目录：{id}");
            }
            catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException
                or InvalidOperationException or FormatException or ArgumentException)
            {
                Log.Write($"旧位置的工作区配置不合格，未迁移也不加载（原地保留）：{legacy}：{error.Message}");
            }
        }

        if (!done)
        {
            SecureStore.WriteAtomic(marker, Encoding.UTF8.GetBytes(DateTime.Now.ToString("O")));
        }
    }

    /// <summary>新建工作区。</summary>
    /// <param name="request">字段：见 docs\07-管道接口.md 的 WorkspaceConfig；没给的用默认值。</param>
    /// <param name="defaults">默认设置（出口策略、额度阈值），可空。</param>
    /// <returns>新工作区。</returns>
    public JsonObject Create(JsonObject request, JsonObject? defaults = null)
    {
        string id = "ws-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant(); // 新 id
        JsonObject workspace = new()
        {
            ["id"] = id,
            ["name"] = request["name"]?.GetValue<string>()?.Trim() ?? throw new InvalidDataException("缺少 name"),
            ["color"] = request["color"]?.GetValue<string>() ?? "#4F8EF7",
            ["note"] = request["note"]?.GetValue<string>() ?? "",
            ["tags"] = request["tags"]?.DeepClone() ?? new JsonArray(),
            ["email"] = request["email"]?.GetValue<string>() ?? "",
            ["nodeId"] = request["nodeId"]?.GetValue<string>(),
            ["exitPolicy"] = ExitMode?.Invoke() ?? SettingsStore.NormalizePolicy(defaults?["defaultExitPolicy"]?.GetValue<string>() ?? request["exitPolicy"]?.GetValue<string>()),
            ["expectedExit"] = null,
            ["language"] = request["language"]?.GetValue<string>(),
            ["timezone"] = request["timezone"]?.GetValue<string>(),
            ["homeUrl"] = request["homeUrl"]?.GetValue<string>() ?? "about:blank",
            ["relay"] = new JsonObject
            {
                ["enabled"] = request["relay"]?["enabled"]?.GetValue<bool>() ?? false,
                ["stop5h"] = request["relay"]?["stop5h"]?.GetValue<int>() ?? defaults?["defaultStop5h"]?.GetValue<int>() ?? 90,
                ["stop7d"] = request["relay"]?["stop7d"]?.GetValue<int>() ?? defaults?["defaultStop7d"]?.GetValue<int>() ?? 95,
            },
            ["billing"] = request["billing"]?.DeepClone() ?? new JsonObject { ["account"] = "", ["renewAt"] = "", ["resets"] = 0, ["resetsExpireAt"] = "", ["fableResetsExpireAt"] = "" },
            ["status"] = "active",
            ["enabled"] = false, // 新账号先关着：登录、授权反代、检测通过后再开
            ["enabledBy"] = "auto",
            ["discardedAt"] = null,
            ["createdAt"] = DateTime.Now.ToString("O"),
        }; // 工作区
        Validate(workspace);
        lock (sync)
        {
            Directory.CreateDirectory(Path.Combine(root, id, "browser"));
            Directory.CreateDirectory(Path.Combine(root, id, "downloads"));
            Directory.CreateDirectory(ConfigDirectoryOf(id));
            Save(workspace);
        }

        AppendEvent(id, "info", "新建工作区");
        return workspace;
    }

    /// <summary>修改工作区字段；换节点或换策略会清掉已绑定的出口（下次打开要重新确认）。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="changes">要改的字段。</param>
    /// <param name="isOpen">工作区是否打开中（打开时不许换节点、换策略）。</param>
    /// <returns>修改后的工作区。</returns>
    public JsonObject Update(string id, JsonObject changes, bool isOpen = false)
    {
        lock (sync)
        {
            JsonObject workspace = Get(id); // 原工作区
            List<string> changed = []; // 改了的字段
            foreach (string field in TextFields)
            {
                if (!changes.ContainsKey(field))
                {
                    continue;
                }

                string? value = changes[field]?.GetValue<string>(); // 新值
                if (field == "name")
                {
                    value = value?.Trim();
                }

                if (value == workspace[field]?.GetValue<string>())
                {
                    continue;
                }

                if (field is "nodeId" or "exitPolicy")
                {
                    if (isOpen)
                    {
                        throw new InvalidOperationException("工作区打开时不能换节点或出口策略，先关闭");
                    }

                    bool hadNode = workspace["nodeId"]?.GetValue<string>() is { Length: > 0 }; // 原来选过节点（第一次选不算换）
                    if (field == "nodeId" && hadNode && changes["confirmNodeChange"]?.GetValue<bool>() != true)
                    {
                        throw new InvalidOperationException("换节点要二次确认：出口 IP 一变，Claude 可能触发风控甚至封号");
                    }

                    workspace["expectedExit"] = null;
                    workspace.Remove("claudePassed"); // Claude 检测通过记录跟着出口绑定一起作废
                    if (workspace["enabled"]?.GetValue<bool>() == true)
                    {
                        workspace["enabled"] = false; // 换了出口：账号先停用，重新确认出口、检测通过后再开
                        workspace["enabledBy"] = "auto";
                        workspace["disabledReason"] = "换了节点或出口策略，要重新确认出口并通过检测";
                    }
                }

                workspace[field] = value;
                changed.Add(field);
            }

            if (changes["tags"] is JsonArray tags)
            {
                workspace["tags"] = tags.DeepClone();
                changed.Add("tags");
            }

            foreach (string group in new[] { "relay", "billing" })
            {
                if (changes[group] is not JsonObject patch)
                {
                    continue;
                }

                JsonObject target = workspace[group] as JsonObject ?? []; // 原分组
                foreach ((string key, JsonNode? value) in patch)
                {
                    target[key] = value?.DeepClone();
                }

                workspace[group] = target;
                changed.Add(group);
            }

            Validate(workspace);
            Save(workspace);
            if (changed.Count > 0)
            {
                bool rebound = changed.Contains("nodeId") || changed.Contains("exitPolicy"); // 是否清了绑定
                AppendEvent(id, "info", $"修改设置：{string.Join("、", changed.Select(FieldText))}"
                    + (rebound ? "（已清除出口绑定，下次打开要重新确认）" : ""));
            }

            return workspace;
        }
    }

    /// <summary>放弃（归档）或恢复工作区：只改状态，不删资料。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="discard">true 放弃，false 恢复。</param>
    /// <param name="isOpen">是否打开中（打开时不许放弃）。</param>
    /// <returns>修改后的工作区。</returns>
    public JsonObject SetDiscarded(string id, bool discard, bool isOpen)
    {
        if (discard && isOpen)
        {
            throw new InvalidOperationException("工作区还开着，先关闭再放弃");
        }

        lock (sync)
        {
            JsonObject workspace = Get(id); // 工作区
            workspace["status"] = discard ? "discarded" : "active";
            workspace["discardedAt"] = discard ? DateTime.Now.ToString("O") : null;
            Save(workspace);
            AppendEvent(id, discard ? "warn" : "info", discard ? "已放弃（资料保留，可恢复）" : "已恢复");
            return workspace;
        }
    }

    /// <summary>迁移来的工作区：写入期望出口、放弃状态和迁移记录（05 §6.1）。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="expectedIp">AirLock 记录的出口 IP（空 = 首次打开时再确认）。</param>
    /// <param name="discarded">是否放弃状态。</param>
    /// <param name="migration">迁移记录（回退用）。</param>
    /// <returns>修改后的工作区。</returns>
    public JsonObject SetMigrated(string id, string? expectedIp, bool discarded, JsonObject migration)
    {
        lock (sync)
        {
            JsonObject workspace = Get(id); // 工作区
            workspace["expectedExit"] = expectedIp is { Length: > 0 }
                ? new JsonObject { ["ip"] = expectedIp, ["source"] = "airlock", ["boundAt"] = DateTime.Now.ToString("O") }
                : null;
            workspace["status"] = discarded ? "discarded" : "active";
            workspace["discardedAt"] = discarded ? DateTime.Now.ToString("O") : null;
            workspace["migration"] = migration.DeepClone();
            Save(workspace);
            AppendEvent(id, "info", "从旧版迁入" + (expectedIp is { Length: > 0 } ? "，期望出口沿用旧版记录" : ""));
            return workspace;
        }
    }

    /// <summary>检查备份里的工作区配置能不能恢复（id 和字段合法）；不写任何东西。</summary>
    /// <param name="workspace">工作区配置（会被补默认字段，传副本）。</param>
    public static void CheckForRestore(JsonObject workspace)
    {
        ValidateId(workspace["id"]?.GetValue<string>() ?? throw new InvalidDataException("备份里的工作区缺少 id"));
        Validate(Upgrade(workspace));
    }

    /// <summary>从备份恢复一个工作区：同 id 覆盖配置和出口历史（不碰浏览资料、事件）。</summary>
    /// <param name="workspace">工作区配置。</param>
    /// <param name="history">exit-history.jsonl 内容（可空 = 不写）。</param>
    public void Restore(JsonObject workspace, string? history)
    {
        string id = workspace["id"]?.GetValue<string>() ?? throw new InvalidDataException("备份里的工作区缺少 id"); // 工作区 id
        Validate(Upgrade(workspace));
        workspace.Remove("claudePassed"); // 备份来的不沿用：只认本机 Guard 亲自判过的 Claude 检测
        lock (sync)
        {
            Directory.CreateDirectory(Path.Combine(DirectoryOf(id), "browser"));
            Directory.CreateDirectory(Path.Combine(DirectoryOf(id), "downloads"));
            Directory.CreateDirectory(ConfigDirectoryOf(id));
            Save(workspace);
            if (history is not null)
            {
                SecureStore.WriteAtomic(Path.Combine(ConfigDirectoryOf(id), HistoryFile), Encoding.UTF8.GetBytes(history));
            }
        }

        AppendEvent(id, "info", "从备份恢复");
    }

    /// <summary>绑定出口（第一次进入、Claude 检测通过后自动绑定）。时区一起记下（浏览器按它对齐）。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="exit">出口。</param>
    public void Bind(string id, ExitInfo exit)
    {
        lock (sync)
        {
            JsonObject workspace = Get(id); // 工作区
            workspace["expectedExit"] = new JsonObject
            {
                ["ip"] = exit.Ip, ["country"] = exit.Country, ["asn"] = exit.Asn, ["timezone"] = exit.Timezone,
                ["boundAt"] = DateTime.Now.ToString("O"),
            };
            Save(workspace);
        }
    }

    /// <summary>记下绑定出口的时区（检测页改正过时）。只在出口 IP 还是绑定的那个时改。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="ip">本次出口 IP。</param>
    /// <param name="zone">时区。</param>
    public void SetBoundZone(string id, string ip, string zone)
    {
        lock (sync)
        {
            JsonObject workspace = Get(id); // 工作区
            if (workspace["expectedExit"] is JsonObject bound && bound["ip"]?.GetValue<string>() == ip)
            {
                bound["timezone"] = zone;
                Save(workspace);
            }
        }
    }

    /// <summary>记下一次 Claude 检测的结论和各项读数（claudeLast，首页逐项显示）。
    /// 通过：记下出口 IP（claudePassed，只开线路模式据此沿用这一步，见 docs/09）；明确没通过：作废旧的通过记录；无法判定：不动它。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="passed">true 通过 / false 没通过 / null 无法判定。</param>
    /// <param name="ip">检测时的出口 IP（没核对到出口时为空）。</param>
    /// <param name="items">各项（ClaudeCheck.Evaluate 的结果；没读到检测页时为空）。</param>
    /// <param name="summary">结论（人话）。</param>
    /// <param name="steps">基础检测五步当时的状态（账号详情逐步显示；没有为 null）。</param>
    /// <returns>更新后的工作区。</returns>
    public JsonObject RecordClaudeCheck(string id, bool? passed, string? ip, JsonArray items, string summary, JsonArray? steps = null)
    {
        string now = DateTime.Now.ToString("O"); // 时间
        lock (sync)
        {
            JsonObject workspace = Get(id); // 工作区
            workspace["claudeLast"] = new JsonObject
            {
                ["passed"] = passed, ["ip"] = ip, ["at"] = now, ["summary"] = summary, ["items"] = items.DeepClone(), ["steps"] = steps,
            };
            if (passed == true && ip is not null)
            {
                workspace["claudePassed"] = new JsonObject { ["ip"] = ip, ["at"] = now };
            }
            else if (passed == false)
            {
                workspace.Remove("claudePassed");
            }

            Save(workspace);
            return workspace;
        }
    }

    /// <summary>测试用：把 Claude 检测通过记录的时间往前拨（验证有效期和定期重检）。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="minutes">往前拨多少分钟。</param>
    /// <returns>修改后的工作区。</returns>
    public JsonObject AgeClaudePass(string id, int minutes)
    {
        lock (sync)
        {
            JsonObject workspace = Get(id); // 工作区
            if (workspace["claudePassed"] is JsonObject pass)
            {
                pass["at"] = DateTime.Now.AddMinutes(-minutes).ToString("O");
                Save(workspace);
            }

            return workspace;
        }
    }

    /// <summary>
    /// 账号启用开关（v0.5）：开 = 专属线路可以开、反代可以用它；关 = 线路收掉，它的全部联网（含反代通道）停止。
    /// by = user（手动）或 auto（自动检测）；手动关掉的不会被“自动开启”打开。
    /// </summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="enabled">开还是关。</param>
    /// <param name="by">谁改的：user / auto。</param>
    /// <param name="reason">原因（关时写在卡片上）。</param>
    /// <returns>更新后的工作区；状态没变时原样返回。</returns>
    public JsonObject SetEnabled(string id, bool enabled, string by, string? reason)
    {
        lock (sync)
        {
            JsonObject workspace = Get(id); // 工作区
            bool same = workspace["enabled"]?.GetValue<bool>() == enabled && workspace["enabledBy"]?.GetValue<string>() == by; // 没变
            if (same && (enabled || workspace["disabledReason"]?.GetValue<string>() == reason))
            {
                return workspace;
            }

            workspace["enabled"] = enabled;
            workspace["enabledBy"] = by;
            workspace["disabledReason"] = enabled ? null : reason;
            workspace["enabledAt"] = DateTime.Now.ToString("O");
            Save(workspace);
            string who = by == "user" ? "手动" : "自动"; // 人话
            AppendEvent(id, enabled ? "info" : "warn", enabled ? $"{who}启用账号" : $"{who}停用账号：{reason}");
            return workspace;
        }
    }

    /// <summary>读一个工作区（旧版配置缺的字段补默认值）。</summary>
    /// <param name="id">工作区 id。</param>
    /// <returns>工作区。</returns>
    public JsonObject Get(string id)
    {
        string path = Path.Combine(ConfigDirectoryOf(id), ConfigFile); // 文件
        return File.Exists(path) ? Upgrade(JsonNode.Parse(File.ReadAllBytes(path))!.AsObject(), ExitMode?.Invoke()) : throw new KeyNotFoundException($"没有工作区 {id}");
    }

    /// <summary>列出全部工作区（含已放弃的）。</summary>
    /// <returns>数组。</returns>
    public JsonArray List() => new(ReadConfigs().Select(w => (JsonNode)Upgrade(w, ExitMode?.Invoke())).ToArray());

    // 首次升级必须读磁盘原值；经过 Upgrade 的账号已经被全局设置覆盖。
    internal IEnumerable<JsonObject> ReadConfigs()
    {
        foreach (string directory in Directory.EnumerateDirectories(configRoot).Order())
        {
            string path = Path.Combine(directory, ConfigFile); // 文件
            if (File.Exists(path))
            {
                yield return JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
            }
        }
    }

    /// <summary>追加一条出口历史。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="exit">出口。</param>
    /// <param name="verdict">结论。</param>
    public void AppendHistory(string id, ExitInfo exit, string verdict)
    {
        JsonObject line = new()
        {
            ["at"] = DateTime.Now.ToString("O"), ["ip"] = exit.Ip, ["country"] = exit.Country, ["asn"] = exit.Asn,
            ["source"] = exit.Source, ["verdict"] = verdict,
        }; // 历史行
        File.AppendAllText(Path.Combine(ConfigDirectoryOf(id), HistoryFile), line.ToJsonString() + "\n", Encoding.UTF8);
    }

    /// <summary>追加一条工作区事件（详情页的事件时间线）。写失败只记日志，不影响安全动作。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="level">info / warn / error。</param>
    /// <param name="text">说明（会脱敏）。</param>
    public void AppendEvent(string id, string level, string text)
    {
        try
        {
            JsonObject line = new() { ["at"] = DateTime.Now.ToString("O"), ["level"] = level, ["text"] = Log.Redact(text) }; // 事件行
            lock (sync)
            {
                File.AppendAllText(Path.Combine(DirectoryOf(id), "events.jsonl"), line.ToJsonString() + "\n", Encoding.UTF8);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log.Write($"写工作区事件失败：{id} {error.Message}");
        }
    }

    /// <summary>读工作区事件（新的在前）。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="limit">条数。</param>
    /// <returns>事件数组。</returns>
    public JsonArray ReadEvents(string id, int limit)
    {
        JsonArray items = []; // 结果
        foreach (string text in Log.TailFile(Path.Combine(DirectoryOf(id), "events.jsonl"), limit))
        {
            try
            {
                items.Add(JsonNode.Parse(text));
            }
            catch (System.Text.Json.JsonException)
            {
                // 半行（写入中断）跳过。
            }
        }

        return items;
    }

    /// <summary>出口是否符合工作区策略。</summary>
    /// <param name="workspace">工作区。</param>
    /// <param name="exit">实际出口。</param>
    /// <returns>不符合时的原因；符合返回 null。</returns>
    public static string? CheckPolicy(JsonObject workspace, ExitInfo exit)
    {
        if (workspace["exitPolicy"]?.GetValue<string>() == "variable") return null;
        string? bound = workspace["expectedExit"]?["ip"]?.GetValue<string>();
        return !string.IsNullOrWhiteSpace(bound) && bound == exit.Ip ? null :
            $"出口 IP 固定：绑定 {bound ?? "未知"}，实际 {exit.Ip}。已停止，未改绑。轮换线路请在订阅页选择「出口可变」。";
    }

    /// <summary>进入时出口核对的结论。</summary>
    internal enum ExitVerdict
    {
        /// <summary>还没绑定出口：Claude 检测通过后绑定。</summary>
        FirstBind,

        /// <summary>用户明确确认的新固定 IP，仍须完整检测通过后才能写入。</summary>
        Rebind,

        /// <summary>符合绑定。</summary>
        Pass,

        /// <summary>与原策略不符：锁定并保留原绑定。</summary>
        Lock,
    }

    /// <summary>首次检测可以建立绑定，已有绑定只能按账号选择的策略核对。</summary>
    /// <param name="workspace">工作区配置。</param>
    /// <param name="exit">这次核对到的出口。</param>
    /// <returns>结论和说明（Pass / FirstBind 说明为 null）。</returns>
    internal static (ExitVerdict Verdict, string? Note) DecideExit(JsonObject workspace, ExitInfo exit, ExitInfo? confirmed = null)
    {
        if (confirmed is not null)
        {
            if (workspace["exitPolicy"]?.GetValue<string>() != "fixed-ip" || workspace["expectedExit"] is not JsonObject ||
                confirmed.Ip != exit.Ip || confirmed.Country != exit.Country || confirmed.Asn != exit.Asn)
            {
                return (ExitVerdict.Lock, $"复检出口 {exit.Ip} 与确认的出口 {confirmed.Ip} 不一致，保留原绑定。");
            }

            return (ExitVerdict.Rebind, null);
        }

        if (workspace["expectedExit"] is not JsonObject expected)
        {
            return (ExitVerdict.FirstBind, null);
        }

        string? mismatch = CheckPolicy(workspace, exit); // 按原策略比
        return mismatch is null ? (ExitVerdict.Pass, null) : (ExitVerdict.Lock, mismatch);
    }

    /// <summary>旧版（阶段 2）配置补齐阶段 3 字段。</summary>
    /// <param name="workspace">工作区。</param>
    /// <returns>同一对象。</returns>
    private static JsonObject Upgrade(JsonObject workspace, string? mode = null)
    {
        workspace["exitPolicy"] = mode ?? SettingsStore.NormalizePolicy(workspace["exitPolicy"]?.GetValue<string>());
        workspace["note"] ??= "";
        workspace["tags"] ??= new JsonArray();
        workspace["email"] ??= "";
        workspace["relay"] ??= new JsonObject { ["enabled"] = false, ["stop5h"] = 90, ["stop7d"] = 95 };
        workspace["billing"] ??= new JsonObject { ["account"] = "", ["renewAt"] = "", ["resets"] = 0 };
        JsonObject billing = workspace["billing"]!.AsObject(); // 付款信息
        billing["resetsExpireAt"] ??= "";
        billing["fableResetsExpireAt"] ??= "";
        workspace["status"] ??= "active";
        if (!workspace.ContainsKey("enabled"))
        {
            // 0.4 升级上来：原来开着反代且检测通过的账号保持在用，其余先关着（自动开启会接手）。
            bool wasRunning = workspace["relay"]?["enabled"]?.GetValue<bool>() == true && workspace["claudePassed"] is JsonObject; // 原来在用
            workspace["enabled"] = wasRunning;
            workspace["enabledBy"] = "auto";
        }

        if (!workspace.ContainsKey("discardedAt"))
        {
            workspace["discardedAt"] = null;
        }

        return workspace;
    }

    /// <summary>写配置（原子）。</summary>
    /// <param name="workspace">工作区。</param>
    private void Save(JsonObject workspace) =>
        SecureStore.WriteAtomic(Path.Combine(ConfigDirectoryOf(workspace["id"]!.GetValue<string>()), ConfigFile),
            Encoding.UTF8.GetBytes(workspace.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })));

    /// <summary>字段的中文名（事件时间线用）。</summary>
    /// <param name="field">字段。</param>
    /// <returns>中文名。</returns>
    private static string FieldText(string field) => field switch
    {
        "name" => "名字", "color" => "颜色", "note" => "备注", "email" => "邮箱", "nodeId" => "节点", "exitPolicy" => "出口策略",
        "language" => "语言", "timezone" => "时区", "homeUrl" => "主页", "tags" => "标签", "relay" => "额度阈值", "billing" => "账单",
        _ => field,
    };

    /// <summary>校验字段。</summary>
    /// <param name="workspace">工作区。</param>
    public static void Validate(JsonObject workspace)
    {
        string policy = workspace["exitPolicy"]?.GetValue<string>() ?? ""; // 策略
        if (!Policies.Contains(policy))
        {
            throw new InvalidDataException($"出口策略只能是 {string.Join("/", Policies)}");
        }

        string name = workspace["name"]?.GetValue<string>() ?? ""; // 名字
        if (name.Length is 0 or > 40)
        {
            throw new InvalidDataException("工作区名字长度 1–40");
        }

        foreach (string key in new[] { "resetsExpireAt", "fableResetsExpireAt" })
        {
            string date = workspace["billing"]?[key]?.GetValue<string>() ?? ""; // 过期日
            if (date.Length > 0 && !DateTime.TryParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _))
            {
                throw new InvalidDataException($"billing.{key} 要是 yyyy-MM-dd 或空");
            }
        }

        foreach (string key in new[] { "stop5h", "stop7d" })
        {
            int value = workspace["relay"]?[key]?.GetValue<int>() ?? 0; // 阈值
            if (value is < 1 or > 100)
            {
                throw new InvalidDataException("额度停用阈值要在 1–100（百分比）");
            }
        }
    }

    /// <summary>id 只许 ws-十六进制，防止路径穿越。</summary>
    /// <param name="id">id。</param>
    private static void ValidateId(string id)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^ws-[0-9a-f]{8}$"))
        {
            throw new InvalidDataException($"工作区 id 不合法：{id}");
        }
    }
}
