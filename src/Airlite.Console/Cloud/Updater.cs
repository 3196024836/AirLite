using System.IO;
using System.Net;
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
/// <param name="ReleaseNotes">发布说明（最多 2000 字）。</param>
/// <param name="AssetName">安装包文件名。</param>
/// <param name="Size">安装包大小（字节）。</param>
/// <param name="Sha256">安装包 SHA-256（小写十六进制）。</param>
/// <param name="DownloadUrl">下载地址。</param>
public sealed record UpdateInfo(Version Version, string ReleaseNotes, string AssetName, long Size, string Sha256, string DownloadUrl);

/// <summary>检查更新的结果。</summary>
/// <param name="Status">结论类别。</param>
/// <param name="Message">给用户看的中文说明。</param>
/// <param name="Info">仅 <see cref="UpdateStatus.UpdateAvailable"/> 时有值。</param>
public sealed record UpdateCheckResult(UpdateStatus Status, string Message, UpdateInfo? Info);

/// <summary>
/// 软件更新：从 GitHub Release 查最新版本，选安装包并取得 SHA-256，下载时边下边校验，不匹配就删除。
/// 没有校验值一律拒绝更新。
/// </summary>
public sealed class Updater
{
    /// <summary>默认 API 基址。</summary>
    public const string DefaultApiBase = "https://api.github.com"; // 默认 API 基址

    /// <summary>默认仓库。</summary>
    public const string DefaultRepo = "3196024836/AirLite"; // 默认仓库

    /// <summary>安装包最大字节数（500MB）。</summary>
    public const long MaxAssetBytes = 500L * 1024 * 1024; // 安装包上限

    /// <summary>发布说明最大字数。</summary>
    public const int MaxNotesLength = 2000; // 发布说明上限

    /// <summary>校验文件（.sha256 / SHA256SUMS）最大字节数。</summary>
    private const long MaxHashFileBytes = 1024 * 1024; // 校验文件上限

    /// <summary>User-Agent。</summary>
    private const string UserAgent = "AirLite-Updater"; // 请求标识

