using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

using Airlite.Guard;
using Airlite.Guard.Wfp;

using static Airlite.Guard.Wfp.WfpNative;

// AirLite Guard 入口。
// 命令：service | console [--no-wfp] [--pipe 名] | install-rules | uninstall-rules | rules | selfcheck；
// 都接受 --policy 路径（默认是程序旁的 guard-policy.json）。
Console.OutputEncoding = System.Text.Encoding.UTF8;
string command = args.Length > 0 ? args[0] : "help"; // 命令
string policyPath = Option(args, "--policy") ?? Path.Combine(AppContext.BaseDirectory, "guard-policy.json"); // 策略文件
try
{
    return command switch
    {
        "service" => RunService(policyPath),
        "console" => RunConsole(policyPath, !args.Contains("--no-wfp"), Option(args, "--pipe"), Option(args, "--usage-url")),
        "install-rules" => InstallRules(policyPath),
        "rollback-views" => RollbackViews(policyPath, Option(args, "--previous") ?? throw new ArgumentException("缺少旧策略")),
        "uninstall-rules" => UninstallRules(policyPath),
        "rules" => ShowRules(policyPath),
        "selfcheck" => SelfCheck(policyPath),
        _ => Help(),
    };
}
catch (Exception error)
{
    Console.Error.WriteLine($"失败：{error.Message}");
    Log.Write($"命令 {command} 失败：{error}");
    return 1;
}

/// <summary>服务模式：由 SCM 启动，以控制台用户身份启动业务进程。</summary>
/// <param name="path">策略文件。</param>
/// <returns>退出码。</returns>
static int RunService(string path)
{
    return ServiceHost.Run(() =>
    {
        GuardPolicy policy = GuardPolicy.Load(path); // 策略
        Log.Init(Path.Combine(policy.DataDir, "logs"));
        GuardCore core = new(policy, wfpEnabled: true, launchAsConsoleUser: UserSession.IsSystem(), PortPlan.For(policy, service: true)); // 核心
        core.Start();
        ServiceHost.Power = core.OnPower;
        PipeServer pipe = new(core, policy, PipeServer.DefaultName, devMode: false); // 管道
        pipe.Start();
        return new Stopper(pipe, core);
    });
}

/// <summary>前台模式（开发/诊断）：回车或 Ctrl+C 停止。</summary>
/// <param name="path">策略文件。</param>
/// <param name="wfp">是否管理 WFP（关掉时不需要管理员，用于验证 Job、租约、管道）。</param>
/// <param name="pipeName">管道名（默认 AirLite.Guard.dev）。</param>
/// <param name="usageUrl">开发用的假用量接口（只认 --no-wfp 下的本机 http 地址）。</param>
/// <returns>退出码。</returns>
static int RunConsole(string path, bool wfp, string? pipeName, string? usageUrl)
{
    // 开发机上一直装着正式版：开发实例不许用正式管道名，装了正式版时也不许碰 WFP（提供者/子层键和正式版是同一组）。
    pipeName ??= PipeServer.DefaultName + ".dev";
    if (pipeName.Equals(PipeServer.DefaultName, StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine($"console 模式不能用正式管道名 {PipeServer.DefaultName}");
        return 2;
    }

    if (wfp && ServiceHost.Installed())
    {
        Console.Error.WriteLine($"本机装了正式版（服务 {ServiceHost.ServiceName}），console 模式只能加 --no-wfp：WFP 规则和正式版共用一组键，会改到正式版");
        return 2;
    }

    GuardPolicy policy = GuardPolicy.Load(path); // 策略
    PortPlan ports = PortPlan.For(policy, service: false); // 开发端口段；碰到正式版端口直接拒绝
    Log.Init(Path.Combine(policy.DataDir, "logs"));
    if (usageUrl is not null && !RelayHost.UsageUrlAllowed(usageUrl, wfp))
    {
        Console.Error.WriteLine("--usage-url 只给开发实例用：要加 --no-wfp，地址必须是本机（127.0.0.1）");
        return 2;
    }

    using GuardCore core = new(policy, wfp, launchAsConsoleUser: false, ports, usageUrl ?? RelayHost.DefaultUsageUrl); // 核心
    core.PipeName = pipeName;
    core.Start();
    using PipeServer pipe = new(core, policy, core.PipeName, devMode: !wfp); // 管道
    pipe.Start();
    using ManualResetEventSlim done = new(); // 停止信号
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        done.Set();
    };

    // 标准输入关闭（被脚本托管）时只靠 Ctrl+C / 进程结束。
    Thread input = new(() =>
    {
        if (Console.ReadLine() is not null)
        {
            done.Set();
        }
    }) { IsBackground = true }; // 读回车
    input.Start();
    done.Wait();
    return 0;
}

