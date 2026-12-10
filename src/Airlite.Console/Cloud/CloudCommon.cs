using System.Net;
using System.Text.Json.Nodes;

namespace AirLite.Gui.Cloud;

/// <summary>
/// 云功能（更新、登录、备份）统一抛出的异常，消息是写给普通用户看的中文。
/// </summary>
public sealed class CloudException : Exception
{
    /// <summary>用中文消息创建异常。</summary>
    /// <param name="message">面向用户的中文说明。</param>
    public CloudException(string message) : base(message)
    {
    }

    /// <summary>用中文消息和内部原因创建异常。</summary>
    /// <param name="message">面向用户的中文说明。</param>
    /// <param name="inner">内部原因。</param>
    public CloudException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>
/// 云功能共用的 HTTP 小工具：建请求、发请求（网络错误转中文）、读 JSON 字段、把错误响应翻成中文。
/// </summary>
internal static class CloudHttp
{
    /// <summary>创建带 User-Agent 和 Accept 的请求。</summary>
    /// <param name="method">HTTP 方法。</param>
    /// <param name="url">完整地址。</param>
    /// <param name="userAgent">User-Agent。</param>
    /// <param name="accept">Accept 头。</param>
    /// <returns>请求消息。</returns>
    public static HttpRequestMessage CreateRequest(HttpMethod method, string url, string userAgent, string accept)
    {
        HttpRequestMessage request = new(method, url); // 请求
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        request.Headers.TryAddWithoutValidation("Accept", accept);
        return request;
    }

    /// <summary>发送请求；网络故障和超时转成中文异常，调用方取消则原样抛出取消异常。</summary>
    /// <param name="http">HttpClient。</param>
    /// <param name="request">请求（发送后会被释放）。</param>
    /// <param name="option">读取方式。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>响应，调用方负责释放。</returns>
    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient http, HttpRequestMessage request, HttpCompletionOption option, CancellationToken token)
    {
        using (request)
        {
            try
            {
                return await http.SendAsync(request, option, token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new CloudException("无法连接到 GitHub，请检查网络后重试。", ex);
            }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
            {
                throw new CloudException("连接 GitHub 超时，请稍后重试。", ex);
            }
        }
    }

    /// <summary>把 JSON 文本解析成对象；不是 JSON 对象就抛中文异常。</summary>
    /// <param name="text">JSON 文本。</param>
    /// <returns>JSON 对象。</returns>
    public static JsonObject ParseObject(string text)
    {
        try
        {
            JsonNode? node = JsonNode.Parse(text); // 解析结果
            if (node is JsonObject obj)
            {
                return obj;
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // 落到下面统一抛中文异常
        }

        throw new CloudException("GitHub 返回的内容无法识别，请稍后重试。");
    }

    /// <summary>读取对象里的字符串字段，缺失或类型不对返回 null。</summary>
    /// <param name="node">JSON 节点。</param>
    /// <param name="key">字段名。</param>
    /// <returns>字符串或 null。</returns>
    public static string? Str(JsonNode? node, string key)
    {
        if ((node as JsonObject)?[key] is JsonValue value && value.TryGetValue(out string? text))
        {
            return text;
        }

        return null;
    }

    /// <summary>读取对象里的整数字段，缺失或类型不对返回 null。</summary>
    /// <param name="node">JSON 节点。</param>
    /// <param name="key">字段名。</param>
    /// <returns>整数或 null。</returns>
    public static long? Int(JsonNode? node, string key)
    {
        if ((node as JsonObject)?[key] is JsonValue value && value.TryGetValue(out long number))
        {
            return number;
        }

        return null;
    }

    /// <summary>读取对象里的布尔字段，缺失或类型不对返回 null。</summary>
    /// <param name="node">JSON 节点。</param>
    /// <param name="key">字段名。</param>
    /// <returns>布尔值或 null。</returns>
    public static bool? Bool(JsonNode? node, string key)
    {
        if ((node as JsonObject)?[key] is JsonValue value && value.TryGetValue(out bool flag))
        {
            return flag;
        }

        return null;
    }

    /// <summary>把失败的响应翻成中文异常（限流、401、其他状态码）。</summary>
    /// <param name="response">失败的响应。</param>
    /// <param name="what">正在做的事，如“检查更新”。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>中文异常（由调用方 throw）。</returns>
    public static async Task<CloudException> DescribeAsync(HttpResponseMessage response, string what, CancellationToken token)
    {
        string body = string.Empty; // 响应正文
        try
        {
            body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            // 读不到正文就只报状态码
        }

        string? detail = null; // GitHub 给的英文说明
        try
        {
            detail = Str(JsonNode.Parse(body), "message");
        }
        catch (System.Text.Json.JsonException)
        {
            // 不是 JSON 就忽略
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            return new CloudException("GitHub 登录已失效，请重新登录。");
        }

        bool limited = response.Headers.TryGetValues("X-RateLimit-Remaining", out IEnumerable<string>? remain)
            && remain.FirstOrDefault() == "0"; // 是否触发限流
        if (limited || response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return new CloudException("GitHub 访问太频繁被临时限制，请过几分钟再试。");
        }

        string suffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : "（" + detail + "）"; // 附带原文
        return new CloudException($"{what}失败：GitHub 返回 {(int)response.StatusCode}{suffix}。");
    }

    /// <summary>去掉基址末尾的斜杠。</summary>
    /// <param name="baseUrl">基址。</param>
    /// <returns>规整后的基址。</returns>
    public static string TrimBase(string baseUrl)
    {
        return baseUrl.TrimEnd('/');
    }
}
