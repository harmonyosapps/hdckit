using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace HoKit.WinUI.Services;

/// <summary>华为开发者账号登录信息（与原版 UserInfoLike 对齐）。</summary>
public sealed class HuaweiUser
{
    public string UserId { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string JwtToken { get; set; } = "";
    public string Name { get; set; } = "";
    public string NickName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string HeadPictureUrl { get; set; } = "";
    public string NationalCode { get; set; } = "";
    public string TeamId { get; set; } = "";
    public string SiteId { get; set; } = "1";
    public string CountryCode { get; set; } = "CN";
    public string Region { get; set; } = "CN";
    public bool RealName { get; set; }
    public long UpdatedAt { get; set; }

    public string ShowName => !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName : !string.IsNullOrWhiteSpace(NickName) ? NickName : !string.IsNullOrWhiteSpace(Name) ? Name : UserId;
}

public sealed class HuaweiLoginSession
{
    public string AuthUrl { get; init; } = "";
    public bool BrowserOpened { get; init; }
    public Task<HuaweiUser> Result { get; init; } = null!;
    public Action Cancel { get; init; } = () => { };
}

/// <summary>华为开发者账号 OAuth 登录（移植自原版 huawei-oauth.ts）。</summary>
public sealed class HuaweiAccountService
{
    public static HuaweiAccountService Shared { get; } = new();

    private const string UserAgent = "hdckit/2.2.4";
    private const string OpenUserInfoUrl = "https://account.cloud.huawei.com/rest.php?nsp_svc=GOpen.User.getInfo";
    private const int LoginTimeoutMs = 5 * 60 * 1000;
    private static readonly HttpClient Http = CreateHttp();

    private readonly object _gate = new();
    private HuaweiUser? _user;
    private bool _initialized;
    private bool _refreshing;

    public event Action? Changed;
    public HuaweiUser? User { get { lock (_gate) return _user; } }
    public bool SignedIn => User != null;
    public bool Refreshing { get { lock (_gate) return _refreshing; } }

    private static HttpClient CreateHttp()
    {
        var h = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        h.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        return h;
    }

    // ---------------- 区域与端点 ----------------
    public static string NormalizeRegion(string? raw, string fallback = "CN")
    {
        var s = (raw ?? "").Trim();
        return s.ToUpperInvariant() switch
        {
            "1" or "CN" or "CN-CN" => "CN",
            "5" or "SG" => "SG",
            "7" or "DE" or "EU" => "DE",
            "8" or "RU" => "RU",
            _ => fallback
        };
    }

    public static string DetectRegion(string? locale, string? timeZoneId)
    {
        var lower = (locale ?? "").ToLowerInvariant().Replace('_', '-');
        if (lower.StartsWith("zh-cn") || lower.StartsWith("zh-hans")) return "CN";
        if (lower.StartsWith("zh-hk") || lower.StartsWith("zh-tw") || lower.StartsWith("zh-mo") || lower.StartsWith("zh-hant")) return "SG";
        if (lower.StartsWith("ru")) return "RU";
        var tz = timeZoneId ?? "";
        if (tz is "Asia/Shanghai" or "Asia/Chongqing" or "Asia/Urumqi") return "CN";
        if (tz.StartsWith("Asia/")) return "SG";
        if (tz == "Europe/Moscow") return "RU";
        if (tz.StartsWith("Europe/")) return "DE";
        return "CN";
    }

    public static string CurrentRegion()
    {
        var raw = SettingsService.Current.Settings.Region;
        if (string.IsNullOrWhiteSpace(raw) || raw.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return DetectRegion(CultureInfo.CurrentUICulture.Name, TimeZoneInfo.Local.Id);
        }
        return NormalizeRegion(raw);
    }

    public static string DevecoBase(string region) => NormalizeRegion(region) switch
    {
        "SG" => "https://sg.devecostudio.huawei.com",
        "DE" => "https://de.devecostudio.huawei.com",
        "RU" => "https://ru.devecostudio.huawei.com",
        _ => "https://cn.devecostudio.huawei.com"
    };

    public static string AgcBase(string region) => NormalizeRegion(region) switch
    {
        "SG" => "https://connect-api-dra.cloud.huawei.com",
        "DE" => "https://connect-api-dre.cloud.huawei.com",
        "RU" => "https://connect-api-drru.cloud.huawei.com",
        _ => "https://connect-api.cloud.huawei.com"
    };

