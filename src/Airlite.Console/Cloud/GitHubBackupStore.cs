using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace AirLite.Gui.Cloud;

/// <summary>备份仓库的位置。</summary>
/// <param name="Owner">仓库所有者（用户名）。</param>
/// <param name="Name">仓库名。</param>
public sealed record BackupRepoRef(string Owner, string Name);

/// <summary>仓库查询结果。</summary>
/// <param name="Exists">仓库是否存在。</param>
/// <param name="IsPrivate">是否私有（不存在时为 false）。</param>
public sealed record RepoInfo(bool Exists, bool IsPrivate);

/// <summary>上传结果。</summary>
/// <param name="ContentSha">文件的 blob sha（下次覆盖上传要用）。</param>
/// <param name="CommitSha">本次提交的 sha。</param>
public sealed record BackupUploadResult(string ContentSha, string CommitSha);

/// <summary>下载结果。</summary>
/// <param name="Data">文件原始字节。</param>
/// <param name="LastModified">云端最后修改时间；取不到为 null。</param>
public sealed record BackupDownloadResult(byte[] Data, DateTimeOffset? LastModified);

/// <summary>
/// 把备份文件存到用户自己的 GitHub 私有仓库。
/// 安全硬规则：仓库不是私有就拒绝上传和下载（备份即使加密也不往公开仓库放）。
/// </summary>
public sealed class GitHubBackupStore
{
    /// <summary>默认 API 基址。</summary>
    public const string DefaultApiBase = "https://api.github.com"; // 默认 API 基址

    /// <summary>默认备份仓库名。</summary>
    public const string DefaultRepoName = "airlite-backup"; // 默认仓库名

    /// <summary>默认备份文件路径。</summary>
    public const string DefaultPath = "airlite.alb"; // 默认文件路径

    /// <summary>允许上传的最大字节数（50MB）。</summary>
    public const long MaxUploadBytes = 50L * 1024 * 1024; // 上传上限

    /// <summary>允许下载的最大字节数（100MB，GitHub contents 接口本身的上限）。</summary>
    private const long MaxDownloadBytes = 100L * 1024 * 1024; // 下载上限

    /// <summary>User-Agent。</summary>
    private const string UserAgent = "AirLite"; // 请求标识

    /// <summary>HTTP 客户端（调用方传入）。</summary>
    private readonly HttpClient _http; // HTTP 客户端

    /// <summary>登录 token。</summary>
    private readonly string _accessToken; // 登录 token

    /// <summary>API 基址。</summary>
    private readonly string _apiBase; // API 基址

    /// <summary>创建备份存储。</summary>
    /// <param name="http">HTTP 客户端。</param>
    /// <param name="accessToken">GitHub access token（不要写日志）。</param>
    /// <param name="apiBase">API 基址，默认 GitHub。</param>
    public GitHubBackupStore(HttpClient http, string accessToken, string apiBase = DefaultApiBase)
    {
        _http = http;
        _accessToken = accessToken;
        _apiBase = CloudHttp.TrimBase(apiBase);
    }

