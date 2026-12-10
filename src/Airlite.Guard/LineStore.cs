using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

using Airlite.Core.Lines;

namespace Airlite.Guard;

/// <summary>
/// 线路库（§5）：线路来源清单 Data\lines\sources.json（不含链接本身，链接在保管库 sub:名字），
/// 解析出的节点 Data\lines\nodes.bin（DPAPI 本机加密，含密码等字段）。目录只有 SYSTEM 能访问。
/// 订阅由 Guard 直连下载（不经过任何本机代理），只存解析结果。
/// </summary>
internal sealed class LineStore
{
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
    public JsonObject Import(string name, string? url, string? text, int clientPid)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 48)
        {
            throw new InvalidDataException("来源名不合法");
        }

        string? userInfo = null; // 订阅流量信息
        if (!string.IsNullOrWhiteSpace(url))
        {
            vault.Put($"sub:{name}", "subscription", url.Trim(), $"线路来源 {name} 的订阅链接", clientPid);
            (text, userInfo) = Download(url.Trim());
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
            JsonObject? existing = sources.OfType<JsonObject>().FirstOrDefault(s => s["name"]?.GetValue<string>() == name);
            string sourceId = existing?["id"]?.GetValue<string>() ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant(); // 来源 id
            if (existing is not null)
            {
                sources.Remove(existing);
            }

            JsonArray list = nodes["nodes"]!.AsArray(); // 节点数组
            foreach (JsonNode? old in list.Where(n => n?["source"]?.GetValue<string>() == sourceId).ToList())
            {
                list.Remove(old);
            }

            foreach (NodeDef node in parsed.Nodes)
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
                });
            }

            sources.Add(new JsonObject
            {
                ["id"] = sourceId,
                ["name"] = name,
                ["kind"] = url is null ? "text" : "subscription",
                ["vault"] = url is null ? null : $"sub:{name}",
                ["importedAt"] = DateTime.Now.ToString("O"),
                ["nodeCount"] = parsed.Nodes.Count,
                ["userInfo"] = userInfo,
            });
            SaveNodes(nodes);
            SecureStore.WriteAtomic(Path.Combine(directory, "sources.json"), Encoding.UTF8.GetBytes(sources.ToJsonString()));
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
        string url = vault.Get($"sub:{name}") ?? throw new KeyNotFoundException($"来源 {name} 没有订阅链接");
        return Import(name, url, null, clientPid);
    }

    /// <summary>列出来源和节点（节点只给名字、类型、协议；不给服务器、密码）。</summary>
    /// <returns>JSON。</returns>
    public JsonObject List()
    {
        lock (sync)
        {
            JsonArray nodes = new(LoadNodes()["nodes"]!.AsArray().OfType<JsonObject>().Select(n => (JsonNode)new JsonObject
            {
                ["id"] = n["id"]!.GetValue<string>(),
                ["source"] = n["source"]!.GetValue<string>(),
                ["name"] = n["name"]!.GetValue<string>(),
                ["type"] = n["type"]!.GetValue<string>(),
                ["udp"] = n["transport"]!.GetValue<byte>() == 17,
            }).ToArray()); // 节点摘要
            return new JsonObject { ["sources"] = LoadSources(), ["nodes"] = nodes };
        }
    }

    /// <summary>导出来源清单和全部节点（含密码等字段，只给备份用）。</summary>
    /// <returns>sources 数组 + nodes 数组。</returns>
    public JsonObject Export()
    {
        lock (sync)
        {
            return new JsonObject { ["sources"] = LoadSources(), ["nodes"] = LoadNodes()["nodes"]!.DeepClone() };
        }
    }

    /// <summary>从备份恢复：同名（或同 id）来源整体覆盖（连同旧节点），其余不动；保留备份里的来源 id 和节点 id。</summary>
    /// <param name="backupSources">备份里的来源。</param>
    /// <param name="backupNodes">备份里的节点。</param>
    public void Restore(JsonArray backupSources, JsonArray backupNodes)
    {
        lock (sync)
        {
            JsonArray sources = LoadSources(); // 现有来源
            JsonObject nodes = LoadNodes(); // 现有节点库
            JsonArray list = nodes["nodes"]!.AsArray(); // 节点数组
            foreach (JsonObject incoming in backupSources.OfType<JsonObject>())
            {
                string name = incoming["name"]!.GetValue<string>(); // 来源名
                string id = incoming["id"]!.GetValue<string>(); // 来源 id
                foreach (JsonObject old in sources.OfType<JsonObject>()
                    .Where(s => s["name"]?.GetValue<string>() == name || s["id"]?.GetValue<string>() == id).ToList())
                {
                    string oldId = old["id"]!.GetValue<string>(); // 被覆盖来源的 id
                    sources.Remove(old);
                    foreach (JsonNode? node in list.Where(n => n?["source"]?.GetValue<string>() == oldId).ToList())
                    {
                        list.Remove(node);
                    }
                }

                sources.Add(incoming.DeepClone());
                foreach (JsonObject node in backupNodes.OfType<JsonObject>().Where(n => n["source"]?.GetValue<string>() == id))
                {
                    list.Add(node.DeepClone());
                }
            }

            SaveNodes(nodes);
            SecureStore.WriteAtomic(Path.Combine(directory, "sources.json"), Encoding.UTF8.GetBytes(sources.ToJsonString()));
        }
    }

    /// <summary>按 id 取节点完整定义（只在 Guard 内部用）。</summary>
    /// <param name="id">节点 id。</param>
    /// <returns>节点。</returns>
    public NodeDef GetNode(string id)
    {
        lock (sync)
        {
            JsonObject node = LoadNodes()["nodes"]!.AsArray().OfType<JsonObject>()
                .FirstOrDefault(n => n["id"]?.GetValue<string>() == id) ?? throw new KeyNotFoundException($"没有节点 {id}"); // 节点
            return new NodeDef(node["name"]!.GetValue<string>(), node["type"]!.GetValue<string>(),
                node["server"]!.GetValue<string>(), node["port"]!.GetValue<ushort>(), node["transport"]!.GetValue<byte>(),
                node["mihomo"]!.AsObject().DeepClone().AsObject());
        }
    }

    /// <summary>直连下载订阅（UA 用 clash.meta 拿 Mihomo 格式；限大小和时长）。</summary>
    /// <param name="url">订阅链接。</param>
    /// <returns>内容和 subscription-userinfo 头。</returns>
    private static (string Text, string? UserInfo) Download(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("https" or "http"))
        {
            throw new InvalidDataException("订阅链接必须是 http(s)");
        }

        using HttpClient http = new(new SocketsHttpHandler { UseProxy = false, AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = MaxDownloadBytes,
        }; // 直连客户端
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("clash.meta", null));
        using HttpResponseMessage response = http.GetAsync(uri).GetAwaiter().GetResult(); // 响应
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidDataException($"订阅下载失败：HTTP {(int)response.StatusCode}");
        }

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
