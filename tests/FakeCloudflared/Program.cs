using System.Security.Cryptography;

// 假 cloudflared。用法同真的：cloudflared tunnel [--no-autoupdate] --url http://127.0.0.1:端口
// 日志写到标准错误（真 cloudflared 也是），内容仿真实格式；地址每次启动随机，随后一直运行直到被杀。
// 环境变量 FAKE_CLOUDFLARED_EXIT=退出码：打印完日志不给地址就退出（测“进程先退出”）。
string[] words = ["clinics", "gen", "sports", "peas", "orange", "river", "silver", "mount", "quiet", "paper", "linen", "ocean", "delta", "harbor", "nickel", "violet"]; // 词库

if (args.Length == 0 || args[0] != "tunnel")
{
    Console.Out.WriteLine("cloudflared version 2026.12.0 (fake, test only)");
    return 0;
}

string? origin = null; // 本地源站
for (int i = 1; i < args.Length - 1; i++)
{
    if (args[i] == "--url")
    {
        origin = args[i + 1];
    }
}

if (origin is null)
{
    Console.Error.WriteLine("ERR Cannot determine default configuration path. No file [config.yml config.yaml] in [~/.cloudflared ...]");
    return 1;
}

void Log(string text) => Console.Error.WriteLine($"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} INF {text}");

Log("Thank you for trying Cloudflare Tunnel. Doing so, without a Cloudflare account, is a quick way to experiment and try it out. However, be aware that these account-less Tunnels have no uptime guarantee.");
Log("Requesting new quick Tunnel on trycloudflare.com...");
if (int.TryParse(Environment.GetEnvironmentVariable("FAKE_CLOUDFLARED_EXIT"), out int exitCode))
{
    Log("failed to request quick Tunnel: Post \"https://api.trycloudflare.com/tunnel\": context deadline exceeded");
    return exitCode;
}

string host = string.Join('-', Enumerable.Range(0, 4).Select(_ => words[RandomNumberGenerator.GetInt32(words.Length)])); // 随机主机名
string link = $"https://{host}.trycloudflare.com"; // 隧道地址
string bar = "+" + new string('-', 94) + "+"; // 横线
Log(bar);
Log("|  Your quick Tunnel has been created! Visit it at (it may take some time to be reachable):  |".PadRight(96));
Log($"|  {link,-90}  |");
Log(bar);
Log("Version 2026.12.0 (fake)");
Log($"Settings: map[ha-connections:1 no-autoupdate:true protocol:quic url:{origin}]");
Log("Generated Connector ID: 00000000-0000-4000-8000-000000000000");
Log("Initial protocol quic");
Log("Registered tunnel connection connIndex=0 location=fake protocol=quic");
await Task.Delay(Timeout.Infinite);
return 0;
