using OpenFindBearings.Admin.Authorization;
using OpenFindBearings.Admin.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenFindBearings.Admin.Models.DTOs;

namespace OpenFindBearings.Admin.Controllers;

/// <summary>
/// 用户管理控制器（调用 Identity API）
/// </summary>
[Authorize]
[PanelPermission("user.view")]
public class UsersController : Controller
{
    private readonly IHttpClientFactory _factory;
    private readonly IConfiguration _config;
    private readonly ILogger<UsersController> _logger;

    public UsersController(IHttpClientFactory factory, IConfiguration config, ILogger<UsersController> logger)
    {
        _factory = factory;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// 用户列表
    /// 改动说明（v1.30.0）：includeDeleted 勾选升级为状态下拉（正常/已禁用=黑名单/已锁定/已删除/全部）——
    /// 封禁处置与软删待恢复是两种生命周期阶段，各给独立视图快速定位
    /// </summary>
    public async Task<IActionResult> Index(string search = "", int page = 1, int pageSize = 20, string status = "enabled", string tab = "all")
    {
        // 改动说明（2026-11-30）：分页钳制
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var identityBase = ApiUrlResolver.Identity(_config);
        var client = _factory.CreateClient("IdentityClient");
        // 改动说明（新认证服务迁移）：用户管理改走租户级 /api/tenant/users，
        // 状态过滤、关键字与分页由本控制器在返回的用户集合上完成（认证服务单次最多返回 200 条）。
        var url = $"{identityBase}/api/tenant/users?includeDeleted=true";
        if (!string.IsNullOrWhiteSpace(search))
            url += $"&keyword={Uri.EscapeDataString(search)}";
        var effectiveStatus = string.IsNullOrWhiteSpace(status) ? "enabled" : status.Trim().ToLowerInvariant();
        ViewBag.Status = effectiveStatus;

        try
        {
            var resp = await client.GetAsync(url);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var mapped = new List<UserItemDto>();
                if (doc.RootElement.TryGetProperty("users", out var usersEl) && usersEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var u in usersEl.EnumerateArray())
                    {
                        var deletedAt = u.TryGetProperty("deletedAt", out var da) && da.ValueKind == System.Text.Json.JsonValueKind.String ? da.GetString() : null;
                        var isEnabled = u.TryGetProperty("isEnabled", out var ie) && ie.ValueKind == System.Text.Json.JsonValueKind.True;
                        var isMerged = u.TryGetProperty("isMerged", out var im) && im.ValueKind == System.Text.Json.JsonValueKind.True;
                        var isLockedOut = u.TryGetProperty("isLockedOut", out var il) && il.ValueKind == System.Text.Json.JsonValueKind.True;
                        mapped.Add(new UserItemDto
                        {
                            Id = u.TryGetProperty("id", out var idEl) && idEl.TryGetGuid(out var gid) ? gid : Guid.Empty,
                            UserName = u.TryGetProperty("userName", out var un) ? un.GetString() : null,
                            Name = u.TryGetProperty("displayName", out var dn) ? dn.GetString() : null,
                            Email = u.TryGetProperty("email", out var em) ? em.GetString() : null,
                            PhoneNumber = u.TryGetProperty("phoneNumber", out var ph) ? ph.GetString() : null,
                            IsEnabled = isEnabled,
                            IsActive = deletedAt == null && isEnabled && !isMerged,
                            IsLockedOut = isLockedOut,
                            CreatedAt = u.TryGetProperty("createdAt", out var ca) && ca.TryGetDateTimeOffset(out var cao) ? cao : DateTimeOffset.MinValue,
                            LastLoginAt = u.TryGetProperty("lastLoginAt", out var ll) && ll.ValueKind == System.Text.Json.JsonValueKind.String && ll.TryGetDateTimeOffset(out var llo) ? llo : null
                        });
                    }
                }
                var filtered = effectiveStatus switch
                {
                    "deleted" => mapped.Where(x => !x.IsActive).ToList(),
                    "disabled" => mapped.Where(x => x.IsActive && !x.IsEnabled).ToList(),
                    "locked" => mapped.Where(x => x.IsActive && x.IsEnabled && x.IsLockedOut).ToList(),
                    "all" => mapped,
                    _ => mapped.Where(x => x.IsActive && x.IsEnabled && !x.IsLockedOut).ToList()
                };
                ViewBag.TotalCount = filtered.Count;
                ViewBag.Items = filtered.Skip((page - 1) * pageSize).Take(pageSize).ToList();
                ViewBag.Page = page;
                ViewBag.PageSize = pageSize;
            }
            else
            {
                // 改动说明：失败分支显式写入"空结果"占位，避免视图读 null 抛异常；
                //   并通过 TempData 给出可观测的诊断信息，区分"API 不可达"与"无数据"
                ViewBag.Items = new List<UserItemDto>();
                ViewBag.TotalCount = 0;
                ViewBag.Page = page;
                ViewBag.PageSize = pageSize;
                TempData["Error"] = $"加载用户列表失败: HTTP {(int)resp.StatusCode} {resp.StatusCode}";
            }
        }
        catch (Exception ex)
        {
            ViewBag.Items = new List<UserItemDto>();
            ViewBag.TotalCount = 0;
            ViewBag.Page = page;
            ViewBag.PageSize = pageSize;
            TempData["Error"] = $"加载失败: {ex.Message}";
        }