    /// <summary>64 位十六进制。</summary>
    private static readonly Regex HexRegex = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled); // SHA-256 格式

    /// <summary>HTTP 客户端（调用方传入）。</summary>
    private readonly HttpClient _http; // HTTP 客户端

    /// <summary>API 基址。</summary>
    private readonly string _apiBase; // API 基址

    /// <summary>仓库（owner/name）。</summary>
    private readonly string _repo; // 仓库

    /// <summary>是否允许 http://127.0.0.1 下载地址（仅测试用）。</summary>
    private readonly bool _allowLoopbackHttp; // 允许本机 http

    /// <summary>创建更新器。</summary>
    /// <param name="http">HTTP 客户端。</param>
    /// <param name="apiBase">API 基址，默认 GitHub。</param>
    /// <param name="repo">仓库 owner/name。</param>
    /// <param name="allowLoopbackHttp">是否允许 http://127.0.0.1 地址（仅测试用，默认关）。</param>
    public Updater(HttpClient http, string apiBase = DefaultApiBase, string repo = DefaultRepo, bool allowLoopbackHttp = false)
    {
        _http = http;
        _apiBase = CloudHttp.TrimBase(apiBase);
        _repo = repo;
        _allowLoopbackHttp = allowLoopbackHttp;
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
    /// <returns>检查结果；网络故障抛 <see cref="CloudException"/>。</returns>
    public async Task<UpdateCheckResult> CheckAsync(Version current, CancellationToken token = default)
    {
        string url = $"{_apiBase}/repos/{_repo}/releases/latest"; // 请求地址
        JsonObject release; // 发布信息
        using (HttpResponseMessage response = await CloudHttp.SendAsync(
            _http, CloudHttp.CreateRequest(HttpMethod.Get, url, UserAgent, "application/vnd.github+json"),
            HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false))
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(UpdateStatus.NoRelease, "还没有发布任何版本，暂时没有可用更新。", null);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw await CloudHttp.DescribeAsync(response, "检查更新", token).ConfigureAwait(false);
            }

            release = CloudHttp.ParseObject(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        }

        string tag = CloudHttp.Str(release, "tag_name") ?? string.Empty; // 版本标签
        if (!TryParseTag(tag, out Version latest))
        {
            throw new CloudException($"最新发布的版本号“{tag}”格式无法识别，请稍后再试。");
        }

        if (latest <= Normalize(current))
        {
            return new UpdateCheckResult(UpdateStatus.UpToDate, "已是最新版本。", null);
        }

        string notes = CloudHttp.Str(release, "body") ?? string.Empty; // 发布说明
        if (notes.Length > MaxNotesLength)
        {
            notes = notes[..MaxNotesLength];
        }

        List<JsonObject> assets = (release["assets"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>(); // 附件列表
        JsonObject? asset = PickInstaller(assets); // 选中的安装包
        if (asset == null)
        {
            return Reject($"新版本 {latest} 没有提供安装包，暂时不能自动更新。");
        }

        string name = CloudHttp.Str(asset, "name") ?? string.Empty; // 安装包名
        string downloadUrl = CloudHttp.Str(asset, "browser_download_url") ?? string.Empty; // 下载地址
        long size = CloudHttp.Int(asset, "size") ?? 0; // 安装包大小
        if (!IsUrlAllowed(downloadUrl))
        {
            return Reject("新版本的下载地址不是安全的 https 地址，已拒绝更新。");
        }

        if (size > MaxAssetBytes)
        {
            return Reject("新版本的安装包超过 500MB，已拒绝更新。");
        }

        string? sha = await FindHashAsync(asset, assets, name, token).ConfigureAwait(false); // 校验值
        if (sha == null)
        {
            return Reject("新版本没有提供 SHA-256 校验值，为了安全已拒绝更新。");
        }

        UpdateInfo info = new(latest, notes, name, size, sha, downloadUrl); // 新版本信息
        return new UpdateCheckResult(UpdateStatus.UpdateAvailable, $"发现新版本 {latest}。", info);
    }

    /// <summary>下载安装包到目标目录，边下边算 SHA-256，匹配才改成正式文件名。</summary>
    /// <param name="info">新版本信息。</param>
    /// <param name="targetDir">目标目录（不存在会创建）。</param>
    /// <param name="progress">进度 0~1，可为 null。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>下载好的安装包完整路径。</returns>
    public async Task<string> DownloadAsync(
        UpdateInfo info, string targetDir, IProgress<double>? progress = null, CancellationToken token = default)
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
        string partPath = finalPath + ".part"; // 临时文件路径
        try
        {
            string actual; // 实际 SHA-256
            using (HttpResponseMessage response = await CloudHttp.SendAsync(
                _http, CloudHttp.CreateRequest(HttpMethod.Get, info.DownloadUrl, UserAgent, "application/octet-stream"),
                HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    throw await CloudHttp.DescribeAsync(response, "下载安装包", token).ConfigureAwait(false);
                }

                long? length = response.Content.Headers.ContentLength; // 服务器声明的长度
                if (length > MaxAssetBytes)
                {
                    throw new CloudException("安装包超过 500MB，已拒绝下载。");
                }

                double total = length ?? (info.Size > 0 ? info.Size : 0); // 进度分母
                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); // 哈希计算器
                await using (Stream input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false)) // 网络流
                await using (FileStream output = new(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true)) // 临时文件流
                {
                    byte[] buffer = new byte[81920]; // 读缓冲
                    long done = 0; // 已下载字节
                    while (true)
                    {
                        int read = await input.ReadAsync(buffer, token).ConfigureAwait(false); // 本次读到的字节
                        if (read == 0)
                        {
                            break;
                        }

                        done += read;
                        if (done > MaxAssetBytes)
                        {
                            throw new CloudException("安装包超过 500MB，已中止下载。");
                        }

                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                        if (total > 0)
                        {
                            progress?.Report(Math.Min(1.0, done / total));
                        }
                    }
                }

                actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }

            if (!string.Equals(actual, info.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new CloudException("安装包校验失败（文件可能被篡改或下载不完整），已删除，请稍后重试。");
            }

            File.Move(partPath, finalPath, true);
            progress?.Report(1.0);
            return finalPath;
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }
    }

    /// <summary>构造“拒绝更新”的结果。</summary>
    /// <param name="message">中文原因。</param>
    /// <returns>拒绝结果。</returns>
    private static UpdateCheckResult Reject(string message)
    {
        return new UpdateCheckResult(UpdateStatus.Rejected, message, null);
    }

    /// <summary>尽力删除文件，失败忽略。</summary>
    /// <param name="path">文件路径。</param>
    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // 删不掉就留着，下次下载会覆盖
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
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

    /// <summary>选安装包：优先 AirLite-Setup*.exe，其次任意 .exe/.msi。</summary>
    /// <param name="assets">附件列表。</param>
    /// <returns>选中的附件或 null。</returns>
    private static JsonObject? PickInstaller(List<JsonObject> assets)
    {
        foreach (JsonObject a in assets) // 逐个附件
        {
            string n = CloudHttp.Str(a, "name") ?? string.Empty; // 附件名
            if (n.StartsWith("AirLite-Setup", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return a;
            }
        }

        foreach (JsonObject a in assets) // 逐个附件
        {
            string n = CloudHttp.Str(a, "name") ?? string.Empty; // 附件名
            if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
            {
                return a;
            }
        }

        return null;
    }

    /// <summary>按顺序找 SHA-256：digest 字段、同名 .sha256、SHA256SUMS(.txt)。</summary>
    /// <param name="asset">安装包附件。</param>
    /// <param name="assets">全部附件。</param>
    /// <param name="name">安装包名。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>小写十六进制，找不到返回 null。</returns>
    private async Task<string?> FindHashAsync(JsonObject asset, List<JsonObject> assets, string name, CancellationToken token)
    {
        string? digest = CloudHttp.Str(asset, "digest"); // digest 字段
        if (digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            string digestHex = digest[7..]; // 十六进制部分
            if (HexRegex.IsMatch(digestHex))
            {
                return digestHex.ToLowerInvariant();
            }
        }

        JsonObject? single = assets.FirstOrDefault(a => string.Equals(CloudHttp.Str(a, "name"), name + ".sha256", StringComparison.OrdinalIgnoreCase)); // 同名 .sha256
        if (single != null)
        {
            string? singleText = await FetchSmallTextAsync(single, token).ConfigureAwait(false); // 文件内容
            string? singleHex = singleText == null ? null : ParseHash(singleText, name, false); // 解析结果
            if (singleHex != null)
            {
                return singleHex;
            }
        }

        JsonObject? sums = assets.FirstOrDefault(a =>
        {
            string n = CloudHttp.Str(a, "name") ?? string.Empty; // 附件名
            return n.Equals("SHA256SUMS", StringComparison.OrdinalIgnoreCase) || n.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase);
        }); // 汇总校验文件
        if (sums != null)
        {
            string? sumsText = await FetchSmallTextAsync(sums, token).ConfigureAwait(false); // 文件内容
            return sumsText == null ? null : ParseHash(sumsText, name, true);
        }

        return null;
    }

    /// <summary>下载一个小文本附件（校验文件）；地址不安全或过大返回 null。</summary>
    /// <param name="asset">附件。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>文本或 null。</returns>
    private async Task<string?> FetchSmallTextAsync(JsonObject asset, CancellationToken token)
    {
        string url = CloudHttp.Str(asset, "browser_download_url") ?? string.Empty; // 附件地址
        if (!IsUrlAllowed(url))
        {
            return null;
        }

        using HttpResponseMessage response = await CloudHttp.SendAsync(
            _http, CloudHttp.CreateRequest(HttpMethod.Get, url, UserAgent, "application/octet-stream"),
            HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false); // 响应
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxHashFileBytes)
        {
            return null;
        }

        return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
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
