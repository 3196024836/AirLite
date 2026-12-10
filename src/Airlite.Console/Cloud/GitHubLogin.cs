using System.Text.Json.Nodes;

namespace AirLite.Gui.Cloud;

/// <summary>设备码登录第一步拿到的信息。</summary>
/// <param name="UserCode">要用户在网页里输入的验证码。</param>
/// <param name="VerificationUri">让用户打开的网址。</param>
/// <param name="DeviceCode">程序轮询用的设备码（不要给用户看）。</param>
/// <param name="Interval">建议轮询间隔（秒）。</param>
/// <param name="ExpiresIn">验证码有效期（秒）。</param>
public sealed record DeviceCodeInfo(string UserCode, string VerificationUri, string DeviceCode, int Interval, int ExpiresIn);

/// <summary>开始登录的结果。</summary>
/// <param name="NeedsConfiguration">true 表示还没配置 clientId，没有发任何请求。</param>
/// <param name="Message">给用户看的中文说明。</param>
/// <param name="Device">设备码信息；需要配置时为 null。</param>
public sealed record LoginStartResult(bool NeedsConfiguration, string Message, DeviceCodeInfo? Device);

/// <summary>
/// GitHub 设备码登录（OAuth Device Flow）：先要验证码，让用户在网页确认，再轮询拿 token。
/// </summary>
public sealed class GitHubLogin
{
    /// <summary>默认网页基址。</summary>
    public const string DefaultWebBase = "https://github.com"; // 默认网页基址

    /// <summary>设备码授权类型。</summary>
    private const string GrantType = "urn:ietf:params:oauth:grant-type:device_code"; // 授权类型

    /// <summary>User-Agent。</summary>
    private const string UserAgent = "AirLite"; // 请求标识

    /// <summary>HTTP 客户端（调用方传入）。</summary>
    private readonly HttpClient _http; // HTTP 客户端

    /// <summary>网页基址。</summary>
    private readonly string _webBase; // 网页基址

    /// <summary>等待时间缩放（秒到实际等待的倍数，正式使用为 1，测试可调小）。</summary>
    private readonly double _waitScale; // 等待缩放

    /// <summary>轮询当前使用的间隔（秒），收到 slow_down 会增加。</summary>
    public int CurrentInterval { get; private set; }

    /// <summary>创建登录器。</summary>
    /// <param name="http">HTTP 客户端。</param>
    /// <param name="webBase">网页基址，默认 https://github.com。</param>
    /// <param name="waitScale">等待时间缩放，默认 1（仅测试调小）。</param>
    public GitHubLogin(HttpClient http, string webBase = DefaultWebBase, double waitScale = 1.0)
    {
        _http = http;
        _webBase = CloudHttp.TrimBase(webBase);
        _waitScale = waitScale;
    }

    /// <summary>向 GitHub 要一个设备码。</summary>
    /// <param name="clientId">GitHub App 的 Client ID；为空时不发请求。</param>
    /// <param name="scope">权限范围，GitHub App 可留空。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>开始结果；clientId 为空时 NeedsConfiguration 为 true。</returns>
    public async Task<LoginStartResult> StartAsync(string? clientId, string scope = "", CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return new LoginStartResult(true, "需要配置：还没注册 GitHub App，暂时不能登录 GitHub。", null);
        }

        Dictionary<string, string> form = new() { ["client_id"] = clientId.Trim() }; // 表单
        if (!string.IsNullOrWhiteSpace(scope))
        {
            form["scope"] = scope;
        }

        JsonObject json = await PostFormAsync("/login/device/code", form, token).ConfigureAwait(false); // 返回的 JSON
        string? error = CloudHttp.Str(json, "error"); // 错误码
        if (error != null)
        {
            throw new CloudException(DescribeError(error));
        }

        string? userCode = CloudHttp.Str(json, "user_code"); // 用户验证码
        string? uri = CloudHttp.Str(json, "verification_uri"); // 验证网址
        string? deviceCode = CloudHttp.Str(json, "device_code"); // 设备码
        if (userCode == null || uri == null || deviceCode == null)
        {
            throw new CloudException("GitHub 返回的登录信息不完整，请稍后重试。");
        }