    private static string SiteIdForRegion(string region) => NormalizeRegion(region) switch { "SG" => "5", "DE" => "7", "RU" => "8", _ => "1" };

    // ---------------- 持久化（DPAPI 加密） ----------------
    private static string StorePath => Path.Combine(ToolLocator.DataDir, "secure", "account.bin");

    public void Initialize()
    {
        lock (_gate)
        {
            if (_initialized) return;
            _initialized = true;
        }
        try
        {
            if (File.Exists(StorePath))
            {
                var plain = Dpapi.Unprotect(File.ReadAllBytes(StorePath));
                var u = JsonSerializer.Deserialize<HuaweiUser>(Encoding.UTF8.GetString(plain));
                if (u != null && !string.IsNullOrEmpty(u.UserId) && !string.IsNullOrEmpty(u.AccessToken))
                {
                    lock (_gate) _user = u;
                    AppLog.Info("Account", "已恢复本地华为账号登录态");
                }
            }
        }
        catch (Exception ex) { AppLog.Warn("Account", "读取账号凭据失败：" + ex.Message); }
        Changed?.Invoke();
        if (SignedIn) _ = Task.Run(() => RefreshAsync(true));
    }

    private void SaveUser(HuaweiUser? user)
    {
        lock (_gate) _user = user;
        try
        {
            if (user == null)
            {
                if (File.Exists(StorePath)) File.Delete(StorePath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
                var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(user));
                File.WriteAllBytes(StorePath, Dpapi.Protect(plain));
            }
        }
        catch (Exception ex) { AppLog.Warn("Account", "保存账号凭据失败：" + ex.Message); }
        Changed?.Invoke();
    }

    public void Logout()
    {
        SaveUser(null);
        AppLog.Info("Account", "已退出华为账号");
    }

    /// <summary>启动或手动刷新账号信息；服务端明确拒绝时清除登录态，网络错误保留本地登录。</summary>
    public async Task<bool> RefreshAsync(bool silent = false)
    {
        var u = User;
        if (u == null) return false;
        lock (_gate) { if (_refreshing) return false; _refreshing = true; }
        Changed?.Invoke();
        try
        {
            var fresh = await FetchUserAsync(u.JwtToken, u.Region);
            if (fresh == null)
            {
                AppLog.Warn("Account", "账号凭据已失效，需重新登录");
                SaveUser(null);
                return false;
            }
            fresh.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            fresh = await EnrichProfileAsync(fresh);
            SaveUser(fresh);
            if (!silent) AppLog.Info("Account", "账号信息已刷新");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("Account", "刷新账号信息失败（保留本地登录）：" + ex.Message);
            return false;
        }
        finally
        {
            lock (_gate) _refreshing = false;
            Changed?.Invoke();
        }
    }

