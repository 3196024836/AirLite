using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>
/// 保管库（§10.1）：订阅链接、CPA key 等秘密。文件 Data\vault\vault.bin，目录只有 SYSTEM 能访问；
/// 每条记录 AES-256-GCM 单独加密，附加数据（AAD）= 名字 + 版本号，防止记录被互换；
/// 数据密钥用 DPAPI 本机范围 + 附加熵保护。界面只拿到打码值，看明文要走 reveal（只有已安装的 AirLite.exe 或管理员能调，见 PipeServer），每次都记审计。
/// </summary>
internal sealed class Vault
{
    private static readonly byte[] Entropy = "AirLite.Vault/1"u8.ToArray(); // DPAPI 附加熵

    private readonly string directory; // 保管库目录
    private readonly string filePath; // vault.bin
    private readonly string auditPath; // 审计日志
    private readonly object sync = new(); // 读写互斥
    private byte[]? dataKey; // 数据密钥（首次使用时解开）

    /// <summary>创建保管库访问对象（目录不存在则建，并收紧权限）。</summary>
    /// <param name="dataDir">数据根目录。</param>
    public Vault(string dataDir)
    {
        directory = Path.Combine(dataDir, "vault");
        filePath = Path.Combine(directory, "vault.bin");
        auditPath = Path.Combine(directory, "audit.log");
        SecureStore.EnsurePrivateDirectory(directory);
    }

    /// <summary>启动时把所有秘密登记到日志脱敏表。</summary>
    public void RegisterSecretsForRedaction()
    {
        lock (sync)
        {
            JsonObject file = Load(); // 文件
            foreach ((string name, _) in Records(file))
            {
                Log.AddSecret(DecryptLocked(file, name));
            }
        }
    }

    /// <summary>列出全部记录（只给打码值）。</summary>
    /// <returns>记录数组。</returns>
    public JsonArray List()
    {
        lock (sync)
        {
            JsonObject file = Load(); // 文件
            JsonArray list = []; // 结果
            foreach ((string name, JsonObject record) in Records(file))
            {
                list.Add(new JsonObject
                {
                    ["name"] = name,
                    ["kind"] = record["kind"]?.GetValue<string>(),
                    ["note"] = record["note"]?.GetValue<string>(),
                    ["masked"] = Mask(DecryptLocked(file, name)),
                    ["updatedAt"] = record["updatedAt"]?.GetValue<string>(),
                });
            }

            return list;
        }
    }

    /// <summary>导出全部记录的明文（只给备份用，不出 Guard；记一条审计）。</summary>
    /// <returns>名字、类别、备注、明文值。</returns>
    public List<(string Name, string? Kind, string? Note, string Value)> ExportAll()
    {
        lock (sync)
        {
            JsonObject file = Load(); // 文件
            List<(string, string?, string?, string)> items = Records(file).Select(r => (r.Name, r.Record["kind"]?.GetValue<string>(),
                r.Record["note"]?.GetValue<string>(), DecryptLocked(file, r.Name))).ToList(); // 全部记录
            Audit("export", "*", Environment.ProcessId);
            return items;
        }
    }

    /// <summary>写入或覆盖一条记录（版本号加一）。</summary>
    /// <param name="name">名字（如 sub:机场A、cpa:key）。</param>
    /// <param name="kind">类别：subscription / apikey / other。</param>
    /// <param name="value">明文值。</param>
    /// <param name="note">备注。</param>
    /// <param name="clientPid">发起方 PID（审计用）。</param>
    public void Put(string name, string kind, string value, string? note, int clientPid)
    {
        ValidateName(name);
        Log.AddSecret(value);
        lock (sync)
        {
            JsonObject file = Load(); // 文件
            JsonObject records = file["records"]!.AsObject(); // 记录表
            long ver = (records[name]?["ver"]?.GetValue<long>() ?? 0) + 1; // 新版本号
            byte[] nonce = RandomNumberGenerator.GetBytes(12); // GCM 随机数
            byte[] plain = Encoding.UTF8.GetBytes(value); // 明文
            byte[] cipher = new byte[plain.Length]; // 密文
            byte[] tag = new byte[16]; // 认证标签
            using (AesGcm aes = new(Key(file), 16))
            {
                aes.Encrypt(nonce, plain, cipher, tag, Aad(name, ver));
            }

            CryptographicOperations.ZeroMemory(plain);
            records[name] = new JsonObject
            {
                ["kind"] = kind,
                ["note"] = note,
                ["ver"] = ver,
                ["nonce"] = Convert.ToBase64String(nonce),
                ["cipher"] = Convert.ToBase64String(cipher),
                ["tag"] = Convert.ToBase64String(tag),
                ["updatedAt"] = DateTime.Now.ToString("O"),
            };
            Save(file);
            Audit("put", name, clientPid);
        }
    }

    /// <summary>Guard 内部取明文（不记审计，不出 Guard）。</summary>
    /// <param name="name">名字。</param>
    /// <returns>明文；没有返回 null。</returns>
    public string? Get(string name)
    {
        lock (sync)
        {
            JsonObject file = Load(); // 文件
            return file["records"]![name] is null ? null : DecryptLocked(file, name);
        }
    }

    /// <summary>给用户看明文（客户端负责 30 s 自动打码）；每次都记审计。</summary>
    /// <param name="name">名字。</param>
    /// <param name="clientPid">发起方 PID。</param>
    /// <returns>明文。</returns>
    public string Reveal(string name, int clientPid)
    {
        string value = Get(name) ?? throw new KeyNotFoundException($"保管库没有 {name}"); // 明文
        lock (sync)
        {
            Audit("reveal", name, clientPid);
        }

        return value;
    }

