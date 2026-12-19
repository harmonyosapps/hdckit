using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HoKit.WinUI.Services;

/// <summary>华为云端重签名接口调用失败；LoginRequired=true 表示需要重新登录华为账号。</summary>
public sealed class HuaweiCloudException : Exception
{
    public bool LoginRequired { get; }
    public HuaweiCloudException(string message, bool loginRequired = false) : base(message) { LoginRequired = loginRequired; }
}

public sealed class HuaweiCertInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "debug";
    public long CreateTime { get; set; }
    public long ExpireTime { get; set; }
    public string DownloadUrl { get; set; } = "";
    public bool IsExpired => ExpireTime > 0 && ExpireTime < DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public string ExpireDate => ExpireTime <= 0 ? "unknown" : DateTimeOffset.FromUnixTimeMilliseconds(ExpireTime).LocalDateTime.ToString("yyyyMMdd");
    public string ExpireText => ExpireTime <= 0 ? "长期/未知" : DateTimeOffset.FromUnixTimeMilliseconds(ExpireTime).LocalDateTime.ToString("yyyy-MM-dd");
    public string Display => $"{Name} · {Type} · 有效期至 {ExpireText}" + (IsExpired ? "（已过期）" : "") + $" · {Id}";
}

public sealed class HuaweiRegisteredDevice
{
    public string Id { get; set; } = "";
    public string Udid { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string DeviceType { get; set; } = "";
    public long CreateTime { get; set; }
    public string Display => $"{DeviceName} · {Udid}" + (string.IsNullOrEmpty(Id) ? "" : $" · ID {Id}");
}

public sealed class HuaweiDeviceRegistration
{
    public string DeviceName { get; set; } = "";
    public string Udid { get; set; } = "";
    public string DeviceType { get; set; } = "4";
}

public sealed class HuaweiProvisionInfo
{
    public string DownloadUrl { get; set; } = "";
    public string ProvisionId { get; set; } = "";
}

public sealed class CloudPreparedResources
{
    public string CertPath { get; set; } = "";
    public string ProvisionPath { get; set; } = "";
    public string CertId { get; set; } = "";
    public string CertName { get; set; } = "";
    public int DeviceCount { get; set; }
    public bool TestProvision { get; set; } = true;
}

/// <summary>在线设备快照（用于自动注册到华为云端；必须在 UI 线程取好再传入后台重签名）。</summary>
public sealed class OnlineDeviceInfo
{
    public string Serial { get; set; } = "";
    public string Name { get; set; } = "";
    public string Udid { get; set; } = "";
}

/// <summary>
/// 华为开发者平台（DevEco / AGC Cloud Gateway）证书、调试设备、授权文件 API。
/// 逻辑对照原版 packages/signing 中的 HuaweiCertService / HuaweiDeviceService / HuaweiProvisionApiClient。
/// </summary>
public sealed class HuaweiCloudSigning
{
    public static HuaweiCloudSigning Shared { get; } = new();

    private const string UrlCertList = "/api/cps/harmony-cert-manage/v1/cert/list";
    private const string UrlCertAdd = "/api/cps/harmony-cert-manage/v1/cert/add";
    private const string UrlCertDelete = "/api/cps/harmony-cert-manage/v1/cert/delete";
    private const string UrlDeviceList = "/api/cps/device-manage/v1/device/list?start=1&pageSize=100&encodeFlag=0";
    private const string UrlDeviceAdd = "/api/cps/device-manage/v1/device/add";
    private const string UrlDeviceDelete = "/api/cps/device-manage/v1/device/delete";
    private const string UrlProvisionAdd = "/api/cps/provision-manage/v1/provision/add";
    private const string UrlProvisionAddTest = "/api/cps/provision-manage/v1/ide/test/provision/add";
    private const string UrlProvisionDelete = "/api/cps/provision-manage/v1/provision/delete";
    private const string UrlObjectReapply = "/api/amis/app-manage/v1/objects/url/reapply";
    private const string UrlAppBriefInfo = "/api/amis/app-manage/v1/manage/app/brief-info/list";
    private const string UrlCreateProject = "/api/cpms/project-management-service/v1/projects";
    private const string UrlCreateApp = "/api/publish/v3/app";
    private const string UrlServicesAggregateInfo = "/api/cpms/project-service/v1/services-aggregate-info";
    private const string UserAgent = "DevEcoStudio/5.0.3 (WindowsNT)";

    // 与原版 resign-resources.ts hmsProbeSignals 一致的 Ark 字节码特征（仅用于判断是否自动开通 AGC 开放能力）
    private static readonly string[] HmsProbeSignals =
    {
        "@hms.core.map", "mapservice.kit", "com.hms.core.map", "@hms.core.push", "@hms.core.location",
        "@hms.core.liveview", "@hms.core.intents", "@hms.core.safetydetect", "@hms.core.deviceSecurity",
        "@hms.core.autofill", "@hms.core.game"
    };

    private static readonly HttpClient Http = CreateHttp();
    private static readonly JsonSerializerOptions JsonOpts = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static HttpClient CreateHttp()
    {
        var h = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        h.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        return h;
    }

    private static HuaweiUser? Current => HuaweiAccountService.Shared.User;

    private static async Task<HuaweiUser> EnsureUserAsync(bool refresh, CancellationToken ct = default)
    {
        var u = Current;
        if (u == null) throw new HuaweiCloudException("请先登录华为账号：点击左侧栏底部「华为账号 · 未登录」完成登录后重试。", true);
        if (refresh)
        {
            await HuaweiAccountService.Shared.RefreshAsync(true);
            u = Current;
            if (u == null) throw new HuaweiCloudException("华为账号登录已失效，请重新登录华为账号。", true);
        }
        return u;
    }

    private static string ResolveUrl(HuaweiUser user, string path)
        => path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? path : HuaweiAccountService.AgcBase(user.Region) + path;

    private async Task<string> SendAsync(HuaweiUser user, HttpMethod method, string path, string? body, string contentType, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(method, ResolveUrl(user, path));
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("oauth2Token", user.AccessToken);
            req.Headers.TryAddWithoutValidation("uid", user.UserId);
            req.Headers.TryAddWithoutValidation("teamId", string.IsNullOrWhiteSpace(user.TeamId) ? user.UserId : user.TeamId);
            if (body != null)
            {
                req.Content = new StringContent(body, Encoding.UTF8);
                req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            }
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (attempt == 0 && ((int)resp.StatusCode == 401 || (int)resp.StatusCode == 403))
            {
                await HuaweiAccountService.Shared.RefreshAsync(true).ConfigureAwait(false);
                var fresh = Current;
                if (fresh == null) throw new HuaweiCloudException("华为账号登录已失效，请重新登录华为账号。", true);
                user = fresh;
                continue;
            }
            if ((int)resp.StatusCode < 200 || (int)resp.StatusCode >= 300)
                throw new HuaweiCloudException($"华为接口返回 HTTP {(int)resp.StatusCode}" + (text.Length > 0 ? "：" + Trim(text, 180) : ""));
            return text;
        }
    }

