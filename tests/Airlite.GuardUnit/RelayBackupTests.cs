using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Airlite.Guard;

namespace Airlite.GuardUnit;

/// <summary>
/// 反代多 key、外网识别、加密备份的测试：备份往返（随机内容属性测试）、口令错、预览与取消不改东西、
/// 转发头一律算外网、停用 key 被拒、统计计数、前门真连接、用户可见文字里没有旧产品名。
/// </summary>
internal static class RelayBackupTests
{
    /// <summary>跑全部检查。</summary>
    /// <param name="check">登记一项检查。</param>
    public static void Run(Action<string, bool> check)
    {
        BackupRoundTrip(check);
        KeyStoreRoundTrip(check);
        GateRules(check);
        FrontEndToEnd(check);
        NoLegacyNameInUserText(check);
    }

    /// <summary>造一份随机备份内容（有 key、账号授权、设置）。</summary>
    /// <param name="random">随机源。</param>
    /// <returns>(备份内容, key 数, 账号数)。</returns>
    private static (JsonObject Root, int Keys, int Accounts) RandomBackup(Random random)
    {
        RelayKeyStore store = new(""); // 内存 key 库
        int keyCount = random.Next(0, 6); // key 数
        for (int i = 0; i < keyCount; i++)
        {
            store.Create("key" + i + new string((char)random.Next('a', 'z'), random.Next(1, 8)));
        }

        JsonArray accounts = []; // 反代账号
        int accountCount = random.Next(0, 5); // 账号数
        for (int i = 0; i < accountCount; i++)
        {
            accounts.Add(new JsonObject
            {
                ["name"] = $"user{i}@example.com", ["workspace"] = "w" + random.Next(100),
                ["auth"] = new JsonObject { ["type"] = "claude", ["token"] = Convert.ToHexString(random.GetItems<byte>(new byte[24], 16)) },
            });
        }

        JsonObject root = new()
        {
            ["format"] = "airlite-backup/1", ["createdAt"] = DateTime.UtcNow.ToString("O"),
            ["settings"] = new JsonObject { ["defaultStop5h"] = random.Next(1, 101) },
            ["workspaces"] = new JsonArray(), ["lines"] = new JsonObject { ["sources"] = new JsonArray(), ["nodes"] = new JsonArray() },
            ["vault"] = new JsonArray(), ["relayAccounts"] = accounts,
            ["relayKeys"] = store.Export(), ["relayOptions"] = new JsonObject { ["access"] = "local", ["baseUrl"] = "", ["domain"] = "" },
        };
        return (root, keyCount, accountCount);
    }

    /// <summary>备份往返：加密再解密得到一模一样的内容；口令错必败；预览只出数量且不改任何东西。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void BackupRoundTrip(Action<string, bool> check)
    {
        Random random = new(20260611); // 固定种子，可复现
        bool same = true; // 往返一致
        bool counts = true; // 预览数量对
        bool previewPure = true; // 预览不改内容
        bool wrongFails = true; // 口令错必败
        bool noPlain = true; // 密文里没有明文
        for (int round = 0; round < 12; round++)
        {
            (JsonObject root, int keys, int accounts) = RandomBackup(random); // 随机内容
            byte[] plain = Encoding.UTF8.GetBytes(root.ToJsonString()); // 明文
            string pass = "口令-" + Convert.ToHexString(random.GetItems<byte>(new byte[8], 8)); // 随机口令（≥10 字符）
            byte[] blob = Backup.Encrypt(plain, pass); // 密文
            same &= Backup.Decrypt(blob, pass).AsSpan().SequenceEqual(plain);
            noPlain &= !Encoding.UTF8.GetString(blob).Contains("airlite-backup/1", StringComparison.Ordinal);
            try
            {
                Backup.Decrypt(blob, pass + "x");
                wrongFails = false;
            }
            catch (InvalidDataException)
            {
            }

            string before = root.ToJsonString(); // 预览前
            JsonObject summary = Backup.Summarize(JsonNode.Parse(Backup.Decrypt(blob, pass))!.AsObject()); // 预览
            counts &= summary["relayKeys"]!.GetValue<int>() == keys && summary["relayAccounts"]!.GetValue<int>() == accounts;
            previewPure &= root.ToJsonString() == before && !summary.ToJsonString().Contains("token", StringComparison.Ordinal);
        }

        check("备份：随机内容加密再解密一模一样（12 轮）", same);
        check("备份：密文里看不到明文内容", noPlain);
        check("备份：口令错一律解不开", wrongFails);
        check("备份：预览数量正确，且不含任何授权明文", counts && previewPure);

        JsonObject bad = RandomBackup(random).Root; // 坏内容
        bad["format"] = "other/9";
        bool rejected = false; // 坏内容被拒
        try
        {
            Backup.Check(bad);
        }
        catch (InvalidDataException)
        {
            rejected = true;
        }

        check("备份：版本不认识就整份拒绝（取消式失败，不会写东西）", rejected);
        check("备份：短口令被拒", ShortPassphraseRejected());
    }

