using OpenFindBearings.Admin.Helpers;

namespace OpenFindBearings.Admin.Services;

/// <summary>
/// 站点品牌信息的内存快照（单例）。
/// 由后台刷新服务定时从 API 的匿名配置端点拉取并写入，视图同步读取，
/// 使侧栏、页脚、浏览器标题等品牌口径统一来自后台"系统配置 - 站点信息"，
/// 无需重启或重新部署即可跟随后台设置变更。
/// </summary>
public sealed class SiteBrandingHolder
{
    private volatile string? _siteName;
    private volatile string? _siteDescription;

    /// <summary>当前站点名（来自 API 配置），为空表示尚未取到。</summary>
    public string? SiteName => _siteName;

    /// <summary>当前站点描述（来自 API 配置），可为空。</summary>
    public string? SiteDescription => _siteDescription;

    /// <summary>是否已成功取到站点名。</summary>
    public bool HasValue => !string.IsNullOrWhiteSpace(_siteName);

    /// <summary>
    /// 用最新拉取结果覆盖快照；仅接受非空站点名，避免 API 暂时返回空时把品牌刷没。
    /// </summary>
    public void Update(string? siteName, string? siteDescription)
    {
        if (!string.IsNullOrWhiteSpace(siteName))
            _siteName = siteName.Trim();
        _siteDescription = string.IsNullOrWhiteSpace(siteDescription) ? null : siteDescription.Trim();
    }
}

/// <summary>
/// 站点品牌刷新后台服务：启动即拉一次，此后按固定间隔刷新，
/// 数据源为 API 的 /api/mobile/config（匿名端点，返回 SystemConfigs 中的 SiteName/SiteDescription）。
/// 取数失败仅记录日志、保留上一次快照，不阻断 Admin 运行。
/// </summary>
public sealed class SiteBrandingRefreshService : BackgroundService
{
    private readonly IHttpClientFactory _factory;
    private readonly IConfiguration _config;
    private readonly SiteBrandingHolder _holder;
    private readonly ILogger<SiteBrandingRefreshService> _logger;
    private readonly TimeSpan _interval = TimeSpan.FromMinutes(5);

    public SiteBrandingRefreshService(
        IHttpClientFactory factory,
        IConfiguration config,
        SiteBrandingHolder holder,
        ILogger<SiteBrandingRefreshService> logger)
    {
        _factory = factory;
        _config = config;
        _holder = holder;
        _logger = logger;
    }

    /// <summary>
    /// 周期刷新循环：先立即拉取一次，再每隔 5 分钟刷新，随宿主停机一起取消。
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 启动瞬间 API 可能尚未就绪，先给一个短延迟再首次拉取，避免开局即失败
        await SafeDelayAsync(TimeSpan.FromSeconds(3), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshOnceAsync(stoppingToken);
            await SafeDelayAsync(_interval, stoppingToken);
        }
    }

    /// <summary>
    /// 拉取一次站点配置并写入快照；任何异常都被吞掉并记日志，保留旧值。
    /// </summary>
    private async Task RefreshOnceAsync(CancellationToken ct)
    {
        try
        {
            var apiBase = ApiUrlResolver.Api(_config);
            var client = _factory.CreateClient("BrandingClient");
            var resp = await client.GetAsync($"{apiBase}/api/mobile/config", ct);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("拉取站点品牌失败，状态码 {Status}", (int)resp.StatusCode);
                return;
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != System.Text.Json.JsonValueKind.Object)
                return;

            var siteName = data.TryGetProperty("siteName", out var sn) ? sn.GetString() : null;
            var siteDesc = data.TryGetProperty("siteDescription", out var sd) ? sd.GetString() : null;
            _holder.Update(siteName, siteDesc);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "拉取站点品牌异常，保留上一次快照");
        }
    }

    /// <summary>
    /// 可取消的延时，主机停机时立即返回。
    /// </summary>
    private static async Task SafeDelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); }
        catch (OperationCanceledException) { }
    }
}