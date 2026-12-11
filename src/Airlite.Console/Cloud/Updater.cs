using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AirLite.Gui.Cloud;

/// <summary>检查更新的结论类别。</summary>
public enum UpdateStatus
{
    /// <summary>已经是最新版本。</summary>
    UpToDate,

    /// <summary>有新版本，可以下载。</summary>
    UpdateAvailable,

    /// <summary>仓库还没有发布任何版本。</summary>
    NoRelease,

    /// <summary>有新版本但不能安全更新（没有安装包、没有校验值、地址不安全等）。</summary>
    Rejected,
}

/// <summary>可下载的新版本信息。</summary>
/// <param name="Version">新版本号。</param>
/// <param name="ReleaseNotes">发布说明（最多 2000 字）；取不到时是指向发布页的一句话。</param>
/// <param name="AssetName">安装包文件名。</param>
/// <param name="Size">安装包大小（字节）；检查阶段不知道时为 0，下载时从响应头取。</param>
/// <param name="Sha256">安装包 SHA-256（小写十六进制）。</param>
/// <param name="DownloadUrl">下载地址。</param>
public sealed record UpdateInfo(Version Version, string ReleaseNotes, string AssetName, long Size, string Sha256, string DownloadUrl);

/// <summary>检查更新的结果。</summary>
/// <param name="Status">结论类别。</param>
/// <param name="Message">给用户看的中文说明。</param>
/// <param name="Info">仅 <see cref="UpdateStatus.UpdateAvailable"/> 时有值。</param>
public sealed record UpdateCheckResult(UpdateStatus Status, string Message, UpdateInfo? Info);

/// <summary>
/// 软件更新。不调 GitHub API 查版本（匿名每个 IP 每小时只有 60 次，机场出口 IP 上人人共用，忙的节点直接 403）：
/// 改访问 github.com/{repo}/releases/latest 看跳转得到 tag，再按发布工作流固定的文件名拼出安装包和 .sha256 的下载地址。
/// 发布说明才用 API，而且尽力而为，失败不影响更新。
/// 两条线路依次试：线路一是控制台自己的 HttpClient（走系统代理），线路二是让 Guard 去取（不受 WFP 限制）。
/// 下载后一定核对 SHA-256，不匹配就删除；没有校验值一律拒绝更新。
/// </summary>
public sealed class Updater
{
    /// <summary>默认网页基址（版本跳转和下载走这里，不限流）。</summary>
    public const string DefaultWebBase = "https://github.com"; // 默认网页基址

    /// <summary>默认 API 基址（只用来取发布说明）。</summary>
    public const string DefaultApiBase = "https://api.github.com"; // 默认 API 基址

    /// <summary>默认仓库。</summary>
    public const string DefaultRepo = "3196024836/AirLite"; // 默认仓库

    /// <summary>安装包最大字节数（500MB）。</summary>
    public const long MaxAssetBytes = 500L * 1024 * 1024; // 安装包上限

    /// <summary>发布说明最大字数。</summary>
    public const int MaxNotesLength = 2000; // 发布说明上限

    /// <summary>取发布说明的最长等待（秒）。</summary>
    private const int NotesTimeoutSeconds = 8; // 发布说明超时

    /// <summary>User-Agent。</summary>
    private const string UserAgent = "AirLite-Updater"; // 请求标识

