using System.ComponentModel;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;

using Airlite.Guard.Wfp;

namespace Airlite.Guard;

/// <summary>管道客户端的角色。</summary>
internal enum ClientRole
{
    Rejected, // 拒绝
    Console, // 已安装的 AirLite.exe
    Admin, // 已提权的管理员（运维、验收）
    Browser, // 当前会话的浏览器外壳（只能取会话参数和状态）
}

/// <summary>
/// Guard 控制管道：DACL 只给 SYSTEM、管理员和安装用户，拒绝网络登录；首实例独占，防止抢注。
/// 每个连接一行 JSON 请求、一行 JSON 响应。客户端身份按“进程映像路径 = 已安装控制台”或“已提权管理员”判定。
/// </summary>
internal sealed class PipeServer : IDisposable
{
    public const string DefaultName = "AirLite.Guard"; // 正式管道名

    private readonly object nodeBinding = new(); // 删除来源与账号选节点不能交错
    private readonly GuardCore core; // 核心
    private readonly GuardPolicy policy; // 策略
    private readonly string name; // 管道名
    private readonly bool devMode; // 开发模式：控制台角色也可用 test.*
    private readonly CancellationTokenSource stop = new(); // 停止信号
    private Thread? acceptThread; // 接受连接线程

    /// <summary>创建管道服务（不启动）。</summary>
    /// <param name="core">核心。</param>
    /// <param name="policy">策略。</param>
    /// <param name="name">管道名。</param>
    /// <param name="devMode">开发模式。</param>
    public PipeServer(GuardCore core, GuardPolicy policy, string name, bool devMode)
    {
        this.core = core;
        this.policy = policy;
        this.name = name;
        this.devMode = devMode;
    }

    /// <summary>创建首个管道实例（失败即抛出：说明名字被抢注）并启动接受线程。</summary>
    public void Start()
    {
        NamedPipeServerStream first = CreateInstance(firstInstance: true); // 首实例
        acceptThread = new Thread(() => AcceptLoop(first)) { IsBackground = true, Name = "pipe-accept" };
        acceptThread.Start();
        Log.Write($@"管道已开启：\\.\pipe\{name}（开发模式={devMode}）");
    }

    /// <summary>停止接受连接。</summary>
    public void Dispose()
    {
        stop.Cancel();
    }

    /// <summary>接受连接循环：每个连接交给线程池处理，立刻创建下一个实例。</summary>
    /// <param name="first">首实例。</param>
    private void AcceptLoop(NamedPipeServerStream first)
    {
        NamedPipeServerStream? current = first; // 当前等待连接的实例（已交给处理线程的不再归这里管）
        while (!stop.IsCancellationRequested)
        {
            try
            {
                current ??= CreateInstance(firstInstance: false);
                current.WaitForConnectionAsync(stop.Token).GetAwaiter().GetResult();
                NamedPipeServerStream connected = current; // 已连接实例
                current = null;
                ThreadPool.QueueUserWorkItem(_ => Serve(connected));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception error)
            {
                Log.Write($"管道接受出错：{error.Message}");
                current?.Dispose();
                current = null;
                Thread.Sleep(200);
            }
        }

        current?.Dispose();
    }