    // ---------------- 登录流程 ----------------
    public async Task<HuaweiLoginSession> StartLoginAsync()
    {
        var configuredRegion = CurrentRegion();
        var tcs = new TaskCompletionSource<HuaweiUser>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = 0;
        CallbackServer? server = null;
        CancellationTokenSource? timeoutCts = null;

        void Finish(HuaweiUser? user, Exception? error)
        {
            if (Interlocked.Exchange(ref finished, 1) != 0) return;
            timeoutCts?.Cancel();
            if (user != null) tcs.TrySetResult(user);
            else tcs.TrySetException(error ?? new Exception("登录失败"));
            try { server?.Dispose(); } catch { }
        }

        async Task<string> OnCallbackAsync(string body)
        {
            var form = ParseForm(body);
            form.TryGetValue("tempToken", out var tempToken);
            if (string.IsNullOrEmpty(tempToken)) throw new Exception("授权回调缺少 tempToken");
            var site = form.TryGetValue("siteId", out var sid) && !string.IsNullOrEmpty(sid) ? sid : form.GetValueOrDefault("site");
            var region = configuredRegion;
            if (!string.IsNullOrEmpty(site)) region = NormalizeRegion(site, configuredRegion);
            else
            {
                var rawToken = tempToken.Split('&')[0].Trim();
                var last = rawToken.Length > 0 ? rawToken[^1].ToString() : "";
                if (last is "1" or "5" or "7" or "8") region = NormalizeRegion(last, configuredRegion);
            }
            var jwt = await ExchangeTempTokenAsync(tempToken, region);
            if (string.IsNullOrEmpty(jwt) && region != configuredRegion)
            {
                region = configuredRegion;
                jwt = await ExchangeTempTokenAsync(tempToken, region);
            }
            if (string.IsNullOrEmpty(jwt)) throw new Exception("验证授权信息失败");
            var fresh = await FetchUserAsync(jwt, region);
            if (fresh == null) throw new Exception("获取用户信息失败");
            fresh.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            fresh = await EnrichProfileAsync(fresh);
            SaveUser(fresh);
            AppLog.Info("Account", "华为账号登录成功");
            Finish(fresh, null);
            return Page(true, "可以关闭此页面，回到 hdckit");
        }

        server = await CallbackServer.StartAsync(OnCallbackAsync);
        var authUrl = $"{DevecoBase(configuredRegion)}/console/DevEcoIDE/apply?port={server.Port}";
        timeoutCts = new CancellationTokenSource();
        var token = timeoutCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(LoginTimeoutMs, token);
                Finish(null, new Exception("登录超时：未收到浏览器回调。若浏览器无法访问 localhost，请检查代理是否绕过本地地址"));
            }
            catch (TaskCanceledException) { }
        });

        var opened = true;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(authUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            opened = false;
            AppLog.Warn("Account", "打开浏览器失败：" + ex.Message);
        }

        return new HuaweiLoginSession
        {
            AuthUrl = authUrl,
            BrowserOpened = opened,
            Result = tcs.Task,
            Cancel = () => Finish(null, new Exception("已取消登录"))
        };
    }

    private static string Page(bool ok, string message)
    {
        static string Esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        return "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>hdckit</title></head>" +
               "<body style=\"font-family:sans-serif;text-align:center;margin-top:96px\">" +
               $"<h2 style=\"color:{(ok ? "#0A6CFF" : "#E84026")}\">{(ok ? "登录成功" : "登录失败")}</h2>" +
               $"<p>{Esc(message)}</p></body></html>";
    }

    private static Dictionary<string, string> ParseForm(string body)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            var k = idx >= 0 ? pair[..idx] : pair;
            var v = idx >= 0 ? pair[(idx + 1)..] : "";
            dict[WebUtility.UrlDecode(k.Replace('+', ' '))] = WebUtility.UrlDecode(v.Replace('+', ' '));
        }
        return dict;
    }

    // ---------------- 华为网络接口 ----------------
    private static async Task<string?> ExchangeTempTokenAsync(string tempToken, string region)
    {
        var token = tempToken.Split('&')[0];
        var url = $"{DevecoBase(region)}/authrouter/auth/api/temptoken/check?site={Uri.EscapeDataString(region)}" +
                  $"&tempToken={Uri.EscapeDataString(token)}&appid=1007&version=4.2.0";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        using var resp = await Http.SendAsync(req);
        var text = (await resp.Content.ReadAsStringAsync()).Trim();
        return resp.StatusCode == HttpStatusCode.OK && text.Length > 0 ? text : null;
    }

    public static async Task<HuaweiUser?> FetchUserAsync(string jwtToken, string region)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{DevecoBase(region)}/authrouter/auth/api/jwToken/check");
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("jwtToken", jwtToken);
        req.Headers.TryAddWithoutValidation("refresh", "true");
        req.Headers.TryAddWithoutValidation("Cache-Control", "no-cache, no-store");
        req.Headers.TryAddWithoutValidation("Pragma", "no-cache");
        using var resp = await Http.SendAsync(req);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return null;
        if (resp.StatusCode != HttpStatusCode.OK) throw new Exception($"用户信息接口返回 {(int)resp.StatusCode}");
        var text = await resp.Content.ReadAsStringAsync();
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); } catch { throw new Exception("用户信息响应不是 JSON"); }
        using (doc)
        {
            var root = doc.RootElement;
            var data = root.TryGetProperty("userInfo", out var ui) && ui.ValueKind == JsonValueKind.Object ? ui : root;
            static string Str(JsonElement e, string k) => e.TryGetProperty(k, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
            var user = new HuaweiUser
            {
                UserId = Str(data, "userId"),
                AccessToken = Str(data, "accessToken") is { Length: > 0 } at ? at : Str(root, "accessToken"),
                JwtToken = jwtToken,
                Name = Str(data, "name"),
                NickName = Str(data, "nickName"),
                NationalCode = Str(data, "nationalCode"),
                TeamId = Str(data, "teamId") is { Length: > 0 } tid ? tid : (Str(root, "teamId")),
                SiteId = SiteIdForRegion(region),
                CountryCode = NormalizeRegion(region),
                Region = NormalizeRegion(region)
            };
            JsonElement? realNameEl = data.TryGetProperty("realName", out var rn) ? rn : root.TryGetProperty("realName", out var rn2) ? rn2 : null;
            user.RealName = NormalizeRealName(realNameEl);
            if (user.UserId.Length == 0 || user.AccessToken.Length == 0) return null;
            if (!user.RealName)
            {
                if (await ProbeRealNameAsync(user, region, Str(data, "teamId"))) user.RealName = true;
            }
            return user;
        }
    }

    private static bool NormalizeRealName(JsonElement? el)
    {
        if (el == null) return false;
        var e = el.Value;
        if (e.ValueKind == JsonValueKind.String)
        {
            var t = (e.GetString() ?? "").Trim();
            if (t.Length == 0 || t.Equals("false", StringComparison.OrdinalIgnoreCase) || t == "0") return false;
            return true;
        }
        return e.ValueKind is JsonValueKind.True || (e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var n) && n != 0);
    }

    private static async Task<bool> ProbeRealNameAsync(HuaweiUser user, string region, string teamId)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{AgcBase(region)}/api/cps/harmony-cert-manage/v1/cert/list");
            req.Headers.TryAddWithoutValidation("User-Agent", "DevEcoStudio/5.0.3 (WindowsNT)");
            req.Headers.TryAddWithoutValidation("oauth2Token", user.AccessToken);
            req.Headers.TryAddWithoutValidation("uid", user.UserId);
            req.Headers.TryAddWithoutValidation("teamId", string.IsNullOrEmpty(teamId) ? user.UserId : teamId);
            req.Headers.TryAddWithoutValidation("Cache-Control", "no-cache, no-store");
            req.Headers.TryAddWithoutValidation("Pragma", "no-cache");
            req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var cts = new CancellationTokenSource(10000);
            using var resp = await Http.SendAsync(req, cts.Token);
            if (resp.StatusCode != HttpStatusCode.OK) return false;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            bool failed = false;
            if (root.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Object && ret.TryGetProperty("code", out var rc))
                failed |= !IsZero(rc);
            if (root.TryGetProperty("code", out var code)) failed |= !IsZero(code);
            if (root.TryGetProperty("result", out var result)) failed |= !IsZero(result);
            return !failed && root.TryGetProperty("certList", out var cl) && cl.ValueKind == JsonValueKind.Array;
        }
        catch { return false; }
    }

    private static bool IsZero(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Null || e.ValueKind == JsonValueKind.Undefined) return true;
        if (e.ValueKind == JsonValueKind.String)
        {
            var s = (e.GetString() ?? "").Trim();
            if (s.Length == 0) return true;
            return long.TryParse(s, out var n) && n == 0;
        }
        if (e.ValueKind == JsonValueKind.Number) return e.TryGetInt64(out var n) && n == 0;
        return false;
    }

    private static async Task<HuaweiUser> EnrichProfileAsync(HuaweiUser user)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, OpenUserInfoUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Content = new StringContent($"access_token={Uri.EscapeDataString(user.AccessToken)}&getNickName=1", Encoding.UTF8, "application/x-www-form-urlencoded");
            using var resp = await Http.SendAsync(req);
            if (resp.StatusCode != HttpStatusCode.OK) return user;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            if (root.TryGetProperty("displayName", out var dn) && dn.ValueKind == JsonValueKind.String) user.DisplayName = dn.GetString() ?? "";
            if (root.TryGetProperty("headPictureURL", out var hp) && hp.ValueKind == JsonValueKind.String) user.HeadPictureUrl = hp.GetString() ?? "";
        }
        catch { }
        return user;
    }
}

