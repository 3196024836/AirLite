using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>反代的外网访问选项（不含密钥，明文 JSON：Data\relay\options.json）。</summary>
internal sealed class RelayOptions
{
    private readonly string path; // options.json；空串 = 只放内存
    private readonly object sync = new(); // 读写互斥
    private string access = RelayAccess.Local; // 访问方式
    private string baseUrl = ""; // 自定义地址（空 = 自动）
    private string domain = ""; // 域名或公网 IP

    /// <summary>创建并读盘（文件坏了当没有，回到默认的“只许本机”，不会更开放）。</summary>
    /// <param name="path">文件路径；空串 = 只放内存。</param>
    public RelayOptions(string path)
    {
        this.path = path;
        if (path.Length > 0 && File.Exists(path))
        {
            try
            {
                JsonObject json = JsonNode.Parse(File.ReadAllText(path))!.AsObject(); // 内容
                Validate(json["access"]?.GetValue<string>() ?? RelayAccess.Local, json["baseUrl"]?.GetValue<string>() ?? "", json["domain"]?.GetValue<string>() ?? "");
                access = json["access"]?.GetValue<string>() ?? RelayAccess.Local;
                baseUrl = json["baseUrl"]?.GetValue<string>() ?? "";
                domain = json["domain"]?.GetValue<string>() ?? "";
            }
            catch (Exception error) when (error is System.Text.Json.JsonException or InvalidDataException or InvalidOperationException or IOException)
            {
                Log.Write("反代：外网访问选项文件读不了，按“只许本机”处理");
            }
        }
    }

    /// <summary>当前访问方式。</summary>
    public string Access
    {
        get
        {
            lock (sync)
            {
                return access;
            }
        }
    }

    /// <summary>校验一组选项。</summary>
    /// <param name="access">访问方式。</param>
    /// <param name="baseUrl">自定义地址（可空）。</param>
    /// <param name="domain">域名或公网 IP（可空）。</param>
    public static void Validate(string access, string baseUrl, string domain)
    {
        if (!RelayAccess.All.Contains(access))
        {
            throw new InvalidDataException($"不认识的访问方式：{access}");
        }

        if (baseUrl.Length > 0 && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https")
            || uri.Query.Length > 0 || uri.Fragment.Length > 0 || baseUrl.Length > 200))
        {
            throw new InvalidDataException("自定义地址要写成 http:// 或 https:// 开头的完整地址，不带 ? 或 #");
        }

        if (domain.Length > 0 && (domain.Length > 120 || domain.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '[' or ']'))))
        {
            throw new InvalidDataException("域名或 IP 只能含字母、数字、点、短横线和冒号");
        }
    }

    /// <summary>改选项并写盘。</summary>
    /// <param name="access">访问方式。</param>
    /// <param name="baseUrl">自定义地址（可空）。</param>
    /// <param name="domain">域名或公网 IP（可空）。</param>
    public void Set(string access, string baseUrl, string domain)
    {
        Validate(access, baseUrl, domain);
        lock (sync)
        {
            this.access = access;
            this.baseUrl = baseUrl.TrimEnd('/');
            this.domain = domain;
            if (path.Length > 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                SecureStore.WriteAtomic(path, System.Text.Encoding.UTF8.GetBytes(ToJson().ToJsonString()));
            }
        }
    }

    /// <summary>转 JSON。</summary>
    /// <returns>{ access, baseUrl, domain }。</returns>
    public JsonObject ToJson()
    {
        lock (sync)
        {
            return new JsonObject { ["access"] = access, ["baseUrl"] = baseUrl, ["domain"] = domain };
        }
    }
}

/// <summary>反代的多 key、外网访问、前门（RelayHost 的另一半）。</summary>
internal sealed partial class RelayHost
{
    public const string FrontKeyName = "cpa:front-key"; // 保管库里“前门转给 CPA 用”的内部 key
    private RelayKeyStore? keyStore; // 多 key 库（用到才建）
    private RelayOptions? relayOptions; // 外网访问选项（用到才建）
    private readonly object lazyLock = new(); // 保护 keyStore / relayOptions 的懒创建（否则会建出两个库抢写同一个文件）
    private Cloudflared? tunnel; // 只记录显式启动过的隧道，关闭时不创建或下载组件
    private RelayFront? front; // 前门（跟 CPA 一起起停）
    private string frontShape = ""; // 前门当前的“端口/绑定”，变了就重起