    /// <summary>删除一条记录。</summary>
    /// <param name="name">名字。</param>
    /// <param name="clientPid">发起方 PID。</param>
    /// <returns>是否存在并已删除。</returns>
    public bool Delete(string name, int clientPid)
    {
        lock (sync)
        {
            JsonObject file = Load(); // 文件
            bool removed = file["records"]!.AsObject().Remove(name); // 是否删除
            if (removed)
            {
                Save(file);
                Audit("delete", name, clientPid);
            }

            return removed;
        }
    }

    /// <summary>打码：URL 只露协议和主机，其他只露前 4 后 2 位。</summary>
    /// <param name="value">明文。</param>
    /// <returns>打码值。</returns>
    public static string Mask(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && uri.Scheme.StartsWith("http", StringComparison.Ordinal))
        {
            return $"{uri.Scheme}://{uri.Host}/••••••";
        }

        return value.Length <= 8 ? "••••••" : $"{value[..4]}••••••{value[^2..]}";
    }

    /// <summary>名字只许字母数字和 : _ - . 以及中文，长度 1–64。</summary>
    /// <param name="name">名字。</param>
    public static void ValidateName(string name)
    {
        bool ok = name.Length is > 0 and <= 64
            && name.All(c => char.IsLetterOrDigit(c) || c is ':' or '_' or '-' or '.'); // 是否合法
        if (!ok)
        {
            throw new InvalidDataException($"保管库名字不合法：{name}");
        }
    }

    /// <summary>读文件（不存在则返回带新数据密钥的空库，尚未写盘）。</summary>
    /// <returns>文件 JSON。</returns>
    private JsonObject Load()
    {
        if (File.Exists(filePath))
        {
            return JsonNode.Parse(File.ReadAllBytes(filePath))!.AsObject();
        }

        byte[] key = RandomNumberGenerator.GetBytes(32); // 新数据密钥
        JsonObject empty = new()
        {
            ["format"] = "airlite-vault/1",
            ["key"] = Convert.ToBase64String(SecureStore.Protect(key, Entropy)),
            ["records"] = new JsonObject(),
        }; // 空库
        dataKey = key;
        return empty;
    }

    /// <summary>写文件（原子替换）。</summary>
    /// <param name="file">文件 JSON。</param>
    private void Save(JsonObject file) => SecureStore.WriteAtomic(filePath, Encoding.UTF8.GetBytes(file.ToJsonString()));

    /// <summary>取数据密钥（缓存在内存里）。</summary>
    /// <param name="file">文件 JSON。</param>
    /// <returns>32 字节密钥。</returns>
    private byte[] Key(JsonObject file) =>
        dataKey ??= SecureStore.Unprotect(Convert.FromBase64String(file["key"]!.GetValue<string>()), Entropy);

    /// <summary>解密一条记录（调用方持有 sync）。认证失败说明被改过，直接抛出。</summary>
    /// <param name="file">文件 JSON。</param>
    /// <param name="name">名字。</param>
    /// <returns>明文。</returns>
    private string DecryptLocked(JsonObject file, string name)
    {
        JsonObject record = file["records"]![name]!.AsObject(); // 记录
        byte[] nonce = Convert.FromBase64String(record["nonce"]!.GetValue<string>()); // 随机数
        byte[] cipher = Convert.FromBase64String(record["cipher"]!.GetValue<string>()); // 密文
        byte[] tag = Convert.FromBase64String(record["tag"]!.GetValue<string>()); // 标签
        byte[] plain = new byte[cipher.Length]; // 明文
        using (AesGcm aes = new(Key(file), 16))
        {
            aes.Decrypt(nonce, cipher, tag, plain, Aad(name, record["ver"]!.GetValue<long>()));
        }

        string value = Encoding.UTF8.GetString(plain); // 字符串
        CryptographicOperations.ZeroMemory(plain);
        return value;
    }

    /// <summary>附加数据：名字 + 版本。</summary>
    /// <param name="name">名字。</param>
    /// <param name="ver">版本。</param>
    /// <returns>AAD 字节。</returns>
    private static byte[] Aad(string name, long ver) => Encoding.UTF8.GetBytes($"{name}\n{ver}");

    /// <summary>枚举记录。</summary>
    /// <param name="file">文件 JSON。</param>
    /// <returns>名字与记录。</returns>
    private static IEnumerable<(string Name, JsonObject Record)> Records(JsonObject file) =>
        file["records"]!.AsObject().Select(pair => (pair.Key, pair.Value!.AsObject())).ToList();

    /// <summary>保管库审计的最后几行（新的在前；只有动作、名字、PID、程序，没有值）。</summary>
    /// <param name="limit">行数。</param>
    /// <returns>文本行。</returns>
    public List<string> AuditTail(int limit) => Log.TailFile(auditPath, limit);

    /// <summary>写审计行（只记动作、名字、PID 和程序路径，不记值）。</summary>
    /// <param name="action">动作。</param>
    /// <param name="name">名字。</param>
    /// <param name="clientPid">PID。</param>
    private void Audit(string action, string name, int clientPid)
    {
        string line = $"{DateTime.Now:O}\t{action}\t{name}\tpid={clientPid}\t{PipeServer.ImagePath(clientPid)}"; // 审计行
        File.AppendAllText(auditPath, line + Environment.NewLine, Encoding.UTF8);
        Log.Write($"保管库 {action}：{name}（pid={clientPid}）");
    }
}