/// <summary>同时监听 127.0.0.1 与 ::1 的本地 OAuth 回调服务（授权页以 localhost 回调）。</summary>
internal sealed class CallbackServer : IDisposable
{
    private readonly TcpListener _v4;
    private TcpListener? _v6;
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<string, Task<string>> _onBody;
    private int _disposed;

    public int Port { get; }

    private CallbackServer(TcpListener v4, TcpListener? v6, int port, Func<string, Task<string>> onBody)
    {
        _v4 = v4; _v6 = v6; Port = port; _onBody = onBody;
        _ = Task.Run(() => AcceptLoopAsync(_v4));
        if (_v6 != null) _ = Task.Run(() => AcceptLoopAsync(_v6));
    }

    public static Task<CallbackServer> StartAsync(Func<string, Task<string>> onBody)
    {
        Exception? last = null;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            TcpListener? v4 = null, v6 = null;
            try
            {
                v4 = new TcpListener(IPAddress.Loopback, 0);
                v4.Start();
                int port = ((IPEndPoint)v4.LocalEndpoint).Port;
                try
                {
                    v6 = new TcpListener(IPAddress.IPv6Loopback, port);
                    v6.Start();
                }
                catch (SocketException ex)
                {
                    v6 = null;
                    if (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                    {
                        v4.Stop();
                        continue; // ::1 同端口被占，换端口重试
                    }
                }
                return Task.FromResult(new CallbackServer(v4, v6, port, onBody));
            }
            catch (Exception ex)
            {
                last = ex;
                try { v4?.Stop(); } catch { }
                try { v6?.Stop(); } catch { }
            }
        }
        throw new Exception("无法启动本地登录回调服务" + (last != null ? "：" + last.Message : ""));
    }