// 仅在停止服务后的升级回滚中使用。禁止改动旧策略的任何规则，也不清扫未知规则。
static int RollbackViews(string path, string previous)
{
    GuardPolicy current = GuardPolicy.Load(path);
    GuardPolicy old = GuardPolicy.Load(previous);
    if (old.SlotCount != 1 || current.SlotCount <= old.SlotCount || current.DataDir != old.DataDir)
        throw new InvalidDataException("并非原地扩展槽位");
    WfpRules before = new(old);
    WfpRules expanded = new(current);
    HashSet<Guid> keep = before.Specs.Select(s => s.Key).ToHashSet();
    if (!keep.SetEquals(new WfpRules(new GuardPolicy { Programs = current.Programs.Where(p => p.Slot <= old.SlotCount).ToList(), Reservations = current.Reservations }).Specs.Select(s => s.Key)))
        throw new InvalidDataException("旧规则集不匹配");
    using WfpEngine engine = new(dynamic: false, "AirLite rollback views");
    foreach (WfpFilterSpec spec in expanded.Specs.Where(s => !keep.Contains(s.Key))) engine.DeleteFilter(spec.Key);
    return before.Inspect(engine, new ActiveKeySet()).Intact ? 0 : 2;
}

/// <summary>安装持久规则和开机过滤器（需要管理员）。</summary>
/// <param name="path">策略文件。</param>
/// <returns>退出码：规则完整为 0。</returns>
static int InstallRules(string path)
{
    WfpRules rules = new(GuardPolicy.Load(path)); // 规则
    using WfpEngine engine = new(dynamic: false, "AirLite install"); // 会话
    int added = rules.Install(engine); // 新增数
    RuleReport report = rules.Inspect(engine, new ActiveKeySet()); // 安装后核对
    Console.WriteLine($"新增 {added} 条；预期 {rules.Specs.Count}，存在 {report.Present}（开机 {report.BootTimePresent}），完整={report.Intact}");
    return report.Intact ? 0 : 2;
}

/// <summary>卸载全部规则并证明没有残留。</summary>
/// <param name="path">策略文件；读不到时仍按固定键清扫。</param>
/// <returns>退出码：无残留为 0。</returns>
static int UninstallRules(string path)
{
    GuardPolicy policy = File.Exists(path) ? GuardPolicy.Load(path) : new GuardPolicy { DataDir = Path.GetTempPath() }; // 策略
    using WfpEngine engine = new(dynamic: false, "AirLite uninstall"); // 会话
    List<string> residue = new WfpRules(policy).Uninstall(engine); // 残留
    Console.WriteLine(residue.Count == 0 ? "已卸载，无残留" : "仍有残留：\n" + string.Join("\n", residue));
    return residue.Count == 0 ? 0 : 2;
}

