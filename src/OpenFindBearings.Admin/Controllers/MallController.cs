using OpenFindBearings.Admin.Authorization;
using OpenFindBearings.Admin.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using System.Text.Json;

namespace OpenFindBearings.Admin.Controllers;

/// <summary>
/// 商城目录管理控制器（v2.3.0 商城虚拟权益）：代理 API /api/admin/mall/items。
/// 列表 system.view 可见；编辑/上下架 system.manage（复用既有键，免新增权限迁移）。
/// 价格与闪购窗口实时读不缓存——改完即生效，无需发版
/// </summary>
[Authorize]
[PanelPermission("system.view")]
public class MallController : Controller
{
    private readonly IHttpClientFactory _factory;
    private readonly IConfiguration _config;
    private readonly ILogger<MallController> _logger;

    public MallController(IHttpClientFactory factory, IConfiguration config, ILogger<MallController> logger)
    {
        _factory = factory;
        _config = config;
        _logger = logger;
    }

    /// <summary>商城管理页（v2.4.0 三区：平台权益目录 / 商家挂礼待审 / 托管中礼品单）</summary>
    public async Task<IActionResult> Index()
    {
        var vm = new MallIndexVm();
        var apiBase = ApiUrlResolver.Api(_config);
        var client = _factory.CreateClient("ApiClient");
        try
        {
            var resp = await client.GetAsync($"{apiBase}/api/admin/mall/items");
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("data", out var d))
                {
                    vm.Items = d.EnumerateArray().Select(x => new MallItemRowVm
                    {
                        Id = x.GetProperty("id").GetGuid(),
                        Key = x.GetProperty("key").GetString() ?? "",
                        Name = x.GetProperty("name").GetString() ?? "",
                        Description = x.GetProperty("description").GetString() ?? "",
                        Icon = x.GetProperty("icon").GetString() ?? "",
                        // v3.0.0 商品域：kind/pointsPrice 为新字段，category/pointPrice 保留灰度回退
                        Kind = x.TryGetProperty("kind", out var kd) ? kd.GetInt32()
                            : (x.TryGetProperty("category", out var cat) ? cat.GetInt32() : 0),
                        PointsPrice = x.TryGetProperty("pointsPrice", out var psp) ? psp.GetInt32()
                            : (x.TryGetProperty("pointPrice", out var pp) ? pp.GetInt32() : 0),
                        DurationHours = NumOrNull(x, "durationHours"),
                        Stock = x.GetProperty("stock").GetInt32(),
                        SoldCount = x.GetProperty("soldCount").GetInt32(),
                        Enabled = x.GetProperty("enabled").GetBoolean(),
                        SortOrder = x.GetProperty("sortOrder").GetInt32(),
                        // 改动说明（v2.10.0 寻货置顶）：置顶对象类型透传（列表列+编辑下拉数据源）
                        TargetKind = x.TryGetProperty("targetKind", out var tk) ? tk.GetInt32() : 1
                    }).ToList();
                }
            }
            else TempData["Error"] = $"商城目录加载失败: {resp.StatusCode}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "商城目录拉取异常");
            TempData["Error"] = $"商城目录拉取失败: {ex.Message}";
        }

        return View(vm);
    }

    /// <summary>拉取并映射 API 数组载荷（失败回空表，不阻断整页——各区独立降级）</summary>
    private static async Task<List<T>> GetArrayAsync<T>(string apiBase, HttpClient client, string path, Func<JsonElement, T> map)
    {
        var list = new List<T>();
        try
        {
            var resp = await client.GetAsync(apiBase + path);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("data", out var d))
                    list.AddRange(d.EnumerateArray().Select(map));
            }
        }
        catch
        {
            // 降级空表：礼品审核/订单区无数据时给空态提示即可
        }
        return list;
    }

    /// <summary>新增平台服务商品（v3.0.0）：置顶卡/次数包等，Key 全局唯一</summary>
    [HttpPost]
    [PanelPermission("system.manage")]
    public async Task<IActionResult> Create(string key, string name, string description, string icon,
        int pointPrice, int? durationHours, int stock, int sortOrder, int targetKind = 1)
    {
        var apiBase = ApiUrlResolver.Api(_config);
        var client = _factory.CreateClient("ApiClient");
        try
        {
            var payload = new
            {
                key,
                name,
                description,
                icon,
                pointPrice,
                durationHours,
                stock,
                sortOrder,
                targetKind
            };
            var resp = await client.PostAsJsonAsync($"{apiBase}/api/admin/mall/items", payload);
            TempData[resp.IsSuccessStatusCode ? "Success" : "Error"] = resp.IsSuccessStatusCode
                ? "服务商品已创建"
                : $"创建失败: {(int)resp.StatusCode}（Key 可能已存在）";
        }
        catch (Exception ex)
        {
            TempData["Error"] = $"创建失败: {ex.Message}";
        }
        return RedirectToAction("Index");
    }

    /// <summary>编辑商品（价格/闪购窗口/库存/时长/上下架/文案/排序）</summary>
    [HttpPost]
    [PanelPermission("system.manage")]
    public async Task<IActionResult> Update(Guid id, string name, string description, string icon,
        int pointPrice,
        int? durationHours, int stock, int sortOrder, bool enabled,
        // 改动说明（v2.10.0 寻货置顶）：置顶对象类型透传 API（1=商品/2=需求）
        int targetKind = 1)
    {
        var apiBase = ApiUrlResolver.Api(_config);
        var client = _factory.CreateClient("ApiClient");
        try
        {
            var payload = new
            {
                name,
                description,
                icon,
                pointPrice,
                durationHours,
                stock,
                enabled,
                sortOrder,
                targetKind
            };
            var resp = await client.PutAsJsonAsync($"{apiBase}/api/admin/mall/items/{id}", payload);
            TempData[resp.IsSuccessStatusCode ? "Success" : "Error"] =
                resp.IsSuccessStatusCode ? "商品已保存" : $"保存失败: {resp.StatusCode}";
        }
        catch (Exception ex)
        {
            TempData["Error"] = $"保存失败: {ex.Message}";
        }
        return RedirectToAction("Index");
    }

    /// <summary>读取可空整数（缺省/null 安全）</summary>
    private static int? NumOrNull(JsonElement x, string prop) =>
        x.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : (int?)null;

    /// <summary>解析前端提交的 UTC ISO 串（空/非法返回 null）</summary>
    private static DateTime? ParseUtc(string? s) =>
        !string.IsNullOrWhiteSpace(s) &&
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
            ? dt
            : (DateTime?)null;
}

/// <summary>商城管理页视图模型（三区数据）</summary>
public class MallIndexVm
{
    /// <summary>平台权益目录行</summary>
    public List<MallItemRowVm> Items { get; set; } = new();

    /// <summary>待审商家挂礼</summary>

    /// <summary>托管中礼品单（争议退款队列）</summary>
}

/// <summary>待审挂礼行</summary>
public class MallItemRowVm
{
    public Guid Id { get; set; }
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Icon { get; set; } = "";
    public int Kind { get; set; }
    public int PointsPrice { get; set; }
    public int? DurationHours { get; set; }
    public int Stock { get; set; }
    public int SoldCount { get; set; }
    public bool Enabled { get; set; }
    public int SortOrder { get; set; }
    // 改动说明（v2.10.0 寻货置顶）：置顶对象类型（1=商品/2=需求，非置顶卡恒 1）
    public int TargetKind { get; set; } = 1;
}
