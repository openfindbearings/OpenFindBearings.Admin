using OpenFindBearings.Admin.Authorization;
using OpenFindBearings.Admin.Helpers;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenFindBearings.Admin.Models.DTOs;

namespace OpenFindBearings.Admin.Controllers;

/// <summary>
/// 商户证照材料审核（v2.7.0 由"营业执照审核"LicenseController 泛化改名）。
/// 只承载入驻后的材料变更队列（换证/补授权书/厂房照）；
/// 随入驻申请提交的材料在"入驻申请审批"抽屉内级联审，不进本队列。
/// </summary>
[Authorize]
[PanelPermission("merchant.verify")]
public class DocumentController : Controller
{
    private readonly IHttpClientFactory _factory;
    private readonly IConfiguration _config;
    private readonly ILogger<DocumentController> _logger;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public DocumentController(IHttpClientFactory factory, IConfiguration config, ILogger<DocumentController> logger)
    {
        _factory = factory;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// 待审核证照材料列表（分页）
    /// </summary>
    public async Task<IActionResult> Index(int page = 1, int pageSize = 20)
    {
        var apiBase = ApiUrlResolver.Api(_config);
        var client = _factory.CreateClient("ApiClient");
        // 改动说明（2026-11-30）：分页钳制；异常不再静默，页面显式提示
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var url = $"{apiBase}/api/admin/documents/pending?page={page}&pageSize={pageSize}";
        try
        {
            var resp = await client.GetAsync(url);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                var apiResp = JsonSerializer.Deserialize<ApiResponse<PagedData<DocumentItemDto>>>(json, JsonOpts);
                ViewBag.Items = apiResp?.Data?.Items ?? [];
                ViewBag.TotalCount = apiResp?.Data?.TotalCount ?? 0;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载待审证照失败");
            ViewBag.Error = "加载待审证照失败，请稍后重试";
        }
        ViewBag.Page = page;
        ViewBag.PageSize = pageSize;
        return View();
    }

    /// <summary>
    /// 通过单条材料审核（不自动认证——认证由"入驻申请审批"页 verify 按材料矩阵口径判定）
    /// </summary>
    [PanelPermission("merchant.verify")]
    [HttpPost]
    public async Task<IActionResult> Approve(string id)
    {
        var apiBase = ApiUrlResolver.Api(_config);
        var client = _factory.CreateClient("ApiClient");
        try
        {
            var resp = await client.PostAsync($"{apiBase}/api/admin/documents/{id}/approve", null);
            TempData[resp.IsSuccessStatusCode ? "Success" : "Error"] = resp.IsSuccessStatusCode ? "材料已通过" : $"操作失败: {resp.StatusCode}";
        }
        catch (Exception ex)
        {
            TempData["Error"] = $"操作失败: {ex.Message}";
        }
        return RedirectToAction("Index");
    }

    /// <summary>
    /// 拒绝单条材料审核（携带理由回传商户端）
    /// </summary>
    [PanelPermission("merchant.verify")]
    [HttpPost]
    public async Task<IActionResult> Reject(string id, string? reason)
    {
        // 改动说明（2026-12-09 审核原因统一）：拒绝是商户端可见的对外不利处置，原因必填（后端兜底，去掉空值默认文案）
        if (string.IsNullOrWhiteSpace(reason))
        {
            TempData["Error"] = "请填写拒绝原因";
            return RedirectToAction("Index");
        }
        var apiBase = ApiUrlResolver.Api(_config);
        var client = _factory.CreateClient("ApiClient");
        try
        {
            // 原有说明保留：随表单提交理由，商户端可见具体驳回原因
            var content = new StringContent(
                JsonSerializer.Serialize(new { reason = reason.Trim() }),
                System.Text.Encoding.UTF8, "application/json");
            var resp = await client.PostAsync($"{apiBase}/api/admin/documents/{id}/reject", content);
            TempData[resp.IsSuccessStatusCode ? "Success" : "Error"] = resp.IsSuccessStatusCode ? "已拒绝" : $"操作失败: {resp.StatusCode}";
        }
        catch (Exception ex)
        {
            TempData["Error"] = $"操作失败: {ex.Message}";
        }
        return RedirectToAction("Index");
    }
}