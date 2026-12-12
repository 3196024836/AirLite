using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>
/// 加密备份与恢复（阶段 6，06 §6.4）：文件 Data\backups\airlite-yyyyMMdd-HHmmss.alb，格式 ALB1 =
/// 魔数(4) + 盐(16) + 迭代次数(4，小端) + 随机数(12) + AES-256-GCM 密文 + 标签(16)；密钥 = PBKDF2-HMAC-SHA256(口令, 盐, 600000)。
/// 头部（魔数、盐、迭代次数）作附加数据，被改会认证失败。一律要口令（≥ 10 位）；文件名之外没有任何明文。
/// 内容：settings、工作区配置与出口历史、线路来源与节点、保管库全部记录、反代账号授权。不含浏览资料、日志、运行目录。
/// 不联网：只做本地保留份数和可选的复制到另一个本地文件夹。
/// </summary>
internal sealed class Backup : IDisposable
{
    public const string PassphraseName = "backup:passphrase"; // 保管库里自动备份口令的名字
    private const int Iterations = 600_000; // PBKDF2 迭代次数（OWASP 对 PBKDF2-SHA256 的建议值）
    private const int MinPassphrase = 10; // 口令最短长度
    private const int SaltSize = 16; // 盐长度
    private const int NonceSize = 12; // GCM 随机数长度
    private const int TagSize = 16; // GCM 标签长度
    private const int HeaderSize = 4 + SaltSize + 4; // 魔数 + 盐 + 迭代次数
    private const long MaxFileBytes = 256L * 1024 * 1024; // 恢复时备份文件最大 256 MB
    private const int AutoCheckMs = 30_000; // 自动备份检查间隔
    private static readonly byte[] Magic = "ALB1"u8.ToArray(); // 魔数
    private static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1); // 自动备份失败后多久重试

    private readonly GuardCore core; // 核心
    private readonly string directory; // Data\backups
    private readonly string lastPath; // last.json
    private readonly object sync = new(); // 备份/恢复互斥
    private readonly CancellationTokenSource stop = new(); // 停止信号
    private Thread? timer; // 自动备份线程
    private DateTime nextTry = DateTime.MinValue; // 自动备份下次最早尝试时间

    /// <summary>创建备份服务（建目录并收紧权限，不启动线程）。</summary>
    /// <param name="core">核心。</param>
    /// <param name="dataDir">数据根目录。</param>
    public Backup(GuardCore core, string dataDir)
    {
        this.core = core;
        directory = Path.Combine(dataDir, "backups");
        lastPath = Path.Combine(directory, "last.json");
        SecureStore.EnsurePrivateDirectory(directory);
    }

    /// <summary>启动自动备份线程。</summary>
    public void Start()
    {
        timer = new Thread(AutoLoop) { IsBackground = true, Name = "auto-backup" };
        timer.Start();
    }

    /// <summary>停止自动备份线程。</summary>
    public void Dispose()
    {
        stop.Cancel();
        timer?.Join(3000);
    }

    /// <summary>手动备份一次。</summary>
    /// <param name="passphrase">口令；不给就用保管库 backup:passphrase。</param>
    /// <returns>文件名、大小、是否已复制到镜像文件夹。</returns>
    public JsonObject Run(string? passphrase) => RunCore(passphrase, "manual");

    /// <summary>备份列表（文件名、大小、时间）、最后一次结果、自动备份状态。</summary>
    /// <returns>JSON。</returns>
    public JsonObject List()
    {
        lock (sync)
        {
            JsonArray items = new(Directory.EnumerateFiles(directory, "airlite-*.alb").Select(f => new FileInfo(f))
                .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                .Select(f => (JsonNode)new JsonObject
                {
                    ["name"] = f.Name, ["size"] = f.Length, ["at"] = f.LastWriteTime.ToString("O"),
                }).ToArray()); // 备份文件
            return new JsonObject
            {
                ["items"] = items,
                ["last"] = ReadLast(),
                ["autoBackup"] = core.Settings.Get()["autoBackup"]?.GetValue<bool>() ?? false,
                ["hasPassphrase"] = core.Vault.Get(PassphraseName) is not null,
            };
        }
    }

    /// <summary>取一份备份文件的内容（已加密的 .alb，base64），给控制台导出到文件或上传到自己的 GitHub。</summary>
    /// <param name="name">备份文件名（只认 airlite-*.alb，不带路径）。</param>
    /// <returns>{ name, size, data }。</returns>
    public JsonObject Export(string name)
    {
        lock (sync)
        {
            if (Path.GetFileName(name) != name || !name.StartsWith("airlite-", StringComparison.Ordinal) || !name.EndsWith(".alb", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("name 要是备份列表里的文件名");
            }

            string path = Path.Combine(directory, name); // 文件
            if (!File.Exists(path))
            {
                throw new InvalidDataException("没有这个备份文件");
            }

            byte[] data = File.ReadAllBytes(path); // 密文
            return new JsonObject { ["name"] = name, ["size"] = data.Length, ["data"] = Convert.ToBase64String(data) };
        }
    }

    /// <summary>开或关自动备份：开 = 口令存保管库并登记脱敏；关 = 从保管库删口令。</summary>
    /// <param name="enabled">开关。</param>
    /// <param name="passphrase">口令（开时给；不给就用保管库里已有的）。</param>
    /// <param name="clientPid">发起方 PID（审计用）。</param>
    /// <returns>当前状态。</returns>
    public JsonObject SetAuto(bool enabled, string? passphrase, int clientPid)
    {
        lock (sync)
        {
            if (enabled)
            {
                string pass = passphrase ?? core.Vault.Get(PassphraseName)
                    ?? throw new InvalidDataException("打开自动备份要给口令（passphrase）"); // 口令
                CheckPassphrase(pass);
                Log.AddSecret(pass);
                if (passphrase is not null)
                {
                    core.Vault.Put(PassphraseName, "passphrase", pass, "自动备份口令（AirLite 自动备份用，也是恢复时要输的口令）", clientPid);
                }

                nextTry = DateTime.MinValue;
            }
            else
            {
                core.Vault.Delete(PassphraseName, clientPid);
            }

            core.Settings.Set(new JsonObject { ["autoBackup"] = enabled });
            Log.Write($"自动备份：{(enabled ? "已打开" : "已关闭")}");
            return new JsonObject { ["autoBackup"] = enabled, ["hasPassphrase"] = core.Vault.Get(PassphraseName) is not null };
        }
    }

    /// <summary>恢复：只在没有工作区进入、反代没在运行、没有授权登录时可用；先整份解密校验，再写入；口令错不动任何文件。
    /// 同 id 工作区、同名保管库记录、同名反代账号、同名线路来源覆盖，其余保留。</summary>
    /// <param name="path">.alb 文件的绝对路径。</param>
    /// <param name="passphrase">口令。</param>
    /// <param name="clientPid">发起方 PID（审计用）。</param>
    /// <returns>各部分恢复了多少。</returns>
    public JsonObject Restore(string path, string passphrase, int clientPid)
    {
        lock (sync)
        {
            if (core.HasActiveWorkspace())
            {
                throw new InvalidOperationException("有工作区打开中（或正在导入资料），先关闭再恢复");
            }

            if (core.Relay.RestoreBlocker() is { } blocker)
            {
                throw new InvalidOperationException(blocker);
            }

            byte[] plain = Decrypt(ReadBackupFile(path, passphrase), passphrase); // 明文（解不开就抛，此前没动任何文件）
            try
            {
                JsonObject root = JsonNode.Parse(plain)?.AsObject() ?? throw new InvalidDataException("备份内容不是 JSON 对象");
                return Apply(root, clientPid);
            }
            catch (JsonException error)
            {
                throw new InvalidDataException("备份内容损坏：" + error.Message);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
    }

    /// <summary>校验过的备份内容（Check 的产出；Apply 只认这个，保证“先全校验、后写入”）。</summary>
    /// <param name="Settings">设置。</param>
    /// <param name="Workspaces">工作区。</param>
    /// <param name="Sources">线路来源。</param>
    /// <param name="Nodes">线路节点。</param>
    /// <param name="Vault">保管库记录。</param>
    /// <param name="Accounts">反代账号。</param>
    /// <param name="RelayKeys">反代 key 记录（导出格式；旧备份没有则为 null）。</param>
    /// <param name="RelayOptions">反代外网选项（旧备份没有则为 null）。</param>
    internal sealed record Checked(JsonObject Settings, JsonArray Workspaces, JsonArray Sources, JsonArray Nodes, JsonArray Vault,
        List<(string Name, string Workspace, JsonObject Auth)> Accounts, JsonObject? RelayKeys, JsonObject? RelayOptions);

    /// <summary>校验备份内容（纯函数，不碰任何现有数据）。预览和恢复共用这一份校验。</summary>
    /// <param name="root">备份内容。</param>
    /// <returns>校验过的内容；不合法就抛 InvalidDataException。</returns>
    internal static Checked Check(JsonObject root)
    {
        if (root["format"]?.GetValue<string>() != "airlite-backup/1")
        {
            throw new InvalidDataException("不认识的备份内容版本");
        }

        JsonObject settingsIn = root["settings"]?.AsObject().DeepClone().AsObject() ?? []; // 备份里的设置
        if (settingsIn["backupMirrorDir"]?.GetValue<string>() is { Length: > 0 } mirror && !(Path.IsPathRooted(mirror) && Directory.Exists(mirror)))
        {
            settingsIn.Remove("backupMirrorDir"); // 换了台机器，镜像文件夹不在了：保持现有值
        }

        JsonArray workspaces = root["workspaces"]?.AsArray() ?? []; // 工作区
        foreach (JsonObject item in workspaces.OfType<JsonObject>())
        {
            WorkspaceStore.CheckForRestore(item["workspace"]?.AsObject().DeepClone().AsObject() ?? throw new InvalidDataException("备份里的工作区缺少配置"));
        }

        SettingsStore.MergeLegacyPolicies(settingsIn, workspaces.OfType<JsonObject>().Select(item => item["workspace"]!.AsObject()));

        JsonObject linesIn = root["lines"]?.AsObject() ?? []; // 线路
        JsonArray sources = linesIn["sources"]?.AsArray() ?? []; // 来源
        JsonArray nodes = linesIn["nodes"]?.AsArray() ?? []; // 节点
        foreach (JsonObject source in sources.OfType<JsonObject>())
        {
            if (source["id"]?.GetValue<string>() is not { Length: > 0 } || source["name"]?.GetValue<string>() is not { Length: > 0 })
            {
                throw new InvalidDataException("备份里的线路来源缺少 id 或 name");
            }
        }

        JsonArray vaultIn = root["vault"]?.AsArray() ?? []; // 保管库
        foreach (JsonObject record in vaultIn.OfType<JsonObject>())
        {
            Vault.ValidateName(record["name"]?.GetValue<string>() ?? "");
            _ = record["value"]?.GetValue<string>() ?? throw new InvalidDataException("备份里的保管库记录缺少 value");
        }

        List<(string Name, string Workspace, JsonObject Auth)> accounts = []; // 反代账号
        foreach (JsonObject item in (root["relayAccounts"]?.AsArray() ?? []).OfType<JsonObject>())
        {
            JsonObject auth = item["auth"]?.AsObject() ?? throw new InvalidDataException("备份里的反代账号缺少 auth"); // 授权
            if (auth["type"]?.GetValue<string>() is not { Length: > 0 })
            {
                throw new InvalidDataException("备份里的反代账号授权缺少 type");
            }

            accounts.Add((item["name"]?.GetValue<string>() ?? throw new InvalidDataException("备份里的反代账号缺少 name"),
                item["workspace"]?.GetValue<string>() ?? "", auth));
        }

        JsonObject? keysIn = root["relayKeys"]?.AsObject(); // 反代 key
        if (keysIn is not null)
        {
            RelayKeyStore.Validate(keysIn);
        }

        JsonObject? optionsIn = root["relayOptions"]?.AsObject(); // 反代外网选项
        if (optionsIn is not null)
        {
            RelayOptions.Validate(optionsIn["access"]?.GetValue<string>() ?? RelayAccess.Local, optionsIn["baseUrl"]?.GetValue<string>() ?? "", optionsIn["domain"]?.GetValue<string>() ?? "");
        }

        return new Checked(settingsIn, workspaces, sources, nodes, vaultIn, accounts, keysIn, optionsIn);
    }

    /// <summary>数一数备份里有什么（只给数量，不含任何明文）。</summary>
    /// <param name="root">备份内容。</param>
    /// <returns>各部分数量。</returns>
    internal static JsonObject Summarize(JsonObject root)
    {
        Checked content = Check(root); // 校验过的内容
        return new JsonObject
        {
            ["createdAt"] = root["createdAt"]?.GetValue<string>(),
            ["workspaces"] = content.Workspaces.Count, ["sources"] = content.Sources.Count, ["nodes"] = content.Nodes.Count,
            ["vault"] = content.Vault.Count, ["relayAccounts"] = content.Accounts.Count,
            ["relayKeys"] = content.RelayKeys?["keys"]?.AsArray().Count ?? 0,
        };
    }

    /// <summary>预览：解密并校验备份文件，只回数量；不写任何东西，取消就是什么都不做。口令错抛 InvalidDataException。</summary>
    /// <param name="path">.alb 文件的绝对路径。</param>
    /// <param name="passphrase">口令。</param>
    /// <returns>各部分数量。</returns>
    public JsonObject Preview(string path, string passphrase)
    {
        byte[] plain = Decrypt(ReadBackupFile(path, passphrase), passphrase); // 明文
        try
        {
            return Summarize(JsonNode.Parse(plain)?.AsObject() ?? throw new InvalidDataException("备份内容不是 JSON 对象"));
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("备份内容损坏：" + error.Message);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>认文件类型：本程序的加密备份、旧版数据（可走旧版导入）、或不认识。只看文件头和目录结构，不解密。</summary>
    /// <param name="path">文件或文件夹的绝对路径。</param>
    /// <returns>{ kind: alb / legacy / unknown, detail }。</returns>
    public static JsonObject Detect(string path)
    {
        if (Directory.Exists(path))
        {
            bool legacy = File.Exists(Path.Combine(path, "app-settings.json")) || Directory.Exists(Path.Combine(path, "backups")); // 旧版数据目录特征
            return new JsonObject { ["kind"] = legacy ? "legacy" : "unknown", ["detail"] = legacy ? "旧版数据文件夹" : "文件夹里没有认识的内容" };
        }

        if (!File.Exists(path))
        {
            return new JsonObject { ["kind"] = "unknown", ["detail"] = "文件不存在" };
        }

        byte[] head = new byte[4]; // 文件头
        int read; // 读到几个字节
        using (FileStream stream = File.OpenRead(path))
        {
            read = stream.Read(head, 0, 4);
        }

        if (read == 4 && head.AsSpan().SequenceEqual(Magic))
        {
            return new JsonObject { ["kind"] = "alb", ["detail"] = "AirLite 加密备份" };
        }

        bool zip = read == 4 && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && head[0] == 0x50 && head[1] == 0x4B; // 旧版备份包（zip 文件头 PK）
        return new JsonObject { ["kind"] = zip ? "legacy" : "unknown", ["detail"] = zip ? "旧版备份压缩包" : "不是 AirLite 备份，也不是旧版数据" };
    }

    /// <summary>读备份文件字节（先查路径、大小、口令非空）。</summary>
    /// <param name="path">路径。</param>
    /// <param name="passphrase">口令。</param>
    /// <returns>文件内容。</returns>
    private static byte[] ReadBackupFile(string path, string passphrase)
    {
        if (!Path.IsPathRooted(path) || !path.EndsWith(".alb", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
        {
            throw new InvalidDataException("path 要是已存在的 .alb 文件的绝对路径");
        }

        if (new FileInfo(path).Length > MaxFileBytes)
        {
            throw new InvalidDataException("备份文件太大");
        }

        if (passphrase.Length == 0)
        {
            throw new InvalidDataException("缺少口令");
        }

        Log.AddSecret(passphrase);
        return File.ReadAllBytes(path);
    }

    /// <summary>校验备份内容再逐部分写入。</summary>
    /// <param name="root">备份内容。</param>
    /// <param name="clientPid">发起方 PID。</param>
    /// <returns>结果计数。</returns>
    private JsonObject Apply(JsonObject root, int clientPid)
    {
        // 先全部校验，任何一项不合法就整份拒绝，一个文件都不写。
        Checked content = Check(root); // 校验过的内容
        JsonObject settingsIn = content.Settings; // 设置
        JsonArray workspaces = content.Workspaces; // 工作区
        JsonArray sources = content.Sources; // 来源
        JsonArray nodes = content.Nodes; // 节点
        JsonArray vaultIn = content.Vault; // 保管库
        List<(string Name, string Workspace, JsonObject Auth)> accounts = content.Accounts; // 反代账号
        core.Settings.Set(settingsIn); // 设置自带校验，先写（唯一可能再抛的一步）
        foreach (JsonObject record in vaultIn.OfType<JsonObject>())
        {
            core.Vault.Put(record["name"]!.GetValue<string>(), record["kind"]?.GetValue<string>() ?? "secret",
                record["value"]!.GetValue<string>(), record["note"]?.GetValue<string>(), clientPid);
        }

        core.Lines.Restore(sources, nodes);
        foreach (JsonObject item in workspaces.OfType<JsonObject>())
        {
            core.Workspaces.Restore(item["workspace"]!.AsObject().DeepClone().AsObject(), item["history"]?.GetValue<string>());
        }

        core.Relay.RestoreAccounts(accounts);
        if (content.RelayKeys is not null)
        {
            core.Relay.Keys.Import(content.RelayKeys);
        }

        if (content.RelayOptions is not null)
        {
            string access = content.RelayOptions["access"]?.GetValue<string>() ?? RelayAccess.Local; // 备份里的访问方式
            bool hasKey = (content.RelayKeys?["keys"]?.AsArray().Count ?? 0) > 0; // 备份带不带 key（没有 key 就不开外网）
            core.Relay.Options.Set(hasKey ? access : RelayAccess.Local, content.RelayOptions["baseUrl"]?.GetValue<string>() ?? "", content.RelayOptions["domain"]?.GetValue<string>() ?? "");
        }

        core.Vault.RegisterSecretsForRedaction();
        Log.Write($"备份恢复完成：工作区 {workspaces.Count}，线路来源 {sources.Count}，保管库 {vaultIn.Count}，反代账号 {accounts.Count}");
        return new JsonObject
        {
            ["workspaces"] = workspaces.Count, ["sources"] = sources.Count, ["nodes"] = nodes.Count,
            ["vault"] = vaultIn.Count, ["relayAccounts"] = accounts.Count, ["relayKeys"] = content.RelayKeys?["keys"]?.AsArray().Count ?? 0,
        };
    }

    /// <summary>备份一次：收集内容 → 加密 → 原子写文件 → 保留最新 N 份 → 可选复制；结果写 last.json。</summary>
    /// <param name="passphrase">口令（空则用保管库里的）。</param>
    /// <param name="trigger">manual / auto。</param>
    /// <returns>结果。</returns>
    private JsonObject RunCore(string? passphrase, string trigger)
    {
        lock (sync)
        {
            try
            {
                string pass = passphrase ?? core.Vault.Get(PassphraseName)
                    ?? throw new InvalidDataException("没有口令：请在请求里给 passphrase，或先打开自动备份（口令存在保管库）"); // 口令
                CheckPassphrase(pass);
                Log.AddSecret(pass);
                byte[] plain = Collect(); // 明文
                byte[] blob; // 备份文件内容
                try
                {
                    blob = Encrypt(plain, pass);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }

                string name = $"airlite-{DateTime.Now:yyyyMMdd-HHmmss}.alb"; // 文件名
                SecureStore.WriteAtomic(Path.Combine(directory, name), blob);
                JsonObject settings = core.Settings.Get(); // 设置
                Prune(directory, settings["backupKeep"]!.GetValue<int>());
                bool mirrored = false; // 是否已复制
                string? mirrorError = null; // 复制失败的原因
                if (settings["backupMirrorDir"]?.GetValue<string>() is { Length: > 0 } mirror)
                {
                    try
                    {
                        File.Copy(Path.Combine(directory, name), Path.Combine(mirror, name), overwrite: true);
                        Prune(mirror, settings["backupKeep"]!.GetValue<int>());
                        mirrored = true;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        mirrorError = Log.Redact(error.Message);
                    }
                }

                JsonObject result = new()
                {
                    ["at"] = DateTime.Now.ToString("O"), ["ok"] = true, ["trigger"] = trigger, ["file"] = name,
                    ["size"] = blob.Length, ["mirrored"] = mirrored, ["mirrorError"] = mirrorError, ["error"] = null,
                };
                WriteLast(result);
                Log.Write($"备份完成：{name}（{blob.Length} 字节，{trigger}，镜像={mirrored}）");
                return result;
            }
            catch (Exception error)
            {
                WriteLast(new JsonObject
                {
                    ["at"] = DateTime.Now.ToString("O"), ["ok"] = false, ["trigger"] = trigger, ["file"] = null,
                    ["size"] = 0, ["mirrored"] = false, ["error"] = Log.Redact(error.Message),
                });
                Log.Write($"备份失败（{trigger}）：{Log.Redact(error.Message)}");
                throw;
            }
        }
    }

    /// <summary>自动备份线程：每 30 秒看一次，开着且今天还没成功备份过就做一次；失败 1 小时后重试。</summary>
    private void AutoLoop()
    {
        while (!stop.Token.WaitHandle.WaitOne(AutoCheckMs))
        {
            try
            {
                if (core.Settings.Get()["autoBackup"]?.GetValue<bool>() != true || DateTime.Now < nextTry)
                {
                    continue;
                }

                JsonObject? last = ReadLast(); // 最近结果
                if (last?["ok"]?.GetValue<bool>() == true && DateTime.TryParse(last["at"]?.GetValue<string>(), out DateTime at) && at.Date == DateTime.Today)
                {
                    continue; // 今天已经成功备份过
                }

                try
                {
                    RunCore(null, "auto");
                }
                catch (Exception error)
                {
                    nextTry = DateTime.Now + RetryAfter;
                    Log.Write($"自动备份失败，{RetryAfter.TotalMinutes:0} 分钟后重试：{Log.Redact(error.Message)}");
                }
            }
            catch (Exception error)
            {
                Log.Write($"自动备份线程出错：{Log.Redact(error.Message)}");
            }
        }
    }

    /// <summary>收集要备份的全部内容（明文，用完调用方清零）。</summary>
    /// <returns>JSON 的 UTF-8 字节。</returns>
    private byte[] Collect()
    {
        JsonArray workspaces = []; // 工作区
        foreach (JsonObject workspace in core.Workspaces.List().OfType<JsonObject>())
        {
            string historyPath = Path.Combine(core.Workspaces.ConfigDirectoryOf(workspace["id"]!.GetValue<string>()), "exit-history.jsonl"); // 出口历史
            workspaces.Add(new JsonObject
            {
                ["id"] = workspace["id"]!.GetValue<string>(),
                ["workspace"] = workspace.DeepClone(),
                ["history"] = File.Exists(historyPath) ? File.ReadAllText(historyPath, Encoding.UTF8) : null,
            });
        }

        JsonArray vault = new(core.Vault.ExportAll().Select(r => (JsonNode)new JsonObject
        {
            ["name"] = r.Name, ["kind"] = r.Kind, ["note"] = r.Note, ["value"] = r.Value,
        }).ToArray()); // 保管库
        JsonArray accounts = new(core.Relay.ExportAuths().Select(a => (JsonNode)new JsonObject
        {
            ["name"] = a.Name, ["workspace"] = a.WorkspaceId, ["auth"] = a.Auth,
        }).ToArray()); // 反代账号
        JsonObject root = new()
        {
            ["format"] = "airlite-backup/1",
            ["createdAt"] = DateTime.Now.ToString("O"),
            ["settings"] = core.Settings.Get(),
            ["workspaces"] = workspaces,
            ["lines"] = core.Lines.Export(),
            ["vault"] = vault,
            ["relayAccounts"] = accounts,
            ["relayKeys"] = core.Relay.Keys.Export(),
            ["relayOptions"] = core.Relay.Options.ToJson(),
        }; // 全部内容
        return JsonSerializer.SerializeToUtf8Bytes(root);
    }

    /// <summary>加密成 ALB1 文件内容。</summary>
    /// <param name="plain">明文。</param>
    /// <param name="passphrase">口令。</param>
    /// <returns>文件内容。</returns>
    internal static byte[] Encrypt(byte[] plain, string passphrase)
    {
        byte[] blob = new byte[HeaderSize + NonceSize + plain.Length + TagSize]; // 文件内容
        Magic.CopyTo(blob, 0);
        RandomNumberGenerator.Fill(blob.AsSpan(4, SaltSize));
        BitConverter.TryWriteBytes(blob.AsSpan(4 + SaltSize, 4), Iterations);
        RandomNumberGenerator.Fill(blob.AsSpan(HeaderSize, NonceSize));
        byte[] key = DeriveKey(passphrase, blob.AsSpan(4, SaltSize), Iterations); // 密钥
        try
        {
            using AesGcm aes = new(key, TagSize);
            aes.Encrypt(blob.AsSpan(HeaderSize, NonceSize), plain, blob.AsSpan(HeaderSize + NonceSize, plain.Length),
                blob.AsSpan(HeaderSize + NonceSize + plain.Length, TagSize), blob.AsSpan(0, HeaderSize));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        return blob;
    }

    /// <summary>解密 ALB1 文件内容；口令错或被改过一律抛 InvalidDataException。</summary>
    /// <param name="blob">文件内容。</param>
    /// <param name="passphrase">口令。</param>
    /// <returns>明文（调用方清零）。</returns>
    internal static byte[] Decrypt(byte[] blob, string passphrase)
    {
        if (blob.Length < HeaderSize + NonceSize + TagSize || !blob.AsSpan(0, 4).SequenceEqual(Magic))
        {
            throw new InvalidDataException("不是 AirLite 备份文件（ALB1）");
        }

        int iterations = BitConverter.ToInt32(blob, 4 + SaltSize); // 迭代次数
        if (iterations is < 100_000 or > 10_000_000)
        {
            throw new InvalidDataException("备份文件的迭代次数不合理");
        }

        int length = blob.Length - HeaderSize - NonceSize - TagSize; // 密文长度
        byte[] plain = new byte[length]; // 明文
        byte[] key = DeriveKey(passphrase, blob.AsSpan(4, SaltSize), iterations); // 密钥
        try
        {
            using AesGcm aes = new(key, TagSize);
            aes.Decrypt(blob.AsSpan(HeaderSize, NonceSize), blob.AsSpan(HeaderSize + NonceSize, length),
                blob.AsSpan(HeaderSize + NonceSize + length, TagSize), plain, blob.AsSpan(0, HeaderSize));
            return plain;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plain);
            throw new InvalidDataException("口令错误，或备份文件已损坏");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>PBKDF2-HMAC-SHA256 派生 32 字节密钥（口令字节用完清零）。</summary>
    /// <param name="passphrase">口令。</param>
    /// <param name="salt">盐。</param>
    /// <param name="iterations">迭代次数。</param>
    /// <returns>密钥。</returns>
    private static byte[] DeriveKey(string passphrase, ReadOnlySpan<byte> salt, int iterations)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(passphrase); // 口令字节
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(bytes, salt, iterations, HashAlgorithmName.SHA256, 32);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>口令至少 10 位。</summary>
    /// <param name="passphrase">口令。</param>
    internal static void CheckPassphrase(string passphrase)
    {
        if (passphrase.Length < MinPassphrase)
        {
            throw new InvalidDataException($"口令至少 {MinPassphrase} 位");
        }
    }

    /// <summary>只保留文件名最新的 N 份 airlite-*.alb。</summary>
    /// <param name="folder">文件夹。</param>
    /// <param name="keep">保留份数。</param>
    private static void Prune(string folder, int keep)
    {
        foreach (string old in Directory.EnumerateFiles(folder, "airlite-*.alb").OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal).Skip(keep))
        {
            File.Delete(old);
        }
    }

    /// <summary>读最后一次结果。</summary>
    /// <returns>结果；没有或损坏返回 null。</returns>
    private JsonObject? ReadLast()
    {
        try
        {
            return File.Exists(lastPath) ? JsonNode.Parse(File.ReadAllBytes(lastPath))?.AsObject() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>写最后一次结果。</summary>
    /// <param name="result">结果。</param>
    private void WriteLast(JsonObject result) =>
        SecureStore.WriteAtomic(lastPath, Encoding.UTF8.GetBytes(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
}
