using System.Security.Claims;
using OpenFindBearings.Admin.Helpers;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenFindBearings.Admin.Constants;
using OpenFindBearings.Admin.Models.ViewModels;

namespace OpenFindBearings.Admin.Controllers
{
    /// <summary>
    /// 账户控制器 - 处理登录/登出/回调
    /// </summary>
    [AllowAnonymous]
    public class AccountController : Controller
    {
        private readonly IConfiguration _configuration;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<AccountController> _logger;

        public AccountController(
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory,
            ILogger<AccountController> logger)
        {
            _configuration = configuration;
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        /// <summary>
        /// 登录入口 - 直接跳转通用认证服务授权页，不再经过 Admin 自己的登录落地页。
        /// 改动说明：登录表单与首次改密页面统一由认证服务提供，Admin 只负责发起 OIDC 授权码 + PKCE 流程。
        /// </summary>
        [HttpGet]
        [AllowAnonymous]
        public IActionResult Login(string? returnUrl = null)
        {
            return LoginAction(returnUrl);
        }

        /// <summary>
        /// 触发 OAuth 登录流程（从落地页点击按钮调用）
        /// </summary>
        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public IActionResult LoginAction(string? returnUrl = "/")
        {
            var authority = _configuration["Identity:Authority"] ?? "https://localhost:7201";
            var clientId = _configuration["Identity:ClientId"] ?? "admin_client";
            // 改动说明：追加 offline_access —— OpenIddict 授权码流程只有带该 scope 才签发 refresh_token，
            // 缺失导致 cookie 无 refresh_token、access 过期后无法续期→全站 401。
            var scope = _configuration["Identity:Scope"] ?? "openid profile email roles api:admin offline_access";

            // 设备标识：用于刷新令牌的设备绑定。
            // 改动说明：原实现每次登录都新建并覆盖 device_id cookie——若已有有效会话（旧 refresh 绑定旧 device_id），
            // 覆盖后旧 refresh 与新 device_id 不匹配 → 刷新失败。改为：已存在则复用，仅首次生成，
            // 使同一浏览器的 device_id 稳定、refresh 绑定一致（等价移动端"一台设备一条链"）。
            if (!HttpContext.Request.Cookies.TryGetValue("device_id", out var deviceId) || string.IsNullOrEmpty(deviceId))
            {
                deviceId = Guid.NewGuid().ToString("N");
                HttpContext.Response.Cookies.Append("device_id", deviceId, new CookieOptions
                {
                    HttpOnly = true,
                    Secure = HttpContext.Request.IsHttps,
                    SameSite = SameSiteMode.Lax,
                    Expires = DateTimeOffset.UtcNow.AddDays(30)
                });
            }

            // 改动说明（2026-11-30 安全加固）：state 改为一次性 nonce，写入 HttpOnly Cookie，
            // 回调时严格比对——原来随机 state 生成后既不保存也不校验，存在登录 CSRF
            var stateNonce = Guid.NewGuid().ToString("N");
            HttpContext.Response.Cookies.Append("oidc_state", stateNonce, new CookieOptions
            {
                HttpOnly = true,
                Secure = HttpContext.Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Expires = DateTimeOffset.UtcNow.AddMinutes(10)
            });

            // 改动说明（切换通用认证服务）：授权码客户端强制 PKCE，生成 code_verifier/challenge 并随 state 一起校验回调。
            var codeVerifier = Base64UrlEncode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var codeChallenge = Base64UrlEncode(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(codeVerifier)));
            HttpContext.Response.Cookies.Append("oidc_code_verifier", codeVerifier, new CookieOptions
            {
                HttpOnly = true,
                Secure = HttpContext.Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Expires = DateTimeOffset.UtcNow.AddMinutes(10)
            });

            var authorizationUrl = $"{authority}/connect/authorize" +
                $"?response_type=code" +
                $"&client_id={Uri.EscapeDataString(clientId)}" +
                $"&redirect_uri={Uri.EscapeDataString(_configuration["Identity:CallbackUrl"] ?? "https://localhost:7167/callback")}" +
                $"&scope={Uri.EscapeDataString(scope)}" +
                $"&state={stateNonce}" +
                $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
                $"&code_challenge_method=S256" +
                $"&device_id={Uri.EscapeDataString(deviceId)}";

            // 改动说明（2026-11-30）：授权 URL 含 state/device_id，日志只留主机
            _logger.LogInformation("用户点击登录，跳转 Identity: {Authority}", authority);
            return Redirect(authorizationUrl);
        }

