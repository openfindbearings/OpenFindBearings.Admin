using OpenFindBearings.Admin.Authorization;
using OpenFindBearings.Admin.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenFindBearings.Admin.Models.DTOs;
using OpenFindBearings.Admin.Services;
using System.Text.Json;

namespace OpenFindBearings.Admin.Controllers;

/// <summary>
/// 系统配置管理控制器，代理 API /api/admin/config 端点
/// </summary>
[Authorize]
[PanelPermission("system.view")]
public class ConfigController : Controller
{
    private readonly IHttpClientFactory _factory;
    private readonly IConfiguration _config;
    private readonly ILogger<ConfigController> _logger;

    public ConfigController(IHttpClientFactory factory, IConfiguration config, ILogger<ConfigController> logger)
    {
        _factory = factory;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// 配置列表页，按 Group 分组以 tab 页签展示（v1.28.0：末位 tab 为积分赚分规则，
    /// 原独立"积分任务"页并入；规则拉取失败不阻塞配置 tab，单独提示；
    /// v2.6.0 M3 追加"商家任务"tab——集体任务定义管理）
    /// </summary>
    public async Task<IActionResult> Index()
    {
        var apiBase = ApiUrlResolver.Api(_config);
        var client = _factory.CreateClient("ApiClient");
        await LoadPointRulesAsync(client, apiBase);
        // 改动说明（v2.12.0 等级玩法）：段位档位表 tab（阈值/段位名/升档礼/启停，实时生效）
        await LoadPointLevelsAsync(client, apiBase);
        await LoadMerchantTasksAsync(client, apiBase);
        // 改动说明（v2.22.0 菜单收敛）：勋章目录自独立页并入本页最后一个 tab
        await LoadAchievementsAsync(client, apiBase);
        try
        {
            var resp = await client.GetAsync($"{apiBase}/api/admin/config");
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                var doc = JsonDocument.Parse(json);
                // ApiResponse 包装结构：{ success, data: [...] }
                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    var items = JsonSerializer.Deserialize<List<SystemConfigDto>>(data.GetRawText(),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
                    // 按 Group 分组排序
                     ViewBag.Items = items;
                     ViewBag.GroupedItems = items
                         .GroupBy(i => i.Group)
                         .OrderBy(g => g.Key)
                         .ToList();
                     return View();
                 }
             }

             // 改动说明：原实现在非 2xx 响应时静默返回空列表，页面显示"暂无配置数据"，
             //           运维无法区分"API 不可用/无权限"与"配置表为空"，难以定位问题
             _logger.LogWarning("获取系统配置返回非成功状态: {StatusCode}", (int)resp.StatusCode);
             TempData["Error"] = $"获取配置失败: HTTP {(int)resp.StatusCode} {resp.StatusCode}";
         }
         catch (Exception ex)
         {
             _logger.LogWarning(ex, "获取系统配置失败");
             TempData["Error"] = $"获取配置失败: {ex.Message}";
         }
         return View();
    }

