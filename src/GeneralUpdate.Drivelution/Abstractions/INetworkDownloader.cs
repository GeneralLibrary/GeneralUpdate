namespace GeneralUpdate.Drivelution.Abstractions;

/// <summary>
/// 网络下载器接口：负责把驱动包从远端取回本地。
/// Network downloader abstraction: fetches driver packages to local storage.
/// </summary>
public interface INetworkDownloader
{
    /// <summary>
    /// 异步下载驱动文件（支持镜像回退与断点续传），返回本地文件完整路径。
    /// Downloads a driver file asynchronously (mirror fallback + resume support); returns the local file path.
    /// </summary>
    /// <param name="request">下载请求 / Download request</param>
    /// <param name="progress">下载进度回调（0-100）/ Download progress callback (0-100)</param>
    /// <param name="cancellationToken">取消令牌 / Cancellation token</param>
    /// <returns>本地文件路径 / Local file path</returns>
    /// <exception cref="InvalidOperationException">所有地址都下载失败时抛出 / Thrown when all URLs fail</exception>
    Task<string> DownloadAsync(
        NetworkDownloadRequest request,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 取消当前下载
    /// Cancels the current download
    /// </summary>
    void CancelDownload();
}

/// <summary>
/// 下载请求描述
/// Download request descriptor
/// </summary>
public class NetworkDownloadRequest
{
    /// <summary>
    /// 主下载地址
    /// Primary download URL
    /// </summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// 镜像地址列表（主地址失败时按顺序尝试）
    /// Mirror URLs (tried in order when the primary fails)
    /// </summary>
    public IList<string>? MirrorUrls { get; set; }

    /// <summary>
    /// 本地保存目录
    /// Local target directory
    /// </summary>
    public string TargetDirectory { get; set; } = string.Empty;

    /// <summary>
    /// 期望的 SHA256（下载完成后校验，不匹配则抛出异常）
    /// Expected SHA256 (verified after download; mismatch throws)
    /// </summary>
    public string? ExpectedSha256 { get; set; }

    /// <summary>
    /// 是否允许断点续传（默认 true）
    /// Whether resuming a partial download is allowed (default true)
    /// </summary>
    public bool Resume { get; set; } = true;

    /// <summary>
    /// 附加请求头（随主地址与镜像地址一起发送；用于 Token/BasicAuth 等鉴权场景）
    /// Extra request headers sent with the primary URL and every mirror (e.g. Bearer tokens,
    /// Basic auth credentials)
    /// </summary>
    public IDictionary<string, string>? Headers { get; set; }
}