    private async Task AcceptLoopAsync(TcpListener listener)
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_cts.Token); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 15000;
                using var stream = client.GetStream();
                var buf = new List<byte>(2048);
                var one = new byte[1];
                while (buf.Count < 32768)
                {
                    int n = await stream.ReadAsync(one.AsMemory(0, 1));
                    if (n <= 0) return;
                    buf.Add(one[0]);
                    int c = buf.Count;
                    if (c >= 4 && buf[c - 4] == '\r' && buf[c - 3] == '\n' && buf[c - 2] == '\r' && buf[c - 1] == '\n') break;
                }
                var head = Encoding.ASCII.GetString(buf.ToArray());
                var lines = head.Split("\r\n");
                var first = lines.Length > 0 ? lines[0].Split(' ') : Array.Empty<string>();
                var method = first.Length > 0 ? first[0] : "";
                var path = first.Length > 1 ? first[1].Split('?')[0] : "/";
                int contentLength = 0;
                foreach (var l in lines)
                {
                    if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(l["Content-Length:".Length..].Trim(), out contentLength);
                }
                if (contentLength > 65536)
                {
                    await SendAsync(stream, 413, "text/plain; charset=utf-8", "Payload Too Large");
                    return;
                }
                var bodyBytes = new byte[contentLength];
                int read = 0;
                while (read < contentLength)
                {
                    int n = await stream.ReadAsync(bodyBytes.AsMemory(read, contentLength - read));
                    if (n <= 0) break;
                    read += n;
                }
                if (method != "POST" || path != "/callback")
                {
                    await SendAsync(stream, 404, "text/plain; charset=utf-8", "Not Found");
                    return;
                }
                var body = Encoding.UTF8.GetString(bodyBytes, 0, read);
                string html;
                int status = 200;
                try
                {
                    html = await _onBody(body);
                }
                catch (Exception ex)
                {
                    status = 400;
                    html = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>hdckit</title></head><body style=\"font-family:sans-serif;text-align:center;margin-top:96px\"><h2 style=\"color:#E84026\">登录失败</h2><p>" +
                           WebUtility.HtmlEncode(ex.Message) + "</p></body></html>";
                }
                await SendAsync(stream, status, "text/html; charset=utf-8", html);
            }
            catch { }
        }
    }

    private static async Task SendAsync(Stream stream, int status, string contentType, string body)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var reason = status == 200 ? "OK" : status == 404 ? "Not Found" : status == 413 ? "Payload Too Large" : "Bad Request";
        var header = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes);
        await stream.WriteAsync(bodyBytes);
        await stream.FlushAsync();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _v4.Stop(); } catch { }
        try { _v6?.Stop(); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}

/// <summary>Windows DPAPI（当前用户）加解密本地账号凭据。</summary>
internal static class Dpapi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static byte[] Protect(byte[] data) => Transform(data, true);
    public static byte[] Unprotect(byte[] data) => Transform(data, false);

    private static byte[] Transform(byte[] input, bool protect)
    {
        var inBlob = new DATA_BLOB { cbData = input.Length, pbData = Marshal.AllocHGlobal(input.Length) };
        DATA_BLOB outBlob;
        try
        {
            Marshal.Copy(input, 0, inBlob.pbData, input.Length);
            bool ok = protect
                ? CryptProtectData(ref inBlob, "hdckit Account", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x01, out outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x01, out outBlob);
            if (!ok) throw new InvalidOperationException("DPAPI 操作失败：" + Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally { LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(inBlob.pbData); }
    }
}