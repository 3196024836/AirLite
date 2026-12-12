using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

using Airlite.Core.Lines;

namespace Airlite.Guard;

/// <summary>
/// 线路库（§5）：线路来源清单 Data\lines\sources.json（不含链接本身，链接在保管库 sub:来源id；旧版数据是 sub:名字，按清单里记的键读），
/// 解析出的节点 Data\lines\nodes.bin（DPAPI 本机加密，含密码等字段）。目录只有 SYSTEM 能访问。
/// 订阅由 Guard 直连下载（不经过任何本机代理），只存解析结果。
/// </summary>
internal sealed class LineStore
{
    internal Func<string>? ExitMode { get; init; }

    // 只投影本模式下可用的实测结果，不覆盖已存证据。旧记录没有稳定性样本，不能冒充固定出口。
    internal static JsonObject CheckForMode(JsonObject? check, string mode)
    {
        if (check is null) return PendingCheck();
        if (mode == "fixed-ip" && check["state"]?.GetValue<string>() == "passed" &&
            (check["stableIp"]?.GetValue<bool>() != true || check["exit"]?["ip"]?.GetValue<string>() is not { Length: > 0 }))
            return new JsonObject { ["state"] = "pending", ["reason"] = "尚未核对出口稳定性，请点「完整检测」" };
        if (mode == "variable" && check["unstable"]?.GetValue<bool>() == true)
            return new JsonObject { ["state"] = "pending", ["reason"] = "已切换出口可变，请重新完整检测" };
        return (JsonObject)check.DeepClone();
    }

    private const int MaxDownloadBytes = 4 * 1024 * 1024; // 订阅最大 4 MB
    private static readonly byte[] Entropy = "AirLite.Nodes/1"u8.ToArray(); // DPAPI 附加熵

    private readonly string directory; // 线路目录
    private readonly Vault vault; // 保管库
    private readonly object sync = new(); // 读写互斥

    /// <summary>创建线路库。</summary>
    /// <param name="dataDir">数据根目录。</param>
    /// <param name="vault">保管库（存订阅链接）。</param>
    public LineStore(string dataDir, Vault vault)
    {
        directory = Path.Combine(dataDir, "lines");
        this.vault = vault;
        SecureStore.EnsurePrivateDirectory(directory);
    }

    /// <summary>导入一个线路来源：给链接就存进保管库并直连下载，给文本就直接解析。同名来源整体替换。</summary>
    /// <param name="name">来源名。</param>
    /// <param name="url">订阅链接（可空）。</param>
    /// <param name="text">订阅内容或节点 URI 列表（可空）。</param>
    /// <param name="clientPid">发起方 PID（审计用）。</param>
    /// <returns>导入结果（节点数、忽略、拒绝，均已脱敏）。</returns>
    public JsonObject Import(string name, string? url, string? text, int clientPid) =>
        ImportCore(name, url, text, clientPid, null);

