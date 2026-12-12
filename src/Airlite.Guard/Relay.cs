using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;
using Airlite.Guard.Wfp;
using Microsoft.Win32.SafeHandles;

namespace Airlite.Guard;

/// <summary>一个已进入、开了反代的工作区给反代用的入口（03 §7.1）。</summary>
/// <param name="WorkspaceId">工作区 id。</param>
/// <param name="WorkspaceName">工作区名字。</param>
/// <param name="Port">反代入口端口。</param>
/// <param name="User">一次性用户名。</param>
/// <param name="Password">一次性密码。</param>
/// <param name="Timezone">工作区时区（可空）。</param>
/// <param name="ExitIp">当前出口 IP（显示用）。</param>
internal sealed record RelayRoute(string WorkspaceId, string? WorkspaceName, ushort Port, string User, string Password,
    string? Timezone, string? ExitIp)
{
    /// <summary>给 CPA 的上游代理地址。</summary>
    public string ProxyUrl => $"http://{User}:{Password}@127.0.0.1:{Port}";
}

/// <summary>GuardCore 交给反代的回调（反代不直接碰会话表）。</summary>
internal interface IRelayHost
{
    /// <summary>环境防护通过且没有安全警报。</summary>
    bool RelayAllowed { get; }

    /// <summary>由 Guard 检查防护并保存反代开关。</summary>
    /// <param name="enabled">是否启用。</param>
    void SetRelayEnabled(bool enabled);

    /// <summary>当前可用的反代入口（只含 Open 且开了反代的工作区）。</summary>
    /// <returns>入口列表。</returns>
    List<RelayRoute> RelayRoutes();

    /// <summary>某工作区的全部工作区名字（含没进入的），显示用。</summary>
    /// <param name="id">工作区 id。</param>
    /// <returns>名字；没有返回 null。</returns>
    string? WorkspaceName(string id);

    /// <summary>让某工作区的浏览器新开标签打开一个地址。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="url">地址。</param>
    void Navigate(string id, string url);

    /// <summary>判断 PID 是否为该工作区当前的浏览器外壳。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="pid">PID。</param>
    /// <returns>是否。</returns>
    bool IsWorkspaceBrowser(string id, int pid);
}

/// <summary>
/// 反代（阶段 4，03 §7.1）：管 CPA 进程、账号授权文件、账号与工作区的绑定、授权登录。
/// CPA 只在“全局开 + 至少一个绑了账号的工作区已进入”时运行；工作区停下时 GuardCore 先杀 Mihomo、撤 P4，
/// 这里随后用管理接口停用账号、改文件。授权文件静态加密存放，运行时才解到运行目录，停时读回、删明文。
/// </summary>
internal sealed partial class RelayHost : IDisposable
{
    public const string ClientKeyName = "cpa:client-key"; // 保管库里客户端 key 的名字
    private const string Blackhole = "http://127.0.0.1:9"; // 黑洞代理：连不上，杂项请求一律失败
    private const int LoginTimeoutMs = 10 * 60_000; // 授权登录最长时间
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AirLite.Relay/1"); // 账号库附加熵
    private static readonly Regex AuthorizeUrl = new(@"https://claude\.ai/oauth/authorize\S+", RegexOptions.Compiled); // 授权链接
    private static readonly string[] ControlledFields = ["proxy_url", "disabled", "timezone"]; // Guard 控制的字段（读回时不收）