    /// <summary>处理一个连接：识别身份、读一行请求、写一行响应。</summary>
    /// <param name="pipe">已连接的管道。</param>
    private void Serve(NamedPipeServerStream pipe)
    {
        using (pipe)
        {
            JsonObject response; // 响应
            int clientPid = 0; // 客户端 PID
            ClientRole role = ClientRole.Rejected; // 客户端角色
            string? command = null; // 命令名
            try
            {
                // 先读请求再识别身份：命名管道要求读过数据之后才能模拟客户端。
                using StreamReader reader = new(pipe, Encoding.UTF8, false, 4096, leaveOpen: true); // 读请求
                string line = reader.ReadLine() ?? throw new InvalidDataException("空请求"); // 请求行
                (clientPid, string? image, role) = Identify(pipe);
                JsonObject request = JsonNode.Parse(line)?.AsObject() ?? throw new InvalidDataException("请求不是 JSON 对象");
                command = request["cmd"]?.GetValue<string>() ?? throw new InvalidDataException("缺少 cmd");
                response = role == ClientRole.Rejected
                    ? Fail($"拒绝：客户端 {image ?? "未知"} 不是已安装的 AirLite 控制台，也不是已提权管理员")
                    : Handle(role, command, request, clientPid);
            }
            catch (Exception error)
            {
                response = Fail(CommandError(error));
            }

            response["role"] = role.ToString();
            if (!IsReadOnly(command))
            {
                ChangeFeed.Bump(); // 改状态的命令做完了：叫醒等 events.wait 的界面（落盘写也会叫，这里兜住只改内存的命令）
            }

            bool quiet = command is "status" or "browser.state" or "update.status" or "lines.checkStatus" or "cloudflared.status" or "events.wait" && response["ok"]?.GetValue<bool>() == true; // 高频轮询不记成功
            if (!quiet)
            {
                Log.Write($"管道请求：pid={clientPid} 角色={role} 命令={command} 结果={(response["ok"]?.GetValue<bool>() == true ? "成功" : response["error"])}");
            }

            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(response.ToJsonString() + "\n"); // 响应字节
                pipe.Write(bytes);
                pipe.Flush();
                pipe.WaitForPipeDrain();
            }
            catch (IOException)
            {
                // 客户端已断开，忽略。
            }
        }
    }

    /// <summary>在管道边界统一翻译异常，既不回传网络异常原文，也不把请求链接写进日志。</summary>
    /// <param name="error">命令异常。</param>
    /// <returns>供界面和命令行共用的中文原因。</returns>
    internal static string CommandError(Exception error) => error switch
    {
        TimeoutException or OperationCanceledException => "请求超时，服务器没有及时回应。",
        HttpRequestException { StatusCode: { } code } => (int)code switch
        {
            401 or 403 => $"服务器拒绝访问（HTTP {(int)code}），请确认链接或访问权限是否有效。",
            404 => "服务器找不到这个地址（HTTP 404），请检查链接。",
            429 => "请求过于频繁（HTTP 429），请稍后再试。",
            >= 500 => $"服务器暂时无法处理请求（HTTP {(int)code}），请稍后再试。",
            _ => $"服务器返回错误（HTTP {(int)code}）。",
        },
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }
            or System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.TryAgain }
            => "无法解析服务器域名，请检查地址和网络连接。",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
            or System.Security.Authentication.AuthenticationException => "无法建立安全连接，请检查服务器证书和电脑时间。",
        HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded } => "下载内容超过允许的大小。",
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError }
            or System.Net.Sockets.SocketException => "连不上服务器，请检查网络连接。",
        HttpRequestException => "下载中断，请检查网络后重试。",
        UnauthorizedAccessException => "没有访问权限，请检查文件或目录权限。",
        System.Text.Json.JsonException => "数据格式不正确，请检查内容后重试。",
        _ when error.Message.Any(ch => ch is >= '一' and <= '鿿') => Log.Redact(error.Message),
        FileNotFoundException or DirectoryNotFoundException => "找不到需要的文件或目录。",
        IOException => "读写失败，请检查磁盘空间和文件占用情况。",
        _ => "操作未完成，请重试。若仍然失败，请查看诊断日志。",
    };

    /// <summary>执行一条命令。</summary>
    /// <param name="role">客户端角色。</param>
    /// <param name="command">命令名。</param>
    /// <param name="request">请求。</param>
    /// <param name="clientPid">客户端 PID（审计用）。</param>
    /// <returns>响应。</returns>
    private JsonObject Handle(ClientRole role, string command, JsonObject request, int clientPid)
    {
        // 浏览器外壳只能用 browser.*；browser.* 也只给浏览器外壳。
        if (role == ClientRole.Browser || command.StartsWith("browser.", StringComparison.Ordinal))
        {
            if (role != ClientRole.Browser)
            {
                return Fail("browser.* 只给工作区浏览器");
            }

            return command switch
            {
                "browser.session" => Ok(core.BrowserSession(Str(request, "workspace"), clientPid)),
                "browser.state" => Ok(core.BrowserState(clientPid)),
                "browser.claudeCheck" => Ok(core.ClaudeCheckReport(clientPid,
                    request["readings"]?.DeepClone().AsObject() ?? throw new InvalidDataException("缺少 readings"))),
                "browser.oauthCallback" => Ok(core.Relay.Callback(Str(request, "url"), clientPid)),
                "browser.importSession" => Ok(core.BrowserImportSession(clientPid)),
                "browser.importResult" => Ok(core.BrowserImportResult(clientPid, request["result"]?.DeepClone().AsObject() ?? throw new InvalidDataException("缺少 result"))),
                _ => Fail($"浏览器不能用命令：{command}"),
            };
        }

        // test.* 只给管理员且策略开了测试模式；开发模式（非服务、无 WFP）也给控制台。
        if (command.StartsWith("test.", StringComparison.Ordinal))
        {
            bool allowed = devMode || (role == ClientRole.Admin && policy.TestMode); // 是否允许测试命令
            if (!allowed)
            {
                return Fail("测试命令未开放");
            }
        }

        switch (command)
        {
            case "status":
                return Ok(core.Status());
            case "events.wait": // 长等：状态序号离开 since 才返回（最多 waitMs），一次带回首页、账号、反代三份状态，界面不用每秒轮询
                long seq = ChangeFeed.Wait(request["since"]?.GetValue<long>() ?? 0,
                    TimeSpan.FromMilliseconds(Math.Clamp(request["waitMs"]?.GetValue<int>() ?? 0, 0, 25_000))); // 先取序号再读状态：读的过程中再变，下次立刻返回
                JsonObject relayNow = core.Relay.Status(); // 反代状态
                relayNow["ready"] = core.Readiness();
                return Ok(new JsonObject
                {
                    ["seq"] = seq,
                    ["status"] = core.Status(),
                    ["items"] = core.Workspaces.List(),
                    ["relay"] = relayNow,
                });
            case "console.attach":
                return Ok(core.AttachConsole(clientPid)); // 只登记发请求的进程本身
            case "lock-all":
                core.LockByUser();
                return Ok(core.Status());
            case "vault.list":
                return Ok(new JsonObject { ["items"] = core.Vault.List() });
            case "vault.put":
                core.Vault.Put(Str(request, "name"), request["kind"]?.GetValue<string>() ?? "secret", Str(request, "value"),
                    request["note"]?.GetValue<string>(), clientPid);
                return Ok(new JsonObject { ["items"] = core.Vault.List() });
            case "vault.reveal":
                return Ok(new JsonObject { ["value"] = core.Vault.Reveal(Str(request, "name"), clientPid) });
            case "vault.delete":
                return Ok(new JsonObject { ["deleted"] = core.Vault.Delete(Str(request, "name"), clientPid) });
            case "lines.import":
                return Ok(core.Lines.Import(Str(request, "name"), request["url"]?.GetValue<string>(),
                    request["text"]?.GetValue<string>(), clientPid));
            case "lines.refresh":
                return Ok(core.Lines.Refresh(Str(request, "name"), clientPid));
            case "lines.remove":
                lock (nodeBinding)
                {
                    return Ok(new JsonObject { ["removed"] = core.Lines.RemoveSource(Str(request, "id"), clientPid) });
                }
            case "lines.list":
                return Ok(core.Lines.List());
            case "lines.test":
                return Ok(core.TestNodes(request["ids"]?.AsArray().Select(n => n!.GetValue<string>()).ToList()));
            case "lines.check": // 节点完整检测：每个节点临时隔离环境，基础检测 + Claude 检测页全部项目
                return Ok(core.StartNodeCheck(request["source"]?.GetValue<string>()));
            case "lines.checkStatus":
                return Ok(core.NodeCheckStatus());
            case "update.fetch": // 小请求：取版本跳转、.sha256、发布说明（只许 GitHub 白名单域名）
                return Ok(UpdateFetcher.For(policy.DataDir, devMode, core).FetchAsync(Str(request, "url"),
                    request["follow"]?.GetValue<bool>() ?? true, ReadVia(request)).GetAwaiter().GetResult());
            case "update.start": // 后台下载安装包到 <DataDir>\update，边下边算 SHA-256
                return Ok(UpdateFetcher.For(policy.DataDir, devMode, core).Start(Str(request, "url"), Str(request, "name"),
                    Str(request, "sha256"), request["maxBytes"]?.GetValue<long>() ?? 0, ReadVia(request)));
            case "update.status": // 进度：state、bytes、total、error、path
                return Ok(UpdateFetcher.For(policy.DataDir, devMode, core).Status());
            case "update.cancel": // 取消下载并删掉 .part
                return Ok(UpdateFetcher.For(policy.DataDir, devMode, core).Cancel());
            case "cloudflared.start": // 一键：没有就下载并校验 cloudflared，再起免费随机域名隧道（已在跑则重启，地址会变）
                return Ok(core.Relay.StartTunnel(Cloudflared.For(policy.DataDir, devMode)));
            case "cloudflared.status": // 状态；带 since 和 waitMs 时等到状态变化（或超时）才返回，界面不用定时轮询
                return Ok(Cloudflared.For(policy.DataDir, devMode).WaitChange(request["since"]?.GetValue<long>() ?? -1,
                    TimeSpan.FromMilliseconds(Math.Clamp(request["waitMs"]?.GetValue<int>() ?? 0, 0, 25_000))));
            case "cloudflared.stop": // 停隧道（也取消正在进行的下载）
                return Ok(Cloudflared.For(policy.DataDir, devMode).Stop());
            case "residential.import":
                return Ok(core.Lines.ImportResidential(Str(request, "text"), request["mode"]?.GetValue<string>(),
                    request["chain"]?.GetValue<string>(), clientPid));
            case "residential.remove":
                return Ok(new JsonObject { ["removed"] = core.Lines.RemoveResidential(Str(request, "id"), clientPid) });
            case "audit.tail":
                return Ok(new JsonObject { ["items"] = Lines(core.Vault.AuditTail(Limit(request, 100))) });
            case "workspace.create":
                JsonObject createInput = request["workspace"]?.AsObject() ?? throw new InvalidDataException("缺少 workspace"); // 新账号配置
                lock (nodeBinding)
                {
                    core.RequireQualifiedNode(createInput["nodeId"]?.GetValue<string>());
                    return Ok(core.Workspaces.Create(createInput, core.Settings.Get()));
                }
            case "workspace.list":
                return Ok(new JsonObject { ["items"] = core.Workspaces.List() });
            case "workspace.update":
                string updateId = Str(request, "id"); // 工作区 id
                JsonObject changes = request["changes"]?.AsObject() ?? throw new InvalidDataException("缺少 changes"); // 要改的项
                JsonObject updated;
                lock (nodeBinding)
                {
                    if (changes.ContainsKey("exitPolicy")) throw new InvalidDataException("请在订阅页统一切换出口模式");
                    if (changes.ContainsKey("nodeId"))
                    {
                        core.RequireQualifiedNode(changes["nodeId"]?.GetValue<string>());
                    }
                    updated = core.Workspaces.Update(updateId, changes, core.IsOpen(updateId));
                }
                core.SyncRelayLines("改了账号设置"); // 反代开关可能变了
                return Ok(updated);
            case "workspace.enable":
                return Ok(core.SetAccountEnabled(Str(request, "id"), request["enabled"]?.GetValue<bool>() ?? throw new InvalidDataException("缺少 enabled")));
            case "workspace.discard":
                string discardId = Str(request, "id"); // 工作区 id
                JsonObject discarded = core.Workspaces.SetDiscarded(discardId, true, core.IsOpen(discardId)); // 放弃后的配置
                core.SyncRelayLines("放弃账号"); // 只开着线路的随即收掉
                return Ok(discarded);
            case "workspace.restore":
                JsonObject restored = core.Workspaces.SetDiscarded(Str(request, "id"), false, false); // 恢复后的配置
                core.SyncRelayLines("恢复账号"); // 开着反代的账号随即开线路
                return Ok(restored);
            case "workspace.events":
                return Ok(new JsonObject { ["items"] = core.Workspaces.ReadEvents(Str(request, "id"), Limit(request, 50)) });
            case "workspace.lock":
                return Ok(core.LockWorkspace(Str(request, "id")));
            case "workspace.ack":
                string acked = core.AckWorkspace(Str(request, "id")); // 确认结果
                core.SyncRelayLines("确认了安全事件"); // 人确认过了，开着反代的账号恢复线路
                return Ok(new JsonObject { ["message"] = acked });
            case "protection.set":
                return Ok(core.SetProtection(request["enabled"]?.GetValue<bool>() ?? throw new InvalidDataException("缺少 enabled")));
            case "check.run":
                return Ok(core.RunChecks());
            case "claude.recheck":
                return Ok(core.ClaudeRecheck(request["id"]?.GetValue<string>()));
            case "log.tail":
                return Ok(new JsonObject { ["items"] = Lines(Log.Tail(Limit(request, 200))) });
            case "settings.get":
                return Ok(core.Settings.Get());
            case "settings.set":
                JsonObject settingChanges = request["changes"]?.AsObject() ?? throw new InvalidDataException("缺少 changes"); // 设置变更
                if (settingChanges.ContainsKey("relayEnabled") || settingChanges.ContainsKey("protectionEnabled"))
                {
                    throw new InvalidDataException("请用环境防护或反代开关，不能通过普通设置修改");
                }

                JsonObject saved;
                lock (nodeBinding) saved = core.ChangeSettings(settingChanges);
                core.Relay.Changed(); // 反代开关、端口可能变了
                core.SyncRelayLines("改了设置");
                return Ok(saved);
            case "relay.status":
                JsonObject relayStatus = core.Relay.Status(); // 反代状态
                relayStatus["ready"] = core.Readiness(); // 就绪裁决（首页五步、账号卡片的问题清单都看它）
                return Ok(relayStatus);
            case "relay.set":
                bool relayOn = request["enabled"]?.GetValue<bool>() ?? throw new InvalidDataException("缺少 enabled"); // 要开还是关
                JsonObject relayState = core.Relay.SetEnabled(relayOn); // 反代状态
                core.SyncRelayLines(relayOn ? "打开反代" : "关闭反代"); // 开：自动开专属线路；关：收掉只开线路的会话
                return Ok(relayState);
            case "relay.import":
                core.Relay.Import(Str(request, "workspace"), Str(request, "name"),
                    request["auth"] is JsonObject auth ? auth : JsonNode.Parse(Str(request, "auth"))?.AsObject() ?? throw new InvalidDataException("缺少 auth"));
                core.SyncRelayLines("导入 Claude 账号");
                return Ok(core.Relay.Status());
            case "relay.remove":
                core.Relay.Remove(Str(request, "name"));
                core.SyncRelayLines("移除 Claude 账号");
                return Ok(core.Relay.Status());
            case "relay.bind":
                core.Relay.Bind(Str(request, "name"), Str(request, "workspace"));
                core.SyncRelayLines("改绑 Claude 账号");
                return Ok(core.Relay.Status());
            case "relay.authorize":
                return Ok(core.Relay.Authorize(Str(request, "workspace")));
            case "relay.authStatus":
                return Ok(core.Relay.AuthStatus());
            case "relay.clientConfig":
                return Ok(core.Relay.ClientConfig());
            case "relay.usage":
                return Ok(core.Relay.Usage(request["refresh"]?.GetValue<bool>() ?? false));
            case "relay.probe":
                return Ok(core.Relay.Probe(request["model"]?.GetValue<string>()));
            case "relay.keys":
                return Ok(core.Relay.KeyListJson());
            case "relay.keyCreate":
                return Ok(core.Relay.KeyCreate(Str(request, "name")));
            case "relay.keySetDisabled":
                return Ok(core.Relay.KeySetDisabled(Str(request, "id"), request["disabled"]?.GetValue<bool>() ?? throw new InvalidDataException("缺少 disabled")));
            case "relay.keyRename":
                return Ok(core.Relay.KeyRename(Str(request, "id"), Str(request, "name")));
            case "relay.keyDelete":
                return Ok(core.Relay.KeyDelete(Str(request, "id")));
            case "relay.keyDetail":
                return Ok(core.Relay.KeyDetail(Str(request, "id")));
            case "relay.optionsSet":
                return Ok(core.Relay.OptionsSet(Str(request, "access"), request["baseUrl"]?.GetValue<string>() ?? "", request["domain"]?.GetValue<string>() ?? ""));
            case "relay.detectTailscale":
                return Ok(core.Relay.DetectTailscale());
            case "relay.checkReachable":
                return Ok(core.Relay.CheckReachable(Str(request, "url")));
            case "backup.preview":
                return Ok(core.Backups.Preview(Str(request, "path"), Str(request, "passphrase")));
            case "backup.detect":
                return Ok(Backup.Detect(Str(request, "path")));
            case "test.scheduleNow":
                return Ok(core.Relay.RunScheduleNow());
            case "backup.run":
                return Ok(core.Backups.Run(request["passphrase"]?.GetValue<string>()));
            case "backup.list":
                return Ok(core.Backups.List());
            case "backup.export":
                return Ok(core.Backups.Export(Str(request, "name")));
            case "backup.setAuto":
                return Ok(core.Backups.SetAuto(request["enabled"]?.GetValue<bool>() ?? throw new InvalidDataException("缺少 enabled"),
                    request["passphrase"]?.GetValue<string>(), clientPid));
            case "backup.restore":
                return Ok(core.Backups.Restore(Str(request, "path"), Str(request, "passphrase"), clientPid));
            case "migrate.preview":
                return Ok(core.Migration.Preview(Str(request, "dir"), request["backup"]?.GetValue<string>()));
            case "migrate.apply":
                return Ok(core.Migration.Apply(Str(request, "ticket"),
                    request["emails"]?.AsArray().Select(e => e!.GetValue<string>()).ToList(), Migration.ApplyParts.From(request), clientPid));
            case "migrate.discard":
                return Ok(core.Migration.Discard(Str(request, "ticket")));
            case "migrate.relayCutover":
                return Ok(core.Migration.RelayCutover(Str(request, "ticket"), request["clientKey"]?.GetValue<string>(), clientPid));
            case "migrate.relayRollback":
                return Ok(core.Migration.RelayRollback());
            case "profile.import":
                string? fakeVersion = request["testWebViewVersion"]?.GetValue<string>(); // 测试用的假版本
                if (fakeVersion is not null && !devMode)
                {
                    return Fail("testWebViewVersion 只在开发模式可用");
                }

                return Ok(core.ImportProfile(Str(request, "workspace"), Str(request, "bundle"), Str(request, "key"), fakeVersion));
            case "workspace.open":
                JsonObject? browserTest = request["browserTest"]?.AsObject(); // 浏览器测试参数
                if (browserTest is not null && !devMode && !(role == ClientRole.Admin && policy.TestMode))
                {
                    return Fail("浏览器测试参数未开放");
                }

                return Ok(core.OpenWorkspace(Str(request, "id"), browserTest?.DeepClone().AsObject(),
                    request["parentHwnd"]?.GetValue<long>() ?? 0, request["theme"]?.GetValue<string>()));
            case "ui.theme":
                return Ok(core.SetUiTheme(Str(request, "theme")));
            case "workspace.close":
                core.CloseWorkspace(request["id"]?.GetValue<string>(), "用户关闭工作区");
                core.SyncRelayLines("关闭浏览器"); // 开着反代的账号：浏览器关了，专属线路按只开线路重新开
                return Ok(core.Status());
            case "workspace.acceptExit":
                return Ok(core.AcceptExit(Str(request, "id"), Str(request, "previousIp"), Str(request, "candidateIp")));
            case "workspace.verify":
                return Ok(core.Reverify(request["id"]?.GetValue<string>(), request["showCheckPage"]?.GetValue<bool>() == true));
            case "ack":
                return Ok(new JsonObject { ["message"] = core.Ack() });
            case "repair":
                return Ok(core.Repair());
            case "test.open":
                return Ok(core.Open(ParsePermits(request["permits"]?.AsObject()), ParseLaunch(request["launch"]?.AsArray())));
            case "test.close":
                core.LockAll(LockClass.Environment, "user", "测试关闭");
                return Ok(core.Status());
            case "test.power":
                core.OnPower(request["suspend"]?.GetValue<bool>() ?? true);
                return Ok(core.Status());
            case "test.network":
                core.SimulateNetworkChange();
                return Ok(core.Status());
            case "test.setNodeCheck":
                core.Lines.SetCheck(Str(request, "id"), new JsonObject
                {
                    ["state"] = request["state"]?.GetValue<string>() ?? "passed",
                    ["reason"] = "测试直接标记",
                    ["at"] = DateTimeOffset.UtcNow.ToString("O"),
                });
                return Ok(new JsonObject());
            case "test.agePass":
                return Ok(core.Workspaces.AgeClaudePass(Str(request, "id"), request["minutes"]?.GetValue<int>() ?? 0));
            case "test.autoEnableNow":
                return Ok(core.AutoEnableTick(ignoreBackoff: true));
            case "test.envFault":
                core.SetEnvFault(request["on"]?.GetValue<bool>() ?? true);
                return Ok(core.RunChecks());
            case "test.hang-probe":
                core.SetProbeHang(request["hang"]?.GetValue<bool>() ?? true);
                return Ok(core.Status());
            default:
                return Fail($"未知命令：{command}");
        }
    }

    /// <summary>识别客户端：PID → 映像路径；等于已安装控制台路径即控制台角色，否则检查是否已提权管理员。</summary>
    /// <param name="pipe">已连接的管道。</param>
    /// <returns>PID、映像路径、角色。</returns>
    private (int Pid, string? Image, ClientRole Role) Identify(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GetNamedPipeClientProcessId");
        }

        string? image = ImagePath((int)pid); // 客户端程序路径
        string browserPath = policy.Of(ProgramRole.BrowserHost).FirstOrDefault()?.Path ?? ""; // 浏览器外壳
        if (image is not null && browserPath.Length > 0 && core.IsSessionBrowser((int)pid)
            && string.Equals(Path.GetFullPath(image), Path.GetFullPath(browserPath), StringComparison.OrdinalIgnoreCase))
        {
            return ((int)pid, image, ClientRole.Browser);
        }

        string consolePath = policy.Of(ProgramRole.Console).FirstOrDefault()?.Path ?? ""; // 已安装控制台
        if (image is not null && string.Equals(Path.GetFullPath(image), Path.GetFullPath(consolePath),
            StringComparison.OrdinalIgnoreCase) && consolePath.Length > 0)
        {
            return ((int)pid, image, ClientRole.Console);
        }

        // 模拟客户端：只有已提权（管理员组生效）的令牌才算管理员；未提权的管理员账户组是 deny-only。
        bool elevated = false; // 是否已提权管理员
        pipe.RunAsClient(() =>
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query); // 客户端身份
            elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        });
        return ((int)pid, image, elevated ? ClientRole.Admin : ClientRole.Rejected);
    }

    /// <summary>创建一个管道实例（DACL：SYSTEM、管理员全权，安装用户读写，拒绝网络）。</summary>
    /// <param name="firstInstance">是否要求首实例。</param>
    /// <returns>管道实例。</returns>
    private NamedPipeServerStream CreateInstance(bool firstInstance)
    {
        PipeSecurity security = new(); // 管道 DACL
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        SecurityIdentifier user = policy.UserSid is { Length: > 0 } sid
            ? new SecurityIdentifier(sid)
            : WindowsIdentity.GetCurrent().User!; // 安装用户（开发模式为当前用户）
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));

        // 创建后续实例需要 CreateNewInstance 权限：只给 Guard 自身身份（服务时是 SYSTEM，开发模式是当前用户）。
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));

        PipeOptions options = PipeOptions.Asynchronous | (firstInstance ? PipeOptions.FirstPipeInstance : 0); // 选项
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, options, 4096, 4096, security);
    }

    /// <summary>解析放行请求。</summary>
    /// <param name="json">JSON 对象（可空）。</param>
    /// <returns>放行请求。</returns>
    private static PermitRequest ParsePermits(JsonObject? json)
    {
        List<ApprovedNode> nodes = []; // 节点
        foreach (JsonNode? node in json?["nodes"]?.AsArray() ?? [])
        {
            nodes.Add(new ApprovedNode(IPAddress.Parse(node!["address"]!.GetValue<string>()),
                node["port"]!.GetValue<ushort>(), node["protocol"]?.GetValue<byte>() ?? 6));
        }

        return new PermitRequest(json?["mihomoPort"]?.GetValue<ushort>() ?? 0, nodes,
            json?["cpaToMihomo"]?.GetValue<bool>() ?? false, json?["cpaListenPort"]?.GetValue<ushort>() ?? 0);
    }

    /// <summary>解析启动列表。</summary>
    /// <param name="json">JSON 数组（可空）。</param>
    /// <returns>启动项。</returns>
    private static List<LaunchItem> ParseLaunch(JsonArray? json)
    {
        List<LaunchItem> items = []; // 启动项
        foreach (JsonNode? node in json ?? [])
        {
            ProgramRole role = Enum.Parse<ProgramRole>(node!["role"]!.GetValue<string>(), ignoreCase: true); // 角色
            if (role == ProgramRole.Console)
            {
                throw new InvalidDataException("不能在工作区里启动控制台");
            }

            items.Add(new LaunchItem(role, node["args"]?.GetValue<string>() ?? ""));
        }

        return items;
    }

    /// <summary>取必填字符串字段。</summary>
    /// <param name="request">请求。</param>
    /// <param name="field">字段名。</param>
    /// <returns>值。</returns>
    private static string Str(JsonObject request, string field) =>
        request[field]?.GetValue<string>() ?? throw new InvalidDataException($"缺少 {field}");

    /// <summary>取更新走哪条线路（via）：不给或 "direct" = Guard 直连，"node" = 经合格节点；别的值一律拒绝。</summary>
    /// <param name="request">请求。</param>
    /// <returns>线路。</returns>
    private static UpdateVia ReadVia(JsonObject request) => request["via"]?.GetValue<string>() switch
    {
        null or "direct" => UpdateVia.Direct,
        "node" => UpdateVia.Node,
        var other => throw new InvalidDataException($"不认识的更新线路：{other}"),
    };

    /// <summary>取 limit 参数（默认值，范围 1–1000）。</summary>
    /// <param name="request">请求。</param>
    /// <param name="fallback">默认值。</param>
    /// <returns>条数。</returns>
    private static int Limit(JsonObject request, int fallback) => Math.Clamp(request["limit"]?.GetValue<int>() ?? fallback, 1, 1000);

    /// <summary>文本行转 JSON 数组。</summary>
    /// <param name="lines">文本行。</param>
    /// <returns>数组。</returns>
    private static JsonArray Lines(IEnumerable<string> lines) => new(lines.Select(l => (JsonNode)l).ToArray());

    /// <summary>成功响应。</summary>
    /// <param name="data">数据。</param>
    /// <returns>响应。</returns>
    private static JsonObject Ok(JsonObject data) => new() { ["ok"] = true, ["data"] = data };

    /// <summary>只读命令：做完不算状态变化（不叫醒 events.wait，免得界面自己读状态又把自己叫醒）。</summary>
    /// <param name="command">命令。</param>
    /// <returns>只读返回 true。</returns>
    internal static bool IsReadOnly(string? command) => command is null or "status" or "events.wait" or "workspace.list" or "relay.status"
        or "lines.list" or "lines.checkStatus" or "log.tail" or "audit.tail" or "settings.get" or "vault.list" or "workspace.events"
        or "browser.state" or "update.status" or "cloudflared.status" or "update.fetch";

    /// <summary>失败响应。</summary>
    /// <param name="error">原因。</param>
    /// <returns>响应。</returns>
    private static JsonObject Fail(string error) => new() { ["ok"] = false, ["error"] = error };

    /// <summary>取进程映像完整路径。</summary>
    /// <param name="pid">PID。</param>
    /// <returns>路径；取不到返回 null。</returns>
    internal static string? ImagePath(int pid)
    {
        IntPtr process = OpenProcess(0x1000, false, (uint)pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            StringBuilder buffer = new(1024); // 路径缓冲
            int size = buffer.Capacity; // 缓冲大小
            return QueryFullProcessImageNameW(process, 0, buffer, ref size) ? buffer.ToString() : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafeHandle pipe, out uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