    /// <summary>短口令（少于 10 字符）要被拒。</summary>
    /// <returns>被拒返回 true。</returns>
    private static bool ShortPassphraseRejected()
    {
        try
        {
            Backup.CheckPassphrase("short");
            return false;
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    /// <summary>key 库导出再导入一模一样；只存哈希；明文只在创建时给一次。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void KeyStoreRoundTrip(Action<string, bool> check)
    {
        RelayKeyStore source = new(""); // 原库
        List<string> plains = []; // 明文
        for (int i = 0; i < 5; i++)
        {
            plains.Add(source.Create("k" + i).Plain);
        }

        source.SetDisabled(source.Find(plains[1])!.Id, true);
        JsonObject exported = source.Export(); // 导出
        RelayKeyStore target = new(""); // 新库
        target.Import(exported);
        bool equal = target.Export().ToJsonString() == exported.ToJsonString() && plains.All(p => target.Has(p)); // 一致
        check("key 库：导出再导入内容一致，旧 key 仍然认得", equal);
        check("key 库：导出里没有明文", plains.All(p => !exported.ToJsonString().Contains(p, StringComparison.Ordinal)));
        check("key 库：停用状态随备份带回", target.Find(plains[1])!.Disabled);
    }

    /// <summary>放行规则：转发头一律算外网；外网或本地模式下没 key 被拒；停用 key 被拒；统计准确。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void GateRules(Action<string, bool> check)
    {
        RelayKeyStore store = new(""); // 内存库
        string plain = store.Create("笔记本").Plain; // 一把 key
        string off = store.Create("停用的").Plain; // 要停用的 key
        store.SetDisabled(store.Find(off)!.Id, true);
        Dictionary<string, string> withKey = new() { ["x-api-key"] = plain }; // 带 key
        Dictionary<string, string> forwarded = new() { ["x-api-key"] = plain, ["x-forwarded-for"] = "203.0.113.4" }; // 带转发头
        Dictionary<string, string> cf = new() { ["x-api-key"] = plain, ["cf-connecting-ip"] = "203.0.113.4" }; // 带 CF 头
        IPAddress loop = IPAddress.Loopback; // 本机

        check("外网识别：x-forwarded-for 算外网", RelayGate.IsExternal(loop, new Dictionary<string, string> { ["x-forwarded-for"] = "1.1.1.1" }));
        check("外网识别：cf-connecting-ip 算外网", RelayGate.IsExternal(loop, new Dictionary<string, string> { ["cf-connecting-ip"] = "1.1.1.1" }));
        check("外网识别：来源不是本机算外网", RelayGate.IsExternal(IPAddress.Parse("203.0.113.5"), new Dictionary<string, string>()));
        check("外网识别：纯本机请求不算外网", !RelayGate.IsExternal(loop, new Dictionary<string, string>()));
        check("本地模式：带转发头即使有有效 key 也拒", !RelayGate.Decide(loop, forwarded, RelayAccess.Local, store).Allowed
            && !RelayGate.Decide(loop, cf, RelayAccess.Local, store).Allowed);
        check("域名模式：外网没 key 被拒（401）", RelayGate.Decide(loop, new Dictionary<string, string> { ["x-forwarded-for"] = "1.1.1.1" }, RelayAccess.Domain, store).Status == 401);
        check("域名模式：外网带有效 key 放行并标记外网", RelayGate.Decide(loop, forwarded, RelayAccess.Domain, store) is { Allowed: true, External: true });
        check("本机请求也必须带 key", !RelayGate.Decide(loop, new Dictionary<string, string>(), RelayAccess.Local, store).Allowed);
        check("停用的 key 被拒（403）", RelayGate.Decide(loop, new Dictionary<string, string> { ["x-api-key"] = off }, RelayAccess.Local, store).Status == 403);

        RelayKeyStore counted = new(""); // 计数库
        (RelayKey record, string good) = counted.Create("计数");
        for (int i = 0; i < 7; i++)
        {
            GateDecision decision = RelayGate.Decide(loop, new Dictionary<string, string> { ["x-api-key"] = good }, RelayAccess.Local, counted); // 决定
            if (decision.Allowed)
            {
                counted.Record(decision.KeyId!, decision.External);
            }
        }

        GateDecision viaProxy = RelayGate.Decide(loop, new Dictionary<string, string> { ["x-api-key"] = good, ["x-real-ip"] = "9.9.9.9" }, RelayAccess.Tailscale, counted); // 经转发
        counted.Record(viaProxy.KeyId!, viaProxy.External);
        RelayKey after = counted.Find(good)!; // 统计后
        check("统计：放行 8 次就记 8 次，其中外网 1 次", after.Requests == 8 && after.ExternalRequests == 1 && after.LastUsedAt is not null && after.LastExternal && record.Id == after.Id);
    }

    /// <summary>前门真连接：对一个假上游，按规则放行或拒绝，被拒时带标记头。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void FrontEndToEnd(Action<string, bool> check)
    {
        TcpListener upstream = new(IPAddress.Loopback, 0); // 假上游
        upstream.Start();
        using CancellationTokenSource stop = new(); // 停止
        int upstreamHits = 0; // 上游收到的请求数
        string lastSeen = ""; // 上游最近一次收到的请求原文
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await upstream.AcceptTcpClientAsync(stop.Token);
                }
                catch (Exception)
                {
                    return;
                }

                Interlocked.Increment(ref upstreamHits);
                using (client)
                {
                    NetworkStream stream = client.GetStream(); // 流
                    byte[] buffer = new byte[4096]; // 缓冲
                    int got = 0; // 读到的字节数
                    using CancellationTokenSource idle = new(300); // 300ms 内没再来数据就认为请求收完了
                    try
                    {
                        int n; // 本次读到
                        while (got < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(got), idle.Token)) > 0)
                        {
                            got += n;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    lastSeen = Encoding.Latin1.GetString(buffer, 0, got);
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray());
                }
            }
        });

        RelayKeyStore store = new(""); // key 库
        string plain = store.Create("前门").Plain; // key
        string off = store.Create("停用").Plain; // 停用的 key
        store.SetDisabled(store.Find(off)!.Id, true);
        string access = RelayAccess.Local; // 当前方式
        using RelayFront front = new(IPAddress.Loopback, 0, () => ((IPEndPoint)upstream.LocalEndpoint).Port, () => access, store, () => "internal");
        try
        {
            (int status, bool marked) ok = Send(front.Port, $"x-api-key: {plain}\r\n"); // 带 key
            (int status, bool marked) none = Send(front.Port, ""); // 不带
            (int status, bool marked) disabled = Send(front.Port, $"x-api-key: {off}\r\n"); // 停用
            (int status, bool marked) forwarded = Send(front.Port, $"x-api-key: {plain}\r\nx-forwarded-for: 8.8.8.8\r\n"); // 转发头
            access = RelayAccess.Domain;
            (int status, bool marked) externalOk = Send(front.Port, $"x-api-key: {plain}\r\nx-forwarded-for: 8.8.8.8\r\n"); // 域名模式下的外网
            check("前门：带有效 key 放行到上游", ok.status == 200 && upstreamHits >= 1);
            int hitsBefore = upstreamHits; // 拒绝前后
            check("前门：没带 key 401 并带标记头", none.status == 401 && none.marked);
            check("前门：停用的 key 403", disabled.status == 403 && disabled.marked);
            check("前门：本地模式下带转发头 403（不到上游）", forwarded.status == 403 && upstreamHits == hitsBefore);
            check("前门：域名模式下外网带 key 放行", externalOk.status == 200);
            check("前门：统计记了 2 次放行（1 本机 + 1 外网）", store.Find(plain)!.Requests == 2 && store.Find(plain)!.ExternalRequests == 1);

            access = RelayAccess.Local;
            int hitsSmuggle = upstreamHits; // 走私测试前上游命中数
            int smuggleLf = RawStatus(front.Port, $"GET /v1/models HTTP/1.1\r\nHost: x\r\nX-A: 1\nAuthorization: Bearer {plain}\r\n\r\n"); // 裸 LF 夹带
            int smuggleCr = RawStatus(front.Port, $"GET /v1/models HTTP/1.1\r\nHost: x\rX-A: 1\r\nx-api-key: {plain}\r\n\r\n"); // 裸 CR
            int smuggleNul = RawStatus(front.Port, $"GET /v1/models HTTP/1.1\r\nHost: x\r\nX-A: a\0b\r\nx-api-key: {plain}\r\n\r\n"); // NUL
            int smuggleFold = RawStatus(front.Port, $"GET /v1/models HTTP/1.1\r\nHost: x\r\nX-A: 1\r\n  folded\r\nx-api-key: {plain}\r\n\r\n"); // 折行
            check("前门：头里夹裸 LF / 裸 CR / NUL / 折行一律 400，上游没收到", smuggleLf == 400 && smuggleCr == 400 && smuggleNul == 400 && smuggleFold == 400 && upstreamHits == hitsSmuggle);

            int keyInUrl = RawStatus(front.Port, $"GET /v1beta/models?alt=sse&key={plain} HTTP/1.1\r\nHost: x\r\n\r\n"); // 网址带 key
            int keyInUrlOk = RawStatus(front.Port, $"GET /v1/models?monkey=1 HTTP/1.1\r\nHost: x\r\nx-api-key: {plain}\r\n\r\n"); // 名字含 key 但不是 key
            check("前门：网址里带 key= 参数 400，不误伤 monkey=", keyInUrl == 400 && keyInUrlOk == 200 && upstreamHits == hitsSmuggle + 1);

            int dupLength = RawStatus(front.Port, $"POST /v1/messages HTTP/1.1\r\nHost: x\r\nx-api-key: {plain}\r\nContent-Length: 2\r\nContent-Length: 2\r\n\r\nhi"); // 重复 CL
            int diffLength = RawStatus(front.Port, $"POST /v1/messages HTTP/1.1\r\nHost: x\r\nx-api-key: {plain}\r\nContent-Length: 2\r\nContent-Length: 9\r\n\r\nhi"); // 不同 CL
            int teAndLength = RawStatus(front.Port, $"POST /v1/messages HTTP/1.1\r\nHost: x\r\nx-api-key: {plain}\r\nContent-Length: 2\r\nTransfer-Encoding: chunked\r\n\r\nhi"); // TE + CL
            check("前门：重复 / 冲突 Content-Length、TE 加 CL 一律 400，上游没收到", dupLength == 400 && diffLength == 400 && teAndLength == 400 && upstreamHits == hitsSmuggle + 1);

            int googStatus = RawStatus(front.Port, $"POST /v1beta/models/m:generateContent HTTP/1.1\r\nHost: x\r\nx-api-key: {plain}\r\nx-goog-api-key: client-secret-value\r\nContent-Length: 4\r\n\r\nbodyEXTRA"); // 带 goog key 和超长正文
            check("前门：客户端的 x-goog-api-key 不转给上游", googStatus == 200 && !lastSeen.Contains("client-secret-value", StringComparison.Ordinal) && !lastSeen.Contains("x-goog-api-key", StringComparison.OrdinalIgnoreCase));
            check("前门：有 Content-Length 时只转这么多正文字节", lastSeen.EndsWith("\r\n\r\nbody", StringComparison.Ordinal));
        }
        finally
        {
            stop.Cancel();
            upstream.Stop();
        }
    }

    /// <summary>原样发一段字节给前门，只回状态码（用来发不合规的请求）。</summary>
    /// <param name="port">前门端口。</param>
    /// <param name="request">请求原文。</param>
    /// <returns>状态码；没收到回复返回 0。</returns>
    private static int RawStatus(int port, string request)
    {
        using TcpClient client = new(); // 连接
        client.ReceiveTimeout = 5000;
        client.Connect(IPAddress.Loopback, port);
        NetworkStream stream = client.GetStream(); // 流
        stream.Write(Encoding.Latin1.GetBytes(request));
        byte[] buffer = new byte[256]; // 缓冲
        int got = 0; // 读到的字节数
        try
        {
            got = stream.Read(buffer);
        }
        catch (IOException)
        {
        }

        Match match = Regex.Match(Encoding.Latin1.GetString(buffer, 0, got), @"^HTTP/1\.\d (\d{3})"); // 状态行
        return match.Success ? int.Parse(match.Groups[1].Value) : 0;
    }

    /// <summary>发一个请求，回状态码和是否带前门标记头。</summary>
    /// <param name="port">前门端口。</param>
    /// <param name="extraHeaders">额外请求头（每行以 CRLF 结尾）。</param>
    /// <returns>(状态码, 是否带标记头)。</returns>
    private static (int Status, bool Marked) Send(int port, string extraHeaders)
    {
        using TcpClient client = new(); // 连接
        client.ReceiveTimeout = 5000;
        client.Connect(IPAddress.Loopback, port);
        NetworkStream stream = client.GetStream(); // 流
        stream.Write(Encoding.ASCII.GetBytes($"GET /v1/models HTTP/1.1\r\nHost: x\r\n{extraHeaders}\r\n"));
        using MemoryStream all = new(); // 收到的全部
        byte[] buffer = new byte[4096]; // 缓冲
        int read; // 读到
        try
        {
            while ((read = stream.Read(buffer)) > 0)
            {
                all.Write(buffer, 0, read);
            }
        }
        catch (IOException)
        {
        }

        string text = Encoding.UTF8.GetString(all.ToArray()); // 响应
        Match match = Regex.Match(text, @"^HTTP/1\.\d (\d{3})"); // 状态行
        return (match.Success ? int.Parse(match.Groups[1].Value) : 0, text.Contains("x-airlite-gate", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>扫描源码：用户看得见的字符串（界面文字、提示、日志、异常信息）里不许出现旧产品名。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void NoLegacyNameInUserText(Action<string, bool> check)
    {
        string? root = AppContext.BaseDirectory; // 向上找 src
        while (root is not null && !Directory.Exists(Path.Combine(root, "src", "Airlite.Console")))
        {
            root = Path.GetDirectoryName(root);
        }

        if (root is null)
        {
            check("扫描：找不到源码目录", false);
            return;
        }

        string legacy = "Air" + "Lock"; // 旧产品名（拆开写，扫描不会扫到自己）
        List<string> bad = []; // 违规
        foreach (string file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs") || f.EndsWith(".xaml")) && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)))
        {
            string[] lines = File.ReadAllLines(file); // 全部行
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i]; // 一行
                if (!line.Contains(legacy, StringComparison.OrdinalIgnoreCase) || line.Contains("[内部名]"))
                {
                    continue;
                }

                string code = Regex.Replace(line, @"\s//.*$", ""); // 去行尾注释
                code = Regex.Replace(code, @"(AutomationProperties\.AutomationId|x:Name|Name)=""[^""]*""", ""); // 去编号和名字属性
                code = Regex.Replace(code, @"""[A-Za-z_]*" + legacy + @"[A-Za-z_]*""", "", RegexOptions.IgnoreCase); // 去纯标识符字符串（自动化编号）
                if (code.TrimStart().StartsWith("//") || code.TrimStart().StartsWith("<!--") || code.TrimStart().StartsWith('*') || !Regex.IsMatch(code, legacy, RegexOptions.IgnoreCase))
                {
                    continue;
                }

                bool quoted = Regex.IsMatch(code, @"""[^""]*" + legacy, RegexOptions.IgnoreCase) || Regex.IsMatch(code, @">[^<]*" + legacy, RegexOptions.IgnoreCase); // 在字符串或标签文字里
                if (!quoted)
                {
                    continue;
                }

                bad.Add($"{Path.GetRelativePath(root, file)}:{i + 1}");
            }
        }

        check("扫描：用户可见文字里没有旧产品名" + (bad.Count > 0 ? "：" + string.Join("，", bad.Take(8)) : ""), bad.Count == 0);
    }
}