    /// <summary>多 key 库。</summary>
    public RelayKeyStore Keys
    {
        get
        {
            lock (lazyLock)
            {
                if (keyStore is null)
                {
                    string file = Path.Combine(rootDir, "keys.bin"); // 文件
                    Directory.CreateDirectory(rootDir);
                    try
                    {
                        keyStore = new RelayKeyStore(file);
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
                    {
                        // 文件坏了：留着原文件改名备查，用空库（不让 Guard 起不来）
                        Log.Write($"反代：key 库读不了（{Log.Redact(error.Message)}），已改名留存并新建空库");
                        File.Move(file, file + $".bad-{DateTime.Now:yyyyMMddHHmmss}", overwrite: true);
                        keyStore = new RelayKeyStore(file);
                    }
                }

                AdoptLegacy(keyStore);
                return keyStore;
            }
        }
    }

    /// <summary>外网访问选项。</summary>
    public RelayOptions Options
    {
        get
        {
            lock (lazyLock)
            {
                return relayOptions ??= new RelayOptions(Path.Combine(rootDir, "options.json"));
            }
        }
    }

    /// <summary>把旧版的单把客户端 key 收编成一把命名 key（已收编过、或删掉的不再收编）。</summary>
    /// <param name="target">key 库。</param>
    private void AdoptLegacy(RelayKeyStore target)
    {
        string? legacy = vault.Get(ClientKeyName); // 旧版单 key
        if (legacy is { Length: > 0 } && target.Adopt("旧版 key", legacy))
        {
            Log.Write("反代：已把旧版客户端 key 收编进 key 列表");
        }
    }

    /// <summary>生成一把新 key。</summary>
    /// <param name="name">名字。</param>
    /// <returns>{ key: 记录, plain: 明文（只此一次） }。</returns>
    public JsonObject KeyCreate(string name)
    {
        (RelayKey record, string plain) = Keys.Create(name); // 新 key
        Log.AddSecret(plain);
        Log.Write($"反代：生成 key“{record.Name}”（…{record.Tail}）");
        return new JsonObject { ["key"] = record.ToJson(false), ["plain"] = plain };
    }

    /// <summary>停用或启用一把 key。</summary>
    /// <param name="id">编号。</param>
    /// <param name="disabled">是否停用。</param>
    /// <returns>key 列表。</returns>
    public JsonObject KeySetDisabled(string id, bool disabled)
    {
        lock (gate)
        {
            Keys.SetDisabled(id, disabled);
            if (disabled) CloseIfNoKeysLocked();
        }

        Log.Write($"反代：key {id} 已{(disabled ? "停用" : "启用")}");
        return KeyListJson();
    }

    /// <summary>改名。</summary>
    /// <param name="id">编号。</param>
    /// <param name="name">新名字。</param>
    /// <returns>key 列表。</returns>
    public JsonObject KeyRename(string id, string name)
    {
        Keys.Rename(id, name);
        return KeyListJson();
    }

    /// <summary>删除一把 key。</summary>
    /// <param name="id">编号。</param>
    /// <returns>key 列表。</returns>
    public JsonObject KeyDelete(string id)
    {
        lock (gate)
        {
            Keys.Delete(id);
            CloseIfNoKeysLocked();
        }

        Log.Write($"反代：key {id} 已删除");
        return KeyListJson();
    }

    /// <summary>一把 key 的详情（不含明文）。</summary>
    /// <param name="id">编号。</param>
    /// <returns>详情。</returns>
    public JsonObject KeyDetail(string id) => new() { ["key"] = Keys.Detail(id) };

    /// <summary>key 列表 + 访问选项 + 地址信息。</summary>
    /// <returns>{ keys, options, address, guide }。</returns>
    public JsonObject KeyListJson()
    {
        JsonObject options = Options.ToJson(); // 选项
        int port = settings.Get()["relayPort"]!.GetValue<int>(); // 端口
        return new JsonObject
        {
            ["keys"] = Keys.List(),
            ["options"] = options,
            ["address"] = EffectiveBaseUrl(options, port),
            ["guide"] = AccessGuide(options["access"]!.GetValue<string>(), port),
        };
    }

    /// <summary>改外网访问选项。非“只许本机”必须已有一把可用的 key。</summary>
    /// <param name="access">访问方式。</param>
    /// <param name="baseUrl">自定义地址。</param>
    /// <param name="domain">域名或公网 IP。</param>
    /// <returns>key 列表和选项。</returns>
    public JsonObject OptionsSet(string access, string baseUrl, string domain)
    {
        RelayOptions.Validate(access, baseUrl, domain);
        lock (gate)
        {
            if (RelayAccess.AllowsExternal(access))
            {
                RequireExternalLocked();
            }

            if (access != RelayAccess.Cloudflare) StopTunnelLocked();
            Options.Set(access, baseUrl, domain);
            Log.Write($"反代：外网访问方式改为 {access}");
            SyncNow();
            return KeyListJson();
        }
    }

    private bool HasActiveKey() => Keys.List().OfType<JsonObject>().Any(k => k["disabled"]?.GetValue<bool>() != true);

    private void RequireExternalLocked()
    {
        if (!host.RelayAllowed || settings.Get()["relayEnabled"]?.GetValue<bool>() != true)
        {
            throw new InvalidOperationException("请先在首页开启环境防护和反代，再确认外网访问");
        }

        if (!HasActiveKey())
        {
            throw new InvalidOperationException("开外网访问前，先生成一把 key（外网访问必须带 key）");
        }
    }

    /// <summary>和关停串行，禁止在防护关闭后异步拉起隧道。</summary>
    internal JsonObject StartTunnel(Cloudflared instance)
    {
        lock (gate)
        {
            RequireExternalLocked();
            if (Options.Access != RelayAccess.Cloudflare)
            {
                throw new InvalidOperationException("请先选择并保存 Cloudflare 访问方式");
            }

            tunnel = instance;
            return instance.Start(settings.Get()["relayPort"]!.GetValue<int>());
        }
    }

    private void StopTunnelLocked()
    {
        tunnel?.Stop();
        tunnel = null;
    }

    private void ResetExternalLocked()
    {
        StopTunnelLocked();
        if (RelayAccess.AllowsExternal(Options.Access))
        {
            Options.Set(RelayAccess.Local, "", "");
            ChangeFeed.Bump();
        }
    }

    private void CloseIfNoKeysLocked()
    {
        if (RelayAccess.AllowsExternal(Options.Access) && !HasActiveKey())
        {
            StopFrontLocked();
            ResetExternalLocked();
            SyncNow();
        }
    }

    /// <summary>客户端该用的地址：自定义地址优先，其次按方式推算。</summary>
    /// <param name="options">选项。</param>
    /// <param name="port">反代端口。</param>
    /// <returns>地址。</returns>
    private static string EffectiveBaseUrl(JsonObject options, int port)
    {
        string custom = options["baseUrl"]?.GetValue<string>() ?? ""; // 自定义地址
        if (custom.Length > 0)
        {
            return custom;
        }

        string domain = options["domain"]?.GetValue<string>() ?? ""; // 域名或 IP
        return options["access"]?.GetValue<string>() switch
        {
            RelayAccess.Tailscale => TailscaleAddress() is { } ip ? $"http://{ip}:{port}" : $"http://127.0.0.1:{port}",
            RelayAccess.Domain when domain.Length > 0 => domain.Contains(':') && !domain.StartsWith('[') ? $"http://{domain}" : $"http://{domain}:{port}",
            _ => $"http://127.0.0.1:{port}",
        };
    }

    /// <summary>各方式的设置指引（白话）。</summary>
    /// <param name="access">访问方式。</param>
    /// <param name="port">反代端口。</param>
    /// <returns>指引文字。</returns>
    private static string AccessGuide(string access, int port) => access switch
    {
        RelayAccess.Tailscale => $"1. 两台设备都装 Tailscale 并登录同一个账号。\n2. 在别的设备上把地址设成上面的 Tailscale 地址（端口 {port}），带上 key。\n3. AirLite 不会替你安装 Tailscale，只检测它在不在。",
        RelayAccess.Domain => $"1. 把域名解析到本机公网 IP，路由器把 {port} 端口转发到本机；或直接填公网 IP。\n2. Windows 防火墙要放行 {port} 端口入站。\n3. 填好后点「检测连通」。注意这是明文 HTTP，别在不可信网络里用；要加密请在前面套 HTTPS 反向代理，并把自定义地址填成 https 地址。",
        RelayAccess.Cloudflare => $"1. 点下面的「启动隧道」，AirLite 会替你下载 cloudflared（校验 SHA-256）并启动，地址形如 https://xxx.trycloudflare.com。\n2. 这是免费随机域名，每次启动都会变；换了地址要重新告诉别的设备。\n3. 隧道只在 AirLite 开着时有效，可随时点「停止隧道」。\n4. 隧道转进来的请求会带 cf-connecting-ip，AirLite 一律按外网处理，必须带 key。",
        _ => "只有这台电脑上的程序能用。要给别的设备用，选下面的外网访问方式；任何外网方式都必须带 key。",
    };

    /// <summary>Tailscale 地址（100.64.0.0/10 网段的本机网卡地址）。</summary>
    /// <returns>地址；没有返回 null。</returns>
    private static string? TailscaleAddress() => TailscaleIp()?.ToString();

    /// <summary>Tailscale 地址（100.64.0.0/10 网段的本机网卡地址）。</summary>
    /// <returns>地址；没有返回 null。</returns>
    private static IPAddress? TailscaleIp() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(a => a.Address))
        .FirstOrDefault(IsTailscaleAddress);

