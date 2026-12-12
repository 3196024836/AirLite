using System.Text;
using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>全局设置（Data\settings.json）：新建工作区的默认值和订阅刷新间隔。没有秘密。</summary>
internal sealed class SettingsStore
{
    private static readonly string[] Policies = ["fixed-ip", "same-asn", "same-country"]; // 允许的出口策略

    private static readonly System.Text.RegularExpressions.Regex TimeOfDay = new(@"^([01]\d|2[0-3]):[0-5]\d$", System.Text.RegularExpressions.RegexOptions.Compiled); // HH:mm

    private readonly string path; // 文件
    private readonly PortPlan ports; // 端口划分
    private readonly object sync = new(); // 读写互斥

    /// <summary>创建设置库。</summary>
    /// <param name="dataDir">数据根目录。</param>
    /// <param name="ports">端口划分：决定反代默认端口和禁止段。</param>
    public SettingsStore(string dataDir, PortPlan ports)
    {
        path = Path.Combine(dataDir, "settings.json");
        this.ports = ports;
    }

    /// <summary>读设置（缺的字段补默认值）。</summary>
    /// <returns>设置。</returns>
    public JsonObject Get()
    {
        lock (sync)
        {
            JsonObject settings = File.Exists(path) ? JsonNode.Parse(File.ReadAllBytes(path))!.AsObject() : []; // 已存设置
            settings["defaultExitPolicy"] ??= "fixed-ip";
            settings["defaultStop5h"] ??= 90;
            settings["defaultStop7d"] ??= 95;
            settings["subscriptionRefreshHours"] ??= 24;
            settings["claudeCheckUrl"] ??= ClaudeCheck.DefaultUrl;
            settings["claudeMinScore"] ??= ClaudeCheck.DefaultMinScore;
            settings["relayEnabled"] ??= false;
            settings["protectionEnabled"] ??= settings["relayEnabled"]!.GetValue<bool>(); // 旧版仅沿用已开的反代；新安装默认关
            settings["autoEnableAccounts"] ??= true; // 环境符合要求时自动开启账号（默认开）
            settings["relayPort"] ??= ports.RelayPort;
            settings["notify"] ??= true;
            settings["renewWarnDays"] ??= 3;
            settings["scheduleEnabled"] ??= false;
            settings["scheduleAnchor"] ??= "09:00";
            settings["scheduleHours"] ??= 5;
            settings["autoBackup"] ??= false;
            settings["backupKeep"] ??= 10;
            settings["backupMirrorDir"] ??= "";
            return settings;
        }
    }

    /// <summary>改设置（只认已知字段，校验范围）。</summary>
    /// <param name="changes">要改的字段。</param>
    /// <returns>改后的设置。</returns>
    public JsonObject Set(JsonObject changes)
    {
        lock (sync)
        {
            JsonObject settings = Get(); // 当前设置
            if (changes["defaultExitPolicy"]?.GetValue<string>() is { } policy)
            {
                settings["defaultExitPolicy"] = Policies.Contains(policy) ? policy
                    : throw new InvalidDataException($"出口策略只能是 {string.Join("/", Policies)}");
            }

            if (changes["claudeCheckUrl"]?.GetValue<string>() is { } checkUrl)
            {
                settings["claudeCheckUrl"] = Uri.TryCreate(checkUrl, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https" ? uri.ToString()
                    : throw new InvalidDataException("Claude 检测页地址要是 http(s) 网址");
            }

            foreach (string key in new[] { "protectionEnabled", "relayEnabled", "notify", "scheduleEnabled", "autoBackup", "autoEnableAccounts" })
            {
                if (changes[key] is { } flag)
                {
                    settings[key] = flag.GetValue<bool>();
                }
            }

            if (changes["scheduleAnchor"]?.GetValue<string>() is { } anchor)
            {
                settings["scheduleAnchor"] = TimeOfDay.IsMatch(anchor) ? anchor : throw new InvalidDataException("scheduleAnchor 要是 HH:mm（00:00–23:59）");
            }

            if (changes["backupMirrorDir"]?.GetValue<string>() is { } mirror)
            {
                bool valid = mirror.Length == 0 || (Path.IsPathRooted(mirror) && Directory.Exists(mirror)); // 空，或已存在的绝对目录
                settings["backupMirrorDir"] = valid ? mirror : throw new InvalidDataException("backupMirrorDir 要空，或是已存在的绝对目录");
            }

            foreach ((string key, int low, int high) in new[] { ("defaultStop5h", 1, 100), ("defaultStop7d", 1, 100), ("subscriptionRefreshHours", 0, 168), ("claudeMinScore", 0, 100), ("relayPort", 1024, 65535), ("renewWarnDays", 0, 30), ("scheduleHours", 1, 24), ("backupKeep", 1, 100) })
            {
                if (changes[key] is null)
                {
                    continue;
                }

                int value = changes[key]!.GetValue<int>(); // 新值
                settings[key] = value >= low && value <= high ? value : throw new InvalidDataException($"{key} 要在 {low}–{high}");
                if (key == "relayPort" && ports.ForbiddenFor(value) is { } range)
                {
                    throw new InvalidDataException($"{range.Low}–{range.High} 是工作区入口保留段，反代端口不能放在这里");
                }
            }

            SecureStore.WriteAtomic(path, Encoding.UTF8.GetBytes(settings.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })));
            return settings;
        }
    }
}