    // ---------------- 证书 ----------------
    public async Task<List<HuaweiCertInfo>> ListCertificatesAsync(bool refreshToken = false, CancellationToken ct = default)
    {
        var user = await EnsureUserAsync(refreshToken, ct).ConfigureAwait(false);
        var text = await SendAsync(user, HttpMethod.Post, UrlCertList, "{}", "application/json", ct).ConfigureAwait(false);
        using var doc = ParseDoc(text);
        var root = doc.RootElement;
        if (TryListFailure(root, out var err)) throw new HuaweiCloudException(err);
        if (!root.TryGetProperty("certList", out var arr) || arr.ValueKind != JsonValueKind.Array)
            throw new HuaweiCloudException("华为证书列表响应格式错误：缺少 certList");
        var list = new List<HuaweiCertInfo>();
        foreach (var item in arr.EnumerateArray())
        {
            var cert = MapCert(item);
            if (!string.IsNullOrWhiteSpace(cert.Id)) list.Add(cert);
        }
        return list;
    }

    public async Task<HuaweiCertInfo?> AddDefaultCertificateAsync(CancellationToken ct = default)
    {
        var user = await EnsureUserAsync(true, ct).ConfigureAwait(false);
        if (!File.Exists(ToolLocator.CsrPath)) throw new HuaweiCloudException("缺少随包 CSR 文件：" + ToolLocator.CsrPath);
        var csr = (await File.ReadAllTextAsync(ToolLocator.CsrPath, ct).ConfigureAwait(false)).Trim();
        if (csr.Length == 0) throw new HuaweiCloudException("随包 CSR 文件为空");
        var payload = JsonSerializer.Serialize(new { certName = "hokit_debug", certType = "1", csr, reqSource = "IDE" }, JsonOpts);
        var text = await SendAsync(user, HttpMethod.Post, UrlCertAdd, payload, "application/json", ct).ConfigureAwait(false);
        using var doc = ParseDoc(text);
        var root = doc.RootElement;
        bool ok = IsZeroProp(root, "code") || (root.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Object && IsZeroProp(ret, "code"));
        if (!ok) throw new HuaweiCloudException(DescribeFailure(root, "向华为服务器申请默认证书失败"));
        if (root.TryGetProperty("cert", out var certEl) || root.TryGetProperty("data", out certEl) || root.TryGetProperty("certInfo", out certEl))
        {
            if (certEl.ValueKind == JsonValueKind.Object)
            {
                var mapped = MapCert(certEl);
                if (!string.IsNullOrWhiteSpace(mapped.Id)) return mapped;
            }
        }
        // 新版 CPS 接口只返回 { code: 0 }，重新拉取证书列表匹配最新的 hokit_debug
        var list = await ListCertificatesAsync(false, ct).ConfigureAwait(false);
        return list.Where(c => c.Name == "hokit_debug").OrderByDescending(c => c.CreateTime).FirstOrDefault();
    }

    public async Task DeleteCertificateAsync(string certId, CancellationToken ct = default)
    {
        var user = await EnsureUserAsync(true, ct).ConfigureAwait(false);
        var payload = JsonSerializer.Serialize(new { certIds = new[] { certId } }, JsonOpts);
        var text = await SendAsync(user, HttpMethod.Delete, UrlCertDelete, payload, "application/json", ct).ConfigureAwait(false);
        using var doc = ParseDoc(text);
        var root = doc.RootElement;
        bool ok = IsZeroProp(root, "code") || (root.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Object && IsZeroProp(ret, "code"));
        if (!ok) throw new HuaweiCloudException(DescribeFailure(root, "删除证书失败"));
    }

