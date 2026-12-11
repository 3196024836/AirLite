using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>反代的外网访问方式（决定监听哪、外网请求放不放行；任何一种都必须带 key）。</summary>
internal static class RelayAccess
{
    public const string Local = "local"; // 只许本机（默认）
    public const string Tailscale = "tailscale"; // 走 Tailscale 内网
    public const string Domain = "domain"; // 自有域名或公网 IP
    public const string Cloudflare = "cloudflare"; // Cloudflare quick tunnel

    /// <summary>全部合法取值。</summary>
    public static readonly string[] All = [Local, Tailscale, Domain, Cloudflare];

    /// <summary>该方式是否会让外网（非本机）请求进来。</summary>
    /// <param name="access">访问方式。</param>
    /// <returns>非本机方式返回 true。</returns>
    public static bool AllowsExternal(string access) => access != Local;

    /// <summary>
    /// 前门该监听哪些地址。只有「自有域名或公网 IP」要监听全部网卡；Tailscale 只听回环 + Tailscale 网卡地址
    /// （Tailscale 没在线就只听回环）；本机和 Cloudflare 隧道（cloudflared 从本机连进来）只听回环。
    /// </summary>
    /// <param name="access">访问方式。</param>
    /// <param name="tailscale">本机 Tailscale 地址；没有为 null。</param>
    /// <returns>监听地址，第一个恒为回环。</returns>
    public static IReadOnlyList<IPAddress> BindAddresses(string access, IPAddress? tailscale) => access switch
    {
        Domain => [IPAddress.Any],
        Tailscale when tailscale is not null && RelayHost.IsTailscaleAddress(tailscale) => [IPAddress.Loopback, tailscale],
        _ => [IPAddress.Loopback],
    };
}

/// <summary>一把反代 key 的记录。只存哈希，明文只在生成那一刻交给调用方。</summary>
internal sealed class RelayKey
{
    public string Id { get; init; } = ""; // 编号（短随机串，不是 key 本身）
    public string Name { get; set; } = ""; // 名字（给人看，如“笔记本 Claude Code”）
    public string Hash { get; init; } = ""; // key 的 SHA-256（十六进制小写）
    public string Tail { get; init; } = ""; // key 末 4 位，打码显示用
    public DateTime CreatedAt { get; init; } // 创建时间
    public bool Disabled { get; set; } // 是否停用
    public long Requests { get; set; } // 放行的请求数（含外网）
    public long ExternalRequests { get; set; } // 其中外网请求数
    public DateTime? LastUsedAt { get; set; } // 最近一次使用
    public bool LastExternal { get; set; } // 最近一次是不是外网请求

    /// <summary>打码显示：前缀 + 末 4 位，其余是圆点。</summary>
    public string Masked => $"{RelayKeyStore.Prefix}••••••{Tail}";

    /// <summary>转成 JSON（不含明文；含哈希，备份用）。</summary>
    /// <param name="withHash">是否带哈希（备份导出带，界面不带）。</param>
    /// <returns>JSON。</returns>
    public JsonObject ToJson(bool withHash)
    {
        JsonObject json = new()
        {
            ["id"] = Id, ["name"] = Name, ["masked"] = Masked, ["tail"] = Tail, ["createdAt"] = CreatedAt.ToString("O"),
            ["disabled"] = Disabled, ["requests"] = Requests, ["externalRequests"] = ExternalRequests,
            ["lastUsedAt"] = LastUsedAt?.ToString("O"), ["lastExternal"] = LastExternal,
        }; // 一把 key
        if (withHash)
        {
            json["hash"] = Hash;
        }

        return json;
    }

    /// <summary>从 JSON 读回（备份导入、读盘用）；字段不合法就抛。</summary>
    /// <param name="json">JSON。</param>
    /// <returns>记录。</returns>
    public static RelayKey FromJson(JsonObject json)
    {
        string hash = json["hash"]?.GetValue<string>() ?? ""; // 哈希
        string id = json["id"]?.GetValue<string>() ?? ""; // 编号
        string tail = json["tail"]?.GetValue<string>() ?? ""; // 末位
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit) || id.Length is 0 or > 32 || tail.Length > 8)
        {
            throw new InvalidDataException("key 记录不合法（编号、哈希或末位格式不对）");
        }

        return new RelayKey
        {
            Id = id, Hash = hash.ToLowerInvariant(), Tail = tail, Name = RelayKeyStore.CheckName(json["name"]?.GetValue<string>() ?? ""),
            CreatedAt = DateTime.TryParse(json["createdAt"]?.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime created) ? created : DateTime.Now,
            Disabled = json["disabled"]?.GetValue<bool>() ?? false,
            Requests = Math.Max(0, json["requests"]?.GetValue<long>() ?? 0),
            ExternalRequests = Math.Max(0, json["externalRequests"]?.GetValue<long>() ?? 0),
            LastUsedAt = DateTime.TryParse(json["lastUsedAt"]?.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime used) ? used : null,
            LastExternal = json["lastExternal"]?.GetValue<bool>() ?? false,
        };
    }
}