        int interval = (int)(CloudHttp.Int(json, "interval") ?? 5); // 轮询间隔
        int expiresIn = (int)(CloudHttp.Int(json, "expires_in") ?? 900); // 有效期
        DeviceCodeInfo device = new(userCode, uri, deviceCode, interval, expiresIn); // 设备码信息
        return new LoginStartResult(false, $"请打开 {uri} 并输入验证码 {userCode}。", device);
    }

    /// <summary>轮询直到用户在网页确认，返回 access token。</summary>
    /// <param name="clientId">GitHub App 的 Client ID。</param>
    /// <param name="deviceCode">设备码。</param>
    /// <param name="interval">起始轮询间隔（秒）。</param>
    /// <param name="expiresIn">设备码有效期（秒）。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>access token（不要写日志）。</returns>
    public async Task<string> PollAsync(string? clientId, string deviceCode, int interval, int expiresIn, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new CloudException("需要配置：还没注册 GitHub App，暂时不能登录 GitHub。");
        }

        CurrentInterval = Math.Max(1, interval);
        double waited = 0; // 已等待的“名义秒数”（不受缩放影响）
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(CurrentInterval * _waitScale), token).ConfigureAwait(false);
            waited += CurrentInterval;
            if (waited > expiresIn)
            {
                throw new CloudException("验证码已过期，请重新点击登录。");
            }

            Dictionary<string, string> form = new()
            {
                ["client_id"] = clientId.Trim(),
                ["device_code"] = deviceCode,
                ["grant_type"] = GrantType,
            }; // 表单
            JsonObject json = await PostFormAsync("/login/oauth/access_token", form, token).ConfigureAwait(false); // 返回的 JSON
            string? accessToken = CloudHttp.Str(json, "access_token"); // 成功时的 token
            if (!string.IsNullOrEmpty(accessToken))
            {
                return accessToken;
            }

            string error = CloudHttp.Str(json, "error") ?? string.Empty; // 错误码
            if (error == "authorization_pending")
            {
                continue;
            }

            if (error == "slow_down")
            {
                long? serverInterval = CloudHttp.Int(json, "interval"); // 服务器给的新间隔
                CurrentInterval = serverInterval is > 0 ? (int)serverInterval.Value : CurrentInterval + 5;
                continue;
            }

            throw new CloudException(DescribeError(error));
        }
    }

    /// <summary>把 GitHub 的错误码翻成中文。</summary>
    /// <param name="error">错误码。</param>
    /// <returns>中文说明。</returns>
    private static string DescribeError(string error)
    {
        return error switch
        {
            "expired_token" => "验证码已过期，请重新点击登录。",
            "access_denied" => "你在 GitHub 页面上取消了授权，登录已中止。",
            "device_flow_disabled" => "这个 GitHub App 没有开启设备码登录，请在 App 设置里勾选 Enable Device Flow。",
            "incorrect_client_credentials" => "GitHub App 的 Client ID 不正确，请检查配置。",
            "incorrect_device_code" => "登录凭据无效，请重新点击登录。",
            _ => "GitHub 登录失败（" + error + "），请稍后重试。",
        };
    }

    /// <summary>以表单 POST 到网页基址下的路径，返回 JSON 对象（GitHub 的错误也在 JSON 里）。</summary>
    /// <param name="path">路径。</param>
    /// <param name="form">表单字段。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>JSON 对象。</returns>
    private async Task<JsonObject> PostFormAsync(string path, Dictionary<string, string> form, CancellationToken token)
    {
        HttpRequestMessage request = CloudHttp.CreateRequest(HttpMethod.Post, _webBase + path, UserAgent, "application/json"); // 请求
        request.Content = new FormUrlEncodedContent(form);
        using HttpResponseMessage response = await CloudHttp.SendAsync(
            _http, request, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false); // 响应
        string body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false); // 正文
        try
        {
            return CloudHttp.ParseObject(body);
        }
        catch (CloudException) when (!response.IsSuccessStatusCode)
        {
            throw await CloudHttp.DescribeAsync(response, "GitHub 登录", token).ConfigureAwait(false);
        }
    }
}
