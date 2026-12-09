using System.Text.Json;
using OpenFindBearings.Admin.Helpers;
using System.Text.Json.Serialization;
using OpenFindBearings.Admin.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenFindBearings.Admin.Models.DTOs;

namespace OpenFindBearings.Admin.Controllers;

/// <summary>
/// 商品审核控制器（v2.15.0）：商家上架商品的人工审核出口。
/// 待审列表服务端渲染（对齐入驻审批/纠错审核页），通过/驳回由浏览器调用
/// Program.cs 注册的代理端点 /api/proxy/merchant-bearings/... 完成。
/// 权限 merchant.verify（与入驻审批同口径）。
/// </summary>
[Authorize]
[PanelPermission("merchant.verify")]
public class MerchantBearingReviewController : Controller
{
    private readonly IHttpClientFactory _factory;
    private readonly IConfiguration _config;
    private readonly ILogger<MerchantBearingReviewController> _logger;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public MerchantBearingReviewController(IHttpClientFactory factory, IConfiguration config, ILogger<MerchantBearingReviewController> logger)
    {
        _factory = factory;
        _config = config;
        _logger = logger;
    }

    /// <summary>API 基址配置（与各控制器同口径）</summary>
    private string ApiBase() => ApiUrlResolver.Api(_config);

    /// <summary>
    /// 待审核商品列表页：拉取 API /api/admin/merchant-bearings/pending，服务端渲染首屏与分页。
    /// API 不可达时降级空表并提示，不阻断页面。
    /// </summary>
    public async Task<IActionResult> Index(int page = 1, int pageSize = 20)
    {
        var client = _factory.CreateClient("ApiClient");
        var url = $"{ApiBase()}/api/admin/merchant-bearings/pending?page={page}&pageSize={pageSize}";
        try
        {
            var resp = await client.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("待审核商品 API 请求失败: {Status}", resp.StatusCode);
                ViewBag.Error = "无法获取待审核商品列表";
            }
            else
            {
                var json = await resp.Content.ReadAsStringAsync();
                var apiResp = JsonSerializer.Deserialize<ApiResponse<PagedData<PendingMerchantBearingRowDto>>>(json, JsonOpts);
                var items = apiResp?.Data?.Items ?? [];
                // 改动说明（2026-12-09 商品审核主数据比对）：按型号查库中已存在的轴承条数，
                // 供管理员判断该上架是否与主数据重复；单行查询失败不影响列表
                foreach (var row in items)
                {
                    var partNumber = row.Bearing?.PartNumber;
                    if (string.IsNullOrWhiteSpace(partNumber)) continue;
                    try
                    {
                        var lookupUrl = $"{ApiBase()}/api/bearings/search?PartNumber={Uri.EscapeDataString(partNumber)}&PageSize=1";
                        var lr = await client.GetAsync(lookupUrl);
                        if (lr.IsSuccessStatusCode)
                        {
                            var lj = await lr.Content.ReadAsStringAsync();
                            var lrData = JsonSerializer.Deserialize<ApiResponse<PagedData<JsonElement>>>(lj, JsonOpts);
                            row.MatchCount = lrData?.Data?.TotalCount ?? 0;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "主数据比对查询失败: {PartNumber}", partNumber);
                    }
                }
                ViewBag.Items = items;
                ViewBag.TotalCount = apiResp?.Data?.TotalCount ?? 0;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取待审核商品列表异常");
            ViewBag.Error = "连接 API 服务异常";
        }

        ViewBag.Page = page;
        ViewBag.PageSize = pageSize;
        return View();
    }
}

/// <summary>
/// 待审核商品行 DTO，字段对齐 API PendingMerchantBearingDto（camelCase 序列化）
/// </summary>
public class PendingMerchantBearingRowDto
{
    /// <summary>商家商品关联 ID（审核动作以此为准）</summary>
    [JsonPropertyName("id")] public Guid Id { get; set; }

    /// <summary>商家信息</summary>
    [JsonPropertyName("merchant")] public PendingMerchantRefDto? Merchant { get; set; }

    /// <summary>轴承信息</summary>
    [JsonPropertyName("bearing")] public PendingBearingRefDto? Bearing { get; set; }

    /// <summary>价格描述（商家自填）</summary>
    [JsonPropertyName("priceDescription")] public string? PriceDescription { get; set; }

    /// <summary>库存描述</summary>
    [JsonPropertyName("stockDescription")] public string? StockDescription { get; set; }

    /// <summary>最小起订量描述</summary>
    [JsonPropertyName("minOrderDescription")] public string? MinOrderDescription { get; set; }

    /// <summary>商家备注</summary>
    [JsonPropertyName("remarks")] public string? Remarks { get; set; }

    /// <summary>
    /// 商家上传的商品实拍图（v1.49.3，最多 3 张，首个为首图）
    /// 改动说明：审核页展示商家自己的图，避免只看型号主图无法判断实物与描述是否相符
    /// </summary>
    [JsonPropertyName("merchantImageUrls")] public List<string> MerchantImageUrls { get; set; } = [];

    /// <summary>提交时间（UTC，展示层转本地）</summary>
    [JsonPropertyName("createdAt")] public DateTime CreatedAt { get; set; }

    /// <summary>提交人（商家员工）</summary>
    [JsonPropertyName("submitterName")] public string? SubmitterName { get; set; }

    /// <summary>
    /// 主数据比对：库中同型号轴承条数（按型号精确匹配，供审核判断是否重复上架）；
    /// 非 API 字段，由控制器查询后填充
    /// </summary>
    public int MatchCount { get; set; }
}

/// <summary>待审核商品所属商家精简信息</summary>
public class PendingMerchantRefDto
{
    [JsonPropertyName("id")] public Guid Id { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("companyName")] public string? CompanyName { get; set; }
}

/// <summary>待审核商品对应轴承精简信息</summary>
public class PendingBearingRefDto
{
    [JsonPropertyName("partNumber")] public string? PartNumber { get; set; }
    [JsonPropertyName("oldNumber")] public string? OldNumber { get; set; }
    [JsonPropertyName("brandName")] public string? BrandName { get; set; }
    [JsonPropertyName("bearingTypeName")] public string? BearingTypeName { get; set; }
    [JsonPropertyName("innerDiameter")] public decimal InnerDiameter { get; set; }
    [JsonPropertyName("outerDiameter")] public decimal OuterDiameter { get; set; }
    [JsonPropertyName("width")] public decimal Width { get; set; }
}