    /// <summary>64 位十六进制。</summary>
    private static readonly Regex HexRegex = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled); // SHA-256 格式

    /// <summary>tag 里能出现的字符（拼下载地址前先卡死，防止跳转地址里夹带路径）。</summary>
    private static readonly Regex TagRegex = new(@"^[0-9A-Za-z][0-9A-Za-z.+\-]*$", RegexOptions.Compiled); // tag 格式

    /// <summary>跳转地址里的 tag 部分。</summary>
    private static readonly Regex TagInPathRegex = new(@"/releases/tag/([^/?#]+)", RegexOptions.Compiled); // 跳转路径

    /// <summary>网页基址。</summary>
    private readonly string _webBase; // 网页基址

    /// <summary>API 基址。</summary>
    private readonly string _apiBase; // API 基址

    /// <summary>仓库（owner/name）。</summary>
    private readonly string _repo; // 仓库

    /// <summary>是否允许 http://127.0.0.1 下载地址（仅测试用）。</summary>
    private readonly bool _allowLoopbackHttp; // 允许本机 http

    /// <summary>按顺序尝试的线路。</summary>
    private readonly List<IUpdateRoute> _routes = new(); // 线路列表

    /// <summary>创建更新器。</summary>
    /// <param name="http">HTTP 客户端。必须关闭自动重定向（AllowAutoRedirect=false）：更新器自己逐跳跟随并检查每一跳。</param>
    /// <param name="webBase">网页基址，默认 GitHub。</param>
    /// <param name="apiBase">API 基址，默认 GitHub；只用来取发布说明。</param>
    /// <param name="repo">仓库 owner/name。</param>
    /// <param name="allowLoopbackHttp">是否允许 http://127.0.0.1 地址（仅测试用，默认关）。</param>
    /// <param name="guard">线路二：通过 Guard 取；为 null 就只有线路一。</param>
    public Updater(
        HttpClient http, string webBase = DefaultWebBase, string apiBase = DefaultApiBase, string repo = DefaultRepo,
        bool allowLoopbackHttp = false, IGuardUpdateChannel? guard = null)
    {
        _webBase = CloudHttp.TrimBase(webBase);
        _apiBase = CloudHttp.TrimBase(apiBase);
        _repo = repo;
        _allowLoopbackHttp = allowLoopbackHttp;
        List<UpdateLine> lines = new() { new UpdateLine(UpdateRouteKind.SystemProxy, "system-proxy", null, false, false, true) }; // 候选线路
        if (guard is not null)
        {
            lines.Add(new UpdateLine(UpdateRouteKind.Direct, "guard-direct", null, false, false, true));
            lines.Add(new UpdateLine(UpdateRouteKind.Node, "guard-node", null, true, false, true)); // 具体用哪个节点由 Guard 现挑（合格且没被账号占用）
        }

        foreach (UpdateLine line in UpdateRoutePlan.Plan(lines)) // 按计划顺序建线路
        {
            _routes.Add(line.Kind == UpdateRouteKind.SystemProxy
                ? new HttpUpdateRoute(http, IsUrlAllowed, UserAgent)
                : new GuardUpdateRoute(guard!, line.Kind == UpdateRouteKind.Node));
        }
    }

    /// <summary>用已排好的线路创建更新器（线路计划由 <see cref="UpdateRoutePlan"/> 产出，节点线路的具体传输由调用方提供）。</summary>
    /// <param name="routes">按顺序要试的线路，至少一条。</param>
    /// <param name="webBase">网页基址。</param>
    /// <param name="apiBase">API 基址。</param>
    /// <param name="repo">仓库 owner/name。</param>
    /// <param name="allowLoopbackHttp">是否允许 http://127.0.0.1 地址（仅测试用）。</param>
    internal Updater(IReadOnlyList<IUpdateRoute> routes, string webBase, string apiBase, string repo, bool allowLoopbackHttp)
    {
        if (routes.Count == 0)
        {
            throw new CloudException("没有可用的更新线路。");
        }

        _webBase = CloudHttp.TrimBase(webBase);
        _apiBase = CloudHttp.TrimBase(apiBase);
        _repo = repo;
        _allowLoopbackHttp = allowLoopbackHttp;
        _routes.AddRange(routes);
    }

    /// <summary>开发时把更新源换成本机测试源的环境变量名。</summary>
    public const string SourceEnvName = "AIRLITE_UPDATE_BASE"; // 测试源环境变量

    /// <summary>
    /// 解析测试源：只在开发管道上、且值恰好是 http://127.0.0.1:端口（不带路径）时生效，其余一律忽略（正式版不会被环境变量改道）。
    /// </summary>
    /// <param name="value">环境变量的值，可为 null。</param>
    /// <param name="devPipe">当前连的是不是开发管道。</param>
    /// <returns>本机测试源基址；不生效返回 null。</returns>
    public static string? ResolveSource(string? value, bool devPipe)
    {
        if (!devPipe || string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        bool plain = uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1" && !uri.IsDefaultPort && uri.AbsolutePath == "/"
            && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.UserInfo); // 只认 http://127.0.0.1:端口
        return plain ? CloudHttp.TrimBase(uri.GetLeftPart(UriPartial.Authority)) : null;
    }

    /// <summary>创建界面用的更新器：不管更新源是 GitHub 还是开发时的本机测试源，都走同一套线路计划（系统代理 → Guard 直连 → Guard 经节点）。本机测试源只在 Guard 也是开发模式时才放行。</summary>
    /// <param name="http">HTTP 客户端（必须关闭自动重定向）。</param>
    /// <param name="guard">Guard 通道。</param>
    /// <param name="devPipe">当前连的是不是开发管道。</param>
    /// <param name="sourceValue">环境变量 <see cref="SourceEnvName"/> 的值。</param>
    /// <returns>更新器。</returns>
    public static Updater Create(HttpClient http, IGuardUpdateChannel? guard, bool devPipe, string? sourceValue)
    {
        string? local = ResolveSource(sourceValue, devPipe); // 本机测试源
        return local is null ? new Updater(http, guard: guard) : new Updater(http, local, local, DefaultRepo, true, guard);
    }

    /// <summary>把 v1.2.3 / 1.2.3 / 1.2.3-beta 解析成版本号（缺的段补 0）。</summary>
    /// <param name="tag">版本标签。</param>
    /// <param name="version">解析结果。</param>
    /// <returns>是否解析成功。</returns>
    public static bool TryParseTag(string tag, out Version version)
    {
        string text = tag.Trim(); // 去空白后的标签
        if (text.StartsWith('v') || text.StartsWith('V'))
        {
            text = text[1..];
        }

        int cut = text.IndexOfAny(new[] { '-', '+' }); // 预发布/构建后缀位置
        if (cut >= 0)
        {
            text = text[..cut];
        }

        if (Version.TryParse(text, out Version? parsed))
        {
            version = Normalize(parsed);
            return true;
        }

        version = new Version(0, 0, 0, 0);
        return false;
    }

    /// <summary>把版本号补齐到四段，便于比较（1.2 与 1.2.0 视为相同）。</summary>
    /// <param name="v">版本号。</param>
    /// <returns>补齐后的版本号。</returns>
    private static Version Normalize(Version v)
    {
        return new Version(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
    }

    /// <summary>检查有没有新版本。</summary>
    /// <param name="current">当前版本。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>检查结果；所有线路都失败时抛 <see cref="CloudException"/>，消息说明哪条线路的哪个域名为什么失败。</returns>
    public async Task<UpdateCheckResult> CheckAsync(Version current, CancellationToken token = default)
    {
        string latestUrl = $"{_webBase}/{_repo}/releases/latest"; // 最新版跳转地址
        RouteReply latest = await OnRoutesAsync(
            "检查更新", r => r.GetAsync(latestUrl, false, token), reply => Judge(reply, expectRedirect: true)).ConfigureAwait(false); // 跳转回复
        if (latest.Status == 404)
        {
            return new UpdateCheckResult(UpdateStatus.NoRelease, "还没有发布任何版本，暂时没有可用更新。", null);
        }

        Match tagMatch = TagInPathRegex.Match(latest.Location ?? string.Empty); // 从跳转地址取 tag
        string tag = tagMatch.Success ? Uri.UnescapeDataString(tagMatch.Groups[1].Value) : string.Empty; // 版本标签
        if (!TagRegex.IsMatch(tag) || !TryParseTag(tag, out Version newest))
        {
            throw new CloudException($"最新发布的版本号“{tag}”格式无法识别，请稍后再试。");
        }

        if (newest <= Normalize(current))
        {
            return new UpdateCheckResult(UpdateStatus.UpToDate, "已是最新版本。", null);
        }

        string name = $"AirLite-Setup-{tag.TrimStart('v', 'V')}.exe"; // 安装包名（发布工作流固定的写法）
        string downloadUrl = $"{_webBase}/{_repo}/releases/download/{tag}/{name}"; // 下载地址
        if (!IsUrlAllowed(downloadUrl))
        {
            return Reject("新版本的下载地址不是安全的 https 地址，已拒绝更新。");
        }

        string shaUrl = downloadUrl + ".sha256"; // 校验文件地址
        RouteReply shaReply = await OnRoutesAsync(
            "取校验值", r => r.GetAsync(shaUrl, true, token), reply => Judge(reply, expectRedirect: false)).ConfigureAwait(false); // 校验文件回复
        if (shaReply.Status == 404)
        {
            return Reject($"新版本 {newest} 没有提供安装包或 SHA-256 校验值，暂时不能自动更新。");
        }

        string? sha = ParseHash(shaReply.Text, name, false); // 校验值
        if (sha == null)
        {
            return Reject("新版本的 SHA-256 校验文件格式不对，为了安全已拒绝更新。");
        }

        string notes = await FetchNotesAsync(tag, token).ConfigureAwait(false); // 发布说明
        UpdateInfo info = new(newest, notes, name, 0, sha, downloadUrl); // 新版本信息
        return new UpdateCheckResult(UpdateStatus.UpdateAvailable, $"发现新版本 {newest}。", info);
    }

    /// <summary>下载安装包到目标目录：依次试各条线路，下完进入“校验中”核对 SHA-256，匹配才改成正式文件名。</summary>
    /// <param name="info">新版本信息。</param>
    /// <param name="targetDir">目标目录（不存在会创建）。</param>
    /// <param name="progress">进度（阶段、百分比、速度、剩余时间），可为 null。</param>
    /// <param name="token">取消令牌；取消时抛 <see cref="OperationCanceledException"/>，并已删除没下完的文件。</param>
    /// <returns>下载好并核对通过的安装包完整路径。</returns>
    public async Task<string> DownloadAsync(
        UpdateInfo info, string targetDir, IProgress<UpdateProgress>? progress = null, CancellationToken token = default)
    {
        if (!IsUrlAllowed(info.DownloadUrl))
        {
            throw new CloudException("下载地址不是安全的 https 地址，已拒绝下载。");
        }

        if (info.Size > MaxAssetBytes)
        {
            throw new CloudException("安装包超过 500MB，已拒绝下载。");
        }

        string safeName = Path.GetFileName(info.AssetName); // 去掉路径后的文件名
        if (string.IsNullOrEmpty(safeName) || safeName != info.AssetName || safeName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new CloudException("安装包文件名不合法，已拒绝下载。");
        }

        if (!HexRegex.IsMatch(info.Sha256))
        {
            throw new CloudException("缺少有效的 SHA-256 校验值，已拒绝下载。");
        }

        Directory.CreateDirectory(targetDir);
        string finalPath = Path.Combine(targetDir, safeName); // 正式文件路径
        string? produced = null; // 线路交付的文件（可能在 Guard 目录里）
        UpdateProgressTracker tracker = new(progress); // 进度跟踪
        try
        {
            produced = await OnRoutesAsync(
                "下载安装包",
                r =>
                {
                    tracker.Start(r.Name);
                    InlineProgress<(long Done, long Total)> relay = new(t => tracker.Report(t.Done, t.Total)); // 线路进度转给跟踪器
                    return r.DownloadAsync(info.DownloadUrl, safeName, info.Sha256, MaxAssetBytes, targetDir, relay, token);
                },
                _ => null).ConfigureAwait(false);
            long length = new FileInfo(produced).Length; // 安装包大小
            tracker.Verifying(length);
            if (!IsInside(produced, targetDir))
            {
                // Guard 目录里的文件：先拷到自己的目录再核对，避免“核对完、使用前”被换掉
                string local = finalPath + ".part"; // 本机临时文件
                File.Copy(produced, local, true);
                produced = local;
            }

            string actual = await HashFileAsync(produced, token).ConfigureAwait(false); // 实际 SHA-256
            if (!string.Equals(actual, info.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new CloudException("安装包校验失败（文件可能被篡改或下载不完整），已删除，请稍后重试。");
            }

            File.Move(produced, finalPath, true);
            produced = finalPath;

            tracker.Ready(length);
            return produced;
        }
        catch
        {
            HttpUpdateRoute.TryDelete(finalPath + ".part");
            if (produced is not null)
            {
                HttpUpdateRoute.TryDelete(produced);
            }

            throw;
        }
    }

    /// <summary>依次试每条线路：回复被 judge 判为失败（返回原因）或线路抛 <see cref="CloudException"/> 就换下一条；全失败时抛出一句话总结。</summary>
    /// <typeparam name="T">线路操作的返回类型。</typeparam>
    /// <param name="what">在做什么（写进失败说明），如“检查更新”。</param>
    /// <param name="action">对某条线路执行的操作。</param>
    /// <param name="judge">判断回复：返回 null 表示接受，返回文字表示这条线路失败的原因。</param>
    /// <returns>第一条成功线路的结果。</returns>
    private async Task<T> OnRoutesAsync<T>(string what, Func<IUpdateRoute, Task<T>> action, Func<T, string?> judge)
    {
        List<string> failures = new(); // 各线路的失败原因
        foreach (IUpdateRoute route in _routes) // 逐条线路
        {
            try
            {
                T result = await action(route).ConfigureAwait(false); // 本线路结果
                string? reason = judge(result); // 失败原因
                if (reason is null)
                {
                    return result;
                }

                failures.Add($"{route.Name}{reason}");
            }
            catch (CloudException ex)
            {
                failures.Add($"{route.Name}：{ex.Message}");
            }
        }

        string tail = _routes.Count < 2 ? "（Guard 线路不可用）" : string.Empty; // 没有第二条线路的提示
        throw new CloudException($"{what}失败，{string.Join("；", failures)}{tail}。请稍后重试，或换个节点。");
    }

    /// <summary>判断一次小请求的回复：能用返回 null，否则返回写着域名和原因的失败说明。</summary>
    /// <param name="reply">回复。</param>
    /// <param name="expectRedirect">是否期望得到跳转（查最新版本时为 true）。</param>
    /// <returns>null 表示接受。</returns>
    private static string? Judge(RouteReply reply, bool expectRedirect)
    {
        if (reply.Status == 404)
        {
            return null;
        }

        bool good = expectRedirect ? reply.Status is >= 300 and < 400 && reply.Location is not null : reply.Status is >= 200 and < 300; // 是否符合预期
        return good ? null : $"：{reply.Host} {HttpUpdateRoute.Reason(reply.Status)}";
    }

    /// <summary>尽力取发布说明（用 API，可能被限流）：任何失败都不报错，退回“详见发布页”。</summary>
    /// <param name="tag">版本标签。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>发布说明文字，最多 2000 字。</returns>
    private async Task<string> FetchNotesAsync(string tag, CancellationToken token)
    {
        string fallback = $"详见 GitHub 发布页：{_webBase}/{_repo}/releases/tag/{tag}"; // 取不到时的说明
        string url = $"{_apiBase}/repos/{_repo}/releases/tags/{tag}"; // API 地址
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(token); // 限时
        limit.CancelAfter(TimeSpan.FromSeconds(NotesTimeoutSeconds));
        foreach (IUpdateRoute route in _routes) // 逐条线路
        {
            try
            {
                RouteReply reply = await route.GetAsync(url, true, limit.Token).ConfigureAwait(false); // API 回复
                if (reply.Status != 200)
                {
                    continue;
                }

                string body = CloudHttp.Str(CloudHttp.ParseObject(reply.Text), "body") ?? string.Empty; // 说明正文
                if (string.IsNullOrWhiteSpace(body))
                {
                    return fallback;
                }

                return body.Length > MaxNotesLength ? body[..MaxNotesLength] : body;
            }
            catch (Exception ex) when ((ex is CloudException or OperationCanceledException) && !token.IsCancellationRequested)
            {
                // 说明只是锦上添花：这条线路不行就试下一条，都不行用 fallback
            }
        }

        return fallback;
    }

    /// <summary>算文件 SHA-256。</summary>
    /// <param name="path">文件路径。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>小写十六进制。</returns>
    private static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true); // 文件流
        byte[] hash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false); // 哈希
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>文件是不是在目录里面（用来判断能不能改名；Guard 目录里的文件我们改不了名）。</summary>
    /// <param name="file">文件路径。</param>
    /// <param name="dir">目录。</param>
    /// <returns>在目录里返回 true。</returns>
    private static bool IsInside(string file, string dir)
    {
        string root = Path.GetFullPath(dir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar; // 目录全路径
        return Path.GetFullPath(file).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>构造“拒绝更新”的结果。</summary>
    /// <param name="message">中文原因。</param>
    /// <returns>拒绝结果。</returns>
    private static UpdateCheckResult Reject(string message)
    {
        return new UpdateCheckResult(UpdateStatus.Rejected, message, null);
    }

    /// <summary>地址是否允许：https，或（开关打开时）http://127.0.0.1。</summary>
    /// <param name="url">地址。</param>
    /// <returns>是否允许。</returns>
    private bool IsUrlAllowed(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            return true;
        }

        return _allowLoopbackHttp && uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1";
    }

    /// <summary>从校验文件文本里找出指定文件的哈希（“hash  文件名”或“hash *文件名”行）。</summary>
    /// <param name="text">文件文本。</param>
    /// <param name="fileName">安装包名。</param>
    /// <param name="requireName">是否必须有文件名且匹配（SHA256SUMS 为 true；单文件 .sha256 可只有哈希）。</param>
    /// <returns>小写十六进制，找不到返回 null。</returns>
    private static string? ParseHash(string text, string fileName, bool requireName)
    {
        foreach (string raw in text.Split('\n')) // 逐行
        {
            string line = raw.Trim(); // 去空白的行
            if (line.Length == 0)
            {
                continue;
            }

            string[] parts = line.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries); // 哈希与文件名
            if (!HexRegex.IsMatch(parts[0]))
            {
                continue;
            }

            if (parts.Length == 1)
            {
                if (!requireName)
                {
                    return parts[0].ToLowerInvariant();
                }

                continue;
            }

            string entry = parts[1].Trim().TrimStart('*'); // 行里的文件名
            if (entry.StartsWith("./", StringComparison.Ordinal))
            {
                entry = entry[2..];
            }

            if (string.Equals(entry, fileName, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0].ToLowerInvariant();
            }
        }

        return null;
    }
}