        /// <summary>
        /// 回调端点 - 用 code 换 token
        /// </summary>
        [HttpGet("~/callback")]
        public async Task<IActionResult> Callback(string code, string state)
        {
            if (string.IsNullOrEmpty(code))
            {
                _logger.LogWarning("回调缺少 code 参数");
                return RedirectToAction("Index", "Home");
            }

            // 改动说明（2026-11-30 安全加固）：校验一次性 state，防登录 CSRF
            var expectedState = HttpContext.Request.Cookies["oidc_state"];
            HttpContext.Response.Cookies.Delete("oidc_state");
            if (string.IsNullOrEmpty(expectedState) || !string.Equals(expectedState, state, StringComparison.Ordinal))
            {
                _logger.LogWarning("回调 state 校验失败，拒绝本次登录");
                TempData["Error"] = "登录状态校验失败，请重新登录";
                return RedirectToAction(nameof(Login));
            }

            var authority = _configuration["Identity:Authority"] ?? "https://localhost:7201";
            var clientId = _configuration["Identity:ClientId"] ?? "admin_client";
            // 改动说明（2026-11-30 安全加固）：缺失即失败，不再回退到仓库里公开的弱密钥
            var clientSecret = _configuration["Identity:ClientSecret"]
                ?? throw new InvalidOperationException("Identity:ClientSecret 未配置");

            try
            {
                var client = _httpClientFactory.CreateClient("IdentityClient");
                var credentials = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"{clientId}:{clientSecret}"));
                client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);

