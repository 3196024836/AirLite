using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace AirLite.Gui;

/// <summary>
/// 系统通知：用托盘气泡（<see cref="Tray"/>）提醒断网熔断、反代意外停止、续费和重置次数快到期、定时刷新结果、自动备份失败。
/// 同一件事只提醒一次（按“事件+工作区+时间/日期”去重），去重记录按天存盘，控制台重启后当天不重复。
/// 设置里 notify 关掉时只写日志不弹气泡。Guard 的数据由主窗口每秒轮询的快照提供，慢数据（设置、反代、备份）每 30 秒取一次。
/// </summary>
internal sealed class Notifier : IDisposable
{
    /// <summary>慢数据取一次的间隔（秒）。</summary>
    private const int SlowSeconds = 30; // 慢数据间隔

    /// <summary>当前通知器，页面用它读提醒天数、设置保存后叫它立刻重读。</summary>
    public static Notifier? Current { get; private set; }

    /// <summary>托盘图标（主窗口建，通知器只借用来弹气泡）。</summary>
    private readonly Tray tray; // 托盘

    /// <summary>已提醒过的事件键。</summary>
    private readonly HashSet<string> seen = []; // 已提醒键

    /// <summary>去重记录和日志所在目录。</summary>
    private readonly string dir; // 存放目录

    /// <summary>去重记录文件。</summary>
    private readonly string statePath; // 去重文件

    /// <summary>日志文件。</summary>
    private readonly string logPath; // 日志文件

    /// <summary>设置里的通知开关。</summary>
    private bool notifyOn = true; // 通知开关

    /// <summary>设置里的提前提醒天数。</summary>
    public int RenewWarnDays { get; private set; } = 3; // 提醒天数

    /// <summary>设置是否已读到过（没读到之前不发通知，免得开关没读到就误弹）。</summary>
    private bool loaded; // 已读到设置

    /// <summary>是否正在取慢数据。</summary>
    private bool fetching; // 取数中

    /// <summary>上次取慢数据的时刻。</summary>
    private DateTime fetchedAt = DateTime.MinValue; // 取数时刻

    /// <summary>是否已用第一份快照记下启动前就有的熔断记录（它们不算新事件）。</summary>
    private bool seeded; // 已记下旧熔断

    /// <summary>上次看到的反代是否在运行。</summary>
    private bool relayWasRunning; // 反代上次在运行

    /// <summary>上次看到的环境闸门状态（checking / pass / fail；还没看到为空）。</summary>
    private string envState = ""; // 环境状态

    /// <summary>去重记录对应的日期。</summary>
    private string day = ""; // 记录日期

    /// <summary>创建通知器。</summary>
    /// <param name="tray">弹气泡用的托盘图标。</param>
    public Notifier(Tray tray)
    {
        this.tray = tray;
        dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirLite", "Console");
        string pipe = GuardClient.PipeTag; // 管道名转文件名
        statePath = Path.Combine(dir, $"notified-{pipe}.json");
        logPath = Path.Combine(dir, $"notify-{pipe}.log");
        LoadState();
        Current = this;
    }

    /// <summary>用最新快照检查要提醒的事；也负责定时去取慢数据。</summary>
    /// <param name="snapshot">最新快照。</param>
    public void OnSnapshot(Snapshot snapshot)
    {
        // 慢数据：设置、反代状态、备份结果
        if (!fetching && DateTime.Now - fetchedAt > TimeSpan.FromSeconds(SlowSeconds))
        {
            _ = FetchAsync();
        }

        // 第一份快照：启动前就存在的熔断记录算旧事，只记下不提醒
        JsonObject? stops = snapshot.Status.O("lastStops"); // 各工作区最近熔断
        if (!seeded)
        {
            seeded = true;
            foreach ((string id, JsonNode? entry) in stops ?? [])
            {
                seen.Add($"stop|{id}|{(entry as JsonObject).S("at")}");
            }

            SaveState();
        }

        // 环境闸门：通过 → 没过 = 电脑环境变了、已锁死；没过 → 通过 = 已解锁
        JsonObject? env = snapshot.Status.O("env"); // 环境闸门
        string state = env.S("state"); // 现在
        string before = envState; // 之前
        envState = state;
        if (!loaded)
        {
            return;
        }

        if (before == "pass" && state == "fail")
        {
            Raise($"envfail|{env.S("at")}", "电脑环境变了，已锁死", $"{env.S("reason")}。浏览器、专属线路、反代已关闭，正在自动重新检测");
        }
        else if (before == "fail" && state == "pass")
        {
            Raise($"envpass|{env.S("at")}", "环境检测通过，已解锁", "可以重新打开浏览器；开着的反代会自动恢复");
        }

        // 新的熔断（用户自己退出、控制台关闭不算）
        foreach ((string id, JsonNode? node) in stops ?? [])
        {
            JsonObject entry = node as JsonObject ?? []; // 熔断记录
            string kind = entry.S("kind"); // 种类
            if (kind is "user" or "console")
            {
                continue;
            }

            string name = snapshot.Config(id).S("name"); // 工作区名
            string title = kind is "network" or "node-down" ? "网络断开，工作区已停下" : "工作区已被熔断"; // 标题
            Raise($"stop|{id}|{entry.S("at")}", title, $"{(name.Length > 0 ? name : id)}：{entry.S("reason")}");
        }

        // 续费、重置次数快到期：同一项每天最多提醒一次
        string today = DateTime.Today.ToString(Expiry.DateFormat); // 今天
        foreach (ExpiryItem item in Expiry.Collect(snapshot.Configs, RenewWarnDays))
        {
            Raise($"{item.Kind}|{item.WorkspaceId}|{item.Date}|{today}", $"{item.Name}：{item.Label}快到期", item.Text);
        }
    }

