namespace AirLite.Gui.Cloud;

/// <summary>Guard 小请求的结果。</summary>
/// <param name="Status">HTTP 状态码。</param>
/// <param name="Location">重定向地址（没有跳转为 null）。</param>
/// <param name="Text">正文文本。</param>
public sealed record GuardFetchResult(int Status, string? Location, string Text);

/// <summary>Guard 下载中的一次进度。</summary>
/// <param name="BytesDone">已下载字节。</param>
/// <param name="BytesTotal">总字节，未知为 0。</param>
public sealed record GuardDownloadTick(long BytesDone, long BytesTotal);

/// <summary>
/// 更新的路线二和三：让不受 WFP 限制的 Guard 服务去 GitHub 取东西（控制台自己只能走本机代理）。
/// viaNode=false 是 Guard 直连；viaNode=true 是 Guard 临时开一条经合格订阅节点的隔离线路再取（系统代理没开、直连又被墙时的最后办法）。
/// 真实实现走命名管道（GuardUpdateChannel），测试里用假实现。
/// </summary>
public interface IGuardUpdateChannel
{
    /// <summary>让 Guard 取一段小文本（版本跳转、校验文件、发布说明）。</summary>
    /// <param name="url">地址。</param>
    /// <param name="follow">是否跟随重定向。</param>
    /// <param name="viaNode">true = 经订阅节点的临时线路，false = Guard 直连。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>状态码、跳转地址和正文；Guard 连不上目标时抛 <see cref="CloudException"/>，消息是带域名的中文原因。</returns>
    Task<GuardFetchResult> FetchAsync(string url, bool follow, bool viaNode, CancellationToken token);

    /// <summary>让 Guard 下载安装包并核对 SHA-256，下完返回 Guard 那边的文件路径。取消时负责通知 Guard 清理。</summary>
    /// <param name="url">安装包地址。</param>
    /// <param name="name">安装包文件名。</param>
    /// <param name="sha256">期望哈希。</param>
    /// <param name="maxBytes">大小上限。</param>
    /// <param name="viaNode">true = 经订阅节点的临时线路，false = Guard 直连。</param>
    /// <param name="progress">进度，可为 null。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>Guard 已核对过的安装包路径；失败抛 <see cref="CloudException"/>。</returns>
    Task<string> DownloadAsync(string url, string name, string sha256, long maxBytes, bool viaNode, IProgress<GuardDownloadTick>? progress, CancellationToken token);
}