        ViewBag.Search = search;
        // 改动说明（v1.30.0）：IncludeDeleted 已废弃，状态下拉以 ViewBag.Status 传递（前段已赋值）
        ViewBag.Tab = tab;

        // 改动说明（v1.29.0）：Identity 列表的 Roles 是认证中心角色（恒空，业务平台角色不在 Identity），
        // 角色列改从 API 批量端点 /api/admin/users/platform-roles 拉 sub→roles[] 字典合并渲染；
        // 拉取失败降级为"无角色显示"，不阻塞列表主流程
        try
        {
            var apiBase = ApiUrlResolver.Api(_config);
            var apiClient = _factory.CreateClient("ApiClient");
            var prResp = await apiClient.GetAsync($"{apiBase}/api/admin/users/platform-roles");
            if (prResp.IsSuccessStatusCode)
            {
                var prJson = await prResp.Content.ReadAsStringAsync();
                var prDoc = System.Text.Json.JsonDocument.Parse(prJson);
                var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                if (prDoc.RootElement.TryGetProperty("data", out var dd) && dd.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    foreach (var prop in dd.EnumerateObject())
                        map[prop.Name] = prop.Value.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x != "").ToList();
                }
                ViewBag.PlatformRoles = map;
            }
            else
            {
                ViewBag.PlatformRoles = new Dictionary<string, List<string>>();
            }