    // 刷新下载不持锁，落盘时必须还是原来的来源，不能把用户刚删除的订阅重新导入。
    private JsonObject ImportCore(string name, string? url, string? text, int clientPid, string? refreshId)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 48)
        {
            throw new InvalidDataException("来源名不合法");
        }

        if (name == ResidentialName)
        {
            throw new InvalidDataException($"来源名「{ResidentialName}」留给住宅 IP，请换一个");
        }

        string sourceId; // 来源 id：同名来源沿用，新来源随机生成
        lock (sync)
        {
            sourceId = FindByName(LoadSources(), name)?["id"]?.GetValue<string>() ?? NewSourceId();
        }

        string? userInfo = null; // 订阅流量信息
        string? vaultKey = null; // 订阅链接在保管库里的键（只由来源 id 决定，和显示名无关）
        if (!string.IsNullOrWhiteSpace(url))
        {
            vaultKey = VaultKey(sourceId);
            Log.AddSecret(url.Trim()); // 下载出错的消息里可能带链接，先登记再下载
            (text, userInfo) = Download(url.Trim()); // 先下载解析，成功了才写保管库（失败不留孤儿、不覆盖旧链接）
        }

        ParseResult parsed = LineParser.Parse(text ?? throw new InvalidDataException("链接和内容至少给一个"));
        if (parsed.Nodes.Count == 0)
        {
            throw new InvalidDataException($"没有可用节点（拒绝 {parsed.Rejected.Count} 条）");
        }

        lock (sync)
        {
            JsonArray sources = LoadSources(); // 来源清单
            JsonObject nodes = LoadNodes(); // 节点库
            JsonArray list = nodes["nodes"]!.AsArray(); // 节点数组
            JsonObject? existing = FindByName(sources, name); // 同名旧来源（含并发导入时刚写进去的）
            string? staleKey = existing?["vault"]?.GetValue<string>(); // 旧来源的保管库键
            string? oldId = existing?["id"]?.GetValue<string>(); // 旧来源 id
            if (refreshId is not null && (oldId != refreshId || oldId != sourceId))
            {
                throw new InvalidOperationException("订阅已删除或替换，本次更新已取消");
            }

            if (existing is not null)
            {
                sources.Remove(existing);
            }

            foreach (JsonNode? old in list.Where(n => n?["source"]?.GetValue<string>() is string s && (s == sourceId || s == oldId)).ToList())
            {
                list.Remove(old);
            }

            foreach (NodeDef node in parsed.Nodes.Where(n => !NodeKinds.IsPolicy(n.Type, n.Name)))
            {
                list.Add(new JsonObject
                {
                    ["id"] = NodeId(sourceId, node),
                    ["source"] = sourceId,
                    ["name"] = node.Name,
                    ["type"] = node.Type,
                    ["server"] = node.Server,
                    ["port"] = node.Port,
                    ["transport"] = node.Transport,
                    ["mihomo"] = node.Mihomo.DeepClone(),
                    ["check"] = PendingCheck(), // 刷新订阅后一律重新检测，哪怕节点内容没变
                });
            }

            sources.Add(new JsonObject
            {
                ["id"] = sourceId,
                ["name"] = name,
                ["kind"] = url is null ? "text" : "subscription",
                ["vault"] = vaultKey,
                ["importedAt"] = DateTime.Now.ToString("O"),
                ["nodeCount"] = list.Count(n => n?["source"]?.GetValue<string>() == sourceId), // 真节点数（策略组名字的不算）
                ["userInfo"] = userInfo,
            });
            SaveNodes(nodes);
            SecureStore.WriteAtomic(Path.Combine(directory, "sources.json"), Encoding.UTF8.GetBytes(sources.ToJsonString()));
            if (vaultKey is not null)
            {
                vault.Put(vaultKey, "subscription", url!.Trim(), $"线路来源 {name} 的订阅链接", clientPid);
            }

            if (staleKey is not null && staleKey != vaultKey)
            {
                // 旧版按显示名起的键（sub:名字），或被替换掉的来源留下的键：新键写好后删掉，不留孤儿明文
                vault.Delete(staleKey, clientPid);
            }

            Log.Write($"线路导入：{name} 节点 {parsed.Nodes.Count}，忽略 {parsed.Ignored.Count}，拒绝 {parsed.Rejected.Count}");
            return new JsonObject
            {
                ["source"] = sourceId,
                ["nodes"] = parsed.Nodes.Count,
                ["ignored"] = new JsonArray(parsed.Ignored.Select(i => (JsonNode)i).ToArray()),
                ["rejected"] = new JsonArray(parsed.Rejected.Select(r => (JsonNode)r).ToArray()),
            };
        }
    }

    /// <summary>重新下载某个订阅来源（链接从保管库取）。</summary>
    /// <param name="name">来源名。</param>
    /// <param name="clientPid">发起方 PID。</param>
    /// <returns>导入结果。</returns>
    public JsonObject Refresh(string name, int clientPid)
    {
        string? key; // 保管库键：以来源清单里记的为准（兼容旧版 sub:名字）
        string id;
        lock (sync)
        {
            JsonObject source = FindByName(LoadSources(), name) ?? throw new KeyNotFoundException("订阅已删除");
            key = source["vault"]?.GetValue<string>();
            id = source["id"]!.GetValue<string>();
        }

        string url = (key is null ? null : vault.Get(key)) ?? throw new KeyNotFoundException($"来源 {name} 没有订阅链接");
        return ImportCore(name, url, null, clientPid, id);
    }

    /// <summary>按来源 id 删除订阅或 YAML。先核对账号和链式引用，保留其他来源及住宅 IP。</summary>
    public bool RemoveSource(string id, int clientPid)
    {
        lock (sync)
        {
            JsonArray sources = LoadSources();
            JsonObject? source = sources.OfType<JsonObject>().FirstOrDefault(s => s["id"]?.GetValue<string>() == id);
            if (source is null) return false;
            if (id == ResidentialSourceId) throw new InvalidOperationException("住宅 IP 请逐条删除");

            JsonObject file = LoadNodes();
            JsonArray nodes = file["nodes"]!.AsArray();
            List<JsonObject> removed = nodes.OfType<JsonObject>().Where(n => n["source"]?.GetValue<string>() == id).ToList();
            HashSet<string> ids = removed.Select(n => n["id"]!.GetValue<string>()).ToHashSet();
            List<string> users = ids.SelectMany(n => NodeUsers?.Invoke(n) ?? []).Distinct().ToList();
            if (users.Count > 0)
            {
                throw new InvalidOperationException($"账号「{string.Join("」「", users.Take(3))}」正在使用这个来源。请先在账号详情更换节点，再删除来源。");
            }

            if (nodes.OfType<JsonObject>().Any(n => n["chain"]?.GetValue<string>() is { } front && ids.Contains(front)))
            {
                throw new InvalidOperationException("有住宅 IP 使用这个来源作为前置节点。请先解除链式引用，再删除来源。");
            }

            string path = Path.Combine(directory, "sources.json");
            byte[] original = File.ReadAllBytes(path);
            sources.Remove(source);
            foreach (JsonObject node in removed) nodes.Remove(node);
            SaveNodes(file);
            try
            {
                SecureStore.WriteAtomic(path, Encoding.UTF8.GetBytes(sources.ToJsonString()));
                if (source["vault"]?.GetValue<string>() is { } key) vault.Delete(key, clientPid);
            }
            catch
            {
                foreach (JsonObject node in removed) nodes.Add(node);
                SaveNodes(file);
                SecureStore.WriteAtomic(path, original);
                throw;
            }

            return true;
        }
    }

    /// <summary>订阅链接在保管库里的键。只用来源 id（小写十六进制），所以显示名里有空格、符号、emoji 都不影响。</summary>
    /// <param name="sourceId">来源 id。</param>
    /// <returns>保管库键。</returns>
    internal static string VaultKey(string sourceId) => "sub:" + sourceId;

    /// <summary>新来源 id：8 位小写十六进制。</summary>
    /// <returns>id。</returns>
    private static string NewSourceId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    /// <summary>按显示名找来源。</summary>
    /// <param name="sources">来源清单。</param>
    /// <param name="name">显示名。</param>
    /// <returns>来源；没有返回 null。</returns>
    private static JsonObject? FindByName(JsonArray sources, string name) =>
        sources.OfType<JsonObject>().FirstOrDefault(s => s["name"]?.GetValue<string>() == name);

    /// <summary>
    /// 列出来源和节点（节点只给名字、类型、协议、检测结果；不给服务器、账密）。策略组类型的记录不列出，
    /// 住宅节点多给 tag、mode、chain、userMask（打码用户名）。
    /// </summary>
    /// <returns>JSON。</returns>
    public JsonObject List()
    {
        lock (sync)
        {
            string mode = ExitMode?.Invoke() ?? "variable";
            JsonArray nodes = new(LoadNodes()["nodes"]!.AsArray().OfType<JsonObject>()
                .Where(n => !NodeKinds.IsPolicy(n["type"]?.GetValue<string>(), n["name"]?.GetValue<string>())).Select(n =>
            {
                JsonObject item = new()
                {
                    ["id"] = n["id"]!.GetValue<string>(),
                    ["source"] = n["source"]!.GetValue<string>(),
                    ["name"] = n["name"]!.GetValue<string>(),
                    ["type"] = n["type"]!.GetValue<string>(),
                    ["udp"] = n["transport"]!.GetValue<byte>() == 17,
                    ["check"] = CheckForMode(n["check"] as JsonObject, mode),
                }; // 节点摘要
                if (n["tag"] is JsonNode tag)
                {
                    item["tag"] = tag.DeepClone();
                    item["mode"] = n["mode"]?.DeepClone();
                    item["chain"] = n["chain"]?.DeepClone();
                    item["userMask"] = n["userMask"]?.DeepClone();
                }

                return (JsonNode)item;
            }).ToArray()); // 节点列表
            return new JsonObject { ["sources"] = LoadSources(), ["nodes"] = nodes, ["exitPolicy"] = mode };
        }
    }

    /// <summary>还没检测的检测记录。</summary>
    /// <returns>state 为 pending 的 JSON。</returns>
    internal static JsonObject PendingCheck() => new() { ["state"] = "pending" };

    /// <summary>写入一个节点的检测结果（不核对版本，测试和手工写入用）。</summary>
    /// <param name="nodeId">节点 id。</param>
    /// <param name="check">检测记录。</param>
    /// <returns>写进去了返回 true。</returns>
    public bool SetCheck(string nodeId, JsonObject check) => SetCheck(nodeId, check, null);

    /// <summary>
    /// 写入一个节点的检测结果（完整检测写；见约定 check 字段）。节点 id 刷新后不变，所以检测开始时拿的版本号要带回来：
    /// 刷新后节点定义变了（版本号不同），迟到的旧结果作废。
    /// </summary>
    /// <param name="nodeId">节点 id。</param>
    /// <param name="check">检测记录：state、at、score、latencyMs、reason、items。</param>
    /// <param name="version">检测开始时 <see cref="CheckTargets"/> 给的版本号；null = 不核对。</param>
    /// <returns>写进去了返回 true；节点没了或版本不符返回 false。</returns>
    public bool SetCheck(string nodeId, JsonObject check, string? version)
    {
        lock (sync)
        {
            JsonObject file = LoadNodes(); // 节点库
            JsonObject? node = file["nodes"]!.AsArray().OfType<JsonObject>().FirstOrDefault(n => n["id"]?.GetValue<string>() == nodeId); // 节点
            if (node is null || version is not null && NodeVersion(node) != version)
            {
                return false; // 节点已被刷新订阅删掉或定义已变，结果作废
            }

            JsonObject next = check.DeepClone().AsObject(); // 重测不能让旧结果继续作为通过凭证
            if (next["state"]?.GetValue<string>() == "running" && node["check"] is JsonObject previous)
            {
                var hint = ZonePolicy.NodeHint(previous); // 只把上次通过的 IP、时区带到重测（含临时重试）
                if (hint.Zone is not null)
                {
                    next["priorExit"] = new JsonObject { ["ip"] = hint.Ip, ["timezone"] = hint.Zone };
                }
            }
            node["check"] = next;
            SaveNodes(file);
            return true;
        }
    }

    /// <summary>完整检测要测的节点：只列固定节点（策略组不算）。</summary>
    /// <param name="source">只列这个来源 id 的节点；null 列全部。</param>
    /// <returns>节点 id、名字、来源 id、版本号（写结果时带回 SetCheck）。</returns>
    public IReadOnlyList<(string Id, string Name, string Source, string Version)> CheckTargets(string? source)
    {
        lock (sync)
        {
            return LoadNodes()["nodes"]!.AsArray().OfType<JsonObject>()
                .Where(n => !NodeKinds.IsPolicy(n["type"]?.GetValue<string>(), n["name"]?.GetValue<string>())
                    && (source is null || n["source"]?.GetValue<string>() == source))
                .Select(n => (n["id"]!.GetValue<string>(), n["name"]!.GetValue<string>(), n["source"]!.GetValue<string>(), NodeVersion(n))).ToList();
        }
    }

    /// <summary>节点定义的版本号：除检测结果外整条记录的哈希（刷新后内容变了它就变）。</summary>
    /// <param name="node">节点记录。</param>
    /// <returns>十六进制哈希。</returns>
    private static string NodeVersion(JsonObject node)
    {
        JsonObject copy = node.DeepClone().AsObject(); // 去掉检测结果后的副本
        copy.Remove("check");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(copy.ToJsonString())));
    }

    /// <summary>导入住宅 IP（多行文本）。账密只进保管库（键 res:节点id），节点记录里只有打码用户名。同一地址同一用户重复导入就覆盖。</summary>
    /// <param name="text">多行文本，格式见 <see cref="ResidentialParser"/>。</param>
    /// <param name="mode">chain（经机场节点链式，默认）或 direct（直连）。</param>
    /// <param name="chainNodeId">链式时的机场节点 id。</param>
    /// <param name="clientPid">发起方 PID。</param>
    /// <returns>导入条数和脱敏的拒绝说明。</returns>
    public JsonObject ImportResidential(string text, string? mode, string? chainNodeId, int clientPid)
    {
        bool chain = string.IsNullOrEmpty(mode) || mode == "chain"; // 是否链式
        if (!chain && mode != "direct")
        {
            throw new InvalidDataException("方式只能是 chain 或 direct");
        }

        (List<ResidentialEntry> entries, List<string> rejected) = ResidentialParser.Parse(text); // 解析结果
        if (entries.Count == 0)
        {
            throw new InvalidDataException($"没有可用的住宅 IP（拒绝 {rejected.Count} 行）");
        }

        lock (sync)
        {
            JsonObject file = LoadNodes(); // 节点库
            JsonArray list = file["nodes"]!.AsArray(); // 节点数组
            if (chain)
            {
                JsonObject? target = list.OfType<JsonObject>().FirstOrDefault(n => n["id"]?.GetValue<string>() == chainNodeId); // 链式用的机场节点
                if (target is null || IsNotChainable(target))
                {
                    throw new InvalidDataException("链式需要选一个机场里的固定节点（不能是策略组或另一个住宅 IP）");
                }
            }

            JsonArray sources = LoadSources(); // 来源清单
            JsonObject source = sources.OfType<JsonObject>().FirstOrDefault(s => s["id"]?.GetValue<string>() == ResidentialSourceId) ?? new JsonObject
            {
                ["id"] = ResidentialSourceId, ["name"] = ResidentialName, ["kind"] = "residential", ["vault"] = null,
            }; // 住宅来源
            if (source.Parent is null)
            {
                sources.Add(source);
            }

            foreach (ResidentialEntry entry in entries)
            {
                string id = "res-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{entry.Type}\n{entry.Host}\n{entry.Port}\n{entry.User}")))[..8].ToLowerInvariant(); // 节点 id
                string key = ResidentialKey(id); // 保管库键
                vault.Put(key, "residential", new JsonObject { ["user"] = entry.User, ["pass"] = entry.Password }.ToJsonString(),
                    $"住宅 IP {entry.Host}:{entry.Port}", clientPid);
                Log.AddSecret(entry.Password); // 日志里出现密码一律脱敏
                Log.AddSecret(entry.User); // 用户名同样脱敏
                foreach (JsonNode? old in list.Where(n => n?["id"]?.GetValue<string>() == id).ToList())
                {
                    list.Remove(old);
                }

                string name = $"住宅 {entry.Host}:{entry.Port}"; // 显示名
                for (int n = 2; list.OfType<JsonObject>().Any(x => x["name"]?.GetValue<string>() == name); n++)
                {
                    name = $"住宅 {entry.Host}:{entry.Port} #{n}";
                }

                JsonObject mihomo = new() { ["name"] = name, ["type"] = entry.Type, ["server"] = entry.Host, ["port"] = (int)entry.Port }; // 不含账密的 mihomo 定义
                if (entry.Tls)
                {
                    mihomo["tls"] = true;
                }

                list.Add(new JsonObject
                {
                    ["id"] = id,
                    ["source"] = ResidentialSourceId,
                    ["name"] = name,
                    ["type"] = entry.Type,
                    ["server"] = entry.Host,
                    ["port"] = (int)entry.Port,
                    ["transport"] = 6,
                    ["mihomo"] = mihomo,
                    ["tag"] = "住宅",
                    ["mode"] = chain ? "chain" : "direct",
                    ["chain"] = chain ? chainNodeId : null,
                    ["vault"] = key,
                    ["userMask"] = ResidentialParser.MaskUser(entry.User),
                    ["check"] = PendingCheck(),
                });
            }

            source["importedAt"] = DateTime.Now.ToString("O");
            source["nodeCount"] = list.OfType<JsonObject>().Count(n => n["source"]?.GetValue<string>() == ResidentialSourceId);
            SaveNodes(file);
            SecureStore.WriteAtomic(Path.Combine(directory, "sources.json"), Encoding.UTF8.GetBytes(sources.ToJsonString()));
            Log.Write($"住宅 IP 导入：{entries.Count} 条（{(chain ? "链式" : "直连")}），拒绝 {rejected.Count}");
            return new JsonObject
            {
                ["imported"] = entries.Count,
                ["rejected"] = new JsonArray(rejected.Select(r => (JsonNode)r).ToArray()),
            };
        }
    }

    /// <summary>查“哪些账号在用这个节点”的回调（Guard 启动时接到工作区库；返回账号名）。没接时不查，只有单元测试里的独立线路库是这样。</summary>
    public Func<string, IReadOnlyList<string>>? NodeUsers { get; set; }

    /// <summary>
    /// 某个链式住宅节点的前置节点（机场节点）：id、名字、版本号、最近一次检测记录。
    /// </summary>
    /// <param name="nodeId">住宅节点 id。</param>
    /// <returns>前置节点；不是链式或前置节点已不在订阅里返回 null。</returns>
    public (string Id, string Name, string Version, JsonObject? Check)? ChainFront(string nodeId)
    {
        lock (sync)
        {
            JsonArray list = LoadNodes()["nodes"]!.AsArray(); // 节点数组
            string? frontId = list.OfType<JsonObject>().FirstOrDefault(n => n["id"]?.GetValue<string>() == nodeId)?["chain"]?.GetValue<string>(); // 前置节点 id
            JsonObject? front = frontId is null ? null : list.OfType<JsonObject>().FirstOrDefault(n => n["id"]?.GetValue<string>() == frontId && !IsNotChainable(n)); // 前置节点
            return front is null ? null : (frontId!, front["name"]!.GetValue<string>(), NodeVersion(front), front["check"]?.DeepClone() as JsonObject);
        }
    }

    /// <summary>删除一个住宅 IP（节点记录和保管库里的账密）。有账号在用就拒绝（说明是哪个账号）。</summary>
    /// <param name="nodeId">节点 id。</param>
    /// <param name="clientPid">发起方 PID。</param>
    /// <returns>存在并已删除返回 true。</returns>
    /// <exception cref="InvalidOperationException">有账号正在用这条住宅线路。</exception>
    public bool RemoveResidential(string nodeId, int clientPid)
    {
        lock (sync)
        {
            JsonObject file = LoadNodes(); // 节点库
            JsonArray list = file["nodes"]!.AsArray(); // 节点数组
            JsonObject? node = list.OfType<JsonObject>().FirstOrDefault(n => n["id"]?.GetValue<string>() == nodeId && n["tag"] is not null); // 住宅节点
            if (node is null)
            {
                return false;
            }

            IReadOnlyList<string> users = NodeUsers?.Invoke(nodeId) ?? []; // 在用的账号
            if (users.Count > 0)
            {
                throw new InvalidOperationException($"这条住宅 IP 正被账号「{string.Join("」「", users.Take(3))}」{(users.Count > 3 ? $"等 {users.Count} 个账号" : "")}使用，先给这些账号换线路再删");
            }

            string? key = node["vault"]?.GetValue<string>(); // 保管库键
            list.Remove(node);
            SaveNodes(file);
            if (key is not null)
            {
                vault.Delete(key, clientPid); // 账密一并清出保管库
            }

            Log.Write($"住宅 IP 已删除：{node["name"]}（账密已从保管库清除）");

            JsonArray sources = LoadSources(); // 来源清单
            if (sources.OfType<JsonObject>().FirstOrDefault(s => s["id"]?.GetValue<string>() == ResidentialSourceId) is { } source)
            {
                int left = list.OfType<JsonObject>().Count(n => n["source"]?.GetValue<string>() == ResidentialSourceId); // 剩余条数
                if (left == 0)
                {
                    sources.Remove(source);
                }
                else
                {
                    source["nodeCount"] = left;
                }

                SecureStore.WriteAtomic(Path.Combine(directory, "sources.json"), Encoding.UTF8.GetBytes(sources.ToJsonString()));
            }

            return true;
        }
    }

    /// <summary>这个节点能不能当链式出口：必须是机场里的固定节点。</summary>
    /// <param name="node">节点记录。</param>
    /// <returns>不能返回 true。</returns>
    private static bool IsNotChainable(JsonObject node) =>
        node["tag"] is not null || NodeKinds.IsPolicy(node["type"]?.GetValue<string>(), node["name"]?.GetValue<string>());

    /// <summary>住宅 IP 来源的显示名（订阅不能用这个名字）。</summary>
    internal const string ResidentialName = "住宅 IP";

    /// <summary>住宅 IP 来源的固定 id。</summary>
    internal const string ResidentialSourceId = "residential";

    /// <summary>住宅账密在保管库里的键。</summary>
    /// <param name="nodeId">节点 id。</param>
    /// <returns>保管库键。</returns>
    internal static string ResidentialKey(string nodeId) => "res:" + nodeId;

    /// <summary>导出来源清单和全部节点（含密码等字段，只给备份用）。</summary>
    /// <returns>sources 数组 + nodes 数组。</returns>
    public JsonObject Export()
    {
        lock (sync)
        {
            return new JsonObject { ["sources"] = LoadSources(), ["nodes"] = LoadNodes()["nodes"]!.DeepClone() };
        }
    }

    /// <summary>
    /// 从备份恢复：同名（或同 id）来源整体覆盖（连同旧节点），其余不动；保留备份里的来源 id 和节点 id。
    /// 备份不可信：保管库键一律按来源 id / 节点 id 重新算（sub:来源id、res:节点id），不信备份里写的；
    /// 被覆盖掉的旧来源留下的、新状态不再引用的 sub:/res: 键一并删掉。
    /// </summary>
    /// <param name="backupSources">备份里的来源。</param>
    /// <param name="backupNodes">备份里的节点。</param>
    public void Restore(JsonArray backupSources, JsonArray backupNodes)
    {
        lock (sync)
        {
            JsonArray sources = LoadSources(); // 现有来源
            JsonObject nodes = LoadNodes(); // 现有节点库
            JsonArray list = nodes["nodes"]!.AsArray(); // 节点数组
            HashSet<string> oldKeys = []; // 被覆盖的旧来源和节点用过的保管库键
            foreach (JsonObject incoming in backupSources.OfType<JsonObject>())
            {
                string name = incoming["name"]!.GetValue<string>(); // 来源名
                string id = incoming["id"]!.GetValue<string>(); // 来源 id
                foreach (JsonObject old in sources.OfType<JsonObject>()
                    .Where(s => s["name"]?.GetValue<string>() == name || s["id"]?.GetValue<string>() == id).ToList())
                {
                    string oldId = old["id"]!.GetValue<string>(); // 被覆盖来源的 id
                    sources.Remove(old);
                    if (old["vault"]?.GetValue<string>() is string oldSourceKey)
                    {
                        oldKeys.Add(oldSourceKey);
                    }

                    foreach (JsonNode? node in list.Where(n => n?["source"]?.GetValue<string>() == oldId).ToList())
                    {
                        if (node?["vault"]?.GetValue<string>() is string oldNodeKey)
                        {
                            oldKeys.Add(oldNodeKey);
                        }

                        list.Remove(node);
                    }
                }

                JsonObject source = incoming.DeepClone().AsObject(); // 来源副本
                if (source["vault"] is not null)
                {
                    source["vault"] = VaultKey(id); // 订阅链接的键只由来源 id 决定
                }

                sources.Add(source);
                foreach (JsonObject node in backupNodes.OfType<JsonObject>().Where(n => n["source"]?.GetValue<string>() == id))
                {
                    JsonObject copy = node.DeepClone().AsObject(); // 节点副本
                    copy["vault"] = copy["vault"] is not null && copy["tag"] is not null ? ResidentialKey(copy["id"]!.GetValue<string>()) : null;
                    list.Add(copy);
                }
            }

            SaveNodes(nodes);
            SecureStore.WriteAtomic(Path.Combine(directory, "sources.json"), Encoding.UTF8.GetBytes(sources.ToJsonString()));
            HashSet<string> inUse = sources.OfType<JsonObject>().Select(s => s["vault"]?.GetValue<string>())
                .Concat(list.OfType<JsonObject>().Select(n => n["vault"]?.GetValue<string>())).OfType<string>().ToHashSet(); // 新状态还在引用的键
            foreach (string stale in oldKeys.Where(k => !inUse.Contains(k) && (k.StartsWith("sub:", StringComparison.Ordinal) || k.StartsWith("res:", StringComparison.Ordinal))))
            {
                vault.Delete(stale, Environment.ProcessId);
            }
        }
    }

    /// <summary>
    /// 按 id 取节点完整定义（只在 Guard 内部用）。住宅节点：账密从保管库补进 mihomo 定义；
    /// 链式的把机场节点的定义放在 airlite-chain 字段里（MihomoConfig.Build 据此生成 dialer-proxy）。
    /// </summary>
    /// <param name="id">节点 id。</param>
    /// <returns>节点。</returns>
    public NodeDef GetNode(string id) => GetNode(id, out _);

    /// <summary>从同一份节点快照读取定义和上次通过的时区，避免额外解密整个节点库。</summary>
    /// <param name="id">节点编号。</param>
    /// <param name="hint">上次实测出口和时区；不能当作通过凭证。</param>
    /// <returns>节点定义。</returns>
    public NodeDef GetNode(string id, out (string? Ip, string? Zone) hint)
    {
        lock (sync)
        {
            JsonArray list = LoadNodes()["nodes"]!.AsArray(); // 节点数组
            JsonObject node = list.OfType<JsonObject>()
                .FirstOrDefault(n => n["id"]?.GetValue<string>() == id) ?? throw new KeyNotFoundException($"没有节点 {id}"); // 节点
            hint = ZonePolicy.NodeHint(node["check"] as JsonObject);
            JsonObject mihomo = node["mihomo"]!.AsObject().DeepClone().AsObject(); // mihomo 定义
            if (node["vault"]?.GetValue<string>() is string key)
            {
                JsonObject secret = JsonNode.Parse(vault.Get(key) ?? throw new KeyNotFoundException("住宅 IP 的账密不在保管库里，请重新导入"))!.AsObject(); // 账密
                mihomo["username"] = secret["user"]!.GetValue<string>();
                mihomo["password"] = secret["pass"]!.GetValue<string>();
                Log.AddSecret(mihomo["username"]!.GetValue<string>()); // 读出来的账密也登记，重启后同样脱敏
                Log.AddSecret(mihomo["password"]!.GetValue<string>());
            }

            if (node["chain"]?.GetValue<string>() is string chainId)
            {
                JsonObject chain = list.OfType<JsonObject>().FirstOrDefault(n => n["id"]?.GetValue<string>() == chainId && !IsNotChainable(n))
                    ?? throw new KeyNotFoundException("住宅 IP 链式用的机场节点已不在订阅里，请重新选择"); // 机场节点
                mihomo[ChainKey] = chain["mihomo"]!.AsObject().DeepClone();
            }

            return new NodeDef(node["name"]!.GetValue<string>(), node["type"]!.GetValue<string>(),
                node["server"]!.GetValue<string>(), node["port"]!.GetValue<ushort>(), node["transport"]!.GetValue<byte>(), mihomo);
        }
    }

    /// <summary>链式出口在 mihomo 定义里的字段名。</summary>
    internal const string ChainKey = NodePin.ChainKey;

    /// <summary>直连下载订阅（UA 用 clash.meta 拿 Mihomo 格式；限大小和时长）。</summary>
    /// <param name="url">订阅链接。</param>
    /// <returns>内容和 subscription-userinfo 头。</returns>
    private static (string Text, string? UserInfo) Download(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("https" or "http"))
        {
            throw new InvalidDataException("订阅链接必须是 http(s)");
        }

        using HttpClient http = new(new SocketsHttpHandler { UseProxy = false, AutomaticDecompression = DecompressionMethods.All, ConnectTimeout = TimeSpan.FromSeconds(12) })
        {
            Timeout = TimeSpan.FromSeconds(60),
            MaxResponseContentBufferSize = MaxDownloadBytes,
        }; // 直连客户端
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("clash.meta", null));
        using HttpResponseMessage response = http.GetAsync(uri).GetAwaiter().GetResult(); // 响应
        response.EnsureSuccessStatusCode(); // 保留结构化状态码，由管道统一转成中文

        string text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult(); // 内容
        string? info = response.Headers.TryGetValues("subscription-userinfo", out IEnumerable<string>? values)
            ? values.FirstOrDefault() : null; // 流量信息
        return (text, info);
    }

    /// <summary>节点 id：来源 + 名字 + 服务器 + 端口的短哈希（重新导入同一节点 id 不变，工作区绑定不丢）。</summary>
    /// <param name="sourceId">来源 id。</param>
    /// <param name="node">节点。</param>
    /// <returns>id。</returns>
    private static string NodeId(string sourceId, NodeDef node) =>
        sourceId + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{node.Name}\n{node.Server}\n{node.Port}")))[..8].ToLowerInvariant();

    /// <summary>读来源清单。</summary>
    /// <returns>数组。</returns>
    private JsonArray LoadSources()
    {
        string path = Path.Combine(directory, "sources.json"); // 文件
        return File.Exists(path) ? JsonNode.Parse(File.ReadAllBytes(path))!.AsArray() : [];
    }

    /// <summary>读节点库（解密）。</summary>
    /// <returns>JSON。</returns>
    private JsonObject LoadNodes()
    {
        string path = Path.Combine(directory, "nodes.bin"); // 文件
        if (!File.Exists(path))
        {
            return new JsonObject { ["nodes"] = new JsonArray() };
        }

        byte[] plain = SecureStore.Unprotect(File.ReadAllBytes(path), Entropy); // 明文
        try
        {
            return JsonNode.Parse(plain)!.AsObject();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>写节点库（加密）。</summary>
    /// <param name="nodes">JSON。</param>
    private void SaveNodes(JsonObject nodes)
    {
        byte[] plain = Encoding.UTF8.GetBytes(nodes.ToJsonString()); // 明文
        try
        {
            SecureStore.WriteAtomic(Path.Combine(directory, "nodes.bin"), SecureStore.Protect(plain, Entropy));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }
}