    private readonly GuardPolicy policy; // 策略
    private readonly bool wfpEnabled; // 是否管理 WFP
    private readonly bool launchAsConsoleUser; // 以控制台用户身份启动
    private readonly ActiveKeySet activeKeys; // 合法动态放行键
    private readonly Vault vault; // 保管库
    private readonly SettingsStore settings; // 设置
    private readonly IRelayHost host; // GuardCore 回调
    private readonly string rootDir; // Data\relay
    private readonly string storePath; // accounts.bin
    private readonly string runDir; // CPA 运行目录（明文授权文件只在这里、只在运行时）
    private readonly string loginDir; // 授权登录目录
    private readonly string schedulePath; // schedule.json（定时刷新额度的最近结果）
    private readonly object scheduleLock = new(); // 定时状态锁（只在 gate 之后取，里面不再取 gate）
    private readonly object gate = new(); // 反代状态锁（顺序：gate → GuardCore.sync，反过来不许）
    private readonly AutoResetEvent wake = new(false); // 唤醒同步线程
    private readonly CancellationTokenSource stop = new(); // 停止信号
    private readonly Thread worker; // 同步线程
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) }; // 连本机 CPA

    private List<RelayAccount> accounts = []; // 账号（含令牌，只在内存）
    private JobHost? job; // CPA 所在 Job
    private int cpaPid; // CPA PID
    private ushort cpaPort; // CPA 监听端口
    private string? managementKey; // 管理 key（每次启动随机）
    private WfpPermits? listenPermit; // P5
    private readonly Dictionary<string, string?> applied = []; // 各账号当前生效的上游（null = 停用）
    private string? lastError; // 最近一次启动失败或异常退出的原因
    private int startFailures; // 连续启动失败次数（成功或不再需要时清零）
    private long retryAtTick; // 启动失败后下次自动重试的时刻（Environment.TickCount64；0 = 不用重试）
    private Login? login; // 进行中的授权登录
    private DateTime? scheduleNextAt; // 下一次定时刷新时刻（null = 没开）
    private string scheduleSignature = ""; // 算 nextAt 时用的设置（变了就重算）
    private JsonObject? scheduleLast; // 最近一次定时刷新的结果

    /// <summary>创建反代（不启动线程）。</summary>
    /// <param name="policy">策略。</param>
    /// <param name="wfpEnabled">是否管理 WFP。</param>
    /// <param name="launchAsConsoleUser">是否以控制台用户身份启动。</param>
    /// <param name="activeKeys">合法动态放行键。</param>
    /// <param name="vault">保管库。</param>
    /// <param name="settings">设置。</param>
    /// <param name="host">GuardCore 回调。</param>
    public RelayHost(GuardPolicy policy, bool wfpEnabled, bool launchAsConsoleUser, ActiveKeySet activeKeys, Vault vault,
        SettingsStore settings, IRelayHost host)
    {
        this.policy = policy;
        this.wfpEnabled = wfpEnabled;
        this.launchAsConsoleUser = launchAsConsoleUser;
        this.activeKeys = activeKeys;
        this.vault = vault;
        this.settings = settings;
        this.host = host;
        rootDir = Path.Combine(policy.DataDir, "relay");
        storePath = Path.Combine(rootDir, "accounts.bin");
        runDir = Path.Combine(rootDir, "run");
        loginDir = Path.Combine(rootDir, "login");
        schedulePath = Path.Combine(rootDir, "schedule.json");
        worker = new Thread(WorkerLoop) { IsBackground = true, Name = "relay-sync" };
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
    }

    /// <summary>网卡地址变了（如 Tailscale 上线/下线）：叫醒同步线程，按新地址重定前门监听。</summary>
    /// <param name="sender">来源。</param>
    /// <param name="args">参数。</param>
    private void OnAddressChanged(object? sender, EventArgs args) => wake.Set();

    /// <summary>绑了 Claude 账号的工作区（只开线路模式判定用；取 gate，调用方不能持有 GuardCore.sync）。</summary>
    /// <returns>工作区 id 集合。</returns>
    public HashSet<string> BoundWorkspaces()
    {
        lock (gate)
        {
            return accounts.Select(a => a.WorkspaceId).ToHashSet();
        }
    }

    /// <summary>是否配置了反代程序。</summary>
    public bool Configured => policy.Programs.Any(p => p.Role == ProgramRole.Cpa);

    /// <summary>
    /// 没有反代程序的原因（配了时为空）。安装包（AirLite.Setup）全新安装一定带 CPA；
    /// 没有只会是：开发实例的策略没登记，或从不带反代的老版本升级上来（升级只换已装的程序，不新增）。
    /// </summary>
    public string MissingReason => Configured ? ""
        : wfpEnabled ? "这次安装没带反代程序：多半是从不带反代的老版本升级上来的（升级只换已装的程序，不新增）"
        : "这是开发实例：启动它的策略文件里没有登记反代程序（CPA）。正式安装包自带 bin\\cpa\\cli-proxy-api.exe，装好后不会出现这句";

    /// <summary>启动：读账号库、清扫上次残留的明文（先读回令牌再删），开同步线程。</summary>
    public void Start()
    {
        lock (gate)
        {
            SecureStore.EnsurePrivateDirectory(rootDir);
            accounts = LoadStore();
            if (Directory.Exists(runDir) || Directory.Exists(loginDir))
            {
                ReadBackLocked();
                SaveStore();
                DeleteDir(runDir);
                DeleteDir(loginDir);
                Log.Write("反代：清扫了上次残留的运行目录");
            }

            foreach (RelayAccount account in accounts)
            {
                RegisterSecrets(account.Auth);
            }
        }

        try
        {
            scheduleLast = File.Exists(schedulePath) ? JsonNode.Parse(File.ReadAllBytes(schedulePath))?.AsObject() : null;
        }
        catch (JsonException)
        {
            scheduleLast = null; // 文件坏了就当没有
        }

        worker.Start();
        wake.Set();
    }

    /// <summary>停止：停 CPA、读回令牌、删明文。</summary>
    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        stop.Cancel();
        wake.Set();
        if (worker.IsAlive) worker.Join(5000); // 初始化失败、还没 Start 也能安全释放
        lock (gate)
        {
            StopLoginLocked("服务停止");
            StopCpaLocked("服务停止");
        }

        http.Dispose();
    }

    /// <summary>工作区状态变了（进入、停下）：叫同步线程重新对齐。可在 GuardCore.sync 内调用（只发信号）。</summary>
    public void Changed() => wake.Set();

    /// <summary>反代状态（不含令牌）。</summary>
    /// <returns>状态。</returns>
    public JsonObject Status()
    {
        lock (gate)
        {
            List<RelayRoute> routes = host.RelayRoutes(); // 当前入口
            JsonObject current = settings.Get(); // 设置
            return new JsonObject
            {
                ["configured"] = Configured,
                ["missing"] = MissingReason,
                ["enabled"] = host.RelayAllowed && current["relayEnabled"]?.GetValue<bool>() == true,
                ["running"] = job is not null,
                ["port"] = current["relayPort"]!.GetValue<int>(),
                ["pid"] = job is null ? null : cpaPid,
                ["error"] = lastError,
                ["accounts"] = new JsonArray(accounts.Select(a =>
                {
                    RelayRoute? route = routes.FirstOrDefault(r => r.WorkspaceId == a.WorkspaceId); // 绑定工作区的入口
                    return (JsonNode)new JsonObject
                    {
                        ["name"] = a.Name,
                        ["workspace"] = a.WorkspaceId,
                        ["workspaceName"] = host.WorkspaceName(a.WorkspaceId),
                        ["email"] = a.Auth["email"]?.GetValue<string>(),
                        ["open"] = route is not null,
                        ["disabled"] = !(applied.GetValueOrDefault(a.Name) is not null && job is not null),
                        ["exitIp"] = route?.ExitIp,
                    };
                }).ToArray()),
                ["stored"] = File.Exists(storePath),
                ["authorizing"] = login is null ? null : LoginJson(login),
                ["schedule"] = ScheduleJson(),
                ["access"] = Options.Access,
                ["address"] = EffectiveBaseUrl(Options.ToJson(), current["relayPort"]!.GetValue<int>()),
                ["keyCount"] = Keys.Count,
                ["rejected"] = front?.Rejected ?? 0,
            };
        }
    }

    /// <summary>能不能做备份恢复：反代没在运行、没有进行中的授权登录。</summary>
    /// <returns>不能时的原因；可以返回 null。</returns>
    public string? RestoreBlocker()
    {
        lock (gate)
        {
            if (job is not null)
            {
                return "反代正在运行，先关闭反代再恢复";
            }

            return login is { Status: not ("done" or "failed") } ? "有授权登录在进行，先完成或取消再恢复" : null;
        }
    }

    /// <summary>从备份恢复账号：同名覆盖，其余保留；写账号库、以磁盘为准重新载入并重新登记脱敏值。</summary>
    /// <param name="restored">(账号名, 工作区 id, 授权)。</param>
    public void RestoreAccounts(IEnumerable<(string Name, string WorkspaceId, JsonObject Auth)> restored)
    {
        lock (gate)
        {
            foreach ((string name, string workspaceId, JsonObject auth) in restored)
            {
                accounts.RemoveAll(a => a.Name == name);
                accounts.Add(new RelayAccount(name, workspaceId, auth.DeepClone().AsObject()));
                applied.Remove(name);
            }

            SaveStore();
            accounts = LoadStore();
            foreach (RelayAccount account in accounts)
            {
                RegisterSecrets(account.Auth);
            }
        }

        wake.Set();
    }

    /// <summary>定时刷新额度的设置与最近结果（relay.status 的 schedule 字段）。</summary>
    /// <returns>JSON。</returns>
    private JsonObject ScheduleJson()
    {
        JsonObject current = settings.Get(); // 设置
        lock (scheduleLock)
        {
            RefreshScheduleLocked();
            return new JsonObject
            {
                ["enabled"] = current["scheduleEnabled"]?.GetValue<bool>() ?? false,
                ["anchor"] = current["scheduleAnchor"]?.GetValue<string>(),
                ["hours"] = current["scheduleHours"]?.GetValue<int>(),
                ["nextAt"] = scheduleNextAt?.ToString("O"),
                ["lastAt"] = scheduleLast?["lastAt"]?.DeepClone(),
                ["ok"] = scheduleLast?["ok"]?.DeepClone(),
                ["skipped"] = scheduleLast?["skipped"]?.DeepClone(),
                ["status"] = scheduleLast?["status"]?.DeepClone(),
                ["ms"] = scheduleLast?["ms"]?.DeepClone(),
                ["detail"] = scheduleLast?["detail"]?.DeepClone(),
            };
        }
    }

    /// <summary>下一个定时时刻：每天从锚点起每隔 hours 小时一个（锚点起 24 小时内），取晚于 now 的第一个。</summary>
    /// <param name="now">当前时间。</param>
    /// <param name="anchor">锚点 HH:mm。</param>
    /// <param name="hours">间隔小时数。</param>
    /// <returns>时刻。</returns>
    internal static DateTime NextSlot(DateTime now, string anchor, int hours)
    {
        TimeSpan start = TimeSpan.ParseExact(anchor, @"hh\:mm", System.Globalization.CultureInfo.InvariantCulture); // 锚点
        for (int day = -1; day <= 1; day++)
        {
            for (int k = 0; k * hours < 24; k++)
            {
                DateTime slot = now.Date.AddDays(day).Add(start).AddHours(k * hours); // 候选时刻
                if (slot > now)
                {
                    return slot;
                }
            }
        }

        return now.AddHours(hours);
    }

    /// <summary>按当前设置刷新 nextAt（设置变了就重算；关了就清空）。调用方持有 scheduleLock。</summary>
    private void RefreshScheduleLocked()
    {
        JsonObject current = settings.Get(); // 设置
        bool enabled = current["scheduleEnabled"]?.GetValue<bool>() ?? false; // 是否开
        string signature = enabled ? $"{current["scheduleAnchor"]}|{current["scheduleHours"]}" : ""; // 设置签名
        if (signature == scheduleSignature && (scheduleNextAt is not null) == enabled)
        {
            return;
        }

        scheduleSignature = signature;
        scheduleNextAt = enabled
            ? NextSlot(DateTime.Now, current["scheduleAnchor"]!.GetValue<string>(), current["scheduleHours"]!.GetValue<int>())
            : null;
    }

    /// <summary>同步线程该等多久：到下一个定时时刻，最多 60 秒（防时钟跳变）；没开定时就一直等。</summary>
    /// <returns>毫秒；-1 = 一直等。</returns>
    private int ScheduleWaitMs()
    {
        lock (scheduleLock)
        {
            RefreshScheduleLocked();
            return scheduleNextAt is { } next ? (int)Math.Clamp((next - DateTime.Now).TotalMilliseconds, 50, 60_000) : Timeout.Infinite;
        }
    }

    /// <summary>到点就发一次（放到线程池，不堵同步线程）。</summary>
    private void ScheduleTick()
    {
        bool due; // 是否到点
        lock (scheduleLock)
        {
            RefreshScheduleLocked();
            due = scheduleNextAt is { } next && DateTime.Now >= next;
        }

        if (!due)
        {
            return;
        }

        Task.Run(() =>
        {
            try
            {
                RunScheduleNow();
            }
            catch (Exception error)
            {
                Log.Write($"定时刷新额度出错：{Log.Redact(error.Message)}");
            }
        });
    }

    /// <summary>执行一次“到点逻辑”：反代在运行就发 probe，没在运行记跳过；结果写 schedule.json，并排好下一次。</summary>
    /// <returns>结果（lastAt、ok、skipped、status、ms、detail、nextAt）。</returns>
    public JsonObject RunScheduleNow()
    {
        JsonObject result = new()
        {
            ["lastAt"] = DateTime.Now.ToString("O"), ["ok"] = false, ["skipped"] = false, ["status"] = 0, ["ms"] = 0, ["detail"] = "",
        }; // 本次结果
        try
        {
            JsonObject probe = Probe(null); // 经反代发最小消息（没在运行会抛 InvalidOperationException）
            int status = probe["status"]!.GetValue<int>(); // 状态码
            result["status"] = status;
            result["ms"] = probe["ms"]!.GetValue<long>();
            result["ok"] = status is >= 200 and < 300;
            string body = probe["body"]!.GetValue<string>(); // 回复摘要
            result["detail"] = body.Length > 200 ? body[..200] : body;
        }
        catch (InvalidOperationException)
        {
            result["skipped"] = true;
            result["detail"] = "跳过：反代没在运行";
        }

        lock (scheduleLock)
        {
            scheduleSignature = ""; // 让下面重算 nextAt
            scheduleNextAt = null;
            RefreshScheduleLocked();
            result["nextAt"] = scheduleNextAt?.ToString("O");
            scheduleLast = result.DeepClone().AsObject();
            SecureStore.WriteAtomic(schedulePath, Encoding.UTF8.GetBytes(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
        }

        Log.Write($"定时刷新额度：{result["detail"]}（状态 {result["status"]}，{result["ms"]} ms）");
        return result;
    }

    /// <summary>全局开关。关 = 停 CPA、全部账号停用。</summary>
    /// <param name="enabled">是否开。</param>
    /// <returns>状态。</returns>
    public JsonObject SetEnabled(bool enabled)
    {
        host.SetRelayEnabled(enabled);
        if (enabled)
        {
            EnsureClientKey();
        }

        Log.Write($"反代全局开关：{(enabled ? "开" : "关")}");
        SyncNow();
        return Status();
    }

    /// <summary>导入一个账号（CPA 授权 JSON）并绑工作区。</summary>
    /// <param name="workspaceId">工作区 id。</param>
    /// <param name="name">账号名（字母数字 . _ - @）。</param>
    /// <param name="auth">授权 JSON。</param>
    public void Import(string workspaceId, string name, JsonObject auth)
    {
        string safe = SafeName(name); // 账号名
        if (host.WorkspaceName(workspaceId) is null)
        {
            throw new InvalidOperationException("没有这个工作区");
        }

        if (auth["type"]?.GetValue<string>() is not { Length: > 0 })
        {
            throw new InvalidDataException("授权 JSON 缺少 type");
        }

        lock (gate)
        {
            JsonObject clean = auth.DeepClone().AsObject(); // 去掉 Guard 控制的字段
            foreach (string field in ControlledFields)
            {
                clean.Remove(field);
            }

            accounts.RemoveAll(a => a.Name == safe);
            accounts.Add(new RelayAccount(safe, workspaceId, clean));
            RegisterSecrets(clean);
            SaveStore();
            applied.Remove(safe);
        }

        Log.Write($"反代：导入账号 {safe}，绑定工作区 {workspaceId}");
        SyncNow();
    }

    /// <summary>取全部账号的当前授权（先从运行中的 CPA 读回刷新过的令牌），回退导出用。</summary>
    /// <returns>(账号名, 工作区 id, 授权副本)。</returns>
    public List<(string Name, string WorkspaceId, JsonObject Auth)> ExportAuths()
    {
        lock (gate)
        {
            if (job is not null)
            {
                ReadBackLocked();
            }

            return accounts.Select(a => (a.Name, a.WorkspaceId, a.Auth.DeepClone().AsObject())).ToList();
        }
    }

    /// <summary>删除账号。</summary>
    /// <param name="name">账号名。</param>
    public void Remove(string name)
    {
        lock (gate)
        {
            RelayAccount account = accounts.FirstOrDefault(a => a.Name == name) ?? throw new InvalidOperationException("没有这个账号");
            if (job is not null)
            {
                PatchDisabled(account.Name, true);
                File.Delete(AuthFile(account.Name));
            }

            accounts.Remove(account);
            applied.Remove(account.Name);
            SaveStore();
        }

        Log.Write($"反代：删除账号 {name}");
        SyncNow();
    }

    /// <summary>改绑工作区。</summary>
    /// <param name="name">账号名。</param>
    /// <param name="workspaceId">新工作区 id。</param>
    public void Bind(string name, string workspaceId)
    {
        if (host.WorkspaceName(workspaceId) is null)
        {
            throw new InvalidOperationException("没有这个工作区");
        }

        lock (gate)
        {
            int index = accounts.FindIndex(a => a.Name == name); // 位置
            if (index < 0)
            {
                throw new InvalidOperationException("没有这个账号");
            }

            if (job is not null)
            {
                PatchDisabled(name, true); // 先停用，按新工作区重新对齐
            }

            accounts[index] = accounts[index] with { WorkspaceId = workspaceId };
            applied[name] = null;
            SaveStore();
        }

        Log.Write($"反代：账号 {name} 改绑工作区 {workspaceId}");
        SyncNow();
    }

    /// <summary>客户端配置（key 打码；明文走保管库查看）。</summary>
    /// <returns>配置。</returns>
    public JsonObject ClientConfig()
    {
        JsonObject list = KeyListJson(); // key 列表、选项、地址
        string baseUrl = list["address"]!.GetValue<string>(); // 地址
        bool hasKey = list["keys"]!.AsArray().Count > 0; // 有没有 key
        return new JsonObject
        {
            ["hasKey"] = hasKey,
            ["baseUrl"] = baseUrl,
            ["keyName"] = null,
            ["keyMasked"] = null,
            ["envText"] = $"ANTHROPIC_BASE_URL={baseUrl}\nANTHROPIC_AUTH_TOKEN=<在 key 列表里生成的 key>",
        };
    }

    /// <summary>从 CPA 的模型列表里挑一个最便宜的 Claude 模型（优先 haiku）；列表取不到时用通用名。</summary>
    /// <param name="client">HTTP 客户端（不走代理）。</param>
    /// <param name="port">CPA 端口。</param>
    /// <param name="key">客户端 key。</param>
    /// <returns>模型名。</returns>
    private static string PickProbeModel(HttpClient client, ushort port, string key)
    {
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, $"http://127.0.0.1:{port}/v1/models");
            request.Headers.Add("x-api-key", key);
            using HttpResponseMessage response = client.Send(request);
            List<string> ids = (JsonNode.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())?["data"] as JsonArray ?? [])
                .Select(m => m?["id"]?.GetValue<string>() ?? "").Where(id => id.StartsWith("claude", StringComparison.Ordinal)).ToList(); // Claude 模型
            return ids.FirstOrDefault(id => id.Contains("haiku", StringComparison.Ordinal)) ?? ids.FirstOrDefault() ?? "claude-haiku-4-5";
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return "claude-haiku-4-5";
        }
    }

    /// <summary>发一次最小请求，验证反代通不通。</summary>
    /// <param name="model">模型名（可空）。</param>
    /// <returns>状态码、用时、错误摘要。</returns>
    public JsonObject Probe(string? model)
    {
        ushort port;
        lock (gate)
        {
            if (job is null)
            {
                throw new InvalidOperationException("反代没在运行：先进入一个绑了账号、开了反代的工作区");
            }

            port = cpaPort;
        }

        string key = EnsureClientKey(); // 客户端 key
        using HttpClient client = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(60) };
        model ??= PickProbeModel(client, port, key);
        using HttpRequestMessage request = new(HttpMethod.Post, $"http://127.0.0.1:{port}/v1/messages");
        request.Headers.Add("x-api-key", key);
        request.Headers.Add("anthropic-version", "2023-06-01");
        request.Content = new StringContent(new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = 1,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" }),
        }.ToJsonString(), Encoding.UTF8, "application/json");
        Stopwatch watch = Stopwatch.StartNew(); // 计时
        try
        {
            using HttpResponseMessage response = client.Send(request);
            string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult(); // 回复
            return new JsonObject
            {
                ["status"] = (int)response.StatusCode,
                ["ms"] = watch.ElapsedMilliseconds,
                ["body"] = Log.Redact(body.Length > 400 ? body[..400] : body),
            };
        }
        catch (Exception error)
        {
            return new JsonObject { ["status"] = 0, ["ms"] = watch.ElapsedMilliseconds, ["body"] = Log.Redact(error.Message) };
        }
    }

    /// <summary>
    /// 各账号的 5 小时 / 7 天额度（按工作区 id 给）。refresh = true 且反代在运行、距上次刷新超过 60 秒时，
    /// 经 CPA 管理接口 api-call 用该账号自己的令牌、自己的上游（工作区入口）查 Anthropic 的用量接口；
    /// 令牌只在 CPA 里替换（$TOKEN$），Guard 拿不到也不记。结果存 usage.json（只有百分比和时间，不是密钥）。
    /// </summary>
    /// <param name="refresh">是否尝试刷新。</param>
    /// <returns>{ items: [{ workspace, name, fiveHour, sevenDay, at, error }], running }。</returns>
    public JsonObject Usage(bool refresh)
    {
        ushort port; // CPA 端口
        string? key; // 管理 key
        List<string> names; // 已启用账号名
        lock (gate)
        {
            port = cpaPort;
            key = job is null ? null : managementKey;
            names = accounts.Where(a => applied.GetValueOrDefault(a.Name) is not null).Select(a => a.Name).ToList();
        }

        JsonObject cache = LoadUsage(); // 账号名 → 额度
        if (refresh && key is not null && DateTime.Now - usageAt > TimeSpan.FromSeconds(60))
        {
            usageAt = DateTime.Now;
            Dictionary<string, string> indexes = AuthIndexes(port, key); // 账号名 → auth_index
            foreach (string name in names)
            {
                cache[name] = FetchUsage(port, key, indexes.GetValueOrDefault(name), cache[name] as JsonObject);
            }

            SecureStore.WriteAtomic(Path.Combine(rootDir, "usage.json"), Encoding.UTF8.GetBytes(cache.ToJsonString()));
        }

        lock (gate)
        {
            return new JsonObject
            {
                ["running"] = job is not null,
                ["items"] = new JsonArray(accounts.Select(a =>
                {
                    JsonObject item = cache[a.Name]?.DeepClone() as JsonObject ?? new JsonObject(); // 这个账号的额度
                    item["name"] = a.Name;
                    item["workspace"] = a.WorkspaceId;
                    item["email"] = a.Auth["email"]?.GetValue<string>();
                    return (JsonNode)item;
                }).ToArray()),
            };
        }
    }

    /// <summary>Anthropic 用量接口（正式地址）。</summary>
    public const string DefaultUsageUrl = "https://api.anthropic.com/api/oauth/usage";

    /// <summary>
    /// 用量接口地址。请求头里带账号令牌（CPA 替换 $TOKEN$），所以不进设置、管道改不了：
    /// 只有开发实例（--no-wfp）启动参数 --usage-url 能换成本机假接口（见 Program.UsageUrlFor）。
    /// </summary>
    public string UsageUrl { get; init; } = DefaultUsageUrl;

    /// <summary>
    /// 启动参数 --usage-url 能不能用：只有开发实例（不管 WFP）且地址是本机绝对地址才行。
    /// 正式服务一律用 <see cref="DefaultUsageUrl"/>，免得请求头里的账号令牌被引到别处。
    /// </summary>
    /// <param name="url">参数值。</param>
    /// <param name="wfpEnabled">是否管理 WFP（正式服务为 true）。</param>
    /// <returns>可以用时为 true。</returns>
    public static bool UsageUrlAllowed(string url, bool wfpEnabled) =>
        !wfpEnabled && Uri.TryCreate(url, UriKind.Absolute, out Uri? fake) && fake.IsLoopback && fake.Scheme is "http" or "https";

    /// <summary>上次刷新额度的时刻（限流用）。</summary>
    private DateTime usageAt = DateTime.MinValue; // 上次刷新额度

    /// <summary>读 usage.json；没有或坏了返回空对象。</summary>
    /// <returns>账号名 → 额度。</returns>
    private JsonObject LoadUsage()
    {
        string path = Path.Combine(rootDir, "usage.json"); // 缓存文件
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>经管理接口取各授权文件的 auth_index。</summary>
    /// <param name="port">CPA 端口。</param>
    /// <param name="key">管理 key。</param>
    /// <returns>账号名 → auth_index；出错返回空表。</returns>
    private Dictionary<string, string> AuthIndexes(ushort port, string key)
    {
        Dictionary<string, string> result = []; // 结果
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, $"http://127.0.0.1:{port}/v0/management/auth-files");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using HttpResponseMessage response = http.Send(request);
            using StreamReader reader = new(response.Content.ReadAsStream(), Encoding.UTF8);
            JsonNode? root = JsonNode.Parse(reader.ReadToEnd()); // 回复
            foreach (JsonNode? file in root?["files"] as JsonArray ?? [])
            {
                string? name = file?["name"]?.ToString(); // 文件名
                string? index = (file?["auth_index"] ?? file?["authIndex"] ?? file?["id"])?.ToString(); // 索引
                if (name is { Length: > 0 } && index is { Length: > 0 })
                {
                    result[name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? name[..^5] : name] = index;
                }
            }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException)
        {
            Log.Write($"反代：取授权文件列表失败：{Log.Redact(error.Message)}");
        }

        return result;
    }

    /// <summary>查一个账号的额度；失败时保留上次读数并写上原因。</summary>
    /// <param name="port">CPA 端口。</param>
    /// <param name="key">管理 key。</param>
    /// <param name="index">auth_index（null = 找不到）。</param>
    /// <param name="previous">上次结果。</param>
    /// <returns>新结果。</returns>
    private JsonObject FetchUsage(ushort port, string key, string? index, JsonObject? previous)
    {
        JsonObject result = previous?.DeepClone() as JsonObject ?? new JsonObject(); // 结果
        if (index is null)
        {
            result["error"] = "反代里找不到这个账号";
            return result;
        }

        try
        {
            using HttpClient client = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(20) };
            using HttpRequestMessage request = new(HttpMethod.Post, $"http://127.0.0.1:{port}/v0/management/api-call");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Content = new StringContent(new JsonObject
            {
                ["auth_index"] = index,
                ["method"] = "GET",
                ["url"] = UsageUrl,
                ["header"] = new JsonObject { ["Authorization"] = "Bearer $TOKEN$", ["anthropic-beta"] = "oauth-2025-04-20" },
            }.ToJsonString(), Encoding.UTF8, "application/json");
            using HttpResponseMessage response = client.Send(request);
            string text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult(); // 回复
            JsonObject? reply = JsonNode.Parse(text) as JsonObject; // 管理接口回复
            int status = int.TryParse(reply?["status_code"]?.ToString(), out int code) ? code : (int)response.StatusCode; // 上游状态码
            string body = reply?["body"] is JsonValue value ? value.ToString() : reply?["body"]?.ToJsonString() ?? text; // 上游正文
            if (status is < 200 or >= 300)
            {
                result["error"] = UsageParser.Explain(status);
                result["errorDetail"] = $"用量接口回了 {status}";
                return result;
            }

            JsonObject parsed = UsageParser.Parse(body); // 解析
            parsed["at"] = DateTime.Now.ToString("O");
            return parsed;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            result["error"] = UsageParser.Explain(0);
            result["errorDetail"] = Log.Redact(error.Message);
            return result;
        }
    }

    /// <summary>
    /// 开始添加账号：在反代 Job 里起一次性登录实例（只听 127.0.0.1），经它的管理接口取授权链接、交回调，
    /// 换令牌走本工作区反代入口。不用 CPA 的 -claude-login：那条路会在 0.0.0.0 和 [::] 上开回调端口。
    /// </summary>
    /// <param name="workspaceId">工作区 id（要已进入、开了反代）。</param>
    /// <returns>授权状态（链接拿到前 url 为空，稍后 authStatus 再取）。</returns>
    public JsonObject Authorize(string workspaceId)
    {
        RelayRoute route = host.RelayRoutes().FirstOrDefault(r => r.WorkspaceId == workspaceId)
            ?? throw new InvalidOperationException("先进入这个工作区，并确认它开了反代");
        ManagedProgram cpa = policy.Single(ProgramRole.Cpa); // 反代程序
        VerifyBinary(cpa);
        lock (gate)
        {
            StopLoginLocked("重新开始授权");
            DeleteDir(loginDir);
            SecureStore.EnsurePrivateDirectory(loginDir, launchAsConsoleUser ? policy.UserSid : null);
            string authDir = Path.Combine(loginDir, "auth"); // 新授权文件落这里
            Directory.CreateDirectory(authDir);
            string configPath = Path.Combine(loginDir, "config.yaml"); // 登录用配置
            ushort loginPort = FreePort(); // 登录实例的回环端口（管理接口）
            string loginKey = RandomNumberGenerator.GetHexString(48, lowercase: true); // 登录实例的管理 key
            Log.AddSecret(loginKey);
            File.WriteAllText(configPath, CpaConfig(loginPort, loginKey, null, authDir, route.ProxyUrl));
            Login started = new(workspaceId, loginPort, loginKey, Path.Combine(loginDir, "login.out"), authDir, Environment.TickCount64);
            try
            {
                if (wfpEnabled)
                {
                    started.Permit = new WfpPermits(policy, new PermitRequest(0, [], false, 0, LoginPort: loginPort), activeKeys);
                }

                started.Job = new JobHost((pid, _) => wake.Set());
                using SafeAccessTokenHandle? token = launchAsConsoleUser ? UserSession.ConsoleUserToken() : null; // 用户令牌
                started.Pid = started.Job.Launch(cpa.Path, $"-config \"{configPath}\" -local-model", token, null, started.OutputPath);
            }
            catch
            {
                started.Dispose();
                throw;
            }

            login = started;
            Log.Write($"反代：开始授权登录，工作区 {workspaceId}，登录实例 pid={started.Pid}，端口 127.0.0.1:{loginPort}（P6 已开）");
            wake.Set(); // 入口是锁外取的：让同步线程按最新入口再核一次，工作区这期间退出了就立刻撤掉
            return LoginJson(started);
        }
    }

    /// <summary>授权登录状态。</summary>
    /// <returns>状态；没有进行中的返回 state=none。</returns>
    public JsonObject AuthStatus()
    {
        lock (gate)
        {
            PollLoginLocked();
            return login is null ? new JsonObject { ["status"] = "none" } : LoginJson(login);
        }
    }

    /// <summary>浏览器交来的回调地址：核对 state、来源浏览器，经管理接口交给登录实例。</summary>
    /// <param name="url">回调地址（http://localhost:54545/callback?...）。</param>
    /// <param name="clientPid">浏览器外壳 PID。</param>
    /// <returns>转发结果。</returns>
    public JsonObject Callback(string url, int clientPid)
    {
        Uri uri = new(url);
        if (!uri.IsLoopback || uri.AbsolutePath != "/callback")
        {
            throw new InvalidOperationException("不是授权回调地址");
        }

        ushort port;
        string key;
        string state;
        lock (gate)
        {
            Login current = login ?? throw new InvalidOperationException("没有进行中的授权");
            if (!host.IsWorkspaceBrowser(current.WorkspaceId, clientPid))
            {
                throw new InvalidOperationException("回调只能由发起授权的工作区浏览器交回");
            }

            state = HttpUtility.ParseQueryString(uri.Query)["state"] ?? "";
            if (current.State is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(current.State)))
            {
                throw new InvalidOperationException("授权回调的 state 对不上，已拒绝");
            }

            port = current.Port;
            key = current.Key;
            current.Status = "forwarded";
            current.Detail = "已把回调转给登录进程，等它换令牌";
        }

        try
        {
            using HttpRequestMessage request = new(HttpMethod.Post, $"http://127.0.0.1:{port}/v0/management/oauth-callback");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Content = new StringContent(new JsonObject { ["provider"] = "anthropic", ["redirect_url"] = url }.ToJsonString(),
                Encoding.UTF8, "application/json");
            using HttpResponseMessage response = http.Send(request);
            Log.Write($"反代：授权回调已转发，登录进程回复 {(int)response.StatusCode}");
            wake.Set();
            return new JsonObject { ["forwarded"] = true, ["status"] = (int)response.StatusCode };
        }
        catch (Exception error)
        {
            lock (gate)
            {
                if (login is { } current)
                {
                    current.Status = "failed";
                    current.Detail = $"转发回调失败：{Log.Redact(error.Message)}";
                }
            }

            throw new InvalidOperationException($"转发回调失败：{Log.Redact(error.Message)}");
        }
    }

    /// <summary>同步线程：等信号（或授权进行中每 500 ms），对齐 CPA 和授权登录。</summary>
    private void WorkerLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            bool polling; // 授权登录进行中
            lock (gate)
            {
                polling = login is not null && login.Status is "starting" or "waiting" or "forwarded";
            }

            WaitHandle.WaitAny([wake, stop.Token.WaitHandle], RelayLogic.WaitMs(polling ? 500 : ScheduleWaitMs(), Volatile.Read(ref retryAtTick), Environment.TickCount64));
            if (stop.IsCancellationRequested)
            {
                return;
            }

            ScheduleTick();

            try
            {
                SyncNow();
                lock (gate)
                {
                    PollLoginLocked();
                }
            }
            catch (Exception error)
            {
                Log.Write($"反代同步出错：{Log.Redact(error.Message)}");
            }

            PublishIfChanged();
        }
    }

    private string publishedStamp = ""; // 上次通知界面时的状态指纹（只在同步线程读写）

    /// <summary>反代的内存状态（进程、错误、授权进度、已应用账号）变了就通知界面（<see cref="ChangeFeed"/>）。</summary>
    private void PublishIfChanged()
    {
        string stamp; // 当前指纹
        lock (gate)
        {
            stamp = $"{job is not null}|{cpaPid}|{lastError}|{login?.Status}|{login?.Detail}|{login?.Url is not null}|{string.Join(",", applied.Select(a => a.Key + "=" + (a.Value is null ? "-" : "+")))}";
        }

        if (stamp != publishedStamp)
        {
            publishedStamp = stamp;
            ChangeFeed.Bump();
        }
    }

    /// <summary>对齐：该停就停，该起就起，起着就改各账号上游/停用。</summary>
    internal void SyncNow()
    {
        lock (gate)
        {
            // 只在拿到 gate 之后取快照。防护掉线时直接撤监听，不等管理接口逐个停用。
            if (!host.RelayAllowed)
            {
                startFailures = 0;
                retryAtTick = 0;
                StopLoginLocked("环境防护未开启或未通过");
                if (job is not null)
                {
                    StopCpaLocked("环境防护未开启或未通过");
                }

                ResetExternalLocked();
                return;
            }

            List<RelayRoute> routes = host.RelayRoutes(); // 锁顺序 gate → sync
            // 授权登录跟着工作区走：工作区退出/熔断了，登录实例和 P6 一起撤，不留到 10 分钟超时。
            if (login is { Status: "starting" or "waiting" or "forwarded" } pending && routes.All(r => r.WorkspaceId != pending.WorkspaceId))
            {
                pending.Status = "failed";
                pending.Detail = "工作区已退出，授权已取消";
                CloseLoginLocked(pending);
            }

            bool enabled = settings.Get()["relayEnabled"]?.GetValue<bool>() ?? false; // 全局开关
            bool wanted = enabled && Configured && accounts.Any(a => routes.Any(r => r.WorkspaceId == a.WorkspaceId)); // 要不要跑
            if (!wanted)
            {
                startFailures = 0;
                retryAtTick = 0;
                if (job is not null)
                {
                    if (enabled) ApplyLocked(routes); // 用户关反代时不等管理接口
                    StopCpaLocked(enabled ? "没有已进入、绑了账号的工作区" : "反代已关");
                }

                if (!enabled) ResetExternalLocked();
                return;
            }

            int port = settings.Get()["relayPort"]!.GetValue<int>(); // 设置里的端口
            if (job is not null && WantedFrontShape(port) != frontShape)
            {
                ApplyLocked([]); // 端口或对外方式改了：先停用全部账号，再重启
                StopCpaLocked($"端口或对外方式改为 {WantedFrontShape(port)}");
            }

            if (job is null)
            {
                StartCpaLocked(routes);
                return;
            }

            ApplyLocked(routes);
        }
    }

    /// <summary>起 CPA（调用方持有 gate）。</summary>
    /// <param name="routes">当前入口。</param>
    private void StartCpaLocked(List<RelayRoute> routes)
    {
        ManagedProgram cpa = policy.Single(ProgramRole.Cpa); // 反代程序
        try
        {
            VerifyBinary(cpa);
            string clientKey = EnsureClientKey(); // 客户端 key
            int publicPort = settings.Get()["relayPort"]!.GetValue<int>(); // 对外端口
            if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == publicPort))
            {
                throw new InvalidOperationException($"反代端口 {publicPort} 已被别的程序占用（旧版的反代可能还开着）");
            }

            cpaPort = FreePort(); // CPA 只听内部随机回环端口，对外由前门接

            managementKey = RandomNumberGenerator.GetHexString(48, lowercase: true);
            Log.AddSecret(managementKey);
            DeleteDir(runDir);
            SecureStore.EnsurePrivateDirectory(runDir, launchAsConsoleUser ? policy.UserSid : null);
            Directory.CreateDirectory(Path.Combine(runDir, "auth"));
            applied.Clear();
            foreach (RelayAccount account in accounts)
            {
                RelayRoute? route = routes.FirstOrDefault(r => r.WorkspaceId == account.WorkspaceId); // 绑定工作区的入口
                WriteAuthFile(account, route);
                applied[account.Name] = route?.ProxyUrl;
            }

            string configPath = Path.Combine(runDir, "config.yaml"); // 配置（JSON 也是 YAML）
            File.WriteAllText(configPath, CpaConfig(cpaPort, managementKey, clientKey, Path.Combine(runDir, "auth")));
            if (wfpEnabled)
            {
                listenPermit = new WfpPermits(policy, new PermitRequest(0, [], false, cpaPort), activeKeys);
            }

            JobHost started = new((pid, abnormal) => OnCpaExit(pid, abnormal)); // CPA Job
            job = started;
            using SafeAccessTokenHandle? token = launchAsConsoleUser ? UserSession.ConsoleUserToken() : null; // 用户令牌
            cpaPid = started.Launch(cpa.Path, $"-config \"{configPath}\" -local-model", token, null, Path.Combine(runDir, "cpa.log"));
            WaitForListener(cpaPort, 8000);
            StartFrontLocked(publicPort);
            lastError = null;
            startFailures = 0;
            retryAtTick = 0;
            Log.Write($"反代：CPA 已启动 pid={cpaPid} 内部端口 127.0.0.1:{cpaPort}，前门 {frontShape}，账号 {accounts.Count} 个，生效 {applied.Values.Count(v => v is not null)} 个（P5 已开）");
        }
        catch (Exception error)
        {
            lastError = Log.Redact(error.Message);
            startFailures++;
            int delay = RelayLogic.RetryDelayMs(startFailures); // 退避：机器忙时一次没起来不算永久失败
            retryAtTick = Environment.TickCount64 + delay;
            Log.Write($"反代：CPA 启动失败（第 {startFailures} 次，{delay / 1000} 秒后自动重试）：{lastError}");
            StopCpaLocked("启动失败");
        }
    }

    /// <summary>按当前入口改各账号（调用方持有 gate）：要停用的先走管理接口再改文件；要启用的先改文件再走管理接口。</summary>
    /// <param name="routes">当前入口。</param>
    private void ApplyLocked(List<RelayRoute> routes)
    {
        bool enabled = settings.Get()["relayEnabled"]?.GetValue<bool>() ?? false; // 全局开关
        foreach (RelayAccount account in accounts)
        {
            RelayRoute? route = enabled ? routes.FirstOrDefault(r => r.WorkspaceId == account.WorkspaceId) : null; // 入口
            string? desired = route?.ProxyUrl; // 期望上游
            if (applied.TryGetValue(account.Name, out string? current) && current == desired)
            {
                continue;
            }

            if (desired is null)
            {
                bool patched = PatchDisabled(account.Name, true); // 立即停用
                WriteAuthFile(account, null);
                Log.Write($"反代：停用账号 {account.Name}（管理接口{(patched ? "已停用" : "失败，已改文件")}）");
            }
            else
            {
                WriteAuthFile(account, route);
                PatchDisabled(account.Name, false);
                Log.Write($"反代：启用账号 {account.Name}，经工作区 {route!.WorkspaceId} 的反代入口 {route.Port}");
            }

            applied[account.Name] = desired;
        }
    }

    /// <summary>停 CPA（调用方持有 gate）：结束进程、撤 P5、读回令牌、删明文。</summary>
    /// <param name="why">原因。</param>
    private void StopCpaLocked(string why)
    {
        StopFrontLocked();
        if (job is not null)
        {
            JobHost stopping = job; // 要停的 Job
            job = null;
            stopping.TerminateAll(3000);
            stopping.Dispose();
            Log.Write($"反代：CPA 已停止（{why}）");
        }

        listenPermit?.Dispose();
        listenPermit = null;
        if (Directory.Exists(runDir))
        {
            ReadBackLocked();
            SaveStore();
            DeleteDir(runDir);
        }

        applied.Clear();
        cpaPid = 0;
        managementKey = null;
    }

    /// <summary>CPA 自己退出了：记下原因，不连带工作区（R4 保证它停了也不会裸连）。</summary>
    /// <param name="pid">PID。</param>
    /// <param name="abnormal">是否异常。</param>
    private void OnCpaExit(int pid, bool abnormal)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (gate)
            {
                if (job is null || pid != cpaPid)
                {
                    return;
                }

                lastError = $"CPA 自己退出了（pid={pid}{(abnormal ? "，异常" : "")}）";
                Log.Write($"反代：{lastError}");
                StopCpaLocked("进程退出");
            }

            ChangeFeed.Bump(); // 界面看到“CPA 自己退出了”
        });
    }

    /// <summary>检查授权登录（调用方持有 gate）：取链接、等新授权文件、超时和进程退出。</summary>
    private void PollLoginLocked()
    {
        if (login is not { } current || current.Status is "done" or "failed")
        {
            return;
        }

        if (current.Url is null && LoginApi(current, "anthropic-auth-url") is { } started)
        {
            string url = started["url"]?.GetValue<string>() ?? ""; // 授权链接
            if (AuthorizeUrl.Match(url) is { Success: true, Index: 0 })
            {
                current.Url = url;
                current.State = started["state"]?.GetValue<string>();
                current.Status = "waiting";
                current.Detail = "已在工作区浏览器打开 Claude 授权页，请在那里登录并授权";
                Log.AddSecret(current.State);
                host.Navigate(current.WorkspaceId, current.Url);
                Log.Write($"反代：拿到授权链接，已交给工作区 {current.WorkspaceId} 的浏览器");
            }
        }

        string? created = Directory.Exists(current.AuthDir)
            ? Directory.GetFiles(current.AuthDir, "*.json").FirstOrDefault()
            : null; // 新授权文件
        if (created is not null)
        {
            JsonObject auth = JsonNode.Parse(ReadShared(created))!.AsObject(); // 新授权
            string name = SafeName(auth["email"]?.GetValue<string>() ?? Path.GetFileNameWithoutExtension(created)); // 账号名
            foreach (string field in ControlledFields)
            {
                auth.Remove(field);
            }

            accounts.RemoveAll(a => a.Name == name);
            accounts.Add(new RelayAccount(name, current.WorkspaceId, auth));
            RegisterSecrets(auth);
            SaveStore();
            applied.Remove(name);
            current.Status = "done";
            current.Detail = "授权完成，账号已绑定到这个工作区";
            current.Account = name;
            Log.Write($"反代：授权完成，新账号 {name} 绑定工作区 {current.WorkspaceId}");
            CloseLoginLocked(current);
            wake.Set();
            return;
        }

        if (current.Status == "forwarded" && current.State is { } pending
            && LoginApi(current, "get-auth-status?state=" + Uri.EscapeDataString(pending)) is { } result
            && result["status"]?.GetValue<string>() == "error")
        {
            current.Status = "failed";
            current.Detail = $"换令牌失败：{Log.Redact(result["error"]?.GetValue<string>() ?? "")}";
            CloseLoginLocked(current);
            return;
        }

        if (Environment.TickCount64 - current.StartedAt > LoginTimeoutMs)
        {
            current.Status = "failed";
            current.Detail = "10 分钟内没完成授权，已取消";
            CloseLoginLocked(current);
            return;
        }

        if (current.Job is { } loginJob && loginJob.ActiveProcesses() == 0)
        {
            string tail = File.Exists(current.OutputPath) ? LastLines(ReadShared(current.OutputPath), 3) : ""; // 最后几行
            current.Status = "failed";
            current.Detail = $"登录实例退出了，没拿到授权：{Log.Redact(tail)}";
            CloseLoginLocked(current);
        }
    }

    /// <summary>调登录实例的管理接口（GET，调用方持有 gate）；还没起来或出错返回 null。</summary>
    /// <param name="current">登录。</param>
    /// <param name="path">/v0/management/ 之后的路径和查询。</param>
    /// <returns>回复 JSON 或 null。</returns>
    private JsonObject? LoginApi(Login current, string path)
    {
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, $"http://127.0.0.1:{current.Port}/v0/management/{path}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", current.Key);
            using HttpResponseMessage response = http.Send(request);
            using StreamReader reader = new(response.Content.ReadAsStream(), Encoding.UTF8);
            return JsonNode.Parse(reader.ReadToEnd()) as JsonObject;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null; // 实例还在启动，下一轮再取
        }
    }

    /// <summary>结束授权登录（调用方持有 gate），结果保留给 authStatus。</summary>
    /// <param name="current">登录。</param>
    private void CloseLoginLocked(Login current)
    {
        current.Dispose();
        DeleteDir(loginDir);
        Log.Write($"反代：授权登录结束（{current.Status}），P6 已撤");
    }

    /// <summary>取消进行中的授权（调用方持有 gate）。</summary>
    /// <param name="why">原因。</param>
    private void StopLoginLocked(string why)
    {
        if (login is { Status: not ("done" or "failed") } current)
        {
            current.Status = "failed";
            current.Detail = why;
            CloseLoginLocked(current);
        }

        login = null;
    }

    /// <summary>写一个账号的授权文件。</summary>
    /// <param name="account">账号。</param>
    /// <param name="route">入口；null = 停用、上游指黑洞。</param>
    private void WriteAuthFile(RelayAccount account, RelayRoute? route)
    {
        JsonObject file = account.Auth.DeepClone().AsObject(); // 文件内容
        file["proxy_url"] = route?.ProxyUrl ?? Blackhole;
        file["disabled"] = route is null;
        if (route?.Timezone is { Length: > 0 } timezone)
        {
            file["timezone"] = timezone;
        }

        File.WriteAllText(AuthFile(account.Name), file.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>从运行目录读回授权文件（令牌可能已被 CPA 刷新），Guard 控制的字段不收（调用方持有 gate）。</summary>
    private void ReadBackLocked()
    {
        string authDir = Path.Combine(runDir, "auth"); // 授权目录
        for (int i = 0; i < accounts.Count; i++)
        {
            string path = Path.Combine(authDir, accounts[i].Name + ".json"); // 文件
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                JsonObject read = JsonNode.Parse(ReadShared(path))!.AsObject(); // 读回内容
                foreach (string field in ControlledFields)
                {
                    read.Remove(field);
                }

                if (read["type"] is not null)
                {
                    accounts[i] = accounts[i] with { Auth = read };
                    RegisterSecrets(read);
                }
            }
            catch (Exception error)
            {
                Log.Write($"反代：读回授权文件 {accounts[i].Name} 失败，保留原令牌：{Log.Redact(error.Message)}");
            }
        }
    }

    /// <summary>管理接口停用/启用一个账号。</summary>
    /// <param name="name">账号名。</param>
    /// <param name="disabled">是否停用。</param>
    /// <returns>成功返回 true。</returns>
    private bool PatchDisabled(string name, bool disabled)
    {
        if (job is null || managementKey is null)
        {
            return false;
        }

        try
        {
            using HttpRequestMessage request = new(HttpMethod.Patch, $"http://127.0.0.1:{cpaPort}/v0/management/auth-files/status");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", managementKey);
            request.Content = new StringContent(new JsonObject { ["name"] = name + ".json", ["disabled"] = disabled }.ToJsonString(),
                Encoding.UTF8, "application/json");
            using HttpResponseMessage response = http.Send(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception error)
        {
            Log.Write($"反代：管理接口改账号 {name} 失败：{Log.Redact(error.Message)}");
            return false;
        }
    }

    /// <summary>取前门转给 CPA 用的内部 key；没有就随机生成一个存进保管库。</summary>
    /// <returns>内部 key。</returns>
    private string EnsureClientKey()
    {
        string? key = vault.Get(FrontKeyName); // 已有内部 key
        if (key is { Length: > 0 })
        {
            return key;
        }

        key = "sk-airlite-int-" + RandomNumberGenerator.GetHexString(40, lowercase: true);
        vault.Put(FrontKeyName, "api-key", key, "反代前门转给 CPA 的内部 key（AirLite 自动生成，客户端用不到）", Environment.ProcessId);
        Log.AddSecret(key);
        return key;
    }

    /// <summary>读账号库。</summary>
    /// <returns>账号列表。</returns>
    private List<RelayAccount> LoadStore()
    {
        if (!File.Exists(storePath))
        {
            return [];
        }

        byte[] plain = SecureStore.Unprotect(File.ReadAllBytes(storePath), Entropy); // 明文
        try
        {
            JsonArray list = JsonNode.Parse(plain)!["accounts"]!.AsArray(); // 账号数组
            return list.Select(a => new RelayAccount(a!["name"]!.GetValue<string>(), a["workspace"]!.GetValue<string>(),
                a["auth"]!.AsObject().DeepClone().AsObject())).ToList();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>写账号库（调用方持有 gate）。</summary>
    private void SaveStore()
    {
        byte[] plain = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["accounts"] = new JsonArray(accounts.Select(a => (JsonNode)new JsonObject
            {
                ["name"] = a.Name, ["workspace"] = a.WorkspaceId, ["auth"] = a.Auth.DeepClone(),
            }).ToArray()),
        }.ToJsonString()); // 明文
        try
        {
            SecureStore.WriteAtomic(storePath, SecureStore.Protect(plain, Entropy));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>生成 CPA 8 配置（JSON 也是合法 YAML）：只听回环，管理接口只许本机、关控制面板，杂项请求走黑洞代理。</summary>
    /// <param name="port">监听端口。</param>
    /// <param name="secret">管理 key。</param>
    /// <param name="clientKey">客户端 key（null = 不设，登录进程用）。</param>
    /// <param name="authDir">授权文件目录。</param>
    /// <param name="proxyUrl">出网代理（登录实例 = 本工作区反代入口；常驻实例 = 黑洞）。</param>
    /// <returns>配置文本。</returns>
    private static string CpaConfig(ushort port, string secret, string? clientKey, string authDir, string proxyUrl = Blackhole) => new JsonObject
    {
        ["config-version"] = 8,
        ["server"] = new JsonObject { ["host"] = "127.0.0.1", ["port"] = port },
        ["management"] = new JsonObject { ["allow-remote"] = false, ["secret-key"] = secret, ["disable-control-panel"] = true },
        ["access"] = new JsonObject { ["api-keys"] = clientKey is null ? new JsonArray() : new JsonArray(clientKey) },
        ["oauth"] = new JsonObject { ["auth-dir"] = authDir },
        ["requests"] = new JsonObject { ["proxy-url"] = proxyUrl },
    }.ToJsonString();

    /// <summary>登录状态转 JSON。</summary>
    /// <param name="current">登录。</param>
    /// <returns>JSON。</returns>
    private static JsonObject LoginJson(Login current) => new()
    {
        ["workspace"] = current.WorkspaceId,
        ["status"] = current.Status,
        ["detail"] = current.Detail,
        ["url"] = current.Url,
        ["account"] = current.Account,
    };

    /// <summary>把授权里的令牌登记到日志打码。</summary>
    /// <param name="auth">授权 JSON。</param>
    private static void RegisterSecrets(JsonObject auth)
    {
        foreach (string field in new[] { "access_token", "refresh_token", "id_token", "api_key" })
        {
            Log.AddSecret(auth[field]?.GetValue<string>());
        }
    }

    /// <summary>账号名只留安全字符（作文件名）。</summary>
    /// <param name="name">原名。</param>
    /// <returns>安全名。</returns>
    private static string SafeName(string name)
    {
        string safe = Regex.Replace(name.Trim(), @"[^A-Za-z0-9._@-]", "_"); // 替换后
        return safe.Length is > 0 and <= 80 && safe.Trim('.').Length > 0 ? safe : throw new InvalidDataException("账号名要是 1–80 个字母、数字或 . _ - @");
    }

    /// <summary>授权文件路径。</summary>
    /// <param name="name">账号名。</param>
    /// <returns>路径。</returns>
    private string AuthFile(string name) => Path.Combine(runDir, "auth", name + ".json");

    /// <summary>读一个可能正被别的进程写着的文件。</summary>
    /// <param name="path">路径。</param>
    /// <returns>内容。</returns>
    private static string ReadShared(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using StreamReader reader = new(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>取最后几行。</summary>
    /// <param name="text">文本。</param>
    /// <param name="count">行数。</param>
    /// <returns>最后几行。</returns>
    private static string LastLines(string text, int count) =>
        string.Join(" | ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(count));

    /// <summary>删目录（不存在就算了；删不掉记日志）。</summary>
    /// <param name="path">目录。</param>
    private static void DeleteDir(string path)
    {
        for (int attempt = 0; attempt < 10 && Directory.Exists(path); attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (IOException) when (attempt < 9)
            {
                Thread.Sleep(200); // 进程刚结束，句柄可能还没放
            }
            catch (Exception error)
            {
                Log.Write($"反代：删除 {path} 失败：{error.Message}");
                return;
            }
        }
    }

    /// <summary>取一个空闲的回环端口（20000–60000，碰不到正式版和开发实例的入口保留段）。</summary>
    /// <returns>端口。</returns>
    private static ushort FreePort()
    {
        HashSet<int> used = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).ToHashSet(); // 已占用
        for (int i = 0; i < 200; i++)
        {
            int port = RandomNumberGenerator.GetInt32(20000, 60000); // 候选
            if (!used.Contains(port))
            {
                return (ushort)port;
            }
        }

        throw new InvalidOperationException("找不到空闲端口");
    }

    /// <summary>等端口开始监听。</summary>
    /// <param name="port">端口。</param>
    /// <param name="timeoutMs">超时。</param>
    private static void WaitForListener(ushort port, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs; // 截止
        while (Environment.TickCount64 < deadline)
        {
            if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port))
            {
                return;
            }

            Thread.Sleep(100);
        }

        throw new TimeoutException($"反代 {timeoutMs / 1000} 秒内没有在 127.0.0.1:{port} 监听");
    }

    /// <summary>校验反代程序哈希。</summary>
    /// <param name="program">程序。</param>
    private static void VerifyBinary(ManagedProgram program)
    {
        if (!File.Exists(program.Path))
        {
            throw new FileNotFoundException("反代程序不存在", program.Path);
        }

        if (string.IsNullOrEmpty(program.Sha256))
        {
            return;
        }

        using FileStream stream = File.OpenRead(program.Path); // 程序文件
        if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(program.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new SecurityException($"二进制校验失败：{program.Path}");
        }
    }

    /// <summary>一个账号：名字、绑定的工作区、CPA 授权 JSON（不含 Guard 控制的字段）。</summary>
    /// <param name="Name">账号名（文件名）。</param>
    /// <param name="WorkspaceId">绑定的工作区。</param>
    /// <param name="Auth">授权 JSON。</param>
    private sealed record RelayAccount(string Name, string WorkspaceId, JsonObject Auth);

    /// <summary>一次授权登录。</summary>
    /// <param name="workspaceId">工作区。</param>
    /// <param name="port">登录实例的回环端口。</param>
    /// <param name="key">登录实例的管理 key。</param>
    /// <param name="outputPath">登录实例输出文件。</param>
    /// <param name="authDir">新授权文件目录。</param>
    /// <param name="startedAt">开始时刻。</param>
    private sealed class Login(string workspaceId, ushort port, string key, string outputPath, string authDir, long startedAt) : IDisposable
    {
        public string WorkspaceId { get; } = workspaceId; // 工作区
        public ushort Port { get; } = port; // 登录实例端口
        public string Key { get; } = key; // 登录实例管理 key
        public string OutputPath { get; } = outputPath; // 输出文件
        public string AuthDir { get; } = authDir; // 新授权文件目录
        public long StartedAt { get; } = startedAt; // 开始时刻
        public JobHost? Job { get; set; } // 登录进程 Job
        public WfpPermits? Permit { get; set; } // P6
        public int Pid { get; set; } // 登录进程 PID
        public string Status { get; set; } = "starting"; // starting / waiting / forwarded / done / failed
        public string? Detail { get; set; } = "正在启动登录进程"; // 说明
        public string? Url { get; set; } // 授权链接
        public string? State { get; set; } // 授权链接里的 state
        public string? Account { get; set; } // 完成后的账号名

        /// <summary>结束登录进程、撤 P6。</summary>
        public void Dispose()
        {
            Job?.TerminateAll(2000);
            Job?.Dispose();
            Job = null;
            Permit?.Dispose();
            Permit = null;
        }
    }
}
