using OpenFindBearings.Admin.Authorization;
using OpenFindBearings.Admin.Ext;
using OpenFindBearings.Admin.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenFindBearings.Admin.Models.DTOs;

namespace OpenFindBearings.Admin.Controllers;

[Authorize]
[PanelPermission("audit.view")]
public class AuditLogController : Controller
{
    private readonly IHttpClientFactory _factory;
    private readonly IConfiguration _config;
    private readonly ILogger<AuditLogController> _logger;
    private readonly IReadOnlyList<IAdminModule> _modules;

    public AuditLogController(IHttpClientFactory factory, IConfiguration config, ILogger<AuditLogController> logger,
        IReadOnlyList<IAdminModule> modules)
    {
        _factory = factory;
        _config = config;
        _logger = logger;
        _modules = modules;
    }

    public async Task<IActionResult> Index(string source = "identity", int page = 1, int pageSize = 30)
    {
        ViewBag.Source = source;
        ViewBag.Page = page;
        ViewBag.PageSize = pageSize;
        ViewBag.Items = new List<AuditLogItemDto>();

        try
        {
            var (items, totalCount) = source switch
            {
                "identity" => await LoadIdentityLogsAsync(page, pageSize),
                "api" => await LoadApiLogsAsync(page, pageSize),
                _ => await LoadModuleLogsAsync(source, page, pageSize)
            };

            ViewBag.Items = items;
            ViewBag.TotalCount = totalCount;
            ViewBag.TotalPages = totalCount > 0 ? (int)Math.Ceiling(totalCount / (double)pageSize) : 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取审计日志失败: {Source}", source);
            // 改动说明（2026-12-09 全量测试 G19）：提示具体原因（权限边界或状态码），不再笼统写服务可能离线
            ViewBag.Error = $"审计日志获取失败：{ex.Message}";
        }

        return View();
    }

    private async Task<(List<AuditLogItemDto>, int)> LoadIdentityLogsAsync(int page, int pageSize)
    {
        var baseUrl = ApiUrlResolver.Identity(_config);
        var client = _factory.CreateClient("IdentityClient");
        // 改动说明（新认证服务迁移）：审计日志改走租户级 /api/admin/audit（返回数组，最多 500 条），
        // 在此按旧分页响应结构组装，复用既有 ParsePagedResponse 与页面渲染。
        var resp = await client.GetAsync($"{baseUrl}/api/admin/audit?take=500");

        // 改动说明（2026-12-09 全量测试 G19）：原非 2xx 一律返回空列表，页面于是显示「暂无日志」，
        //   把「没有权限」和「服务不可用」伪装成「没有数据」；现抛出带状态码的错误，由页面显式提示
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(DescribeAuditFailure("身份审计日志", resp.StatusCode));

        var json = await resp.Content.ReadAsStringAsync();
        using var source = System.Text.Json.JsonDocument.Parse(json);
        var total = source.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
            ? source.RootElement.GetArrayLength()
            : 0;
        var items = new List<object>();
        if (source.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            var skip = Math.Max(0, (page - 1) * pageSize);
            foreach (var item in source.RootElement.EnumerateArray().Skip(skip).Take(pageSize))
            {
                items.Add(new
                {
                    id = item.TryGetProperty("id", out var id) ? id.ToString() : string.Empty,
                    userId = item.TryGetProperty("actorUserId", out var actorId) && actorId.ValueKind != System.Text.Json.JsonValueKind.Null ? actorId.ToString() : null,
                    username = item.TryGetProperty("actorUserName", out var actorName) && actorName.ValueKind == System.Text.Json.JsonValueKind.String ? actorName.GetString() : null,
                    action = item.TryGetProperty("action", out var action) && action.ValueKind == System.Text.Json.JsonValueKind.String ? action.GetString() : null,
                    resourceType = item.TryGetProperty("resourceType", out var rt) && rt.ValueKind == System.Text.Json.JsonValueKind.String ? rt.GetString() : null,
                    resourceId = item.TryGetProperty("resourceId", out var rid) && rid.ValueKind == System.Text.Json.JsonValueKind.String ? rid.GetString() : null,
                    details = item.TryGetProperty("detail", out var detail) && detail.ValueKind == System.Text.Json.JsonValueKind.String ? detail.GetString() : null,
                    ipAddress = item.TryGetProperty("ipAddress", out var ip) && ip.ValueKind == System.Text.Json.JsonValueKind.String ? ip.GetString() : null,
                    createdAt = item.TryGetProperty("createdAt", out var createdAt) && createdAt.ValueKind == System.Text.Json.JsonValueKind.String ? createdAt.GetString() : null
                });
            }
        }
        var normalized = System.Text.Json.JsonSerializer.Serialize(new
        {
            success = true,
            data = new { items, totalCount = total }
        });
        return ParsePagedResponse(normalized);
    }

    private async Task<(List<AuditLogItemDto>, int)> LoadApiLogsAsync(int page, int pageSize)
    {
        var baseUrl = ApiUrlResolver.Api(_config);
        var client = _factory.CreateClient("ApiClient");
        var resp = await client.GetAsync($"{baseUrl}/api/admin/audit-logs?page={page}&pageSize={pageSize}");

        // 改动说明（2026-12-09 全量测试 G19）：同上，失败必须可见
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(DescribeAuditFailure("业务审计日志", resp.StatusCode));

        var json = await resp.Content.ReadAsStringAsync();
        return ParsePagedResponse(json);
    }