/// <summary>
/// 反代 key 库：多把命名 key，每把有统计。文件 Data\relay\keys.bin（DPAPI 加密，附加熵固定）；
/// 里面只有哈希，没有明文，所以备份、日志、界面都拿不到 key 本身。
/// key 形如 sk-airlite- + 40 位随机十六进制（160 位随机数，SHA-256 足够，不需要慢哈希）。
/// 用量统计攒着写盘（最多每 10 秒一次），停止时补写。
/// </summary>
internal sealed class RelayKeyStore
{
    public const string Prefix = "sk-airlite-"; // key 前缀
    public const int MaxKeys = 20; // 最多几把
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AirLite.RelayKeys/1"); // 加密附加熵
    private static readonly TimeSpan FlushEvery = TimeSpan.FromSeconds(10); // 统计写盘最小间隔

    private readonly string path; // keys.bin；空串 = 只放内存（测试用）
    private readonly object sync = new(); // 读写互斥
    private readonly List<RelayKey> keys = []; // 全部 key
    private readonly HashSet<string> adopted = []; // 已收编过的旧 key 哈希（删了也不再收编）
    private DateTime lastFlush = DateTime.MinValue; // 上次写盘时间
    private bool dirty; // 有没写盘的统计

    /// <summary>创建并读盘。</summary>
    /// <param name="path">keys.bin 路径；空串 = 只放内存。</param>
    public RelayKeyStore(string path)
    {
        this.path = path;
        Load();
    }

    /// <summary>当前 key 数。</summary>
    public int Count
    {
        get
        {
            lock (sync)
            {
                return keys.Count;
            }
        }
    }

    /// <summary>名字规范：去首尾空白，1–40 个字符，不含控制字符。</summary>
    /// <param name="name">名字。</param>
    /// <returns>规范后的名字。</returns>
    public static string CheckName(string name)
    {
        string trimmed = name.Trim(); // 去空白
        if (trimmed.Length is 0 or > 40 || trimmed.Any(char.IsControl))
        {
            throw new InvalidDataException("key 的名字要 1–40 个字符，不能有控制字符");
        }

        return trimmed;
    }