                var tokenRequestDict = new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = _configuration["Identity:CallbackUrl"] ?? "https://localhost:7167/callback"
                };
                var savedCodeVerifier = HttpContext.Request.Cookies["oidc_code_verifier"];
                HttpContext.Response.Cookies.Delete("oidc_code_verifier");
                if (!string.IsNullOrEmpty(savedCodeVerifier))
                    tokenRequestDict["code_verifier"] = savedCodeVerifier;

                // 从 cookie 读取 device_id 并附加到 token 请求
                if (HttpContext.Request.Cookies.TryGetValue("device_id", out var deviceIdFromCookie) &&
                    !string.IsNullOrEmpty(deviceIdFromCookie))
                {
                    tokenRequestDict["device_id"] = deviceIdFromCookie;
                }

                var tokenRequest = new FormUrlEncodedContent(tokenRequestDict);

                _logger.LogInformation("Callback: 开始 token 交换, Authority={Authority}", authority);

                var tokenResponse = await client.PostAsync($"{authority}/connect/token", tokenRequest);
                var tokenJson = await tokenResponse.Content.ReadAsStringAsync();

                _logger.LogInformation("Callback: Token 交换响应 {StatusCode}", tokenResponse.StatusCode);

                if (!tokenResponse.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Token 交换失败: {StatusCode}, {Response}", tokenResponse.StatusCode, tokenJson);
                    return RedirectToAction("Index", "Home");
                }

                // 解析 token
                var tokenData = System.Text.Json.JsonDocument.Parse(tokenJson);
                var accessToken = tokenData.RootElement.GetProperty("access_token").GetString();
                var refreshToken = tokenData.RootElement.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
                var expiresIn = tokenData.RootElement.GetProperty("expires_in").GetInt32();

                if (string.IsNullOrEmpty(accessToken))
                {
                    _logger.LogWarning("Token 交换结果缺少 access_token");
                    return RedirectToAction("Index", "Home");
                }

                // 解析 JWT payload 提取用户信息
                var payload = ParseJwtPayload(accessToken);
                var claims = new List<Claim>
                {
                    new Claim(ClaimTypes.NameIdentifier, payload.TryGetValue("sub", out var sub) ? sub : ""),
                    new Claim(ClaimTypes.Name, payload.TryGetValue("name", out var name) ? name : payload.TryGetValue("preferred_username", out var username) ? username : ""),
                    new Claim("access_token", accessToken),
                    new Claim("refresh_token", refreshToken ?? ""),
                    new Claim("expires_at", DateTime.UtcNow.AddSeconds(expiresIn).ToString("O"))
                };
                if (payload.TryGetValue("email", out var email) && !string.IsNullOrEmpty(email))
                    claims.Add(new Claim(ClaimTypes.Email, email));
                if (payload.TryGetValue("tenant_id", out var tenantId) && !string.IsNullOrEmpty(tenantId))
                    claims.Add(new Claim("tenant_id", tenantId));

                // 改动说明（v1.25.0）：后台登录门禁与权限 claim 注入——
                //   角色/权限以 API RBAC 表为唯一事实源（业务权限 API 一家管原则），token 角色不作数；
                //   与面板角色 {Admin,Operator,Auditor} 交集为空即拒登（app 个人用户/商户成员进不来）；
                //   通过后权限清单写 cookie 多值 claim，供菜单渲染与 Controller Policy 消费，
                //   配合 Cookie 事件 30 分钟复核防权限收回后残留
                var apiBase = ApiUrlResolver.Api(_configuration);
                using var permRequest = new HttpRequestMessage(HttpMethod.Get, $"{apiBase}/api/me/permissions");
                permRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
                var permResponse = await client.SendAsync(permRequest);
                var myRoles = new List<string>();
                var myPermissions = new List<string>();
                if (permResponse.IsSuccessStatusCode)
                {
                    var permJson = await permResponse.Content.ReadAsStringAsync();
                    using var permDoc = System.Text.Json.JsonDocument.Parse(permJson);
                    if (permDoc.RootElement.TryGetProperty("data", out var dataEl))
                    {
                        if (dataEl.TryGetProperty("roles", out var rolesEl) && rolesEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                            myRoles = rolesEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
                        if (dataEl.TryGetProperty("permissions", out var permsEl) && permsEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                            myPermissions = permsEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
                    }
                }
                else
                {
                    _logger.LogWarning("登录门禁：API 权限清单获取失败 {StatusCode}，按无权限拒登", permResponse.StatusCode);
                }

                var panelRoles = new[] { "Admin", "Operator", "Auditor" };
                if (!myRoles.Any(r => panelRoles.Contains(r)))
                {
                    _logger.LogWarning("登录门禁：用户无后台面板角色，拒登");
                    TempData["Error"] = "该账号无后台权限，请联系管理员授予面板角色";
                    return RedirectToAction(nameof(Login));
                }

                foreach (var r in myRoles) claims.Add(new Claim("panel_role", r));
                foreach (var p in myPermissions) claims.Add(new Claim("permission", p));
                claims.Add(new Claim("permissions_fetched_at", DateTime.UtcNow.ToString("O")));

                var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
                var principal = new ClaimsPrincipal(identity);

                await HttpContext.SignInAsync(
                    CookieAuthenticationDefaults.AuthenticationScheme,
                    principal,
                    new AuthenticationProperties
                    {
                        IsPersistent = true,
                        ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8)
                    });

                _logger.LogInformation("用户登录成功，Token 有效期 {ExpiresIn} 秒", expiresIn);

                // 改动说明（2026-11-30）：原 state=="changepwd" 分支无调用方且把 state 当模式用，
                // 与 nonce 语义冲突，已随 state 校验一并移除；改密入口在布局里走 Identity 直链
                return Redirect("/");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "回调处理失败");
                return RedirectToAction("Index", "Home");
            }
        }

        /// <summary>
        /// 登出 - 清除本地 Cookie 并重定向到 Identity 结束会话
        /// </summary>
        // 改动说明（2026-11-30 安全加固）：登出改变会话状态，改 POST + 全局防伪，避免 GET 被第三方页面强制下线
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Logout()
        {
            // 改动说明：登出清除该会话的进程级令牌缓存。缓存现按 device_id 键（每浏览器独立），
            // 故用 device_id cookie 值失效；同时兜底按 userId 清（旧数据/无 device_id 场景）。
            OpenFindBearings.Admin.Services.AdminTokenService.Invalidate(
                HttpContext.Request.Cookies["device_id"]);
            OpenFindBearings.Admin.Services.AdminTokenService.Invalidate(
                HttpContext.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                ?? HttpContext.User.FindFirst("sub")?.Value);
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

            // 标准 OIDC RP-Initiated Logout：post_logout_redirect_uri 必须与认证服务注册值完全一致；
            // 优先取显式配置，其次由 Identity:CallbackUrl 推导同源回调，避免反代头缺失时拼出 http 地址。
            var authority = (_configuration["Identity:Authority"] ?? "https://localhost:7201").TrimEnd('/');
            var clientId = _configuration["Identity:ClientId"] ?? "admin_client";
            var postLogoutUri = _configuration["Identity:PostLogoutRedirectUri"];
            if (string.IsNullOrWhiteSpace(postLogoutUri))
            {
                var callbackUrl = _configuration["Identity:CallbackUrl"];
                if (Uri.TryCreate(callbackUrl, UriKind.Absolute, out var callbackUri))
                {
                    postLogoutUri = $"{callbackUri.Scheme}://{callbackUri.Authority}/signout-callback-oidc";
                }
                else
                {
                    postLogoutUri = $"{HttpContext.Request.Scheme}://{HttpContext.Request.Host.Value}/signout-callback-oidc";
                }
            }
            _logger.LogInformation("用户已登出，重定向至 Identity 结束会话");
            return Redirect($"{authority}/connect/logout?client_id={Uri.EscapeDataString(clientId)}&post_logout_redirect_uri={Uri.EscapeDataString(postLogoutUri)}");
        }

        /// <summary>
        /// OIDC 登出回调端点 - Identity 签出后重定向至此
        /// </summary>
        [HttpGet("~/signout-callback-oidc")]
        public IActionResult SignoutCallbackOidc()
        {
            _logger.LogInformation("OIDC 登出回调，重定向至登录页");
            return RedirectToAction("Login");
        }

        /// <summary>
        /// 个人信息页 - 从 JWT + Identity API + API 项目获取完整信息
        /// </summary>
        [HttpGet]
        public async Task<IActionResult> Profile()
        {
            var cookieClaims = HttpContext.User.Claims.ToList();

            var accessToken = cookieClaims.FirstOrDefault(c => c.Type == "access_token")?.Value ?? "";
            var expiresAt = cookieClaims.FirstOrDefault(c => c.Type == "expires_at")?.Value ?? "";

            var model = new OpenFindBearings.Admin.Models.ViewModels.ProfileViewModel
            {
                AccessToken = accessToken.Length > 50 ? accessToken[..50] + "..." : accessToken,
                ExpiresAt = expiresAt
            };

            // 1. 从 JWT payload 提取基本用户信息
            if (!string.IsNullOrEmpty(accessToken))
            {
                var payload = ParseJwtPayload(accessToken);
                model.Id = payload.GetValueOrDefault("sub", "");
                model.UserName = payload.GetValueOrDefault("preferred_username", "");
                model.Email = payload.GetValueOrDefault("email", "");
                model.EmailVerified = payload.GetValueOrDefault("email_verified") == "True";
                model.PhoneNumber = payload.GetValueOrDefault("phone_number", "");
                model.PhoneNumberVerified = payload.GetValueOrDefault("phone_number_verified") == "True";
                model.Name = payload.GetValueOrDefault("name", "");
                model.GivenName = payload.GetValueOrDefault("given_name", "");
                model.FamilyName = payload.GetValueOrDefault("family_name", "");
                model.Nickname = payload.GetValueOrDefault("nickname", "");
                model.Gender = payload.GetValueOrDefault("gender", "");
                model.Birthdate = payload.GetValueOrDefault("birthdate", "");
                model.Locale = payload.GetValueOrDefault("locale", "");
                model.ZoneInfo = payload.GetValueOrDefault("zoneinfo", "");
            }

            if (string.IsNullOrEmpty(accessToken))
            {
                return View(model);
            }

            // 2. 调用 Identity API 获取元数据（创建时间、最后登录等），失败时自动刷新 token 重试
            var identityData = await FetchIdentityProfileAsync(accessToken);

            if (identityData == null)
            {
                // 尝试刷新 token；返回新 access_token（同一请求内 HttpContext.User 不会更新）
                var newAccessToken = await TryRefreshTokenAsync(cookieClaims);
                if (newAccessToken != null)
                {
                    accessToken = newAccessToken;
                    model.AccessToken = accessToken.Length > 50 ? accessToken[..50] + "..." : accessToken;
                    // 重新解析新 token 的 JWT payload，更新基本信息字段
                    var newPayload = ParseJwtPayload(accessToken);
                    model.Id = newPayload.GetValueOrDefault("sub", "");
                    model.UserName = newPayload.GetValueOrDefault("preferred_username", "");
                    model.Email = newPayload.GetValueOrDefault("email", "");
                    model.EmailVerified = newPayload.GetValueOrDefault("email_verified") == "True";
                    model.PhoneNumber = newPayload.GetValueOrDefault("phone_number", "");
                    model.PhoneNumberVerified = newPayload.GetValueOrDefault("phone_number_verified") == "True";
                    model.Name = newPayload.GetValueOrDefault("name", "");
                    model.GivenName = newPayload.GetValueOrDefault("given_name", "");
                    model.FamilyName = newPayload.GetValueOrDefault("family_name", "");
                    model.Nickname = newPayload.GetValueOrDefault("nickname", "");
                    model.Gender = newPayload.GetValueOrDefault("gender", "");
                    model.Birthdate = newPayload.GetValueOrDefault("birthdate", "");
                    model.Locale = newPayload.GetValueOrDefault("locale", "");
                    model.ZoneInfo = newPayload.GetValueOrDefault("zoneinfo", "");
                    model.ExpiresAt = newPayload.GetValueOrDefault("exp", "");
                    identityData = await FetchIdentityProfileAsync(accessToken);
                }
            }

            if (identityData != null)
            {
                if (identityData.Value.TryGetProperty("lastLoginAt", out var lla) && lla.ValueKind == System.Text.Json.JsonValueKind.String)
                    model.LastLoginAt = lla.GetString();
                if (identityData.Value.TryGetProperty("createdAt", out var ca) && ca.ValueKind == System.Text.Json.JsonValueKind.String)
                    model.CreatedAt = ca.GetString();
                if (identityData.Value.TryGetProperty("updatedAt", out var ua) && ua.ValueKind == System.Text.Json.JsonValueKind.String)
                    model.UpdatedAt = ua.GetString();
                if (identityData.Value.TryGetProperty("isEnabled", out var ie))
                    model.IsEnabled = ie.ValueKind != System.Text.Json.JsonValueKind.False && ie.GetBoolean();
            }
            else
            {
                // 两次均失败（含刷新后重试），已登录用户默认视为启用
                model.IsEnabled = true;
            }

            // 3. 调用 API 项目获取业务角色
            try
            {
                var apiBase = ApiUrlResolver.Api(_configuration);
                var apiClient = _httpClientFactory.CreateClient("ApiClient");
                var apiRequest = new HttpRequestMessage(HttpMethod.Get, $"{apiBase}/api/me/roles");
                apiRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
                var apiResponse = await apiClient.SendAsync(apiRequest);

                if (apiResponse.IsSuccessStatusCode)
                {
                    var json = await apiResponse.Content.ReadAsStringAsync();
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    // ApiResponse<List<string>> 结构：{ success, data: [...] }
                    if (root.TryGetProperty("data", out var data) && data.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        model.Roles = data.EnumerateArray()
                            .Select(r => r.GetString() ?? "")
                            .Where(r => !string.IsNullOrEmpty(r))
                            .ToList()!;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "获取 API 项目用户角色失败");
            }

            // 4. JWT 中 role claim 作为兜底
            if (model.Roles.Count == 0)
            {
                var roleClaim = cookieClaims.Where(c => c.Type == ClaimTypes.Role).Select(c => c.Value).ToList();
                if (roleClaim.Count > 0)
                {
                    model.Roles = roleClaim;
                }
            }

            return View(model);
        }

        /// <summary>
        /// 调用 Identity /api/account/me 获取用户元数据，返回 data 节点或 null
        /// </summary>
        private async Task<System.Text.Json.JsonElement?> FetchIdentityProfileAsync(string accessToken)
        {
            try
            {
                var authority = _configuration["Identity:Authority"] ?? "https://localhost:7201";
                // 使用不带 BearerTokenHandler 的裸 HttpClient，避免重复注入过期 token
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                var request = new HttpRequestMessage(HttpMethod.Get, $"{authority}/api/account/me");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
                var response = await client.SendAsync(request);

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Identity /api/account/me 返回 {StatusCode}", response.StatusCode);
                    return null;
                }

                var json = await response.Content.ReadAsStringAsync();
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var root = doc.RootElement;
                // 兼容旧包装 {success,code,data} 与新版扁平用户对象。
                if (root.TryGetProperty("data", out var data) && data.ValueKind == System.Text.Json.JsonValueKind.Object)
                    return data.Clone();
                if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
                    return root.Clone();
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "调用 Identity /api/account/me 失败");
                return null;
            }
        }

        /// <summary>
        /// 使用 refresh_token 换取新 access_token，成功后更新 cookie 并返回新 token；失败返回 null
        /// </summary>
        private async Task<string?> TryRefreshTokenAsync(List<Claim> cookieClaims)
        {
            var refreshToken = cookieClaims.FirstOrDefault(c => c.Type == "refresh_token")?.Value;
            if (string.IsNullOrEmpty(refreshToken))
            {
                _logger.LogWarning("无 refresh_token，无法刷新");
                return null;
            }

            try
            {
                var authority = _configuration["Identity:Authority"] ?? "https://localhost:7201";
                var clientId = _configuration["Identity:ClientId"] ?? "admin_client";
                // 改动说明（2026-11-30 安全加固）：缺失即失败，不再回退到仓库里公开的弱密钥
            var clientSecret = _configuration["Identity:ClientSecret"]
                ?? throw new InvalidOperationException("Identity:ClientSecret 未配置");

                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{clientId}:{clientSecret}"));
                client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);

                // 改动说明：与 AdminTokenService 对齐——OpenIddict 拒 Basic 头+表单 client_secret 双凭证(ID2087)。
                // 已用 Basic(admin_client:secret) 认证，表单只留 client_id + realm（realm 供 Identity 租户解析）。
                var form = new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = refreshToken,
                    ["client_id"] = clientId,
                    ["realm"] = _configuration["Identity:Realm"] ?? "openfindbearings"
                };

                // 附加 device_id（Identity 校验刷新时设备绑定）
                if (HttpContext.Request.Cookies.TryGetValue("device_id", out var deviceId) &&
                    !string.IsNullOrEmpty(deviceId))
                {
                    form["device_id"] = deviceId;
                }

                var response = await client.PostAsync($"{authority}/connect/token", new FormUrlEncodedContent(form));
                var json = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Token 刷新失败: {StatusCode}, {Response}", response.StatusCode, json);
                    return null;
                }

                var tokenData = System.Text.Json.JsonDocument.Parse(json);
                var newAccessToken = tokenData.RootElement.GetProperty("access_token").GetString();
                var newRefreshToken = tokenData.RootElement.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : refreshToken;
                var expiresIn = tokenData.RootElement.GetProperty("expires_in").GetInt32();

                if (string.IsNullOrEmpty(newAccessToken))
                {
                    _logger.LogWarning("Token 刷新结果缺少 access_token");
                    return null;
                }

                // 更新 cookie 中的 token claims
                var newPayload = ParseJwtPayload(newAccessToken);
                var updatedClaims = new List<Claim>
                {
                    new Claim(ClaimTypes.NameIdentifier, newPayload.TryGetValue("sub", out var newSub) ? newSub : ""),
                    new Claim(ClaimTypes.Name, newPayload.TryGetValue("name", out var newName) ? newName : newPayload.TryGetValue("preferred_username", out var newUsername) ? newUsername : ""),
                    new Claim("access_token", newAccessToken),
                    new Claim("refresh_token", newRefreshToken ?? ""),
                    new Claim("expires_at", DateTime.UtcNow.AddSeconds(expiresIn).ToString("O"))
                };
                if (newPayload.TryGetValue("email", out var newEmail) && !string.IsNullOrEmpty(newEmail))
                    updatedClaims.Add(new Claim(ClaimTypes.Email, newEmail));
                if (newPayload.TryGetValue("tenant_id", out var newTenantId) && !string.IsNullOrEmpty(newTenantId))
                    updatedClaims.Add(new Claim("tenant_id", newTenantId));
                // 改动说明（2026-11-30 修复）：原实现只保留 role，丢掉 permission/panel_role，
                // 刷新一次就导致所有面板权限失效（菜单空白、页面 403）。改为保留全部非令牌类声明。
                foreach (var roleClaim in cookieClaims.Where(c => c.Type == ClaimTypes.Role))
                    updatedClaims.Add(roleClaim);
                foreach (var c in cookieClaims)
                {
                    if (c.Type == "access_token" || c.Type == "refresh_token" || c.Type == "expires_at"
                        || c.Type == ClaimTypes.NameIdentifier || c.Type == ClaimTypes.Name
                        || c.Type == ClaimTypes.Email || c.Type == "tenant_id" || c.Type == ClaimTypes.Role)
                        continue;
                    updatedClaims.Add(c);
                }

                var identity = new ClaimsIdentity(updatedClaims, CookieAuthenticationDefaults.AuthenticationScheme);
                var principal = new ClaimsPrincipal(identity);
                await HttpContext.SignInAsync(
                    CookieAuthenticationDefaults.AuthenticationScheme,
                    principal,
                    new AuthenticationProperties
                    {
                        IsPersistent = true,
                        ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8)
                    });

                _logger.LogInformation("Token 刷新成功，新有效期 {ExpiresIn} 秒", expiresIn);
                return newAccessToken;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Token 刷新异常");
                return null;
            }
        }

        /// <summary>
        /// 解析 JWT payload 部分（Base64 解码，不做签名验证）
        /// </summary>
        /// <summary>Base64Url 编码（PKCE 用）。</summary>
        private static string Base64UrlEncode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static Dictionary<string, string> ParseJwtPayload(string token)
        {
            var result = new Dictionary<string, string>();
            try
            {
                var parts = token.Split('.');
                if (parts.Length < 2) return result;
                var payload = parts[1];
                payload = payload.Replace('-', '+').Replace('_', '/');
                switch (payload.Length % 4)
                {
                    case 2: payload += "=="; break;
                    case 3: payload += "="; break;
                }
                var bytes = Convert.FromBase64String(payload);
                var json = Encoding.UTF8.GetString(bytes);
                var doc = System.Text.Json.JsonDocument.Parse(json);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    result[prop.Name] = prop.Value.ToString();
                }
            }
            catch { }
            return result;
        }
    }
}