    // ---------------- 调试设备 ----------------
    public async Task<List<HuaweiRegisteredDevice>> ListDevicesAsync(bool refreshToken = false, CancellationToken ct = default)
    {
        var user = await EnsureUserAsync(refreshToken, ct).ConfigureAwait(false);
        var text = await SendAsync(user, HttpMethod.Get, UrlDeviceList, null, "application/json", ct).ConfigureAwait(false);
        using var doc = ParseDoc(text);
        var root = doc.RootElement;
        if (TryListFailure(root, out var err)) throw new HuaweiCloudException(err);
        if (!root.TryGetProperty("list", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            if (root.TryGetProperty("totalCount", out var tc) && tc.ValueKind == JsonValueKind.Number && tc.TryGetInt32(out var n) && n == 0)
                return new List<HuaweiRegisteredDevice>();
            throw new HuaweiCloudException("华为已注册设备列表响应格式错误：缺少 list");
        }
        var list = new List<HuaweiRegisteredDevice>();
        foreach (var item in arr.EnumerateArray())
        {
            list.Add(new HuaweiRegisteredDevice
            {
                Id = GetStr(item, "id") ?? "",
                Udid = (GetStr(item, "udid") ?? "").Trim(),
                DeviceName = GetStr(item, "deviceName") ?? "",
                DeviceType = GetStr(item, "deviceType") ?? "",
                CreateTime = NormalizeTime(GetLong(item, "createTime"))
            });
        }
        return list;
    }

    public async Task<(bool Success, int Added, string Message)> RegisterDevicesAsync(IReadOnlyList<HuaweiDeviceRegistration> devices, CancellationToken ct = default)
    {
        await EnsureUserAsync(true, ct).ConfigureAwait(false);
        int added = 0;
        var failures = new List<string>();
        foreach (var d in devices)
        {
            try
            {
                var user = Current ?? throw new HuaweiCloudException("请先登录华为账号。", true);
                var payload = JsonSerializer.Serialize(new { deviceName = d.DeviceName, udid = d.Udid, deviceType = d.DeviceType }, JsonOpts);
                var text = await SendAsync(user, HttpMethod.Post, UrlDeviceAdd, payload, "application/json", ct).ConfigureAwait(false);
                using var doc = ParseDoc(text);
                var root = doc.RootElement;
                bool ok = IsZeroProp(root, "code") || (root.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Object && IsZeroProp(ret, "code"));
                if (ok) added++;
                else failures.Add(DescribeFailure(root, "注册调试设备失败"));
            }
            catch (Exception ex) { failures.Add(ex.Message); }
        }
        if (failures.Count == 0) return (true, added, "设备注册成功");
        var reason = string.Join("；", failures.Distinct().Take(3));
        return (added > 0, added, added > 0 ? $"成功 {added} 台，失败 {failures.Count} 台：{reason}" : reason);
    }

    // ---------------- AGC 应用 / 开放能力（原版 HuaweiAppApiClient + HuaweiCapabilityApiClient） ----------------
    private sealed class AgcCloudService
    {
        public string ServiceName { get; set; } = "";
        public string CapabilityKey { get; set; } = "";
        public string ServiceType { get; set; } = "AGC";
        public long Status { get; set; }
        public string? Api { get; set; }
        public string? Permission { get; set; }
    }

    private sealed class OpenCapability
    {
        public string Key { get; set; } = "";
        public string Label { get; set; } = "";
        public string MatchedBy { get; set; } = "";
        public bool AutoSubscribable { get; set; }
    }

    private sealed record CapabilityRule(string Key, string Label, bool AutoSubscribable, Regex[] PermissionPatterns, Regex[] ModulePatterns, string[] ServiceKeywords);

    private static readonly CapabilityRule[] CapabilityRules =
    {
        new("push", "Push Kit 推送服务", true, new[] { new Regex("GET_PUSH_TOKEN", RegexOptions.IgnoreCase), new Regex("PUSH", RegexOptions.IgnoreCase) }, new[] { new Regex("@hms\\.core\\.push", RegexOptions.IgnoreCase), new Regex("pushservice", RegexOptions.IgnoreCase) }, new[] { "push" }),
        new("map", "Map Kit 地图服务", true, Array.Empty<Regex>(), new[] { new Regex("@hms\\.core\\.map", RegexOptions.IgnoreCase), new Regex("mapservice\\.kit", RegexOptions.IgnoreCase), new Regex("com\\.hms\\.core\\.map", RegexOptions.IgnoreCase) }, new[] { "map" }),
        new("hmosLocation", "Location Kit 融合定位", true, Array.Empty<Regex>(), new[] { new Regex("@hms\\.core\\.location", RegexOptions.IgnoreCase), new Regex("@hms\\.core\\.site", RegexOptions.IgnoreCase) }, new[] { "location" }),
        new("liveViewEntry", "Live View 实况窗", true, Array.Empty<Regex>(), new[] { new Regex("@hms\\.core\\.liveview", RegexOptions.IgnoreCase), new Regex("liveview", RegexOptions.IgnoreCase) }, new[] { "liveview" }),
        new("intentsKit", "Intents Kit 意图框架", true, Array.Empty<Regex>(), new[] { new Regex("@hms\\.core\\.intents", RegexOptions.IgnoreCase), new Regex("insightintent", RegexOptions.IgnoreCase) }, new[] { "intent" }),
        new("safetyDetect", "Safety Detect 安全检测", true, Array.Empty<Regex>(), new[] { new Regex("@hms\\.core\\.safetydetect", RegexOptions.IgnoreCase), new Regex("safetydetect", RegexOptions.IgnoreCase) }, new[] { "safetydetect", "safety" }),
        new("deviceVerify", "Device Security 设备安全", true, Array.Empty<Regex>(), new[] { new Regex("@hms\\.core\\.deviceSecurity", RegexOptions.IgnoreCase), new Regex("deviceverify", RegexOptions.IgnoreCase) }, new[] { "deviceverify", "devicesecurity" }),
        new("huaweiAccount", "Account Kit 华为账号", false, Array.Empty<Regex>(), new[] { new Regex("@hms\\.core\\.authentication", RegexOptions.IgnoreCase), new Regex("@hms\\.core\\.account", RegexOptions.IgnoreCase) }, new[] { "account", "huaweiaccount" }),
        new("notificationAgentReminder", "代理提醒服务", true, new[] { new Regex("PUBLISH_AGENT_REMINDER", RegexOptions.IgnoreCase) }, Array.Empty<Regex>(), new[] { "agentreminder", "reminder" }),
        new("textAutoFill", "自动填充服务", true, Array.Empty<Regex>(), new[] { new Regex("@hms\\.core\\.autofill", RegexOptions.IgnoreCase) }, new[] { "autofill" }),
        new("gameLaunchAcceleration", "Game Service 游戏服务", true, Array.Empty<Regex>(), new[] { new Regex("@hms\\.core\\.game", RegexOptions.IgnoreCase) }, new[] { "game" }),
    };

    private async Task<(bool Success, string? AppId, string? ProjectId, string Message)> CheckAppExistsAsync(HuaweiUser user, string packageName, CancellationToken ct)
    {
        var path = $"{UrlAppBriefInfo}?packageNames={Uri.EscapeDataString(packageName)}";
        var text = await SendAsync(user, HttpMethod.Get, path, null, "application/json", ct).ConfigureAwait(false);
        using var doc = ParseDoc(text);
        var root = doc.RootElement;
        bool codeOk = !root.TryGetProperty("code", out var c) || ParseLong(c) == null || ParseLong(c) == 0
                      || (root.TryGetProperty("ret", out var r0) && r0.ValueKind == JsonValueKind.Object && IsZeroProp(r0, "code"))
                      || (root.TryGetProperty("result", out var rs) && ParseLong(rs) == 0);
        if (!codeOk) return (false, null, null, DescribeFailure(root, "查询华为云端包名失败"));
        if (root.TryGetProperty("appInfos", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in arr.EnumerateArray())
                return (true, GetStr(a, "appId") ?? "", GetStr(a, "projectId") ?? "", "云端应用已存在");
        }
        return (true, null, null, "云端尚未注册该应用");
    }

    private static string FormUrlEncoded(IEnumerable<KeyValuePair<string, string>> fields)
        => string.Join("&", fields.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value).Replace("%20", "+")}"));