    /// <summary>算 key 的哈希。</summary>
    /// <param name="key">key 明文。</param>
    /// <returns>SHA-256 十六进制小写。</returns>
    public static string HashOf(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    /// <summary>生成一把新 key。明文只在返回值里出现这一次。</summary>
    /// <param name="name">名字（不能和已有的重名）。</param>
    /// <returns>(记录, 明文)。</returns>
    public (RelayKey Record, string Plain) Create(string name)
    {
        string plain = Prefix + RandomNumberGenerator.GetHexString(40, lowercase: true); // 明文
        return (Add(CheckName(name), plain), plain);
    }

    /// <summary>收编一把已有的 key（旧版本或迁移来的）。同一把只收一次。</summary>
    /// <param name="name">名字。</param>
    /// <param name="plain">明文。</param>
    /// <returns>收编了返回 true；这把以前收编过（含已被删掉的）返回 false。</returns>
    public bool Adopt(string name, string plain)
    {
        string hash = HashOf(plain); // 哈希
        lock (sync)
        {
            if (adopted.Contains(hash) || keys.Any(k => k.Hash == hash))
            {
                return false;
            }

            adopted.Add(hash);
        }

        Add(UniqueName(name), plain);
        return true;
    }

    /// <summary>这把明文是不是库里的一把（含停用的）。</summary>
    /// <param name="plain">明文。</param>
    /// <returns>是否。</returns>
    public bool Has(string plain)
    {
        string hash = HashOf(plain); // 哈希
        lock (sync)
        {
            return keys.Any(k => k.Hash == hash);
        }
    }

    /// <summary>按出示的明文找 key（哈希比对，定长比较）。</summary>
    /// <param name="plain">出示的 key。</param>
    /// <returns>记录；没有返回 null。</returns>
    public RelayKey? Find(string plain)
    {
        byte[] probe = SHA256.HashData(Encoding.UTF8.GetBytes(plain)); // 出示的哈希
        lock (sync)
        {
            RelayKey? found = null; // 命中的
            foreach (RelayKey key in keys)
            {
                if (CryptographicOperations.FixedTimeEquals(probe, Convert.FromHexString(key.Hash)))
                {
                    found = key;
                }
            }

            return found;
        }
    }

    /// <summary>记一次放行的请求。</summary>
    /// <param name="id">key 编号。</param>
    /// <param name="external">是否外网请求。</param>
    public void Record(string id, bool external)
    {
        lock (sync)
        {
            RelayKey? key = keys.FirstOrDefault(k => k.Id == id); // 这把 key
            if (key is null)
            {
                return;
            }

            key.Requests++;
            key.ExternalRequests += external ? 1 : 0;
            key.LastUsedAt = DateTime.Now;
            key.LastExternal = external;
            dirty = true;
            if (DateTime.Now - lastFlush >= FlushEvery)
            {
                try
                {
                    SaveLocked();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // 统计落盘失败不能拖垮请求：内存里已记，标回“待写”，下个周期再写
                    dirty = true;
                    Log.Write($"反代：key 统计写盘失败（{Log.Redact(error.Message)}），稍后重试");
                }
            }
        }
    }

    /// <summary>停用或启用。</summary>
    /// <param name="id">编号。</param>
    /// <param name="disabled">是否停用。</param>
    public void SetDisabled(string id, bool disabled)
    {
        lock (sync)
        {
            ById(id).Disabled = disabled;
            SaveLocked();
        }

        if (disabled)
        {
            Revoked?.Invoke(id);
        }
    }

    /// <summary>某把 key 被停用或删除（锁外触发）：前门据此立刻掐断它正在跑的连接。</summary>
    public event Action<string>? Revoked;

    /// <summary>这把 key 现在还能不能用（存在且没停用）。</summary>
    /// <param name="id">编号。</param>
    /// <returns>能用返回 true。</returns>
    public bool IsUsable(string id)
    {
        lock (sync)
        {
            return keys.Any(k => k.Id == id && !k.Disabled);
        }
    }

    /// <summary>当前能用的 key 编号（调用方持有 sync）。</summary>
    /// <returns>编号集合。</returns>
    private HashSet<string> UsableIdsLocked() => keys.Where(k => !k.Disabled).Select(k => k.Id).ToHashSet();

    /// <summary>改名。</summary>
    /// <param name="id">编号。</param>
    /// <param name="name">新名字。</param>
    public void Rename(string id, string name)
    {
        string checkedName = CheckName(name); // 新名字
        lock (sync)
        {
            if (keys.Any(k => k.Id != id && string.Equals(k.Name, checkedName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException($"已经有叫“{checkedName}”的 key");
            }

            ById(id).Name = checkedName;
            SaveLocked();
        }
    }

    /// <summary>删除（删了就永远验不过，统计一并没了）。</summary>
    /// <param name="id">编号。</param>
    public void Delete(string id)
    {
        lock (sync)
        {
            keys.Remove(ById(id));
            SaveLocked();
        }

        Revoked?.Invoke(id);
    }

    /// <summary>取一把的详情。</summary>
    /// <param name="id">编号。</param>
    /// <returns>JSON（不含明文、不含哈希）。</returns>
    public JsonObject Detail(string id)
    {
        lock (sync)
        {
            return ById(id).ToJson(false);
        }
    }

    /// <summary>全部 key（给界面，不含哈希）。</summary>
    /// <returns>数组。</returns>
    public JsonArray List()
    {
        lock (sync)
        {
            return new JsonArray(keys.OrderBy(k => k.CreatedAt).Select(k => (JsonNode)k.ToJson(false)).ToArray());
        }
    }

    /// <summary>导出全部记录（含哈希、统计，不含明文），备份用。</summary>
    /// <returns>JSON：{ keys, adopted }。</returns>
    public JsonObject Export()
    {
        lock (sync)
        {
            return new JsonObject
            {
                ["keys"] = new JsonArray(keys.OrderBy(k => k.CreatedAt).ThenBy(k => k.Id, StringComparer.Ordinal).Select(k => (JsonNode)k.ToJson(true)).ToArray()),
                ["adopted"] = new JsonArray(adopted.Order(StringComparer.Ordinal).Select(h => (JsonNode)JsonValue.Create(h)!).ToArray()),
            };
        }
    }

    /// <summary>先校验：备份里的 key 记录是否都合法（不动现有数据）。</summary>
    /// <param name="exported">Export 的结果。</param>
    /// <returns>解析好的记录。</returns>
    public static List<RelayKey> Validate(JsonObject exported)
    {
        List<RelayKey> list = (exported["keys"] as JsonArray ?? []).OfType<JsonObject>().Select(RelayKey.FromJson).ToList(); // 记录
        if (list.Select(k => k.Id).Distinct().Count() != list.Count || list.Select(k => k.Hash).Distinct().Count() != list.Count)
        {
            throw new InvalidDataException("备份里的 key 编号或哈希重复");
        }

        if (list.Count > MaxKeys)
        {
            throw new InvalidDataException($"备份里的 key 超过 {MaxKeys} 把");
        }

        foreach (JsonNode? hash in exported["adopted"] as JsonArray ?? [])
        {
            string text = hash?.GetValue<string>() ?? ""; // 已收编哈希
            if (text.Length != 64 || !text.All(Uri.IsHexDigit))
            {
                throw new InvalidDataException("备份里的已收编记录不合法");
            }
        }

        return list;
    }

    /// <summary>导入：同编号覆盖、同哈希（别的编号）覆盖，其余保留。调用前应已 Validate。</summary>
    /// <param name="exported">Export 的结果。</param>
    public void Import(JsonObject exported)
    {
        List<RelayKey> incoming = Validate(exported); // 已校验的记录
        HashSet<string> lost; // 导入前能用、导入后不能用了的编号
        lock (sync)
        {
            HashSet<string> before = UsableIdsLocked(); // 导入前能用的
            foreach (RelayKey key in incoming)
            {
                keys.RemoveAll(k => k.Id == key.Id || k.Hash == key.Hash);
                keys.Add(key);
            }

            foreach (JsonNode? hash in exported["adopted"] as JsonArray ?? [])
            {
                adopted.Add(hash!.GetValue<string>().ToLowerInvariant());
            }

            while (keys.Count > MaxKeys)
            {
                keys.Remove(keys.OrderBy(k => k.CreatedAt).First());
            }

            SaveLocked();
            before.ExceptWith(UsableIdsLocked());
            lost = before;
        }

        foreach (string id in lost)
        {
            Revoked?.Invoke(id);
        }
    }

    /// <summary>把没写盘的统计写盘。</summary>
    public void Flush()
    {
        lock (sync)
        {
            if (dirty)
            {
                SaveLocked();
            }
        }
    }

    /// <summary>加一把（调用方已规范名字）。</summary>
    /// <param name="name">名字。</param>
    /// <param name="plain">明文。</param>
    /// <returns>记录。</returns>
    private RelayKey Add(string name, string plain)
    {
        lock (sync)
        {
            if (keys.Count >= MaxKeys)
            {
                throw new InvalidOperationException($"最多 {MaxKeys} 把 key，先删掉不用的");
            }

            if (keys.Any(k => string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException($"已经有叫“{name}”的 key");
            }

            RelayKey key = new()
            {
                Id = RandomNumberGenerator.GetHexString(8, lowercase: true), Name = name, Hash = HashOf(plain),
                Tail = plain[^4..], CreatedAt = DateTime.Now,
            }; // 新记录
            keys.Add(key);
            SaveLocked();
            return key;
        }
    }

    /// <summary>给收编的 key 找个不重名的名字。</summary>
    /// <param name="name">想要的名字。</param>
    /// <returns>不重名的名字。</returns>
    private string UniqueName(string name)
    {
        lock (sync)
        {
            string candidate = name; // 候选
            for (int n = 2; keys.Any(k => string.Equals(k.Name, candidate, StringComparison.OrdinalIgnoreCase)); n++)
            {
                candidate = $"{name} {n}";
            }

            return candidate;
        }
    }

    /// <summary>按编号找（调用方持锁）。</summary>
    /// <param name="id">编号。</param>
    /// <returns>记录；没有就抛。</returns>
    private RelayKey ById(string id) =>
        keys.FirstOrDefault(k => k.Id == id) ?? throw new InvalidDataException("没有这把 key（可能已删除）");

    /// <summary>读盘；文件坏了就抛（不悄悄当空库，免得 key 无声消失）。</summary>
    private void Load()
    {
        if (path.Length == 0 || !File.Exists(path))
        {
            return;
        }

        byte[] plain = SecureStore.Unprotect(File.ReadAllBytes(path), Entropy); // 明文 JSON
        try
        {
            JsonObject root = JsonNode.Parse(plain)!.AsObject(); // 内容
            keys.AddRange(Validate(root));
            foreach (JsonNode? hash in root["adopted"] as JsonArray ?? [])
            {
                adopted.Add(hash!.GetValue<string>());
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>写盘（调用方持锁）。</summary>
    private void SaveLocked()
    {
        dirty = false;
        lastFlush = DateTime.Now;
        if (path.Length == 0)
        {
            return;
        }

        byte[] plain = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["keys"] = new JsonArray(keys.Select(k => (JsonNode)k.ToJson(true)).ToArray()),
            ["adopted"] = new JsonArray(adopted.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray()),
        }.ToJsonString()); // 明文 JSON
        try
        {
            SecureStore.WriteAtomic(path, SecureStore.Protect(plain, Entropy));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }
}

/// <summary>网关一次判定的结果。</summary>
/// <param name="Allowed">是否放行。</param>
/// <param name="Status">不放行时回的 HTTP 状态码。</param>
/// <param name="Reason">不放行的原因（白话，给调用方看）。</param>
/// <param name="External">是否按外网请求处理。</param>
/// <param name="KeyId">放行时命中的 key 编号。</param>
internal sealed record GateDecision(bool Allowed, int Status, string Reason, bool External, string? KeyId);

/// <summary>
/// 反代网关的判定规则（纯逻辑，不碰网络）：
/// 一、非本机来源，或请求头带了 cf-connecting-ip / x-forwarded-for 等转发头（隧道、反向代理转进来的），一律按外网请求处理；
/// 二、访问方式是“只许本机”时，外网请求直接拒；
/// 三、不管本机还是外网，都必须带库里存在且没停用的 key（x-api-key 或 Authorization: Bearer）。
/// </summary>
internal static class RelayGate
{
    /// <summary>出现任何一个就说明请求是被转进来的，不是本机程序直连。</summary>
    public static readonly string[] ForwardedHeaders =
    [
        "cf-connecting-ip", "cf-connecting-ipv6", "cf-ray", "cf-visitor", "x-forwarded-for", "x-forwarded-host",
        "x-forwarded-proto", "x-real-ip", "forwarded", "true-client-ip",
    ];

    /// <summary>是否外网请求。</summary>
    /// <param name="remote">对端地址。</param>
    /// <param name="headers">请求头（名字不分大小写）。</param>
    /// <returns>外网请求返回 true。</returns>
    public static bool IsExternal(IPAddress? remote, IReadOnlyDictionary<string, string> headers)
    {
        if (remote is null)
        {
            return true;
        }

        IPAddress address = remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote; // 去掉 IPv4 映射
        return !IPAddress.IsLoopback(address) || ForwardedHeaders.Any(headers.ContainsKey);
    }

    /// <summary>取出示的 key：x-api-key 优先，其次 Authorization: Bearer。</summary>
    /// <param name="headers">请求头。</param>
    /// <returns>key；没带返回 null。</returns>
    public static string? PresentedKey(IReadOnlyDictionary<string, string> headers)
    {
        if (headers.TryGetValue("x-api-key", out string? direct) && direct.Trim().Length > 0)
        {
            return direct.Trim();
        }

        if (headers.TryGetValue("authorization", out string? auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            && auth[7..].Trim().Length > 0)
        {
            return auth[7..].Trim();
        }

        return null;
    }

    /// <summary>判一次请求。</summary>
    /// <param name="remote">对端地址。</param>
    /// <param name="headers">请求头（键小写）。</param>
    /// <param name="access">当前访问方式（RelayAccess）。</param>
    /// <param name="store">key 库。</param>
    /// <returns>判定。</returns>
    public static GateDecision Decide(IPAddress? remote, IReadOnlyDictionary<string, string> headers, string access, RelayKeyStore store)
    {
        bool external = IsExternal(remote, headers); // 是否外网
        if (external && !RelayAccess.AllowsExternal(access))
        {
            return new GateDecision(false, 403, "当前只允许本机访问。要从别处连，先在 AirLite「反代 → 外网访问」里选一种方式", true, null);
        }

        string? presented = PresentedKey(headers); // 出示的 key
        if (presented is null)
        {
            return new GateDecision(false, 401, "没带 key：请求头加 x-api-key 或 Authorization: Bearer", external, null);
        }

        RelayKey? found = store.Find(presented); // 命中的 key
        if (found is null)
        {
            return new GateDecision(false, 401, "key 不对或已删除", external, null);
        }

        return found.Disabled
            ? new GateDecision(false, 403, "这把 key 已停用", external, null)
            : new GateDecision(true, 200, "", external, found.Id);
    }
}