    /// <summary>是不是 Tailscale 网段（100.64.0.0/10）。</summary>
    /// <param name="address">地址。</param>
    /// <returns>是否。</returns>
    public static bool IsTailscaleAddress(IPAddress address)
    {
        byte[] b = address.GetAddressBytes(); // 字节
        return address.AddressFamily == AddressFamily.InterNetwork && b[0] == 100 && b[1] is >= 64 and <= 127;
    }

    /// <summary>检测 Tailscale：是否装了、是否在线。</summary>
    /// <returns>{ installed, online, address }。</returns>
    public JsonObject DetectTailscale()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Tailscale", "tailscale.exe"),
        ]; // 常见安装位置
        string? address = TailscaleAddress(); // 网卡地址
        bool installed = address is not null || candidates.Any(File.Exists); // 是否装了
        return new JsonObject { ["installed"] = installed, ["online"] = address is not null, ["address"] = address };
    }

    /// <summary>检测一个地址能不能连到本机反代前门：不带 key 请求，期望得到前门的 401 并带标记头。</summary>
    /// <param name="url">要测的地址（http/https）。</param>
    /// <returns>{ ok, status, message }。</returns>
    public JsonObject CheckReachable(string url)
    {
        if (!Uri.TryCreate(url.TrimEnd('/') + "/v1/models", UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new InvalidDataException("地址要以 http:// 或 https:// 开头");
        }

        using HttpClient client = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(8) }; // 不走代理
        try
        {
            using HttpResponseMessage response = client.GetAsync(uri).GetAwaiter().GetResult(); // 回复
            bool gate = response.Headers.Contains(RelayFront.MarkerHeader); // 是不是前门
            return new JsonObject
            {
                ["ok"] = gate && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
                ["status"] = (int)response.StatusCode,
                ["message"] = gate ? "连通：到的是 AirLite 反代（没带 key 被正确拒绝）" : "连上了，但回复不像 AirLite 反代（可能是别的程序，或反代没在运行）",
            };
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            return new JsonObject { ["ok"] = false, ["status"] = null, ["message"] = $"连不上：{Log.Redact(error.InnerException?.Message ?? error.Message)}" };
        }
    }

    /// <summary>起前门（调用方持有 gate；CPA 已在内部端口监听）。</summary>
    /// <param name="publicPort">对外端口（设置里的 relayPort）。</param>
    private void StartFrontLocked(int publicPort)
    {
        IReadOnlyList<IPAddress> binds = RelayAccess.BindAddresses(Options.Access, TailscaleIp()); // 该听的地址
        front = new RelayFront(binds, publicPort, () => cpaPort, () => Options.Access, Keys, EnsureClientKey, FrontLimits.Default);
        frontShape = ShapeOf(publicPort, front.BoundAddresses);
    }

    /// <summary>停前门（调用方持有 gate）。</summary>
    private void StopFrontLocked()
    {
        front?.Dispose();
        front = null;
        frontShape = "";
    }

    /// <summary>前门当前该是什么形状（端口 + 绑定）。</summary>
    /// <param name="publicPort">对外端口。</param>
    /// <returns>形状串。</returns>
    private string WantedFrontShape(int publicPort) => ShapeOf(publicPort, RelayAccess.BindAddresses(Options.Access, TailscaleIp()));

    /// <summary>形状串：端口 + 监听地址（Tailscale 地址出现、消失或变了都会让形状变，同步线程据此重起前门）。</summary>
    /// <param name="port">端口。</param>
    /// <param name="binds">监听地址。</param>
    /// <returns>形状串。</returns>
    private static string ShapeOf(int port, IReadOnlyList<IPAddress> binds) => $"{port}/{string.Join(",", binds)}";
}