            // 改动说明（v1.29.0）：角色徽章显示中文名——拉 API 角色目录建 name→displayName 映射
            // （roles/all 现有端点，角色数量级小；失败降级为显示英文标识）
            var displayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var roleCatalog = new List<(string Name, string? Display)>();
            var rdResp = await apiClient.GetAsync($"{apiBase}/api/admin/roles/all");
            if (rdResp.IsSuccessStatusCode)
            {
                var rdJson = await rdResp.Content.ReadAsStringAsync();
                using var rdDoc = System.Text.Json.JsonDocument.Parse(rdJson);
                if (rdDoc.RootElement.TryGetProperty("data", out var rarr) && rarr.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var r in rarr.EnumerateArray())
                    {
                        var nm = r.TryGetProperty("name", out var n) ? n.GetString() : null;
                        var dn = r.TryGetProperty("displayName", out var d2) && d2.ValueKind == System.Text.Json.JsonValueKind.String ? d2.GetString() : null;
                        if (!string.IsNullOrEmpty(nm))
                        {
                            if (!string.IsNullOrEmpty(dn)) displayNames[nm] = dn!;
                            roleCatalog.Add((nm!, dn));
                        }
                    }
                }
            }
            ViewBag.RoleDisplayNames = displayNames;
            // 新建用户弹窗的角色复选目录（v1.29.0 建号即分配）
            ViewBag.RoleCatalog = roleCatalog;
        }
        catch
        {
            ViewBag.PlatformRoles = new Dictionary<string, List<string>>();
            ViewBag.RoleDisplayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ViewBag.RoleCatalog = new List<(string Name, string? Display)>();
        }

        return View();
    }

    /// <summary>
    /// 创建后台用户（Identity 建号 + API 预置挂角色）
    /// 改动说明（v1.29.0）：入口语义定死为"后台用户"——平台角色至少勾一个
    /// （不勾建出来是进不了任何面板的孤儿账号，App 用户走 app 自助注册）；
    /// 建号成功即调 API provision 预置业务行并授权，解"未登录过不能分配角色"死结；
    /// provision 失败不回滚账号，提示稍后手动补
    /// </summary>
    [HttpPost]
    [PanelPermission("user.manage")]
    public async Task<IActionResult> Create(string userName, string? email, string? name, string? phoneNumber, List<string>? roles, string? tab, string? status)
    {
        if (roles == null || roles.Count == 0)
        {
            TempData["Error"] = "后台用户必须至少分配一个平台角色（注册用户请在 app 端自助注册）";
            return RedirectToAction("Index", new { tab, status });
        }

        var identityBase = ApiUrlResolver.Identity(_config);
        var client = _factory.CreateClient("IdentityClient");
        try
        {
            // 改动说明（2026-11-30）：管理员不可手填密码，建号密码由后台按运营配置生成
            // （用户名小写 + Admin.InitialPasswordSuffix），并置位"首次登录必须改密"
            var suffix = await GetInitialPasswordSuffixAsync();
            var initialPassword = BuildInitialPassword(userName, suffix);

            // 改动说明（新认证服务迁移）：创建用户改走租户级 /api/tenant/users，请求与响应为扁平 JSON。
            var payload = new
            {
                userName,
                email,
                displayName = name,
                phoneNumber,
                password = initialPassword,
                isBackendAccount = true,
                mustChangePassword = true
            };
            var resp = await client.PostAsJsonAsync($"{identityBase}/api/tenant/users", payload);
            if (!resp.IsSuccessStatusCode)
            {
                TempData["Error"] = $"创建失败: HTTP {(int)resp.StatusCode}{await FormatIdentityErrorAsync(resp)}";
                return RedirectToAction("Index", new { tab, status });
            }

            // 解析新认证服务返回的新用户 id（扁平对象 id），作为 API provision 的 authUserId
            var body = await resp.Content.ReadAsStringAsync();
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var newId = doc.RootElement.TryGetProperty("id", out var directId)
                ? directId.GetString()
                : doc.RootElement.TryGetProperty("data", out var d) && d.TryGetProperty("id", out var i) ? i.GetString() : null;
            if (!string.IsNullOrEmpty(newId))
            {
                var apiBase = ApiUrlResolver.Api(_config);
                var apiClient = _factory.CreateClient("ApiClient");
                var pr = await apiClient.PostAsJsonAsync($"{apiBase}/api/admin/users/provision",
                    new { authUserId = newId, userName, roles });
                TempData["Success"] = pr.IsSuccessStatusCode
                    ? $"用户 '{userName}' 创建成功并已分配角色；初始密码：{initialPassword}（请转告本人，首次登录须修改）"
                    : $"用户 '{userName}' 已创建（初始密码：{initialPassword}），但平台角色预置失败（{pr.StatusCode}），请稍后在\"平台角色\"中手动分配";
            }
            else
            {
                TempData["Success"] = $"用户 '{userName}' 已创建，但未取到新账号 ID，请手动分配平台角色";
            }
        }
        catch (Exception ex)
        {
            TempData["Error"] = $"创建失败: {ex.Message}";
        }
        return RedirectToAction("Index", new { tab, status });
    }

    /// <summary>
    /// 启用/禁用用户
    /// 改动说明（v1.29.2）：① 原 PatchAsync 传 null body，Identity 端点 [FromBody] 必 415
    /// UnsupportedMediaType（禁用/启用一直全坏），改传 {enable:当前取反} 显式目标态；
    /// ② 回跳保留 tab 参数，操作后不跳回默认页签
    /// </summary>
    [HttpPost]
    [PanelPermission("user.ban")]
    // 改动说明（v1.31.1）：status 透传——操作回跳停在当前状态视图（黑名单里解禁不弹回正常页）
    public async Task<IActionResult> ToggleStatus(string id, bool enable, string? tab, string? status)
    {
        var identityBase = ApiUrlResolver.Identity(_config);
        var client = _factory.CreateClient("IdentityClient");
        try
        {
            // 改动说明（新认证服务迁移）：启用/禁用改走租户级 /enabled（JSON 字段 enabled）。
            var resp = await client.PostAsJsonAsync($"{identityBase}/api/tenant/users/{id}/enabled", new { enabled = enable });
            TempData[resp.IsSuccessStatusCode ? "Success" : "Error"] = resp.IsSuccessStatusCode ? (enable ? "已启用，用户回到「正常」视图" : "已禁用（黑名单），该用户将从「正常」视图消失，可在状态筛选「已禁用」中找到并删除/恢复") : $"操作失败: {resp.StatusCode}";
        }
        catch (Exception ex)
        {
            TempData["Error"] = $"操作失败: {ex.Message}";
        }
        return RedirectToAction("Index", new { tab, status });
    }

    /// <summary>
    /// 解锁用户
    /// </summary>
    [HttpPost]
    [PanelPermission("user.ban")]
    public async Task<IActionResult> Unlock(string id, string? tab, string? status)
    {
        var identityBase = ApiUrlResolver.Identity(_config);
        var client = _factory.CreateClient("IdentityClient");
        try
        {
            var resp = await client.PostAsync($"{identityBase}/api/tenant/users/{id}/unlock", null);
            TempData[resp.IsSuccessStatusCode ? "Success" : "Error"] = resp.IsSuccessStatusCode ? "已解锁" : $"操作失败: {resp.StatusCode}";
        }
        catch (Exception ex)
        {
            TempData["Error"] = $"操作失败: {ex.Message}";
        }
        return RedirectToAction("Index", new { tab, status });
    }

    /// <summary>
    /// 重置密码（2026-11-30 改版）：管理员不填密码，由后台按运营配置生成
    /// （用户名小写 + Admin.InitialPasswordSuffix），成功后回显密码供转告本人，
    /// 该账号下次登录被强制改密。
    /// </summary>
    [HttpPost]
    [PanelPermission("user.ban")]
    public async Task<IActionResult> ResetPassword(string id, string? tab, string? status)
    {
        // 改动说明（前端用户免重置守卫）：纯前端用户（挂 Individual 且无后台角色）没有密码——
        // 验证码登录永久可用、密码可在 app 内自助设置；重置为公共已知的系统初始密码反而给
        // 账号装上"人尽皆知"的密码开后门。视图层已隐藏按钮，此处服务端再挡一层防绕过 UI 直发。
        // 角色查询按既有模式降级不阻塞主流程（404=未 JIT 建档必无 Individual，正常放行）
        try
        {
            var guardApiBase = ApiUrlResolver.Api(_config);
            var guardClient = _factory.CreateClient("ApiClient");
            var rolesResp = await guardClient.GetAsync($"{guardApiBase}/api/admin/users/by-auth/{id}/roles");
            if (rolesResp.IsSuccessStatusCode)
            {
                var rolesJson = await rolesResp.Content.ReadAsStringAsync();
                using var rolesDoc = System.Text.Json.JsonDocument.Parse(rolesJson);
                var targetRoles = new List<string>();
                if (rolesDoc.RootElement.TryGetProperty("data", out var rd) && rd.ValueKind == System.Text.Json.JsonValueKind.Array)
                    targetRoles = rd.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
                var panelRoles = new[] { "Admin", "Operator", "Auditor" };
                if (targetRoles.Contains("Individual") && !targetRoles.Any(r => panelRoles.Contains(r)))
                {
                    TempData["Error"] = "前端用户无密码，无需重置（可验证码登录，密码可在 app 内自助设置）";
                    return RedirectToAction("Index", new { tab, status });
                }
            }
        }
        catch
        {
            // 守卫查询异常不阻塞重置主流程
        }

        var identityBase = ApiUrlResolver.Identity(_config);
        var client = _factory.CreateClient("IdentityClient");
        try
        {
            // 改动说明（2026-11-30）：改为"后台按规则生成密码 + 调管理员设密端点"，
            // 密码生成规则属运营配置（API 系统配置），认证服务只接收结果并置位必须改密。
            // 先取目标账号用户名用于生成密码（密码 = 用户名小写 + 后缀）
            // 改动说明（新认证服务迁移）：读取账号改走租户级 GET /api/tenant/users/{id}（扁平对象）。
            var userResp = await client.GetAsync($"{identityBase}/api/tenant/users/{id}");
            if (!userResp.IsSuccessStatusCode)
            {
                TempData["Error"] = $"重置失败：读取账号信息 {userResp.StatusCode}";
                return RedirectToAction("Index", new { tab, status });
            }

            using var userDoc = System.Text.Json.JsonDocument.Parse(await userResp.Content.ReadAsStringAsync());
            var userName = userDoc.RootElement.TryGetProperty("userName", out var un) ? un.GetString() : null;
            if (string.IsNullOrWhiteSpace(userName))
            {
                TempData["Error"] = "重置失败：账号缺少用户名";
                return RedirectToAction("Index", new { tab, status });
            }

            var suffix = await GetInitialPasswordSuffixAsync();
            var newPassword = BuildInitialPassword(userName, suffix);

            var resp = await client.PostAsJsonAsync($"{identityBase}/api/tenant/users/{id}/reset-password",
                new { newPassword, mustChangePassword = true });
            if (resp.IsSuccessStatusCode)
            {
                TempData["Success"] = $"已重置为：{newPassword}（请转告本人，首次登录须修改）";
            }
            else
            {
                TempData["Error"] = $"重置失败: {resp.StatusCode}{await FormatIdentityErrorAsync(resp)}";
            }
        }
        catch (Exception ex)
        {
            TempData["Error"] = $"操作失败: {ex.Message}";
        }
        return RedirectToAction("Index", new { tab, status });
    }

    /// <summary>
    /// 恢复已删除用户
    /// </summary>
    [HttpPost]
    [PanelPermission("user.manage")]
    public async Task<IActionResult> Restore(string id, string? tab, string? status)
    {
        var identityBase = ApiUrlResolver.Identity(_config);
        var client = _factory.CreateClient("IdentityClient");
        try
        {
            var resp = await client.PostAsync($"{identityBase}/api/tenant/users/{id}/restore", null);
            TempData[resp.IsSuccessStatusCode ? "Success" : "Error"] = resp.IsSuccessStatusCode ? "用户已恢复" : $"恢复失败: {resp.StatusCode}";
        }
        catch (Exception ex)
        {
            TempData["Error"] = $"恢复失败: {ex.Message}";
        }
        return RedirectToAction("Index", new { tab, status });
    }

    /// <summary>
    /// 彻底删除用户（物理删除，不可恢复）
    /// </summary>
    [HttpPost]
    [PanelPermission("data.harddelete")]
    public async Task<IActionResult> HardDelete(string id, string? tab, string? status)
    {
        var identityBase = ApiUrlResolver.Identity(_config);
        var client = _factory.CreateClient("IdentityClient");
        try
        {
            var resp = await client.DeleteAsync($"{identityBase}/api/tenant/users/{id}/permanent");
            TempData[resp.IsSuccessStatusCode ? "Success" : "Error"] = resp.IsSuccessStatusCode ? "用户已彻底删除" : $"删除失败: {resp.StatusCode} - {await resp.Content.ReadAsStringAsync()}";
        }
        catch (Exception ex)
        {
            TempData["Error"] = $"删除失败: {ex.Message}";
        }
        return RedirectToAction("Index", new { status = "deleted" });
    }

    /// <summary>
    /// 软删除用户（v1.31.1 两步链路：正常→禁用→删除，删除按钮仅出现在已禁用行；
    /// 已删除视图可恢复或彻底删除）
    /// 守卫（fail-closed，删除属危险操作，验证不了就拒）：不能删自己；
    /// 目标是 Admin 且无其他启用 Admin 时拒绝（防后台集体锁死）。
    /// 注意：删除 app 用户不会级联清理其商户成员/积分/收藏等业务数据——
    /// 常规注销应引导用户走 app 内注销（30 天冷静期+匿名化链），本删除是后台显权
    /// </summary>
    [HttpPost]
    [PanelPermission("user.manage")]
    public async Task<IActionResult> Delete(string id, string? tab, string? status)
    {
        var mySub = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrEmpty(mySub) && mySub == id)
        {
            TempData["Error"] = "不能删除自己的账号";
            return RedirectToAction("Index", new { tab, status });
        }

        var apiBase = ApiUrlResolver.Api(_config);
        var identityBase = ApiUrlResolver.Identity(_config);
        try
        {
            // 最后启用管理员守卫：目标挂 Admin 角色时，须存在其他启用 Admin
            var apiClient = _factory.CreateClient("ApiClient");
            var mapResp = await apiClient.GetAsync($"{apiBase}/api/admin/users/platform-roles");
            if (!mapResp.IsSuccessStatusCode)
            {
                TempData["Error"] = "无法校验角色信息（API 不可达），删除已拒绝，请稍后重试";
                return RedirectToAction("Index", new { tab, status });
            }
            using var mapDoc = System.Text.Json.JsonDocument.Parse(await mapResp.Content.ReadAsStringAsync());
            var roleMap = mapDoc.RootElement.TryGetProperty("data", out var dd) ? dd : default;
            var targetIsAdmin = roleMap.ValueKind == System.Text.Json.JsonValueKind.Object
                && roleMap.TryGetProperty(id, out var tr)
                && tr.EnumerateArray().Any(x => x.GetString() == "Admin");
            if (targetIsAdmin)
            {
                var idClient = _factory.CreateClient("IdentityClient");
                // 改动说明（新认证服务迁移）：用户列表改为租户级接口，默认已排除软删除用户。
                var listResp = await idClient.GetAsync($"{identityBase}/api/tenant/users");
                if (!listResp.IsSuccessStatusCode)
                {
                    TempData["Error"] = "无法统计启用管理员（Identity 不可达），删除已拒绝，请稍后重试";
                    return RedirectToAction("Index", new { tab, status });
                }
                using var listDoc = System.Text.Json.JsonDocument.Parse(await listResp.Content.ReadAsStringAsync());
                var otherActiveAdmins = 0;
                if (listDoc.RootElement.TryGetProperty("users", out var items)
                    && items.ValueKind == System.Text.Json.JsonValueKind.Array
                    && roleMap.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    foreach (var u in items.EnumerateArray())
                    {
                        var uid = u.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
                        var enabled = u.TryGetProperty("isEnabled", out var ie) && ie.ValueKind == System.Text.Json.JsonValueKind.True;
                        if (string.IsNullOrEmpty(uid) || !enabled || uid.Equals(id, StringComparison.OrdinalIgnoreCase)) continue;
                        if (roleMap.TryGetProperty(uid, out var rs)
                            && rs.EnumerateArray().Any(x => x.GetString() == "Admin")) otherActiveAdmins++;
                    }
                }
                if (otherActiveAdmins == 0)
                {
                    TempData["Error"] = "不能删除：该账号是唯一启用的管理员（防后台锁死，请先为其他账号分配管理员角色）";
                    return RedirectToAction("Index", new { tab, status });
                }
            }
        }
        catch (Exception ex)
        {
            TempData["Error"] = $"删除前校验失败，已拒绝: {ex.Message}";
            return RedirectToAction("Index", new { tab, status });
        }

        var client = _factory.CreateClient("IdentityClient");
        try
        {
            var resp = await client.DeleteAsync($"{identityBase}/api/tenant/users/{id}");
            TempData[resp.IsSuccessStatusCode ? "Success" : "Error"] = resp.IsSuccessStatusCode
                ? "用户已删除（可在「已删除」筛选中恢复或彻底删除）"
                : $"删除失败: {resp.StatusCode}";
        }
        catch (Exception ex)
        {
            TempData["Error"] = $"删除失败: {ex.Message}";
        }
        return RedirectToAction("Index", new { tab, status });
    }

    /// <summary>
    /// 平台角色面板数据（v1.25.0）：该用户现有 API 平台角色 + 可分配角色目录。
    /// 改动说明：平台角色存 API RBAC（业务权限 API 一家管），Identity 角色列仅表认证中心
    /// 身份；浏览器无 API token，故经本控制器代理 by-auth 端点（键=Identity sub）
    /// </summary>
    [PanelPermission("user.assign")]
    public async Task<IActionResult> PlatformRoles(string id)
    {
        var client = _factory.CreateClient("ApiClient");
        var apiBase = ApiUrlResolver.Api(_config);
        var roles = new List<string>();
        var catalog = new List<object>();
        var notProvisioned = false;

        var rolesResp = await client.GetAsync($"{apiBase}/api/admin/users/by-auth/{id}/roles");
        if (rolesResp.IsSuccessStatusCode)
        {
            var body = await rolesResp.Content.ReadAsStringAsync();
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.Array)
                roles = d.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
        }
        else if (rolesResp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            notProvisioned = true; // 该用户尚未 JIT 进业务库，无平台角色记录
        }

        var catResp = await client.GetAsync($"{apiBase}/api/admin/roles/all");
        if (catResp.IsSuccessStatusCode)
        {
            var body = await catResp.Content.ReadAsStringAsync();
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                catalog = d.EnumerateArray().Select(x => (object)new
                {
                    name = x.GetProperty("name").GetString(),
                    // 改动说明（v1.29.0）：目录带中文显示名，弹窗勾选行主显 DisplayName
                    displayName = x.TryGetProperty("displayName", out var dn) && dn.ValueKind == System.Text.Json.JsonValueKind.String ? dn.GetString() : null,
                    description = x.TryGetProperty("description", out var dd) && dd.ValueKind == System.Text.Json.JsonValueKind.String ? dd.GetString() : null,
                    isSystemRole = x.TryGetProperty("isSystemRole", out var isSr) && isSr.GetBoolean()
                }).ToList();
            }
        }

        return Json(new { roles, catalog, notProvisioned });
    }

    /// <summary>
    /// 保存平台角色（v1.25.0）：与现有角色做差集，逐个调 API by-auth 分配/移除。
    /// 自锁守卫：不允许移除自己的 Admin 角色（防后台集体失联）
    /// </summary>
    [HttpPost]
    [PanelPermission("user.assign")]
    public async Task<IActionResult> SavePlatformRoles(string id, List<string> roles, string? userName)
    {
        roles ??= new List<string>();
        var mySub = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (string.Equals(mySub, id, StringComparison.OrdinalIgnoreCase) && !roles.Contains("Admin"))
            return Json(new { ok = false, message = "不能移除自己的 Admin 角色" });

        var client = _factory.CreateClient("ApiClient");
        var apiBase = ApiUrlResolver.Api(_config);
        var current = new List<string>();
        var rolesResp = await client.GetAsync($"{apiBase}/api/admin/users/by-auth/{id}/roles");
        if (rolesResp.IsSuccessStatusCode)
        {
            var body = await rolesResp.Content.ReadAsStringAsync();
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.Array)
                current = d.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
        }
        else if (rolesResp.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            return Json(new { ok = false, message = $"读取现有角色失败: {rolesResp.StatusCode}" });
        }
        // 改动说明（v1.29.2）：原"404 才走 provision"判断失效——API GET by-auth 对无业务行用户
        // 返回 200+空数组而非 404，保存时拿空 current 去逐个 POST 授权撞 404（截图"分配 Operator 失败"）。
        // 改为无条件先 provision（幂等：行存在只补角色，不存在则建行+挂全部勾选角色），
        // 再移除"原有但本次未勾"的角色；勾选态=最终态语义不变
        var prResp = await client.PostAsJsonAsync($"{apiBase}/api/admin/users/provision",
            new { authUserId = id, userName, roles });
        if (!prResp.IsSuccessStatusCode)
        {
            return Json(new { ok = false, message = $"角色预置失败: {prResp.StatusCode}（确认 API 版本含 provision 端点）" });
        }

        // 改动说明（2026-11-30）：原实现遇第一个移除失败即返回，新增角色已生效但界面显示失败，
        // 管理员重试可能叠加权限。改为移除全部应移除项并汇总结果。
        var removeFailures = new List<string>();
        foreach (var remove in current.Except(roles))
        {
            var resp = await client.DeleteAsync($"{apiBase}/api/admin/users/by-auth/{id}/roles/{Uri.EscapeDataString(remove)}");
            if (!resp.IsSuccessStatusCode)
                removeFailures.Add($"{remove}({resp.StatusCode})");
        }

        if (removeFailures.Count > 0)
            return Json(new { ok = false, message = $"新增角色已生效；以下移除失败：{string.Join("、", removeFailures)}，请刷新确认后重试" });

        return Json(new { ok = true, message = "平台角色已保存" });
    }

    /// <summary>
    /// 读取后台账号初始密码后缀（API 系统配置 Admin.InitialPasswordSuffix），失败回退默认值。
    /// 该规则属运营配置，落在业务侧；认证服务不感知密码生成方式。
    /// </summary>
    private async Task<string> GetInitialPasswordSuffixAsync()
    {
        const string fallback = "@123456";
        try
        {
            var apiBase = ApiUrlResolver.Api(_config);
            var client = _factory.CreateClient("ApiClient");
            var resp = await client.GetAsync($"{apiBase}/api/admin/config");
            if (!resp.IsSuccessStatusCode) return fallback;

            using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.TryGetProperty("key", out var k)
                        && string.Equals(k.GetString(), "Admin.InitialPasswordSuffix", StringComparison.OrdinalIgnoreCase)
                        && item.TryGetProperty("value", out var v)
                        && v.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        var suffix = v.GetString();
                        if (!string.IsNullOrWhiteSpace(suffix)) return suffix!;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取初始密码后缀失败，使用默认值");
        }
        return fallback;
    }

    /// <summary>
    /// 按运营规则生成后台账号密码：用户名首字母大写、其余小写 + 后缀；
    /// 用户名不以字母开头时首字母大写不成立，末尾补 A 保证结果含大写字母。
    /// </summary>
    private static string BuildInitialPassword(string userName, string suffix)
    {
        var name = userName.Trim().ToLowerInvariant();
        if (name.Length > 0 && char.IsLower(name[0]))
            name = char.ToUpperInvariant(name[0]) + name[1..];
        var password = name + suffix;
        return password.Any(char.IsUpper) ? password : password + "A";
    }

    /// <summary>
    /// 读取认证服务返回的错误正文，拼成可读提示（code: message）；无法解析时返回空串。
    /// 改动说明：此前只显示 HTTP 状态码，密码策略等具体失败原因全部被丢弃。
    /// </summary>
    private static async Task<string> FormatIdentityErrorAsync(HttpResponseMessage resp)
    {
        try
        {
            var text = await resp.Content.ReadAsStringAsync();
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.String ? c.GetString() : null;
            var message = root.TryGetProperty("message", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.String ? m.GetString() : null;
            if (string.IsNullOrWhiteSpace(message)) return string.Empty;
            return string.IsNullOrWhiteSpace(code) ? $" - {message}" : $" - {code}: {message}";
        }
        catch
        {
            return string.Empty;
        }
    }}
