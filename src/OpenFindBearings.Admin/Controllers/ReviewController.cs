using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenFindBearings.Admin.Authorization;
using OpenFindBearings.Admin.Helpers;

namespace OpenFindBearings.Admin.Controllers;

/// <summary>
/// 评价管理（v1.0.0 评价系统）：评价审核队列、举报处理、敏感词词库维护。
/// 全部动作代理业务 API 的 /api/admin/reviews、/api/admin/review-reports、
/// /api/admin/sensitive-words 端点，权限键 review.manage。
/// </summary>
[Authorize]
[PanelPermission("review.manage")]
public class ReviewController : Controller
{
    private readonly IHttpClientFactory _factory;
    private readonly IConfiguration _config;
    private readonly ILogger<ReviewController> _logger;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    /// <summary>注入 HttpClient 工厂、配置与日志</summary>
    public ReviewController(IHttpClientFactory factory, IConfiguration config, ILogger<ReviewController> logger)
    {
        _factory = factory;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// 评价列表：按状态筛选（默认待审）、可按商家过滤；同时加载举报队列摘要
    /// </summary>
    public async Task<IActionResult> Index(int? status = 1, Guid? merchantId = null, int page = 1, int pageSize = 20)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var apiBase = ApiUrlResolver.Api(_config);
        var client = _factory.CreateClient("ApiClient");

        var query = $"?page={page}&pageSize={pageSize}";
        if (status.HasValue) query += $"&status={status.Value}";
        if (merchantId.HasValue) query += $"&merchantId={merchantId.Value}";

        try
        {
            var resp = await client.GetAsync($"{apiBase}/api/admin/reviews{query}");
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var data))
                {
                    ViewBag.Items = JsonSerializer.Deserialize<ReviewListPage>(data.GetRawText(), JsonOpts)?.Items ?? new();
                    ViewBag.Total = JsonSerializer.Deserialize<ReviewListPage>(data.GetRawText(), JsonOpts)?.Total ?? 0;
                }
            }
            else
            {
                ViewBag.Error = $"获取评价失败: HTTP {(int)resp.StatusCode}";
            }

            // 举报队列（待处理）
            var reportResp = await client.GetAsync($"{apiBase}/api/admin/review-reports?status=1&page=1&pageSize=20");
            if (reportResp.IsSuccessStatusCode)
            {
                var rj = await reportResp.Content.ReadAsStringAsync();
                var rdoc = JsonDocument.Parse(rj);
                if (rdoc.RootElement.TryGetProperty("data", out var rd))
                {
                    ViewBag.Reports = JsonSerializer.Deserialize<ReportListPage>(rd.GetRawText(), JsonOpts)?.Items ?? new();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "获取评价列表失败");
            ViewBag.Error = "服务暂不可用，请稍后重试";
        }

        ViewBag.Status = status;
        ViewBag.MerchantId = merchantId;
        ViewBag.Page = page;
        ViewBag.PageSize = pageSize;
        return View();
    }

    /// <summary>评价处置：approve / reject / hide / remove</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Moderate(Guid id, int action, string? reason, int? status, int page, Guid? merchantId = null)
    {
        // 改动说明（2026-12-09 审核原因统一）：驳回(2)/隐藏(3)/删除(4) 均为对外不利处置，原因必填（后端兜底）
        if (action >= 2 && action <= 4 && string.IsNullOrWhiteSpace(reason))
        {
            TempData["Error"] = "请填写处置原因（驳回/隐藏/删除）";
            return RedirectToAction(nameof(Index), new { status, merchantId, page = Math.Max(1, page) });
        }
        var apiBase = ApiUrlResolver.Api(_config);
        var client = _factory.CreateClient("ApiClient");
        var body = JsonSerializer.Serialize(new { action, reason });
        var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");

        var resp = await client.PostAsync($"{apiBase}/api/admin/reviews/{id}/moderate", content);
        if (resp.IsSuccessStatusCode)
        {
            TempData["Success"] = "已处理";
        }
        else
        {
            var text = await resp.Content.ReadAsStringAsync();
            TempData["Error"] = ApiErrorText(text) ?? "处理失败";
        }

        return RedirectToAction(nameof(Index), new { status, merchantId, page = Math.Max(1, page) });
    }

    /// <summary>处理举报：upheld=true 成立（同时隐藏评价）</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> HandleReport(Guid id, bool upheld, int? status, int page)
    {
        var apiBase = ApiUrlResolver.Api(_config);
        var client = _factory.CreateClient("ApiClient");
        var body = JsonSerializer.Serialize(new { upheld });
        var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");

        var resp = await client.PostAsync($"{apiBase}/api/admin/review-reports/{id}/handle", content);
        if (resp.IsSuccessStatusCode)
        {
            TempData["Success"] = "举报已处理";
        }
        else
        {
            var text = await resp.Content.ReadAsStringAsync();
            TempData["Error"] = ApiErrorText(text) ?? "处理失败";
        }

        return RedirectToAction(nameof(Index), new { status, page = Math.Max(1, page) });
    }

    /// <summary>
    /// 敏感词词库：分页查询与筛选（增删改能力随管理界面一并提供）
    /// </summary>
    public async Task<IActionResult> SensitiveWords(int? level = null, string? keyword = null, bool? enabled = null, int page = 1, int pageSize = 50)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var apiBase = ApiUrlResolver.Api(_config);
        var client = _factory.CreateClient("ApiClient");

        var query = $"?page={page}&pageSize={pageSize}";
        if (level.HasValue) query += $"&level={level.Value}";
        if (enabled.HasValue) query += $"&enabled={enabled.Value}";
        if (!string.IsNullOrWhiteSpace(keyword)) query += $"&keyword={Uri.EscapeDataString(keyword)}";

        try
        {
            var resp = await client.GetAsync($"{apiBase}/api/admin/sensitive-words{query}");
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var data))
                {
                    ViewBag.Items = JsonSerializer.Deserialize<SensitiveWordListPage>(data.GetRawText(), JsonOpts)?.Items ?? new();
                    ViewBag.Total = JsonSerializer.Deserialize<SensitiveWordListPage>(data.GetRawText(), JsonOpts)?.Total ?? 0;
                }
            }
            else
            {
                ViewBag.Error = $"获取词库失败: HTTP {(int)resp.StatusCode}";
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "获取敏感词失败");
            ViewBag.Error = "服务暂不可用，请稍后重试";
        }

        ViewBag.Level = level;
        ViewBag.Keyword = keyword;
        ViewBag.Enabled = enabled;
        ViewBag.Page = page;
        ViewBag.PageSize = pageSize;
        return View();
    }

    /// <summary>从 API 错误体里取可读文案（title/detail/message）</summary>
    private static string? ApiErrorText(string text)
    {
        try
        {
            var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            foreach (var key in new[] { "message", "detail", "title" })
            {
                if (root.TryGetProperty(key, out var v) && !string.IsNullOrWhiteSpace(v.GetString()))
                    return v.GetString();
            }
        }
        catch { }
        return null;
    }

    /// <summary>评价分页响应</summary>
    public sealed class ReviewListPage
    {
        /// <summary>评价项</summary>
        public List<ReviewItem> Items { get; set; } = new();
        /// <summary>总数</summary>
        public int Total { get; set; }
    }

    /// <summary>评价项</summary>
    public sealed class ReviewItem
    {
        /// <summary>标识</summary>
        public Guid Id { get; set; }
        /// <summary>商家</summary>
        public Guid MerchantId { get; set; }
        /// <summary>商家名</summary>
        public string? MerchantName { get; set; }
        /// <summary>评分</summary>
        public int Rating { get; set; }
        /// <summary>标签</summary>
        public List<string> Tags { get; set; } = new();
        /// <summary>正文</summary>
        public string? Content { get; set; }
        /// <summary>评价人展示名</summary>
        public string? ReviewerDisplayName { get; set; }
        /// <summary>状态</summary>
        public int Status { get; set; }
        /// <summary>驳回原因</summary>
        public string? RejectReason { get; set; }
        /// <summary>发布时间</summary>
        public DateTime? PublishedAt { get; set; }
        /// <summary>创建时间</summary>
        public DateTime CreatedAt { get; set; }
    }

    /// <summary>举报分页响应</summary>
    public sealed class ReportListPage
    {
        /// <summary>举报项</summary>
        public List<ReportItem> Items { get; set; } = new();
        /// <summary>总数</summary>
        public int Total { get; set; }
    }

    /// <summary>举报项</summary>
    public sealed class ReportItem
    {
        /// <summary>标识</summary>
        public Guid Id { get; set; }
        /// <summary>被举报评价</summary>
        public Guid ReviewId { get; set; }
        /// <summary>评价正文</summary>
        public string? ReviewContent { get; set; }
        /// <summary>评价状态</summary>
        public int ReviewStatus { get; set; }
        /// <summary>举报类型</summary>
        public int ReasonType { get; set; }
        /// <summary>说明</summary>
        public string? Reason { get; set; }
        /// <summary>创建时间</summary>
        public DateTime CreatedAt { get; set; }
    }

    /// <summary>词库分页响应</summary>
    public sealed class SensitiveWordListPage
    {
        /// <summary>词条</summary>
        public List<SensitiveWordItem> Items { get; set; } = new();
        /// <summary>总数</summary>
        public int Total { get; set; }
    }

    /// <summary>词条项</summary>
    public sealed class SensitiveWordItem
    {
        /// <summary>标识</summary>
        public Guid Id { get; set; }
        /// <summary>词条</summary>
        public string Word { get; set; } = string.Empty;
        /// <summary>级别</summary>
        public int Level { get; set; }
        /// <summary>分类</summary>
        public string Category { get; set; } = string.Empty;
        /// <summary>启用</summary>
        public bool Enabled { get; set; }
        /// <summary>备注</summary>
        public string? Remark { get; set; }
        /// <summary>创建时间</summary>
        public DateTime CreatedAt { get; set; }
    }
}