    private async Task<(bool Success, string ProjectId, string Message)> CreateProjectAsync(HuaweiUser user, string projectName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.TeamId) || string.IsNullOrWhiteSpace(user.UserId))
            return (false, "", "用户信息中缺少 teamId/userId");
        var body = FormUrlEncoded(new Dictionary<string, string>
        {
            ["uid"] = user.UserId, ["teamId"] = user.TeamId, ["name"] = projectName,
            ["createAllianceProjectFlag"] = "1", ["createDevProjectFlag"] = "0", ["createTenantProjectFlag"] = "0"
        });
        var text = await SendAsync(user, HttpMethod.Post, UrlCreateProject, body, "application/x-www-form-urlencoded; charset=UTF-8", ct).ConfigureAwait(false);
        using var doc = ParseDoc(text);
        var root = doc.RootElement;
        bool ok = IsZeroProp(root, "code") || (root.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Object && IsZeroProp(ret, "code"));
        if (!ok) return (false, "", DescribeFailure(root, "创建华为云端项目失败"));
        string projectId = "";
        if (root.TryGetProperty("mapping", out var mp) && mp.ValueKind == JsonValueKind.Object) projectId = GetStr(mp, "projectId") ?? "";
        if (projectId == "") projectId = GetStr(root, "projectId", "id") ?? "";
        return projectId == "" ? (false, "", "创建项目成功，但未返回 projectId") : (true, projectId, "ok");
    }

    private async Task<(bool Success, string AppId, string Message)> CreateAppPackageAsync(HuaweiUser user, string projectId, string appName, string packageName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.TeamId)) return (false, "", "用户信息中缺少 teamId");
        var body = FormUrlEncoded(new Dictionary<string, string>
        {
            ["teamId"] = user.TeamId, ["projectId"] = projectId, ["appName"] = appName,
            ["packageName"] = packageName, ["parentType"] = "13", ["installationFree"] = "0"
        });
        var text = await SendAsync(user, HttpMethod.Post, UrlCreateApp, body, "application/x-www-form-urlencoded; charset=UTF-8", ct).ConfigureAwait(false);
        using var doc = ParseDoc(text);
        var root = doc.RootElement;
        bool ok = IsZeroProp(root, "code") || (root.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Object && IsZeroProp(ret, "code"));
        if (!ok) return (false, "", "创建应用失败: " + DescribeFailure(root, "创建云端应用失败"));
        var appId = GetStr(root, "appId") ?? "";
        return appId == "" ? (false, "", "创建应用成功，但未提取到 appId") : (true, appId, "ok");
    }

    private async Task<(string? AppId, string? ProjectId)> EnsureAppExistsAsync(HuaweiUser user, string packageName, CancellationToken ct)
    {
        var check = await CheckAppExistsAsync(user, packageName, ct).ConfigureAwait(false);
        if (!check.Success) { AppLog.Warn("HuaweiSigning", "查询华为云端应用失败：" + check.Message); return (null, null); }
        if (!string.IsNullOrEmpty(check.AppId)) return (check.AppId, check.ProjectId);
        var suffix = packageName.Split('.').LastOrDefault() ?? "App";
        if (suffix == "") suffix = "App";
        var projectName = $"hdckit_Resign_{suffix}";
        var appName = suffix.Length > 50 ? suffix[..50] : suffix;
        var proj = await CreateProjectAsync(user, projectName, ct).ConfigureAwait(false);
        if (!proj.Success) { AppLog.Warn("HuaweiSigning", "自动创建 AGC 项目失败：" + proj.Message); return (null, null); }
        var app = await CreateAppPackageAsync(user, proj.ProjectId, appName, packageName, ct).ConfigureAwait(false);
        if (!app.Success) { AppLog.Warn("HuaweiSigning", "自动创建 AGC 应用失败：" + app.Message); return (null, null); }
        return (app.AppId, proj.ProjectId);
    }

    private async Task<List<AgcCloudService>?> GetAvailableCapabilitiesAsync(HuaweiUser user, string projectId, string appId, CancellationToken ct)
    {
        var path = $"{UrlServicesAggregateInfo}?projectId={Uri.EscapeDataString(projectId)}&appId={Uri.EscapeDataString(appId)}";
        var text = await SendAsync(user, HttpMethod.Get, path, null, "application/json", ct).ConfigureAwait(false);
        using var doc = ParseDoc(text);
        var root = doc.RootElement;
        bool ok = IsZeroProp(root, "code") || (root.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Object && IsZeroProp(ret, "code"));
        if (!ok) { AppLog.Warn("HuaweiSigning", "拉取华为云端服务字典失败：" + DescribeFailure(root, "拉取服务字典失败")); return null; }
        var services = new List<AgcCloudService>();
        if (root.TryGetProperty("services", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            void AddService(JsonElement s, string fallbackType)
            {
                services.Add(new AgcCloudService
                {
                    ServiceName = GetStr(s, "serviceName") ?? "",
                    CapabilityKey = GetStr(s, "capabilityKey") ?? "",
                    ServiceType = (GetStr(s, "serviceType") is { Length: > 0 } st ? st : fallbackType),
                    Status = GetLong(s, "status"),
                    Api = GetStr(s, "api"),
                    Permission = GetStr(s, "permission"),
                });
            }
            foreach (var srv in arr.EnumerateArray())
            {
                AddService(srv, "AGC");
                if (srv.TryGetProperty("subServices", out var subs) && subs.ValueKind == JsonValueKind.Array)
                {
                    var parentType = GetStr(srv, "serviceType") is { Length: > 0 } pt ? pt : "AGC";
                    foreach (var sub in subs.EnumerateArray()) AddService(sub, parentType);
                }
            }
        }
        return services;
    }

    private async Task<bool> EnableCapabilitiesAsync(HuaweiUser user, string projectId, string appId, List<AgcCloudService> toEnable, CancellationToken ct)
    {
        if (toEnable.Count == 0) return true;
        var bodyObj = new Dictionary<string, List<Dictionary<string, object?>>>();
        foreach (var srv in toEnable)
        {
            string key = srv.ServiceType switch
            {
                "AGC" => "agcReq",
                "AppOrder" => "appOrderReq",
                "Alliance" => "allianceReq",
                _ => (srv.ServiceType.Length > 0 ? char.ToLowerInvariant(srv.ServiceType[0]) + srv.ServiceType[1..] : "agc") + "Req"
            };
            if (!bodyObj.TryGetValue(key, out var list)) bodyObj[key] = list = new List<Dictionary<string, object?>>();
            var item = new Dictionary<string, object?>
            {
                ["serviceType"] = srv.ServiceType,
                ["serviceName"] = srv.ServiceName,
                ["operation"] = 1
            };
            if (srv.Api != null) item["api"] = srv.Api;
            if (srv.Permission != null) item["permission"] = srv.Permission;
            list.Add(item);
        }
        var payload = JsonSerializer.Serialize(bodyObj, JsonOpts);
        var path = $"{UrlServicesAggregateInfo}?projectId={Uri.EscapeDataString(projectId)}&appId={Uri.EscapeDataString(appId)}";
        var text = await SendAsync(user, HttpMethod.Post, path, payload, "application/json", ct).ConfigureAwait(false);
        using var doc = ParseDoc(text);
        var root = doc.RootElement;
        bool ok = IsZeroProp(root, "code") || (root.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Object && IsZeroProp(ret, "code"));
        if (!ok) AppLog.Warn("HuaweiSigning", "开通 AGC 高级能力失败：" + DescribeFailure(root, "开通能力服务被拒绝"));
        return ok;
    }

    private static List<OpenCapability> DetectOpenCapabilities(IReadOnlyList<string> permissions, IReadOnlyList<string> hmsModules)
    {
        var results = new List<OpenCapability>();
        foreach (var rule in CapabilityRules)
        {
            string? matchedBy = null;
            foreach (var perm in permissions)
                if (rule.PermissionPatterns.Any(r => r.IsMatch(perm))) { matchedBy = perm; break; }
            if (matchedBy == null)
                foreach (var mod in hmsModules)
                    if (rule.ModulePatterns.Any(r => r.IsMatch(mod))) { matchedBy = mod; break; }
            if (matchedBy != null)
                results.Add(new OpenCapability { Key = rule.Key, Label = rule.Label, MatchedBy = matchedBy, AutoSubscribable = rule.AutoSubscribable });
        }
        return results;
    }

    private static List<AgcCloudService> MatchAgcServices(IReadOnlyList<AgcCloudService> services, IReadOnlyList<string> permissions, IReadOnlyList<OpenCapability> detected)
    {
        var localPerms = new HashSet<string>(permissions, StringComparer.Ordinal);
        var autoKeys = new HashSet<string>(detected.Where(d => d.AutoSubscribable).Select(d => d.Key), StringComparer.Ordinal);
        var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in CapabilityRules)
        {
            if (!autoKeys.Contains(rule.Key)) continue;
            keywords.Add(rule.Key.ToLowerInvariant());
            foreach (var kw in rule.ServiceKeywords) keywords.Add(kw.ToLowerInvariant());
        }
        var matched = new List<AgcCloudService>();
        foreach (var svc in services)
        {
            if (svc.ServiceName == "com.huawei.service.iap") continue;
            if (!string.IsNullOrEmpty(svc.Permission))
            {
                var declared = svc.Permission.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0);
                if (declared.Any(localPerms.Contains)) { matched.Add(svc); continue; }
            }
            var target = ($"{svc.ServiceName}|{svc.CapabilityKey}").ToLowerInvariant();
            if (keywords.Any(kw => target.Contains(kw))) matched.Add(svc);
        }
        return matched;
    }

    /// <summary>扫描 HAP/HSP/.app（含嵌套包）中的 .abc 字节码，返回命中的 @hms 特征串；对应原版 probeArkCompilerMatchedApis。</summary>
    private static async Task<List<string>> ProbeHmsModulesAsync(string? inputPath, CancellationToken ct)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath)) return found.ToList();
        var needles = HmsProbeSignals.Select(s => (Text: s, Bytes: Encoding.ASCII.GetBytes(s))).ToArray();
        try
        {
            await using var fs = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
            await ScanZipAsync(fs, 0, needles, found, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { AppLog.Warn("HuaweiSigning", "扫描应用包 @hms 能力特征失败（按纯测试处理）：" + ex.Message); }
        return found.ToList();

        static void ScanAbc(byte[] buf, int length, (string Text, byte[] Bytes)[] sigs, HashSet<string> hits)
        {
            var span = buf.AsSpan(0, length);
            foreach (var sig in sigs)
            {
                if (hits.Contains(sig.Text)) continue;
                if (span.IndexOf(sig.Bytes) >= 0) hits.Add(sig.Text);
            }
        }

        async Task ScanZipAsync(Stream stream, int depth, (string Text, byte[] Bytes)[] sigs, HashSet<string> hits, CancellationToken token)
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Length <= 0) continue;
                var name = entry.FullName.ToLowerInvariant();
                bool isAbc = name.EndsWith("modules.abc", StringComparison.Ordinal);
                bool isNested = depth < 2 && (name.EndsWith(".hap", StringComparison.Ordinal) || name.EndsWith(".hsp", StringComparison.Ordinal) || name.EndsWith(".zip", StringComparison.Ordinal) || name.EndsWith(".app", StringComparison.Ordinal));
                if (!isAbc && !isNested) continue;
                if (isAbc)
                {
                    if (entry.Length > 32L * 1024 * 1024 || hits.Count >= sigs.Length) continue;
                    await using var es = entry.Open();
                    using var ms = new MemoryStream((int)entry.Length);
                    await es.CopyToAsync(ms, token).ConfigureAwait(false);
                    ScanAbc(ms.GetBuffer(), (int)ms.Length, sigs, hits);
                    if (hits.Count >= sigs.Length) return;
                }
                else
                {
                    if (entry.Length > 256L * 1024 * 1024) continue;
                    await using var es = entry.Open();
                    using var ms = new MemoryStream((int)entry.Length);
                    await es.CopyToAsync(ms, token).ConfigureAwait(false);
                    ms.Position = 0;
                    try { await ScanZipAsync(ms, depth + 1, sigs, hits, token).ConfigureAwait(false); }
                    catch (InvalidDataException) { /* 不是 zip 的嵌套条目忽略 */ }
                    if (hits.Count >= sigs.Length) return;
                }
            }
        }
    }

    private async Task<(bool Enabled, string AppId)> EnsureCloudCapabilitiesAsync(HuaweiUser user, string? inputPath, string packageName, IReadOnlyList<string> permissions, Action<int, string> report, CancellationToken ct)
    {
        var modules = await ProbeHmsModulesAsync(inputPath, ct).ConfigureAwait(false);
        var detected = DetectOpenCapabilities(permissions, modules);
        var autoCaps = detected.Where(d => d.AutoSubscribable).ToList();
        if (autoCaps.Count == 0) return (false, "");
        report(44, $"检测到开放能力（{string.Join("、", autoCaps.Select(c => c.Label))}），正在关联华为云端 AGC 应用…");
        try
        {
            var app = await EnsureAppExistsAsync(user, packageName, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(app.AppId) || string.IsNullOrEmpty(app.ProjectId))
            {
                AppLog.Warn("HuaweiSigning", "AGC 云端应用关联失败（若原包名已被他人占用可先改包名），本次回退纯测试授权");
                return (false, "");
            }
            report(45, "正在拉取并自动开通 AGC 免审开放能力…");
            var services = await GetAvailableCapabilitiesAsync(user, app.ProjectId!, app.AppId!, ct).ConfigureAwait(false);
            if (services == null) return (false, app.AppId!);
            var matched = MatchAgcServices(services, permissions, autoCaps);
            if (matched.Count == 0) return (false, app.AppId!);
            var missing = matched.Where(s => s.Status != 1).ToList();
            if (missing.Count > 0)
            {
                var ok = await EnableCapabilitiesAsync(user, app.ProjectId!, app.AppId!, missing, ct).ConfigureAwait(false);
                if (!ok) AppLog.Warn("HuaweiSigning", "部分 AGC 开放能力订阅失败");
            }
            report(45, $"已关联 AGC 应用并订阅开放能力 {matched.Count} 项，将申请全能力调试授权文件");
            return (true, app.AppId!);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn("HuaweiSigning", "云端开放能力开通异常，改用测试授权：" + ex.Message);
            return (false, "");
        }
    }

    // ---------------- 授权文件（Profile） ----------------
    public async Task<HuaweiProvisionInfo> AddProvisionAsync(string packageName, string appId, IReadOnlyList<string> deviceIds, string certId, IReadOnlyList<string> aclPermissions, bool hasCapabilities, CancellationToken ct = default)
    {
        var user = await EnsureUserAsync(true, ct).ConfigureAwait(false);
        object payloadObj = hasCapabilities
            ? new { certList = new[] { certId }, packageName, deviceList = deviceIds.ToArray(), provisionName = packageName, aclPermissionList = aclPermissions.ToArray(), appId, provisionType = "1", reqSource = "IDE" }
            : new { certList = new[] { certId }, packageName, deviceList = deviceIds.ToArray(), provisionName = packageName, aclPermissionList = aclPermissions.ToArray() };
        var payload = JsonSerializer.Serialize(payloadObj, JsonOpts);
        var text = await SendAsync(user, HttpMethod.Post, hasCapabilities ? UrlProvisionAdd : UrlProvisionAddTest, payload, "application/json", ct).ConfigureAwait(false);
        using var doc = ParseDoc(text);
        var root = doc.RootElement;
        long? code = null;
        if (root.TryGetProperty("code", out var c)) code = ParseLong(c);
        if (code == null && root.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Object && ret.TryGetProperty("code", out var rc)) code = ParseLong(rc);
        if (code != 0) throw new HuaweiCloudException(DescribeFailure(root, "向华为云端申请调试授权文件失败"));
        string downloadUrl = "";
        string provisionId = "";
        if (root.TryGetProperty("provisionInfo", out var pi) && pi.ValueKind == JsonValueKind.Object)
        {
            downloadUrl = GetStr(pi, "provisionFileUrl") ?? "";
            provisionId = GetStr(pi, "id") ?? "";
        }
        if (downloadUrl == "") downloadUrl = GetStr(root, "provisionFileUrl") ?? "";
        if (provisionId == "") provisionId = GetStr(root, "id", "provisionId") ?? "";
        if (root.TryGetProperty("ret", out var ret2) && ret2.ValueKind == JsonValueKind.Object)
        {
            if (downloadUrl == "") downloadUrl = GetStr(ret2, "downloadUrl") ?? "";
            if (provisionId == "") provisionId = GetStr(ret2, "id") ?? "";
        }
        if (string.IsNullOrWhiteSpace(downloadUrl)) throw new HuaweiCloudException("华为服务器创建授权文件成功，但未返回下载地址");
        return new HuaweiProvisionInfo { DownloadUrl = downloadUrl, ProvisionId = provisionId };
    }

    public async Task DeleteProvisionAsync(string provisionId, CancellationToken ct = default)
    {
        var user = await EnsureUserAsync(false, ct).ConfigureAwait(false);
        var path = $"{UrlProvisionDelete}?id={Uri.EscapeDataString(provisionId)}";
        var text = await SendAsync(user, HttpMethod.Delete, path, "{}", "application/json", ct).ConfigureAwait(false);
        using var doc = ParseDoc(text);
        var root = doc.RootElement;
        bool ok = IsZeroProp(root, "code") || (root.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Object && IsZeroProp(ret, "code"));
        if (!ok) throw new HuaweiCloudException(DescribeFailure(root, "销毁云端临时授权文件失败"));
    }

    private async Task<string> ReapplyObjectIdAsync(HuaweiUser user, string objectId, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new { sourceUrls = new[] { objectId } }, JsonOpts);
        var text = await SendAsync(user, HttpMethod.Post, UrlObjectReapply, payload, "application/json", ct).ConfigureAwait(false);
        using var doc = ParseDoc(text);
        var root = doc.RootElement;
        bool ok = IsZeroProp(root, "code") || (root.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Object && IsZeroProp(ret, "code"));
        if (ok && root.TryGetProperty("urlsInfo", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var url = GetStr(item, "newUrl") ?? "";
                if (url != "") return url;
            }
        }
        throw new HuaweiCloudException("华为云端 ObjectId 换取下载直链失败：" + DescribeFailure(root, "无有效下载地址"));
    }

    private async Task DownloadAsync(HuaweiUser user, string urlOrObjectId, string savePath, CancellationToken ct)
    {
        var url = urlOrObjectId.Trim();
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = await ReapplyObjectIdAsync(user, url, ct).ConfigureAwait(false);
        var tmp = savePath + ".downloading";
        try
        {
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw new HuaweiCloudException($"下载华为云端文件失败：HTTP {(int)resp.StatusCode}");
            await using (var fs = File.Create(tmp))
                await resp.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
            var len = new FileInfo(tmp).Length;
            if (len == 0) throw new HuaweiCloudException("从华为服务器下载的文件为空");
            File.Move(tmp, savePath, true);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }

    // ---------------- 高层：准备完整重签资源 ----------------
    public async Task<CloudPreparedResources> PrepareResignAsync(
        string bundleName,
        IReadOnlyList<string> permissions,
        string? selectedCertId,
        string? targetUdid,
        IReadOnlyList<OnlineDeviceInfo> onlineDevices,
        string? inputPath,
        bool enableCloudCapabilities,
        string certsDir,
        string provisionsDir,
        Action<int, string> report,
        CancellationToken ct = default)
    {
        report(26, "正在刷新华为账号凭据…");
        await EnsureUserAsync(true, ct).ConfigureAwait(false);
        report(30, "正在从华为服务器获取已注册调试设备…");
        var registered = await ListDevicesAsync(false, ct).ConfigureAwait(false);

        string autoRegFailure = "";
        var registeredUdids = new HashSet<string>(registered.Where(d => d.Udid.Length == 64).Select(d => d.Udid.ToUpperInvariant()));
        var toRegister = onlineDevices
            .Where(d => d.Udid.Length == 64 && !registeredUdids.Contains(d.Udid.ToUpperInvariant()))
            .Select(d => new HuaweiDeviceRegistration { DeviceName = BuildRegisteredDeviceName(d.Name, d.Serial), Udid = d.Udid.ToUpperInvariant(), DeviceType = "4" })
            .ToList();
        if (toRegister.Count > 0)
        {
            report(32, $"发现 {toRegister.Count} 台在线设备未注册，正在自动注册到华为服务器…");
            var reg = await RegisterDevicesAsync(toRegister, ct).ConfigureAwait(false);
            if (reg.Added > 0) registered = await ListDevicesAsync(false, ct).ConfigureAwait(false);
            if (!reg.Success) autoRegFailure = reg.Message;
        }
        if (registered.Count == 0)
            throw new HuaweiCloudException(autoRegFailure != ""
                ? "没有可用的已注册调试设备：" + autoRegFailure
                : "华为云端没有已注册的调试设备：请连接设备后重试，或先在华为开发者平台注册调试设备");

        var target = registered;
        var udid = (targetUdid ?? "").Trim();
        if (udid.Length > 0)
        {
            target = registered.Where(d => d.Udid.Equals(udid, StringComparison.OrdinalIgnoreCase)).ToList();
            if (target.Count == 0) throw new HuaweiCloudException("未在华为云端已注册设备列表中找到当前设备的 UDID，请确认该设备已在华为开发者平台注册");
        }
        var deviceIds = target.Select(d => d.Id).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
        if (deviceIds.Count == 0) throw new HuaweiCloudException("华为云端设备列表数据异常：缺少有效设备 ID");
        report(36, $"已核对华为云端调试设备：共 {registered.Count} 台，本次授权文件包含 {target.Count} 台");

        report(38, "正在从华为服务器获取签名证书列表…");
        var certs = await ListCertificatesAsync(false, ct).ConfigureAwait(false);
        HuaweiCertInfo? cert;
        if (!string.IsNullOrWhiteSpace(selectedCertId))
        {
            cert = certs.FirstOrDefault(c => c.Id == selectedCertId);
            if (cert == null) throw new HuaweiCloudException("未在华为云端证书列表中找到指定 ID 的证书");
            if (cert.IsExpired) throw new HuaweiCloudException("选中的华为云端证书已过期，请重新申请证书");
            report(40, $"已选中华为云端证书：{cert.Name}（有效期至 {cert.ExpireText}）");
        }
        else
        {
            cert = certs.Where(c => c.Name == "hokit_debug" && !c.IsExpired).OrderByDescending(c => c.CreateTime).FirstOrDefault();
            if (cert == null)
            {
                report(39, "华为云端未找到可用的 hokit_debug 调试证书，正在使用随包 CSR 向华为服务器申请默认调试证书…");
                cert = await AddDefaultCertificateAsync(ct).ConfigureAwait(false);
                if (cert == null) throw new HuaweiCloudException("向华为服务器申请默认调试证书失败：证书列表中没有新生成的 hokit_debug 证书");
            }
            report(40, $"已从华为服务器获取调试证书：{cert.Name}（有效期至 {cert.ExpireText}）");
        }

        Directory.CreateDirectory(certsDir);
        Directory.CreateDirectory(provisionsDir);
        var certPath = Path.Combine(certsDir, $"{Sanitize(cert.Name.Length > 0 ? cert.Name : cert.Id)}_{Sanitize(cert.Id)}_{cert.ExpireDate}.cer");
        if (!File.Exists(certPath) || new FileInfo(certPath).Length == 0)
        {
            if (string.IsNullOrWhiteSpace(cert.DownloadUrl)) throw new HuaweiCloudException("华为云端未返回该证书的下载地址");
            report(41, "正在从华为服务器下载签名证书（.cer）…");
            var u = Current ?? await EnsureUserAsync(false, ct).ConfigureAwait(false);
            await DownloadAsync(u, cert.DownloadUrl, certPath, ct).ConfigureAwait(false);
        }
        report(42, $"华为签名证书已就绪：{Path.GetFileName(certPath)}（{new FileInfo(certPath).Length} 字节）");

        var perms = permissions.Select(p => (p ?? "").Trim()).Where(p => p.Length > 0).OrderBy(p => p, StringComparer.Ordinal).ToList();
        var permsHash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(string.Join(",", perms)))).ToLowerInvariant()[..8];
        var modeSuffix = enableCloudCapabilities ? "" : "_test";
        var provisionPath = Path.Combine(provisionsDir, $"{Sanitize(bundleName)}_{Sanitize(cert.Id)}_{permsHash}{modeSuffix}.p7b");
        var metaPath = provisionPath + ".devices";
        var deviceKey = string.Join("|", deviceIds.OrderBy(x => x, StringComparer.Ordinal));
        bool needCreate = !File.Exists(provisionPath) || new FileInfo(provisionPath).Length == 0 || !File.Exists(metaPath) || File.ReadAllText(metaPath).Trim() != deviceKey;
        bool usedCapabilities = false;
        if (!needCreate)
        {
            report(44, "已复用本地缓存中从华为服务器获取的调试授权文件（.p7b）");
        }
        else
        {
            try { if (File.Exists(provisionPath)) File.Delete(provisionPath); } catch { }
            bool hasCapabilities = false;
            string appId = "";
            if (enableCloudCapabilities)
            {
                var uCap = Current ?? await EnsureUserAsync(false, ct).ConfigureAwait(false);
                var cap = await EnsureCloudCapabilitiesAsync(uCap, inputPath, bundleName, perms, report, ct).ConfigureAwait(false);
                hasCapabilities = cap.Enabled;
                appId = cap.AppId;
                usedCapabilities = hasCapabilities;
            }
            var acl = HuaweiAclPermissions.Filter(perms);
            report(46, hasCapabilities
                ? $"正在向华为云端申请全能力调试授权文件（.p7b）：设备 {target.Count} 台，AGC 应用 {appId}，受限权限 ACL {acl.Count} 项…"
                : $"正在向华为云端申请测试调试授权文件（.p7b）：设备 {target.Count} 台，受限权限 ACL {acl.Count} 项…");
            var prov = await AddProvisionAsync(bundleName, appId, deviceIds, cert.Id, acl, hasCapabilities, ct).ConfigureAwait(false);
            report(49, "正在从华为服务器下载调试授权文件（.p7b）…");
            var u = Current ?? await EnsureUserAsync(false, ct).ConfigureAwait(false);
            await DownloadAsync(u, prov.DownloadUrl, provisionPath, ct).ConfigureAwait(false);
            if (!File.Exists(provisionPath) || new FileInfo(provisionPath).Length == 0) throw new HuaweiCloudException("下载的调试授权文件为空");
            try { await File.WriteAllTextAsync(metaPath, deviceKey, Encoding.UTF8, ct).ConfigureAwait(false); } catch { }
            if (!string.IsNullOrWhiteSpace(prov.ProvisionId))
            {
                report(50, "正在销毁华为云端临时授权记录，避免占用账号配额…");
                try { await DeleteProvisionAsync(prov.ProvisionId, ct).ConfigureAwait(false); }
                catch (Exception ex) { AppLog.Warn("HuaweiSigning", "销毁云端临时授权记录失败（不影响本地签名）：" + ex.Message); }
            }
        }
        report(55, $"华为云端签名资源已就绪：证书 {cert.Name}，授权文件 {Path.GetFileName(provisionPath)}，包含设备 {target.Count} 台");
        return new CloudPreparedResources
        {
            CertPath = certPath,
            ProvisionPath = provisionPath,
            CertId = cert.Id,
            CertName = cert.Name,
            DeviceCount = target.Count,
            TestProvision = !usedCapabilities
        };
    }

    // ---------------- 辅助 ----------------
    public static string BuildRegisteredDeviceName(string? deviceName, string? shortId)
    {
        var id = (shortId ?? "").Trim();
        var name = string.IsNullOrWhiteSpace(deviceName) ? "设备" : deviceName.Trim();
        if (id.Length == 0) return name;
        var suffix = $"（{id}）";
        return name.EndsWith(suffix, StringComparison.Ordinal) ? name : name + suffix;
    }

    private static HuaweiCertInfo MapCert(JsonElement item)
    {
        var typeRaw = GetStr(item, "certType") ?? "";
        var type = typeRaw == "1" ? "debug" : (typeRaw == "0" ? "release" : (typeRaw == "" ? "debug" : "release"));
        return new HuaweiCertInfo
        {
            Id = GetStr(item, "id") ?? "",
            Name = GetStr(item, "certName") ?? "",
            Type = type,
            CreateTime = NormalizeTime(GetLong(item, "createTime")),
            ExpireTime = NormalizeTime(GetLong(item, "expireTime")),
            DownloadUrl = GetStr(item, "certObjectId", "certDownloadUrl", "sourceUrls", "certFileUrl", "certUrl") ?? ""
        };
    }

    private static JsonDocument ParseDoc(string text)
    {
        try { return JsonDocument.Parse(text); }
        catch { throw new HuaweiCloudException("华为服务器返回的不是有效 JSON：" + Trim(text, 160)); }
    }

    private static bool TryListFailure(JsonElement root, out string message)
    {
        message = "";
        long? code = null;
        if (root.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Object && ret.TryGetProperty("code", out var rc)) code = ParseLong(rc);
        if (code == null && root.TryGetProperty("code", out var c)) code = ParseLong(c);
        if (code == null && root.TryGetProperty("result", out var r)) code = ParseLong(r);
        if (code == null || code == 0) return false;
        message = DescribeFailure(root, "获取华为云端数据失败");
        return true;
    }

    private static string DescribeFailure(JsonElement root, string fallback)
    {
        string msg = "";
        string code = "";
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Object)
            {
                msg = GetStr(ret, "msg", "message") ?? "";
                code = GetStr(ret, "code") ?? "";
            }
            if (msg == "") msg = GetStr(root, "message", "msg", "errorMsg", "errMsg") ?? "";
            if (code == "") code = GetStr(root, "code", "result", "retCode", "errorCode") ?? "";
        }
        msg = System.Text.RegularExpressions.Regex.Replace(msg, @"^\[[^\]]+\]\s*", "").Trim();
        if (msg == "") msg = fallback;
        if (code != "" && code != "0") msg += $" (错误码: {code})";
        return msg;
    }

    private static bool IsZeroProp(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var p)) return false;
        var v = ParseLong(p);
        return v == 0;
    }

    private static long? ParseLong(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var n)) return n;
        if (e.ValueKind == JsonValueKind.String)
        {
            var s = (e.GetString() ?? "").Trim();
            if (long.TryParse(s, out var v)) return v;
        }
        return null;
    }

    private static long GetLong(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object) return 0;
        foreach (var n in names)
        {
            if (!obj.TryGetProperty(n, out var p)) continue;
            var v = ParseLong(p);
            if (v.HasValue) return v.Value;
        }
        return 0;
    }

    private static string? GetStr(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        foreach (var n in names)
        {
            if (!obj.TryGetProperty(n, out var p)) continue;
            if (p.ValueKind == JsonValueKind.String) return p.GetString() ?? "";
            if (p.ValueKind == JsonValueKind.Number) return p.GetRawText();
        }
        return null;
    }

    private static long NormalizeTime(long v)
    {
        // 兼容秒与毫秒时间戳
        if (v > 0 && v < 100_000_000_000L) return v * 1000;
        return v;
    }

    private static string Sanitize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s) sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '.' || ch == '-' ? ch : '_');
        return sb.Length == 0 ? "default" : sb.ToString();
    }

    private static string Trim(string s, int max)
    {
        s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }
}