    /// <summary>
    /// 复合源：委托扩展模块加载其专属审计日志源（如外部服务），取回原始 JSON 后按统一口径解析。
    /// 改动说明（v2.18.0 通用扩展点）：骨架只内置 identity/api，其它源交模块贡献。
    /// </summary>
    private async Task<(List<AuditLogItemDto>, int)> LoadModuleLogsAsync(string source, int page, int pageSize)
    {
        foreach (var module in _modules)
        {
            var json = await module.LoadAuditLogJsonAsync(HttpContext.RequestServices, source, page, pageSize);
            if (json != null) return ParsePagedResponse(json);
        }
        return ([], 0);
    }

    /// <summary>
    /// 把审计日志接口的失败状态码翻译成可操作的中文说明。
    /// 改动说明（2026-12-09 全量测试 G19）：403 的真实含义是权限边界（身份审计要求系统租户管理员），
    /// 直接显示状态码会让运维误判为服务故障。
    /// </summary>
    private static string DescribeAuditFailure(string source, System.Net.HttpStatusCode status)
        => status == System.Net.HttpStatusCode.Forbidden
            ? $"{source}需要系统租户管理员权限（当前账号为业务租户管理员，无法查看）"
            : $"{source}接口返回 {(int)status}（{status}）";

    private (List<AuditLogItemDto>, int) ParsePagedResponse(string json)
    {
        var items = new List<AuditLogItemDto>();
        var totalCount = 0;

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("success", out var success) || !success.GetBoolean())
            return (items, totalCount);

        if (!root.TryGetProperty("data", out var data))
            return (items, totalCount);

        // Parse items（兼容各项目 DTO 字段命名差异：互联网数据用 operatorId/operatorName/resourceType/resourceId/ipAddress/createdAt，Identity 用 userId/username，API 用 entityType/entityId/entityName/operatedAt）
        if (data.TryGetProperty("items", out var itemsEl))
        {
            foreach (var item in itemsEl.EnumerateArray())
            {
                items.Add(new AuditLogItemDto(
                    Id: GetGuid(item, "id") ?? Guid.Empty,
                    UserId: GetGuid(item, "operatorId", "userId"),
                    Username: GetString(item, "operatorName", "username"),
                    Action: GetString(item, "action") ?? "",
                    ResourceType: GetString(item, "resourceType", "entityType"),
                    ResourceId: GetResourceId(item),
                    Details: GetString(item, "details", "remarks"),
                    Status: GetString(item, "status"),
                    FailureReason: GetString(item, "failureReason"),
                    ClientId: GetString(item, "clientId"),
                    IpAddress: GetString(item, "ipAddress"),
                    UserAgent: GetString(item, "userAgent"),
                    CreatedAt: GetDateTime(item, "createdAt", "operatedAt"),
                    HttpMethod: GetString(item, "httpMethod", "requestMethod"),
                    RequestPath: GetString(item, "requestPath"),
                    StatusCode: GetInt(item, "statusCode"),
                    DurationMs: GetLong(item, "durationMs")
                ));
            }
        }

        if (data.TryGetProperty("totalCount", out var tc))
            totalCount = tc.GetInt32();

        return (items, totalCount);
    }

    private static string? GetString(System.Text.Json.JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (item.TryGetProperty(name, out var value) &&
                value.ValueKind == System.Text.Json.JsonValueKind.String)
                return value.GetString();
        }
        return null;
    }

    private static Guid? GetGuid(System.Text.Json.JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (item.TryGetProperty(name, out var value) &&
                value.ValueKind == System.Text.Json.JsonValueKind.String &&
                value.TryGetGuid(out var guid))
                return guid;
        }
        return null;
    }

    private static DateTimeOffset GetDateTime(System.Text.Json.JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (item.TryGetProperty(name, out var value) &&
                value.TryGetDateTimeOffset(out var dto))
                return dto;
        }
        return DateTimeOffset.MinValue;
    }

    private static int? GetInt(System.Text.Json.JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (item.TryGetProperty(name, out var value) &&
                value.ValueKind == System.Text.Json.JsonValueKind.Number &&
                value.TryGetInt32(out var val))
                return val;
        }
        return null;
    }

    private static long? GetLong(System.Text.Json.JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (item.TryGetProperty(name, out var value) &&
                value.ValueKind == System.Text.Json.JsonValueKind.Number &&
                value.TryGetInt64(out var val))
                return val;
        }
        return null;
    }

    private static string? GetResourceId(System.Text.Json.JsonElement item)
    {
        if (item.TryGetProperty("resourceId", out var rid) &&
            rid.ValueKind == System.Text.Json.JsonValueKind.String)
            return rid.GetString();

        if (item.TryGetProperty("entityName", out var en) &&
            en.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            var name = en.GetString();
            if (!string.IsNullOrEmpty(name))
                return name;
        }

        if (item.TryGetProperty("entityId", out var eid) &&
            eid.ValueKind == System.Text.Json.JsonValueKind.String)
            return eid.GetString();

        return null;
    }
}
