using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HoKit.WinUI.Models;

namespace HoKit.WinUI.Services;

/// <summary>应用仓库：对接 HoKit 服务端 app-catalog 接口（列表/搜索/分类/排序/分页、镜像下载与 SHA-256 校验）。</summary>
public sealed class RepositoryService
{
    public static RepositoryService Shared { get; } = new();
    public const string DefaultEndpoint = "https://hokit.sparkcove.cn/api/hokit-admin";
    public string Endpoint { get; set; } = DefaultEndpoint;
    private readonly HttpClient _http = CreateHttpClient();
    public ObservableCollection<RepositoryItem> Items { get; } = new();

    private static HttpClient CreateHttpClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        try { h.DefaultRequestHeaders.UserAgent.ParseAdd("HoKit-WinUI/2.1.2"); } catch { }
        return h;
    }

    public static string NormalizeEndpoint(string? endpoint)
    {
        var ep = string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint!.Trim();
        if (ep.Contains("/api/repository/catalog", StringComparison.OrdinalIgnoreCase)) ep = DefaultEndpoint;
        var hash = ep.IndexOf('#'); if (hash >= 0) ep = ep[..hash];
        var qi = ep.IndexOf('?'); if (qi >= 0) ep = ep[..qi];
        ep = ep.TrimEnd('/');
        if (!ep.EndsWith("/client/app-catalog", StringComparison.OrdinalIgnoreCase)) ep += "/client/app-catalog";
        return ep;
    }

    private static string ResolveUrlStatic(string raw, string origin)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return raw;
        return origin.TrimEnd('/') + (raw.StartsWith('/') ? raw : "/" + raw);
    }

    public async Task<RepositoryQueryResult> FetchPageAsync(string? query = null, string? category = null, string? sort = "popular", int page = 1, int size = 24, CancellationToken ct = default)
    {
        var catalog = NormalizeEndpoint(Endpoint);
        Endpoint = catalog;
        var origin = new Uri(catalog).GetLeftPart(UriPartial.Authority);
        var sortValue = string.IsNullOrWhiteSpace(sort) ? "popular" : sort!;
        var url = catalog + $"?q={Uri.EscapeDataString((query ?? "").Trim())}&category={Uri.EscapeDataString((category ?? "").Trim())}&sort={Uri.EscapeDataString(sortValue)}&page={Math.Max(1, page)}&size={Math.Clamp(size, 1, 60)}";
        var text = await _http.GetStringAsync(url, ct);
        return ParsePage(text, origin, page, size);
    }

    public static RepositoryQueryResult ParsePage(string json, string origin = "https://hokit.sparkcove.cn", int page = 1, int size = 24)
    {
        var res = new RepositoryQueryResult { Page = page, Size = size };
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement arr = default; bool found = false;
            if (root.ValueKind == JsonValueKind.Array) { arr = root; found = true; }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("total", out var tv) && tv.TryGetInt64(out var totalVal)) res.Total = totalVal;
                if (root.TryGetProperty("page", out var pv) && pv.TryGetInt32(out var pvNum)) res.Page = pvNum;
                if (root.TryGetProperty("size", out var sv) && sv.TryGetInt32(out var svNum)) res.Size = svNum;
                if (root.TryGetProperty("items", out var iv) && iv.ValueKind == JsonValueKind.Array) { arr = iv; found = true; }
                else
                {
                    foreach (var key in new[] { "apps", "data", "list", "result" })
                    {
                        if (!root.TryGetProperty(key, out var v)) continue;
                        if (v.ValueKind == JsonValueKind.Array) { arr = v; found = true; break; }
                        if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("items", out var di) && di.ValueKind == JsonValueKind.Array)
                        {
                            arr = di;
                            if (res.Total == 0 && v.TryGetProperty("total", out var dt) && dt.TryGetInt64(out var dtn)) res.Total = dtn;
                            found = true; break;
                        }
                    }
                }
            }
            if (!found) return res;
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                string S(params string[] names)
                {
                    foreach (var n in names)
                        if (el.TryGetProperty(n, out var v))
                        {
                            if (v.ValueKind == JsonValueKind.String) return v.GetString() ?? "";
                            if (v.ValueKind == JsonValueKind.Number) return v.ToString();
                        }
                    return "";
                }
                long L(params string[] names)
                {
                    foreach (var n in names)
                        if (el.TryGetProperty(n, out var v))
                        {
                            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var x)) return x;
                            if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var y)) return y;
                        }
                    return 0;
                }
                bool B(string n) => el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
                string JArr(string n)
                {
                    if (!el.TryGetProperty(n, out var v) || v.ValueKind != JsonValueKind.Array) return "";
                    var parts = new List<string>();
                    foreach (var x in v.EnumerateArray())
                    {
                        if (x.ValueKind == JsonValueKind.String) parts.Add(x.GetString() ?? "");
                        else if (x.ValueKind == JsonValueKind.Object && x.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String) parts.Add(nm.GetString() ?? "");
                    }
                    return string.Join(", ", parts);
                }
                var item = new RepositoryItem
                {
                    Id = S("id", "_id", "slug"), Title = S("title", "name", "label"), BundleName = S("bundleName", "bundle_name"),
                    Author = S("author", "publisherName", "developer", "owner"), Category = S("category", "type", "tag"),
                    Description = S("summary", "description", "desc"), Version = S("version", "versionName", "latestVersion"),
                    DownloadUrl = S("downloadUrl", "download_url", "url", "download"), IconUrl = ResolveUrlStatic(S("iconUrl", "icon_url", "icon"), origin),
                    Size = L("size", "fileSize", "sizeBytes"), AssetName = S("assetName", "archiveEntry"), Sha256 = S("sha256", "hash").ToLowerInvariant(),
                    Downloads = L("githubDownloads", "downloads", "downloadCount"), UpdatedAt = S("updatedAt", "updated_at", "updateTime"), PublishedAt = S("publishedAt"),
                    RepoUrl = S("repoUrl"), License = S("license"), ReleaseNotes = S("releaseNotes"), MinApi = S("minApiVersion", "minApi"),
                    TagsText = JArr("tags"), PermissionsText = JArr("permissions"), DeviceTypesText = JArr("deviceTypes"), Featured = B("featured"), Carousel = B("carousel")
                };
                if (item.Title == "" && item.BundleName == "") continue;
                res.Items.Add(item);
            }
            if (res.Total == 0 && res.Items.Count > 0) res.Total = res.Items.Count;
        }
        catch { }
        return res;
    }

    public async Task<List<RepositoryItem>> FetchCatalogAsync(string? endpoint = null, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(endpoint)) Endpoint = endpoint!;
        var r = await FetchPageAsync("", "", "popular", 1, 60, ct);
        Items.Clear();
        foreach (var it in r.Items) Items.Add(it);
        return r.Items;
    }

    public static List<RepositoryItem> ParseCatalog(string json) => ParsePage(json).Items;

    public async Task<string> DownloadAsync(RepositoryItem item, IProgress<(int Percent, string Message)>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(item.DownloadUrl)) throw new Exception("该应用没有可用的下载地址");
        var dir = ToolLocator.DefaultDownloadDir; Directory.CreateDirectory(dir);
        var safeTitle = string.Concat(item.Title.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = item.BundleName;
        var ext = Path.GetExtension(item.AssetName);
        if (string.IsNullOrWhiteSpace(ext)) { try { ext = Path.GetExtension(new Uri(item.DownloadUrl).AbsolutePath); } catch { } }
        if (string.IsNullOrWhiteSpace(ext)) ext = ".hap";
        var ver = string.IsNullOrWhiteSpace(item.Version) ? "" : "_" + item.Version;
        var output = Path.Combine(dir, $"{safeTitle}{ver}{ext}");
        if (File.Exists(output) && (item.Size <= 0 || new FileInfo(output).Length == item.Size))
        {
            if (string.IsNullOrWhiteSpace(item.Sha256) || HdcParsing.Sha256File(output).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
            { progress?.Report((100, "已存在相同文件，跳过下载")); return output; }
        }
        var urls = BuildDownloadCandidates(item.DownloadUrl);
        Exception? lastErr = null;
        foreach (var (url, isMirror, label) in urls)
        {
            try
            {
                if (isMirror) progress?.Report((0, $"直连下载失败，尝试镜像：{label}…"));
                using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? item.Size;
                var tmp = output + ".part";
                await using (var input = await resp.Content.ReadAsStreamAsync(ct))
                await using (var fs = File.Create(tmp))
                {
                    var buf = new byte[131072]; long read = 0; int last = -1, n;
                    while ((n = await input.ReadAsync(buf, ct)) > 0)
                    {
                        await fs.WriteAsync(buf.AsMemory(0, n), ct); read += n;
                        int pct = total > 0 ? (int)Math.Min(99, read * 100 / total) : 50;
                        if (pct != last) { last = pct; progress?.Report((pct, $"正在下载 {FileEntryItem.FormatSize(read)} / {(total > 0 ? FileEntryItem.FormatSize(total) : "未知")}")); }
                    }
                    await fs.FlushAsync(ct);
                }
                if (!string.IsNullOrWhiteSpace(item.Sha256))
                {
                    progress?.Report((99, "正在校验 SHA-256…"));
                    var hash = await Task.Run(() => HdcParsing.Sha256File(tmp), ct);
                    if (!hash.Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                    { try { File.Delete(tmp); } catch { } throw new Exception("SHA-256 校验失败"); }
                }
                if (File.Exists(output)) File.Delete(output); File.Move(tmp, output);
                progress?.Report((100, "下载完成")); return output;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastErr = ex; try { if (File.Exists(output + ".part")) File.Delete(output + ".part"); } catch { }
            }
        }
        throw new Exception("下载失败：" + (lastErr?.Message ?? "所有下载源均不可用"));
    }

    private static List<(string Url, bool IsMirror, string Label)> BuildDownloadCandidates(string url)
    {
        var list = new List<(string, bool, string)> { (url, false, "直连") };
        if (url.Contains("github.com", StringComparison.OrdinalIgnoreCase) || url.Contains("githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var (tpl, label) in new[] { ("https://gh-proxy.com/{url}", "GH-Proxy"), ("https://edgeone.gh-proxy.org/{url}", "GH-Proxy 国内"), ("https://ghfast.top/{url}", "GHFast"), ("https://gh.llkk.cc/{url}", "LLKK") })
                list.Add((tpl.Replace("{url}", url), true, label));
        }
        return list;
    }

        public async Task<List<AnnouncementItem>> FetchAnnouncementsAsync(CancellationToken ct = default)
    {
        var list = new List<AnnouncementItem>();
        try
        {
            var origin = new Uri(Endpoint).GetLeftPart(UriPartial.Authority);
            var text = await _http.GetStringAsync(origin + "/api/announcements", ct);
            using var doc = JsonDocument.Parse(text);
            JsonElement arr = doc.RootElement;
            if (arr.ValueKind == JsonValueKind.Object && arr.TryGetProperty("items", out var items)) arr = items;
            if (arr.ValueKind == JsonValueKind.Object && arr.TryGetProperty("data", out var data)) arr = data;
            if (arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    list.Add(new AnnouncementItem
                    {
                        Id = GetStr(el, "id"), Title = GetStr(el, "title"), Content = GetStr(el, "content", "body"), PublishedAt = GetStr(el, "publishedAt", "createdAt", "time"), Important = el.TryGetProperty("important", out var imp) && imp.ValueKind == JsonValueKind.True
                    });
                }
            }
        }
        catch { }
        var now = DateTime.Now.ToString("yyyy-MM-dd");
        list.Add(new AnnouncementItem { Id = "local-winui-1", Title = "HoKit WinUI 3 重写版已就绪", Content = "HoKit v2.1.2 原生 WinUI 3 版本已就绪：支持 JPEG / H.264 投屏、音频回传、网页分享、应用仓库自动签名安装、应用重签名与设备工具箱。", PublishedAt = now, Important = true });
        list.Add(new AnnouncementItem { Id = "local-winui-2", Title = "应用重签名", Content = "应用重签名使用登录后的华为账号从华为服务器获取调试证书与 Profile，也可导入外部证书 (.cer) 与授权文件 (.p7b)。", PublishedAt = now });
        return list;
    }
    private static string GetStr(JsonElement el, params string[] names)
    {
        foreach (var n in names) if (el.TryGetProperty(n, out var v)) return v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString();
        return "";
    }
}