/// <summary>输出规则核对结果（JSON）。</summary>
/// <param name="path">策略文件。</param>
/// <returns>退出码：完整为 0。</returns>
static int ShowRules(string path)
{
    WfpRules rules = new(GuardPolicy.Load(path)); // 规则
    using WfpEngine engine = new(dynamic: false, "AirLite rules"); // 会话
    RuleReport report = rules.Inspect(engine, new ActiveKeySet()); // 核对
    Console.WriteLine(report.ToJson().ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    return report.Intact ? 0 : 2;
}

/// <summary>
/// 不需要管理员的自检：用系统自己的层定义核对本程序使用的层 GUID 和字段 GUID，
/// 并为每个受管程序算出 App ID，证明规则条件写得对、路径能被 WFP 识别。
/// </summary>
/// <param name="path">策略文件。</param>
/// <returns>退出码：全部通过为 0。</returns>
static int SelfCheck(string path)
{
    // 每层要用到的字段（和 WfpRules/WfpPermits 里的条件一致）。
    (string Name, Guid Layer, Guid[] Fields)[] expected =
    [
        ("connect-v4", ConnectV4, [AppId, RemoteAddress, RemotePort, WfpNative.Protocol]),
        ("connect-v6", ConnectV6, [AppId, RemoteAddress, RemotePort, WfpNative.Protocol]),
        ("accept-v4", AcceptV4, [AppId, RemoteAddress, LocalPort]),
        ("accept-v6", AcceptV6, [AppId, RemoteAddress, LocalPort]),
        ("bind-v4", BindV4, [AppId, LocalPort]),
        ("bind-v6", BindV6, [AppId, LocalPort]),
    ]; // 预期
    bool allOk = true; // 是否全部通过
    using WfpEngine engine = new(dynamic: true, "AirLite selfcheck"); // 会话（只读查询）
    foreach ((string name, Guid layer, Guid[] fields) in expected)
    {
        uint status = FwpmLayerGetByKey0(engine.Handle, in layer, out IntPtr pointer); // 查层
        if (status != 0)
        {
            Console.WriteLine($"[失败] 层 {name} {layer}：0x{status:X8}{(status == 5 ? "（拒绝访问：读层定义需要管理员）" : "")}");
            allOk = false;
            continue;
        }

        try
        {
            LayerInfo info = Marshal.PtrToStructure<LayerInfo>(pointer); // 层信息
            HashSet<Guid> present = []; // 层支持的字段
            for (int i = 0; i < info.FieldCount; i++)
            {
                LayerField field = Marshal.PtrToStructure<LayerField>(info.Fields + i * Marshal.SizeOf<LayerField>()); // 字段
                present.Add(Marshal.PtrToStructure<Guid>(field.Key));
            }

            Guid[] missing = fields.Where(f => !present.Contains(f)).ToArray(); // 缺的字段
            allOk &= missing.Length == 0;
            Console.WriteLine($"[{(missing.Length == 0 ? "通过" : "失败")}] 层 {name}：{Marshal.PtrToStringUni(info.Name)}，"
                + $"字段 {info.FieldCount} 个，所需 {fields.Length} 个{(missing.Length == 0 ? "" : "，缺 " + string.Join(",", missing))}");
        }
        finally
        {
            FwpmFreeMemory0(ref pointer);
        }
    }

    // 受管程序的 App ID（策略存在时）。
    if (File.Exists(path))
    {
        GuardPolicy policy = GuardPolicy.Load(path); // 策略
        foreach (ManagedProgram program in policy.Programs)
        {
            string id = WfpEngine.AppIdText(program.Path); // App ID
            Console.WriteLine($"[通过] {program.Role} App ID：{id}");
        }

        WfpRules rules = new(policy); // 规则
        Console.WriteLine($"[信息] 策略 {policy.Version}：预期规则 {rules.Specs.Count} 条"
            + $"（持久 {rules.Specs.Count(s => s.Flags == FilterPersistent)}，开机 {rules.Specs.Count(s => s.Flags == FilterBootTime)}）");
    }

    Console.WriteLine(allOk ? "自检通过" : "自检失败");
    return allOk ? 0 : 2;
}

/// <summary>用法。</summary>
/// <returns>退出码 64。</returns>
static int Help()
{
    Console.WriteLine("用法：AirLite.Guard service|console [--no-wfp] [--pipe 名]|install-rules|uninstall-rules|rules|selfcheck [--policy 路径]");
    return 64;
}

/// <summary>取命令行选项值。</summary>
/// <param name="argv">参数。</param>
/// <param name="name">选项名。</param>
/// <returns>值；没有返回 null。</returns>
static string? Option(string[] argv, string name)
{
    int index = Array.IndexOf(argv, name); // 位置
    return index >= 0 && index + 1 < argv.Length ? argv[index + 1] : null;
}

/// <summary>服务停止时按顺序释放：先关管道，再停核心（锁定全部）。</summary>
/// <param name="pipe">管道。</param>
/// <param name="core">核心。</param>
internal sealed class Stopper(PipeServer pipe, GuardCore core) : IDisposable
{
    /// <summary>释放。</summary>
    public void Dispose()
    {
        pipe.Dispose();
        core.Dispose();
    }
}