/// <summary>可写入 AGC 调试 Profile 的受限开放权限集合（提取自原版 hap-core 的 RESTRICTED_PERMISSION_CATEGORIES）。</summary>
public static class HuaweiAclPermissions
{
    private static readonly HashSet<string> Restricted = new(StringComparer.Ordinal)
    {
        "ohos.permission.ACCESS_DDK_DRIVERS", "ohos.permission.ACCESS_DDK_HID", "ohos.permission.ACCESS_DDK_SCSI_PERIPHERAL",
        "ohos.permission.ACCESS_DDK_USB", "ohos.permission.ACCESS_DDK_USB_SERIAL", "ohos.permission.ACCESS_DIGITAL_IDENTITY",
        "ohos.permission.ACCESS_DISK_PHY_INFO", "ohos.permission.ACCESS_DLP_SERVICE", "ohos.permission.ACCESS_FIDO2_ONLINEAUTH",
        "ohos.permission.ACCESS_GAME_BUDDY_SERVICE", "ohos.permission.ACCESS_NET_TRACE_INFO", "ohos.permission.ACCESS_SE_KEY",
        "ohos.permission.ACCESS_USER_FULL_DISK", "ohos.permission.ACCESS_VIRTUAL_SCREEN", "ohos.permission.ALLOW_ACCESSORY_ACCESS",
        "ohos.permission.ALLOW_EXTERNAL_NATIVE_CODE", "ohos.permission.ALLOW_USE_BM", "ohos.permission.AUTO_RESTORE_MAIN_WINDOW",
        "ohos.permission.CAPTURE_PLAYBACK_DOWNLINK", "ohos.permission.CHECK_CALL_LOG", "ohos.permission.CONTROL_DEVICE",
        "ohos.permission.CRYPTO_EXTENSION_REGISTER", "ohos.permission.CUSTOM_SANDBOX", "ohos.permission.CUSTOM_SCREEN_RECORDING",
        "ohos.permission.CUSTOMIZE_SAVE_BUTTON", "ohos.permission.DETECT_DEVICE", "ohos.permission.DLP_GET_HIDE_STATUS",
        "ohos.permission.FILE_ACCESS_PERSIST", "ohos.permission.FLOAT_VIEW", "ohos.permission.GET_ABILITY_INFO",
        "ohos.permission.GET_CALL_TRANSFER_INFO", "ohos.permission.GET_ETHERNET_LOCAL_MAC", "ohos.permission.GET_IP_MAC_INFO",
        "ohos.permission.GET_NETWORK_STATS", "ohos.permission.GET_WIFI_LOCAL_MAC", "ohos.permission.GET_WIFI_PEERS_MAC",
        "ohos.permission.HOOK_KEY_EVENT", "ohos.permission.INPUT_DEVICE_CONFIGURATOR", "ohos.permission.INPUT_MONITORING",
        "ohos.permission.INTERCEPT_INPUT_EVENT", "ohos.permission.KEEP_BACKGROUND_RUNNING_SPECIAL_SCENARIO", "ohos.permission.KEEP_BACKGROUND_RUNNING_SYSTEM",
        "ohos.permission.KNOCK_COLLABORATION", "ohos.permission.LINKTURBO", "ohos.permission.MANAGE_APN_SETTING",
        "ohos.permission.MANAGE_BLUETOOTH_ADVERTISER_NAME", "ohos.permission.MANAGE_CALL_FOR_DEVICES", "ohos.permission.MANAGE_MEDIA_RESOURCES_FOR_PUBLIC",
        "ohos.permission.MANAGE_PASTEBOARD_APP_SHARE_OPTION", "ohos.permission.MANAGE_RECENT_SNAPSHOT", "ohos.permission.MANAGE_SANDBOX_BUNDLE",
        "ohos.permission.MANAGE_SCREEN_TIME_GUARD", "ohos.permission.MANAGE_SKILL", "ohos.permission.MANAGE_UDMF_APP_SHARE_OPTION",
        "ohos.permission.PERSISTENT_BLUETOOTH_PEERS_MAC", "ohos.permission.PERSONAL_MANAGE_RESTRICTIONS", "ohos.permission.PRELOAD_FILE",
        "ohos.permission.PRINTER_DRIVER", "ohos.permission.READ_AUDIO", "ohos.permission.READ_CONTACTS",
        "ohos.permission.READ_IMAGEVIDEO", "ohos.permission.READ_LOCAL_DEVICE_NAME", "ohos.permission.READ_PASTEBOARD",
        "ohos.permission.READ_WHOLE_CALENDAR", "ohos.permission.READ_WRITE_DESKTOP_DIRECTORY", "ohos.permission.READ_WRITE_USB_DEV",
        "ohos.permission.READ_WRITE_USER_FILE", "ohos.permission.REGISTER_OBJECTEDITOR_EXTENSION", "ohos.permission.SET_PAC_URL",
        "ohos.permission.SET_SYSTEMSHARE_APPLAUNCHTRUSTLIST", "ohos.permission.SET_TELEPHONY_ESIM_STATE_OPEN", "ohos.permission.SET_WINDOW_ALPHA",
        "ohos.permission.SET_WINDOW_TOUCH_AREAS", "ohos.permission.SHORT_TERM_WRITE_IMAGEVIDEO", "ohos.permission.START_PROVISIONING_MESSAGE",
        "ohos.permission.SUBSCRIBE_NOTIFICATION", "ohos.permission.SYSTEM_FLOAT_WINDOW", "ohos.permission.USE_FLOAT_BALL",
        "ohos.permission.USE_FRAUD_APP_PICKER", "ohos.permission.USE_FRAUD_CALL_LOG_PICKER", "ohos.permission.USE_FRAUD_MESSAGES_PICKER",
        "ohos.permission.WEB_NATIVE_MESSAGING", "ohos.permission.WRITE_AUDIO", "ohos.permission.WRITE_CONTACTS",
        "ohos.permission.WRITE_IMAGEVIDEO", "ohos.permission.WRITE_WHOLE_CALENDAR"
    };

    public static bool IsRestricted(string permission) => Restricted.Contains(permission);
    public static List<string> Filter(IEnumerable<string> permissions)
        => permissions.Where(p => !string.IsNullOrWhiteSpace(p) && Restricted.Contains(p)).Distinct(StringComparer.Ordinal).ToList();
}