    /// <summary>
    /// 拉取勋章目录供"勋章管理"tab 渲染（v2.22.0 自 AchievementController.Index 迁入）。
    /// 失败不阻塞配置页，仅记录告警并置空列表。
    /// </summary>
    private async Task LoadAchievementsAsync(HttpClient client, string apiBase)
    {
        ViewBag.Achievements = new List<AchievementRowVm>();
        try
        {
            var resp = await client.GetAsync($"{apiBase}/api/admin/achievements");
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("获取成就目录返回非成功状态: {StatusCode}", (int)resp.StatusCode);
                return;
            }

            var body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var d) || d.ValueKind != JsonValueKind.Array)
                return;

            ViewBag.Achievements = d.EnumerateArray().Select(x => new AchievementRowVm
            {
                Id = x.GetProperty("id").GetGuid(),
                Key = x.GetProperty("key").GetString() ?? "",
                Name = x.GetProperty("name").GetString() ?? "",
                Description = x.GetProperty("description").GetString() ?? "",
                Scope = x.GetProperty("scope").GetInt32(),
                Category = x.GetProperty("category").GetString() ?? "",
                MetricKey = x.GetProperty("metricKey").GetString() ?? "",
                ProgressTarget = x.GetProperty("progressTarget").GetInt32(),
                MetaPoints = x.GetProperty("metaPoints").GetInt32(),
                TitleReward = x.TryGetProperty("titleReward", out var tr) && tr.ValueKind == JsonValueKind.String ? tr.GetString() : null,
                ImageKey = x.TryGetProperty("imageKey", out var ik) && ik.ValueKind == JsonValueKind.String ? ik.GetString() : null,
                Rare = x.GetProperty("rare").GetBoolean(),
                Hidden = x.GetProperty("hidden").GetBoolean(),
                Enabled = x.GetProperty("enabled").GetBoolean()
            }).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "获取成就目录失败");
        }
    }

    /// <summary>
    /// 拉取积分赚分规则供"积分任务"tab 渲染（v1.28.0 自 PointsController.Index 迁入）
    /// </summary>
    private async Task LoadPointRulesAsync(HttpClient client, string apiBase)
    {
        try
        {
            var resp = await client.GetAsync($"{apiBase}/api/admin/points/rules");
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    ViewBag.PointRules = JsonSerializer.Deserialize<List<PointRuleDto>>(data.GetRawText(),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
                    return;
                }
            }
            _logger.LogWarning("获取积分规则返回非成功状态: {StatusCode}", (int)resp.StatusCode);
        }
        catch (Exception ex)
        {
            // 规则拉取失败仅影响积分 tab，不阻塞配置管理主功能
            _logger.LogWarning(ex, "获取积分规则失败");
        }
        ViewBag.PointRules = new List<PointRuleDto>();
    }

    /// <summary>
    /// 拉取段位档位表供"等级段位"tab 渲染（v2.12.0 等级玩法；失败不阻塞其他 tab）
    /// </summary>
    private async Task LoadPointLevelsAsync(HttpClient client, string apiBase)
    {
        try
        {
            var resp = await client.GetAsync($"{apiBase}/api/admin/points/levels");
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    ViewBag.PointLevels = JsonSerializer.Deserialize<List<PointLevelDto>>(data.GetRawText(),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
                    return;
                }
            }
            _logger.LogWarning("获取段位档位返回非成功状态: {StatusCode}", (int)resp.StatusCode);
        }
        catch (Exception ex)
        {
            // 档位拉取失败仅影响等级段位 tab，不阻塞配置管理主功能
            _logger.LogWarning(ex, "获取段位档位失败");
        }
        ViewBag.PointLevels = new List<PointLevelDto>();
    }

    /// <summary>
    /// 拉取商家集体任务定义供"商家任务"tab 渲染（v2.6.0 M3；失败不阻塞其他 tab）
    /// </summary>
    private async Task LoadMerchantTasksAsync(HttpClient client, string apiBase)
    {
        try
        {
            var resp = await client.GetAsync($"{apiBase}/api/admin/points/merchant-tasks");
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    ViewBag.MerchantTasks = JsonSerializer.Deserialize<List<MerchantTaskDto>>(data.GetRawText(),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
                    return;
                }
            }
            _logger.LogWarning("获取商家集体任务返回非成功状态: {StatusCode}", (int)resp.StatusCode);
        }
        catch (Exception ex)
        {
            // 任务定义拉取失败仅影响商家任务 tab，不阻塞配置管理主功能
            _logger.LogWarning(ex, "获取商家集体任务失败");
        }
        ViewBag.MerchantTasks = new List<MerchantTaskDto>();
    }

    /// <summary>
    /// 更新配置值（v1.28.0：接收 tab 参数，回跳后停留在原页签）
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [PanelPermission("system.manage")]
    public async Task<IActionResult> Update(string key, string value, string? tab)
    {
        // 改动说明（2026-11-30 安全加固）：key 直接拼 URL，可 ../ 穿越到其它端点；限定字符集
        if (string.IsNullOrWhiteSpace(key) || !System.Text.RegularExpressions.Regex.IsMatch(key, @"^[A-Za-z0-9._:-]{1,100}$"))
        {
            TempData["Error"] = "非法的配置键";
            return RedirectToAction(nameof(Index), new { tab });
        }

        var apiBase = ApiUrlResolver.Api(_config);
        var client = _factory.CreateClient("ApiClient");
        try
        {
            var resp = await client.PutAsJsonAsync($"{apiBase}/api/admin/config/{key}", new { value });
            if (resp.IsSuccessStatusCode)
            {
                // 价格配置变更后失效本地缓存，使新值 5 分钟内生效（不必等 TTL）
                if (key.StartsWith("Price.", StringComparison.OrdinalIgnoreCase))
                    PriceConfigService.Invalidate();
                TempData["Success"] = "配置已更新";
            }
            else
            {
                TempData["Error"] = $"更新失败: {resp.StatusCode}";
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "更新配置失败: {Key}", key);
            TempData["Error"] = $"更新失败: {ex.Message}";
        }
        // v1.28.0：回跳保留当前页签
        return RedirectToAction("Index", new { tab });
    }
}