    /// <summary>取当前登录用户名。</summary>
    /// <param name="token">取消令牌。</param>
    /// <returns>用户名（login）。</returns>
    public async Task<string> GetLoginAsync(CancellationToken token = default)
    {
        using HttpResponseMessage response = await SendAsync(HttpMethod.Get, "/user", "application/vnd.github+json", null, token).ConfigureAwait(false); // 响应
        if (!response.IsSuccessStatusCode)
        {
            throw await CloudHttp.DescribeAsync(response, "获取 GitHub 用户信息", token).ConfigureAwait(false);
        }

        JsonObject json = CloudHttp.ParseObject(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false)); // 用户信息
        return CloudHttp.Str(json, "login") ?? throw new CloudException("GitHub 没有返回用户名，请重新登录。");
    }

    /// <summary>查仓库是否存在、是否私有。</summary>
    /// <param name="owner">所有者。</param>
    /// <param name="name">仓库名。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>查询结果。</returns>
    public async Task<RepoInfo> GetRepoAsync(string owner, string name, CancellationToken token = default)
    {
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Get, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}", "application/vnd.github+json", null, token).ConfigureAwait(false); // 响应
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new RepoInfo(false, false);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CloudHttp.DescribeAsync(response, "查询备份仓库", token).ConfigureAwait(false);
        }

        JsonObject json = CloudHttp.ParseObject(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false)); // 仓库信息
        return new RepoInfo(true, CloudHttp.Bool(json, "private") == true);
    }

    /// <summary>确保有一个私有备份仓库：不存在就创建；存在但是公开则拒绝。</summary>
    /// <param name="name">仓库名，默认 airlite-backup。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>仓库位置。</returns>
    public async Task<BackupRepoRef> EnsurePrivateRepoAsync(string name = DefaultRepoName, CancellationToken token = default)
    {
        string owner = await GetLoginAsync(token).ConfigureAwait(false); // 当前用户
        RepoInfo info = await GetRepoAsync(owner, name, token).ConfigureAwait(false); // 仓库状态
        if (info.Exists)
        {
            if (!info.IsPrivate)
            {
                throw PublicRepoError(name);
            }

            return new BackupRepoRef(owner, name);
        }

        JsonObject body = new()
        {
            ["name"] = name,
            ["private"] = true,
            ["auto_init"] = true,
            ["description"] = "AirLite 云备份（请保持私有）",
        }; // 创建请求体
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Post, "/user/repos", "application/vnd.github+json", JsonContent(body), token).ConfigureAwait(false); // 响应
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
        {
            throw new CloudException($"无法自动创建备份仓库，请到 github.com/new 手动建一个私有仓库 {name}，然后重试。");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CloudHttp.DescribeAsync(response, "创建备份仓库", token).ConfigureAwait(false);
        }

        JsonObject created = CloudHttp.ParseObject(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false)); // 新仓库信息
        if (CloudHttp.Bool(created, "private") != true)
        {
            throw PublicRepoError(name);
        }

        return new BackupRepoRef(owner, name);
    }

    /// <summary>上传（新建或覆盖）默认路径 airlite.alb 的备份文件。</summary>
    /// <param name="owner">仓库所有者。</param>
    /// <param name="repo">仓库名。</param>
    /// <param name="data">文件内容。</param>
    /// <param name="message">提交说明。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>上传结果。</returns>
    public Task<BackupUploadResult> UploadAsync(string owner, string repo, byte[] data, string message, CancellationToken token = default)
    {
        return UploadAsync(owner, repo, DefaultPath, data, message, token);
    }

    /// <summary>上传（新建或覆盖）备份文件。</summary>
    /// <param name="owner">仓库所有者。</param>
    /// <param name="repo">仓库名。</param>
    /// <param name="path">仓库内文件路径，默认 airlite.alb。</param>
    /// <param name="data">文件内容。</param>
    /// <param name="message">提交说明。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>上传结果。</returns>
    public async Task<BackupUploadResult> UploadAsync(
        string owner, string repo, string path, byte[] data, string message, CancellationToken token = default)
    {
        if (data.LongLength > MaxUploadBytes)
        {
            throw new CloudException("备份文件超过 50MB，不能上传到 GitHub。");
        }

        await RequirePrivateAsync(owner, repo, token).ConfigureAwait(false);
        string url = ContentsPath(owner, repo, path); // contents 接口路径
        string? sha = null; // 已有文件的 sha（新文件为 null）
        using (HttpResponseMessage probe = await SendAsync(HttpMethod.Get, url, "application/vnd.github+json", null, token).ConfigureAwait(false)) // 探测响应
        {
            if (probe.StatusCode != HttpStatusCode.NotFound)
            {
                if (!probe.IsSuccessStatusCode)
                {
                    throw await CloudHttp.DescribeAsync(probe, "读取云端备份信息", token).ConfigureAwait(false);
                }

                JsonObject existing = CloudHttp.ParseObject(await probe.Content.ReadAsStringAsync(token).ConfigureAwait(false)); // 已有文件信息
                sha = CloudHttp.Str(existing, "sha") ?? throw new CloudException("云端备份路径不是一个文件，无法覆盖。");
            }
        }

        JsonObject body = new()
        {
            ["message"] = message,
            ["content"] = Convert.ToBase64String(data),
        }; // 上传请求体
        if (sha != null)
        {
            body["sha"] = sha;
        }

        using HttpResponseMessage response = await SendAsync(HttpMethod.Put, url, "application/vnd.github+json", JsonContent(body), token).ConfigureAwait(false); // 响应
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            throw new CloudException("云端备份刚刚被别处更新了，请重试一次。");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CloudHttp.DescribeAsync(response, "上传备份", token).ConfigureAwait(false);
        }

        JsonObject result = CloudHttp.ParseObject(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false)); // 上传结果
        string contentSha = CloudHttp.Str(result["content"], "sha") ?? string.Empty; // 文件 sha
        string commitSha = CloudHttp.Str(result["commit"], "sha") ?? string.Empty; // 提交 sha
        return new BackupUploadResult(contentSha, commitSha);
    }

    /// <summary>下载备份文件的原始字节。</summary>
    /// <param name="owner">仓库所有者。</param>
    /// <param name="repo">仓库名。</param>
    /// <param name="path">仓库内文件路径，默认 airlite.alb。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>下载结果；云端还没有备份文件时返回 null。</returns>
    public async Task<BackupDownloadResult?> DownloadAsync(string owner, string repo, string path = DefaultPath, CancellationToken token = default)
    {
        await RequirePrivateAsync(owner, repo, token).ConfigureAwait(false);
        byte[] data; // 文件字节
        using (HttpResponseMessage response = await SendAsync(
            HttpMethod.Get, ContentsPath(owner, repo, path), "application/vnd.github.raw+json", null, token).ConfigureAwait(false)) // 响应
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw await CloudHttp.DescribeAsync(response, "下载备份", token).ConfigureAwait(false);
            }

            if (response.Content.Headers.ContentLength > MaxDownloadBytes)
            {
                throw new CloudException("云端备份文件过大，无法下载。");
            }

            data = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        }

        DateTimeOffset? modified = await TryGetLastModifiedAsync(owner, repo, path, token).ConfigureAwait(false); // 最后修改时间
        return new BackupDownloadResult(data, modified);
    }

    /// <summary>取文件最后一次提交的时间；任何失败都返回 null（这是可选信息）。</summary>
    /// <param name="owner">仓库所有者。</param>
    /// <param name="repo">仓库名。</param>
    /// <param name="path">文件路径。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>时间或 null。</returns>
    private async Task<DateTimeOffset?> TryGetLastModifiedAsync(string owner, string repo, string path, CancellationToken token)
    {
        try
        {
            string url = $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/commits?path={Uri.EscapeDataString(path)}&per_page=1"; // 提交列表路径
            using HttpResponseMessage response = await SendAsync(HttpMethod.Get, url, "application/vnd.github+json", null, token).ConfigureAwait(false); // 响应
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            JsonNode? root = JsonNode.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false)); // 返回数组
            string? date = CloudHttp.Str((root as JsonArray)?.FirstOrDefault()?["commit"]?["committer"], "date"); // 提交时间文本
            return DateTimeOffset.TryParse(date, out DateTimeOffset parsed) ? parsed : null;
        }
        catch (Exception ex) when (ex is CloudException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>确认仓库存在且是私有的，否则抛中文异常。</summary>
    /// <param name="owner">仓库所有者。</param>
    /// <param name="repo">仓库名。</param>
    /// <param name="token">取消令牌。</param>
    private async Task RequirePrivateAsync(string owner, string repo, CancellationToken token)
    {
        RepoInfo info = await GetRepoAsync(owner, repo, token).ConfigureAwait(false); // 仓库状态
        if (!info.Exists)
        {
            throw new CloudException($"备份仓库 {repo} 不存在，请先创建私有仓库。");
        }

        if (!info.IsPrivate)
        {
            throw PublicRepoError(repo);
        }
    }

    /// <summary>仓库是公开的错误。</summary>
    /// <param name="repo">仓库名。</param>
    /// <returns>中文异常。</returns>
    private static CloudException PublicRepoError(string repo)
    {
        return new CloudException($"仓库 {repo} 是公开的，为了安全已拒绝备份。请把它改成私有（Private）或换一个私有仓库。");
    }

    /// <summary>拼 contents 接口路径（路径每段单独转义）。</summary>
    /// <param name="owner">所有者。</param>
    /// <param name="repo">仓库名。</param>
    /// <param name="path">文件路径。</param>
    /// <returns>接口路径。</returns>
    private static string ContentsPath(string owner, string repo, string path)
    {
        string escaped = string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString)); // 逐段转义后的路径
        return $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/contents/{escaped}";
    }

    /// <summary>把 JSON 对象包成请求内容。</summary>
    /// <param name="body">JSON 对象。</param>
    /// <returns>请求内容。</returns>
    private static StringContent JsonContent(JsonObject body)
    {
        return new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
    }

    /// <summary>发带认证的请求；401 直接转成“登录已失效”。</summary>
    /// <param name="method">HTTP 方法。</param>
    /// <param name="pathAndQuery">接口路径（含查询串）。</param>
    /// <param name="accept">Accept 头。</param>
    /// <param name="content">请求内容，可为 null。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>响应，调用方负责释放。</returns>
    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string pathAndQuery, string accept, HttpContent? content, CancellationToken token)
    {
        HttpRequestMessage request = CloudHttp.CreateRequest(method, _apiBase + pathAndQuery, UserAgent, accept); // 请求
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _accessToken);
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        request.Content = content;
        HttpResponseMessage response = await CloudHttp.SendAsync(_http, request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false); // 响应
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            throw new CloudException("GitHub 登录已失效，请重新登录。");
        }

        return response;
    }
}