    /// <summary>设置保存后叫通知器下一轮立刻重读设置。</summary>
    public void Refresh()
    {
        fetchedAt = DateTime.MinValue;
    }

    /// <summary>取设置、反代状态、备份结果，并据此提醒。</summary>
    /// <returns>异步任务。</returns>
    private async Task FetchAsync()
    {
        fetching = true;
        try
        {
            // 设置
            JsonObject? settings = await GuardClient.CallAsync(new JsonObject { ["cmd"] = "settings.get" }) as JsonObject; // 设置
            if (settings is not null)
            {
                notifyOn = settings["notify"]?.GetValue<bool>() ?? true;
                RenewWarnDays = Math.Clamp(settings.I("renewWarnDays", 3), 0, 30);
                loaded = true;
            }

            // 反代：运行中变成没运行（开关还开着、环境也通过）= 意外停止（环境锁死导致的停止已经单独提醒过）；定时刷新有新结果
            JsonObject? relay = await GuardClient.CallAsync(new JsonObject { ["cmd"] = "relay.status" }) as JsonObject; // 反代状态
            if (relay is not null && loaded)
            {
                bool running = relay.B("running"); // 在运行
                if (relayWasRunning && !running && relay.B("enabled") && envState == "pass")
                {
                    string error = relay.S("error"); // 错误
                    Raise($"relaystop|{DateTime.Now:yyyyMMddHHmm}", "反代意外停止", error.Length > 0 ? error : "反代已经停了，请到反代页查看");
                }

                relayWasRunning = running;
                JsonObject? schedule = relay.O("schedule"); // 定时刷新
                string lastAt = schedule.S("lastAt"); // 最近一次时刻
                if (lastAt.Length > 0)
                {
                    bool ok = schedule.B("ok"); // 是否成功
                    string title = schedule.B("skipped") ? "定时刷新额度已跳过" : ok ? "定时刷新额度完成" : "定时刷新额度失败"; // 标题
                    Raise($"schedule|{lastAt}", title, schedule.S("detail").Length > 0 ? schedule.S("detail") : schedule.S("status"));
                }
            }

            // 备份：最近一次失败（含镜像目录复制失败）
            JsonObject? backup = await GuardClient.CallAsync(new JsonObject { ["cmd"] = "backup.list" }) as JsonObject; // 备份
            JsonObject? last = backup.O("last"); // 最近一次
            if (loaded && last is not null && (!last.B("ok") || last.S("mirrorError").Length > 0))
            {
                string reason = last.S("error").Length > 0 ? last.S("error") : last.S("mirrorError"); // 原因
                Raise($"backup|{last.S("at")}", "自动备份失败", reason);
            }
        }
        catch (Exception error)
        {
            Log($"取慢数据失败：{error.Message}");
        }
        finally
        {
            fetchedAt = DateTime.Now;
            fetching = false;
        }
    }

    /// <summary>发一条通知；同一个键只发一次。通知关闭时只写日志。</summary>
    /// <param name="key">去重键。</param>
    /// <param name="title">标题。</param>
    /// <param name="text">正文。</param>
    private void Raise(string key, string title, string text)
    {
        if (!seen.Add(key))
        {
            return;
        }

        SaveState();
        Log($"{(notifyOn ? "通知" : "已静音")} | {title} | {text}");
        if (notifyOn)
        {
            tray.Balloon(title, text);
        }
    }

    /// <summary>读去重记录；不是今天的丢掉。</summary>
    private void LoadState()
    {
        day = DateTime.Today.ToString(Expiry.DateFormat);
        try
        {
            if (File.Exists(statePath) && JsonNode.Parse(File.ReadAllText(statePath)) is JsonObject state && state.S("day") == day)
            {
                foreach (JsonNode? key in state["keys"] as JsonArray ?? [])
                {
                    seen.Add(key?.ToString() ?? "");
                }
            }
        }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            Log($"去重记录读不了，当作没有：{error.Message}");
        }
    }

    /// <summary>写去重记录（跨天时先清空旧的）。</summary>
    private void SaveState()
    {
        string today = DateTime.Today.ToString(Expiry.DateFormat); // 今天
        if (today != day)
        {
            day = today;
            seen.RemoveWhere(k => !k.StartsWith("stop|", StringComparison.Ordinal));
        }

        try
        {
            Directory.CreateDirectory(dir);
            JsonObject state = new() { ["day"] = day, ["keys"] = new JsonArray(seen.Select(k => (JsonNode)k).ToArray()) }; // 记录
            File.WriteAllText(statePath, state.ToJsonString(), new UTF8Encoding(false));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log($"去重记录写不了：{error.Message}");
        }
    }

    /// <summary>追加一行日志（失败就算了）。</summary>
    /// <param name="line">内容。</param>
    private void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}\n", new UTF8Encoding(false));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 日志写不了不影响主流程
            _ = error;
        }
    }

    /// <summary>停用（托盘图标归主窗口管）。</summary>
    public void Dispose()
    {
        Current = null;
    }
}
