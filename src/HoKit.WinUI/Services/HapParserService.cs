using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HoKit.WinUI.Models;

namespace HoKit.WinUI.Services;

public sealed class HapParserService
{
    public static HapParserService Shared { get; } = new();

    public async Task<PackageSummary> ParseAsync(string filePath, CancellationToken ct = default)
    {
        var summary = new PackageSummary { FilePath = filePath, FileName = Path.GetFileName(filePath) };
        try
        {
            if (!File.Exists(filePath)) { summary.Error = "文件不存在"; return summary; }
            var fi = new FileInfo(filePath); summary.FileSize = fi.Length;
            summary.Sha256 = await Task.Run(() => HdcParsing.Sha256File(filePath), ct);
            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            summary.Format = ext == ".app" ? "APP" : ext == ".hsp" ? "HSP" : "HAP";
            await Task.Run(() => ParseFile(filePath, summary, ct), ct);
            BuildAudit(summary);
        }
        catch (Exception ex)
        {
            summary.Error = "解析失败：" + ex.Message;
            AppLog.Warn("HapParser", $"解析 {filePath} 失败：{ex}");
        }
        return summary;
    }

    private void ParseFile(string filePath, PackageSummary summary, CancellationToken ct)
    {
        using var fs = File.OpenRead(filePath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        // 判定是否为 .app（内含 .hap / .hsp）
        var innerHaps = zip.Entries.Where(e => e.Length > 0 && (e.FullName.EndsWith(".hap", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".hsp", StringComparison.OrdinalIgnoreCase))).ToList();
        bool isApp = summary.Format == "APP" || innerHaps.Count > 0;
        if (isApp && innerHaps.Count > 0)
        {
            summary.Format = "APP";
            ParsePackInfo(zip, summary);
            BuildFileTree(zip, summary, skipNestedHaps: false);
            long totalUncompressed = 0; int totalFiles = 0;
            foreach (var hapEntry in innerHaps)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var ms = new MemoryStream();
                    using (var es = hapEntry.Open()) es.CopyTo(ms);
                    ms.Position = 0;
                    using var innerZip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: true);
                    var mod = ParseModule(zip: innerZip, summary, moduleSize: hapEntry.Length, moduleEntryName: hapEntry.FullName, isNestedHap: true);
                    summary.Modules.Add(mod);
                    totalUncompressed += mod.Size; totalFiles++;
                }
                catch (Exception ex) { AppLog.Warn("HapParser", "解析内嵌包 " + hapEntry.FullName + " 失败：" + ex.Message); }
            }
            summary.UncompressedSize = totalUncompressed; summary.FileCount = totalFiles;
            summary.Signature = ParseSignature(filePath) ?? new SignatureInfo();
            FillComposition(zip, summary);
        }
        else
        {
            var mod = ParseModule(zip, summary, new FileInfo(filePath).Length, Path.GetFileName(filePath), false);
            summary.Modules.Add(mod);
            summary.UncompressedSize = zip.Entries.Sum(e => e.Length);
            summary.FileCount = zip.Entries.Count(e => !e.FullName.EndsWith("/"));
            BuildFileTree(zip, summary, skipNestedHaps: false);
            summary.Signature = ParseSignature(filePath) ?? new SignatureInfo();
            FillComposition(zip, summary);
        }
        if (summary.Format == "HSP") summary.BundleType = "shared";
        summary.ModuleDetails.Clear();
        summary.ModuleDetails.Add(new("包格式", summary.Format));
        summary.ModuleDetails.Add(new("解压后大小", FileEntryItem.FormatSize(summary.UncompressedSize)));
        summary.ModuleDetails.Add(new("文件数量", summary.FileCount.ToString()));
        summary.ModuleDetails.Add(new("SHA-256", summary.Sha256));
    }

    private void FillComposition(ZipArchive zip, PackageSummary summary)
    {
        var groups = new Dictionary<string, long>();
        foreach (var e in zip.Entries)
        {
            if (e.FullName.EndsWith("/")) continue;
            var top = e.FullName.Split('/')[0];
            if (top.EndsWith(".hap", StringComparison.OrdinalIgnoreCase)) top = "模块包 (.hap)";
            groups[top] = groups.GetValueOrDefault(top) + e.Length;
        }
        foreach (var kv in groups.OrderByDescending(k => k.Value).Take(12)) summary.Composition.Add(new(kv.Key, FileEntryItem.FormatSize(kv.Value)));
    }

    private void ParsePackInfo(ZipArchive zip, PackageSummary summary)
    {
        try
        {
            var entry = zip.GetEntry("pack.info");
            if (entry == null) return;
            using var s = entry.Open();
            using var doc = JsonDocument.Parse(StripJson(ReadAllText(s)));
            var root = doc.RootElement;
            JsonElement appEl = default; bool hasApp = false;
            if (root.TryGetProperty("summary", out var sum) && sum.TryGetProperty("app", out var a)) { appEl = a; hasApp = true; }
            if (hasApp)
            {
                summary.BundleName = Get(appEl, "bundleName", summary.BundleName);
                summary.Vendor = Get(appEl, "vendor", summary.Vendor);
                summary.VersionName = Get(appEl, "versionName", summary.VersionName);
                summary.VersionCode = Get(appEl, "versionCode", summary.VersionCode);
                summary.MinApiVersion = Get(appEl, "minAPIVersion", summary.MinApiVersion);
                summary.TargetApiVersion = Get(appEl, "targetAPIVersion", summary.TargetApiVersion);
                summary.AppName = Get(appEl, "label", summary.AppName);
                if (appEl.TryGetProperty("debug", out var dbg)) summary.Debug = dbg.ValueKind == JsonValueKind.True || (dbg.ValueKind == JsonValueKind.String && dbg.GetString() == "true");
                summary.BundleType = Get(appEl, "bundleType", summary.BundleType);
                if (appEl.TryGetProperty("deviceTypes", out var dt) && dt.ValueKind == JsonValueKind.Array) summary.DeviceTypes = string.Join(" / ", dt.EnumerateArray().Select(x => x.GetString()));
            }
        }
        catch { }
    }

    private ModuleInfo ParseModule(ZipArchive zip, PackageSummary summary, long moduleSize, string moduleEntryName, bool isNestedHap)
    {
        var mod = new ModuleInfo { Size = moduleSize };
        string moduleJsonText = "";
        ZipArchiveEntry? moduleEntry = zip.GetEntry("module.json") ?? zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("/module.json", StringComparison.OrdinalIgnoreCase) && e.FullName.Count(c => c == '/') <= 1);
        if (moduleEntry != null)
        {
            using var s = moduleEntry.Open();
            moduleJsonText = ReadAllText(s);
        }
        JsonDocument? doc = null;
        try
        {
            if (moduleJsonText != "") doc = JsonDocument.Parse(StripJson(moduleJsonText));
            if (doc != null)
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("app", out var app))
                {
                    if (isNestedHap && summary.BundleName == "") FillSummaryFromApp(app, summary, zip);
                    else if (!isNestedHap) FillSummaryFromApp(app, summary, zip);
                    ParseLabelAndIcon(app, summary, zip);
                }
                if (root.TryGetProperty("module", out var m))
                {
                    mod.Name = Get(m, "name", "");
                    mod.ModuleType = Get(m, "type", "");
                    mod.Description = Get(m, "description", "");
                    mod.MainElement = Get(m, "mainElement", "");
                    if (m.TryGetProperty("deviceTypes", out var dt) && dt.ValueKind == JsonValueKind.Array) mod.DeviceTypes = string.Join(" / ", dt.EnumerateArray().Select(x => x.GetString()));
                    if (m.TryGetProperty("deliveryWithInstall", out var dwi)) mod.DeliveryWithInstall = dwi.ToString();
                    if (m.TryGetProperty("installationFree", out var inf)) mod.InstallationFree = inf.ToString();
                    mod.Pages = Get(m, "pages", "");
                    if (m.TryGetProperty("abilities", out var ab) && ab.ValueKind == JsonValueKind.Array)
                        mod.Abilities = string.Join("、", ab.EnumerateArray().Select(x => Get(x, "name", "")).Where(x => x != ""));
                    if (m.TryGetProperty("extensionAbilities", out var ext) && ext.ValueKind == JsonValueKind.Array)
                    {
                        mod.ExtensionAbilities = string.Join("、", ext.EnumerateArray().Select(x => $"{Get(x, "name", "")} ({Get(x, "type", "")})").Where(x => !x.StartsWith(" (")));
                        foreach (var e in ext.EnumerateArray())
                        {
                            var t = Get(e, "type", "");
                            if (t != "") summary.Capabilities.Add(new("扩展能力 · " + t, Get(e, "name", "")));
                        }
                    }
                    if (m.TryGetProperty("dependencies", out var dep) && dep.ValueKind == JsonValueKind.Array)
                        mod.Dependencies = string.Join("、", dep.EnumerateArray().Select(x => Get(x, "bundleName", "") + "@" + Get(x, "versionCode", "")).Where(x => !x.StartsWith("@")));
                    if (m.TryGetProperty("requestPermissions", out var perms) && perms.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var p in perms.EnumerateArray())
                        {
                            var name = Get(p, "name", "");
                            if (name == "" || summary.Permissions.Any(x => x.Name == name)) continue;
                            bool userGrant = p.TryGetProperty("user_grant", out var ug) && ug.ValueKind == JsonValueKind.True;
                            bool restricted = p.TryGetProperty("availableLevel", out var al) && al.GetString() == "system_core";
                            var reason = Get(p, "reason", "");
                            if (reason.StartsWith("$string:")) reason = ResolveStringRef(zip, reason, summary);
                            var used = "";
                            if (p.TryGetProperty("usedScene", out var us))
                            {
                                if (us.TryGetProperty("abilities", out var ua) && ua.ValueKind == JsonValueKind.Array) used = string.Join("、", ua.EnumerateArray().Select(x => x.GetString()));
                                used += " · " + Get(us, "when", "");
                            }
                            summary.Permissions.Add(new HapPermissionInfo { Name = name, IsUserGrant = userGrant, IsRestricted = restricted, Reason = reason, UsedScene = used });
                        }
                    }
                    if (m.TryGetProperty("definePermissions", out var dp) && dp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var p in dp.EnumerateArray())
                        {
                            var name = Get(p, "name", ""); if (name == "") continue;
                            summary.Capabilities.Add(new("自定义权限", name));
                        }
                    }
                }
                if (root.TryGetProperty("extensionAbilities", out var rootExt) && rootExt.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in rootExt.EnumerateArray())
                    {
                        var t = Get(e, "type", ""); if (t != "") summary.Capabilities.Add(new("扩展能力 · " + t, Get(e, "name", "")));
                    }
                }
            }
        }
        catch (Exception ex) { AppLog.Warn("HapParser", "module.json 解析失败：" + ex.Message); }
        finally { doc?.Dispose(); }

        // 原生库
        foreach (var e in zip.Entries)
        {
            if (e.FullName.StartsWith("libs/", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".so", StringComparison.OrdinalIgnoreCase))
            {
                var parts = e.FullName.Split('/');
                var abi = parts.Length >= 3 ? parts[1] : "unknown";
                var libName = Path.GetFileName(e.FullName);
                if (!summary.NativeLibs.Any(x => x.Key == abi + " · " + libName))
                    summary.NativeLibs.Add(new(abi + " · " + libName, FileEntryItem.FormatSize(e.Length)));
            }
        }
        // 深色模式/多语言
        foreach (var e in zip.Entries)
        {
            if (e.FullName.Contains("dark", StringComparison.OrdinalIgnoreCase) && e.FullName.StartsWith("resources/")) summary.HasDarkMode = true;
        }
        return mod;
    }

    private void FillSummaryFromApp(JsonElement app, PackageSummary summary, ZipArchive zip)
    {
        summary.BundleName = Get(app, "bundleName", summary.BundleName);
        summary.Vendor = Get(app, "vendor", summary.Vendor);
        summary.VersionName = Get(app, "versionName", summary.VersionName);
        summary.VersionCode = Get(app, "versionCode", summary.VersionCode);
        summary.MinApiVersion = Get(app, "minAPIVersion", summary.MinApiVersion);
        summary.TargetApiVersion = Get(app, "targetAPIVersion", summary.TargetApiVersion);
        summary.ApiReleaseType = Get(app, "apiReleaseType", summary.ApiReleaseType);
        summary.BundleType = Get(app, "bundleType", summary.BundleType);
        if (app.TryGetProperty("debug", out var dbg)) summary.Debug = dbg.ValueKind == JsonValueKind.True || (dbg.ValueKind == JsonValueKind.String && dbg.GetString() == "true");
        var label = Get(app, "label", "");
        if (label != "") summary.LabelResource = label;
        var icon = Get(app, "icon", "");
        if (icon != "") summary.IconResource = icon;
        if (app.TryGetProperty("deviceTypes", out var dt) && dt.ValueKind == JsonValueKind.Array) summary.DeviceTypes = string.Join(" / ", dt.EnumerateArray().Select(x => x.GetString()));
        if (app.TryGetProperty("webBundle", out _)) summary.Capabilities.Add(new("运行形态", "Web Bundle"));
        if (app.TryGetProperty("multiAppMode", out _)) summary.Capabilities.Add(new("多实例", "支持"));
    }

    private void ParseLabelAndIcon(JsonElement app, PackageSummary summary, ZipArchive zip)
    {
        try
        {
            // 应用名称
            if (summary.AppName == "")
            {
                var candidates = new List<long>();
                void AddId(JsonElement obj, string key)
                {
                    if (obj.TryGetProperty(key, out var v))
                    {
                        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var id)) candidates.Add(id);
                        else if (v.ValueKind == JsonValueKind.String)
                        {
                            var s = v.GetString() ?? "";
                            var m = Regex.Match(s, @"^\$string:(\d+)$");
                            if (m.Success && long.TryParse(m.Groups[1].Value, out var n)) candidates.Add(n);
                        }
                    }
                }
                AddId(app, "labelId"); AddId(app, "label");
                var labelRef = Get(app, "label", "");
                if (labelRef.StartsWith("$string:"))
                {
                    var rest = labelRef["$string:".Length..];
                    if (!long.TryParse(rest, out _))
                    {
                        var byName = LookupByName(zip, rest);
                        if (byName != null) summary.AppName = byName;
                    }
                }
                if (summary.AppName == "" && candidates.Count > 0)
                {
                    var index = ReadZipEntry(zip, "resources.index") ?? ReadZipEntry(zip, "resources/base/resources.index");
                    if (index != null)
                    {
                        foreach (var id in candidates)
                        {
                            var val = LookupResource(index, id);
                            if (string.IsNullOrEmpty(val)) continue;
                            val = ResolveStringRefByIndex(val, index);
                            if (!string.IsNullOrWhiteSpace(val) && !val.StartsWith("$")) { summary.AppName = val; break; }
                        }
                    }
                }
                if (summary.AppName == "") summary.AppName = summary.LabelResource.StartsWith("$") ? summary.BundleName : (summary.LabelResource != "" ? summary.LabelResource : summary.BundleName);
            }
            // 应用图标
            if (summary.AppIconPath == "")
            {
                string? mediaPath = null;
                var iconRef = summary.IconResource;
                if (iconRef.StartsWith("$media:"))
                {
                    var rest = iconRef["$media:".Length..];
                    if (long.TryParse(rest, out var id))
                    {
                        var index = ReadZipEntry(zip, "resources.index");
                        if (index != null) mediaPath = LookupResource(index, id);
                    }
                    else
                    {
                        var nameNoExt = Regex.Replace(rest, @"\.(png|jpg|jpeg|webp)$", "", RegexOptions.IgnoreCase);
                        mediaPath = zip.Entries.Select(e => e.FullName).FirstOrDefault(f => Regex.IsMatch(f, @"^resources/[^/]+/media/" + Regex.Escape(nameNoExt) + @"\.(png|jpg|jpeg|webp)$", RegexOptions.IgnoreCase));
                        if (mediaPath == null)
                        {
                            var match = zip.Entries.Where(e => e.FullName.StartsWith("resources/") && e.FullName.Contains("/media/") && e.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && e.FullName.Contains("icon", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.FullName.Length).FirstOrDefault();
                            mediaPath = match?.FullName;
                        }
                    }
                }
                if (mediaPath == null)
                {
                    var iconId = app.TryGetProperty("iconId", out var iid) && iid.TryGetInt64(out var iidv) ? iidv : -1;
                    if (iconId >= 0)
                    {
                        var index = ReadZipEntry(zip, "resources.index");
                        if (index != null) mediaPath = LookupResource(index, iconId);
                    }
                }
                if (mediaPath == null)
                {
                    mediaPath = zip.Entries.Where(e => e.FullName.StartsWith("resources/") && e.FullName.Contains("/media/") && e.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && e.FullName.Contains("icon", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.FullName.Length).FirstOrDefault()?.FullName
                                ?? zip.Entries.Where(e => e.FullName.StartsWith("resources/") && e.FullName.Contains("/media/") && e.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.FullName.Length).FirstOrDefault()?.FullName;
                }
                if (mediaPath != null)
                {
                    var entry = zip.GetEntry(mediaPath);
                    if (entry != null)
                    {
                        var iconDir = Path.Combine(ToolLocator.WorkspaceDir, "icons");
                        Directory.CreateDirectory(iconDir);
                        var outPath = Path.Combine(iconDir, summary.Sha256[..Math.Min(16, summary.Sha256.Length)] + Path.GetExtension(mediaPath));
                        using (var es = entry.Open())
                        using (var ofs = File.Create(outPath)) es.CopyTo(ofs);
                        summary.AppIconPath = outPath;
                    }
                }
            }
        }
        catch (Exception ex) { AppLog.Warn("HapParser", "名称/图标解析：" + ex.Message); }
    }

    private string ResolveStringRef(ZipArchive zip, string value, PackageSummary summary)
    {
        try
        {
            if (!value.StartsWith("$string:")) return value;
            var index = ReadZipEntry(zip, "resources.index"); if (index == null) return "";
            return ResolveStringRefByIndex(value, index);
        }
        catch { return ""; }
    }
    private string ResolveStringRefByIndex(string value, byte[] index)
    {
        string cur = value;
        for (int hop = 0; hop < 4; hop++)
        {
            if (!cur.StartsWith("$string:")) return cur;
            var rest = cur["$string:".Length..];
            if (!long.TryParse(rest, out var id)) return "";
            var v = LookupResource(index, id);
            if (string.IsNullOrEmpty(v)) return "";
            cur = v;
        }
        return cur;
    }
    private string? LookupByName(ZipArchive zip, string name)
    {
        var index = ReadZipEntry(zip, "resources.index");
        if (index == null) return null;
        // 旧布局（record-item）遍历按名称查找
        try
        {
            var table = ParseIndexTable(index);
            if (table == null || table.Layout != "record-item") return null;
            foreach (var v in table.Variants)
            {
                int off = v.SegmentOffset;
                if (off < 0 || off + 8 > index.Length) continue;
                int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(index.AsSpan(off + 4));
                for (int i = 0; i < count; i++)
                {
                    int p = off + 8 + i * 8;
                    if (p + 8 > index.Length) break;
                    int recOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(index.AsSpan(p + 4));
                    var rec = ReadRecord(index, recOff, -1);
                    if (rec.HasValue && rec.Value.Name == name) return rec.Value.Value;
                }
            }
        }
        catch { }
        return null;
    }

    private static string ReadAllText(Stream s)
    {
        using var sr = new StreamReader(s, Encoding.UTF8);
        return sr.ReadToEnd();
    }
    private static string StripJson(string text)
    {
        // 去除注释与尾随逗号，容忍 BOM
        text = text.TrimStart('\uFEFF');
        var sb = new StringBuilder(text.Length);
        bool inStr = false, esc = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inStr)
            {
                sb.Append(c);
                if (esc) esc = false;
                else if (c == '\\') esc = true;
                else if (c == '"') inStr = false;
                continue;
            }
            if (c == '"') { inStr = true; sb.Append(c); continue; }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/') { while (i < text.Length && text[i] != '\n') i++; sb.Append('\n'); continue; }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*') { i += 2; while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++; i++; continue; }
            sb.Append(c);
        }
        var noComments = sb.ToString();
        // 移除对象/数组尾随逗号
        return Regex.Replace(noComments, @",(\s*[}\]])", "$1");
    }
    private static string Get(JsonElement o, string name, string def = "")
    {
        if (!o.TryGetProperty(name, out var v)) return def;
        return v.ValueKind == JsonValueKind.String ? (v.GetString() ?? def) : v.ValueKind == JsonValueKind.Null ? def : v.ToString();
    }
    private static byte[]? ReadZipEntry(ZipArchive zip, string name)
    {
        var e = zip.GetEntry(name);
        if (e == null) return null;
        try { using var s = e.Open(); using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray(); } catch { return null; }
    }

    // ================= 资源索引解析（移植自原版 resource-index-table.ts） =================
    private sealed class IndexTable
    {
        public string Toolchain = "";
        public string Layout = "record-item";
        public List<(int Offset, int QualifierCount, int SegmentOffset)> Variants = new();
        public int DataSegmentOffset = -1;
    }
    private IndexTable? ParseIndexTable(byte[] data)
    {
        if (data.Length < 136) return null;
        int nul = Array.IndexOf(data, (byte)0, 0, 128);
        string head = Encoding.Latin1.GetString(data, 0, nul == -1 ? 128 : nul).Trim();
        if (head == "" || !head.StartsWith("Restool", StringComparison.OrdinalIgnoreCase)) return null;
        uint variantCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(132));
        if (variantCount == 0 || variantCount > 1024) return null;
        int keysStart = FindBytes(data, Encoding.ASCII.GetBytes("KEYS"), 132, Math.Min(data.Length, 132 + 20));
        if (keysStart < 0) return null;
        var table = new IndexTable { Toolchain = head };
        int pos = keysStart;
        for (int i = 0; i < variantCount; i++)
        {
            if (pos + 12 > data.Length || Encoding.ASCII.GetString(data, pos, 4) != "KEYS") return null;
            int qc = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 8));
            if (qc > 32) return null;
            int recEnd = pos + 12 + qc * 8; if (recEnd > data.Length) return null;
            table.Variants.Add((pos, qc, (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 4))));
            pos = recEnd;
        }
        bool preferData = head.StartsWith("RestoolV2", StringComparison.OrdinalIgnoreCase);
        int dataSeg = TryDataSegment(data, (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(136)));
        if (dataSeg == -1)
        {
            int idx = FindBytes(data, Encoding.ASCII.GetBytes("DATA"), keysStart, data.Length);
            if (idx >= 0) dataSeg = TryDataSegment(data, idx);
        }
        bool canRecord = table.Variants.Count > 0 && table.Variants.All(v => IsIdss(data, v.SegmentOffset));
        bool canData = dataSeg != -1;
        bool useData = preferData ? canData : !canRecord && canData;
        if (useData) { table.Layout = "data-table"; table.DataSegmentOffset = dataSeg; return table; }
        if (canRecord) { table.Layout = "record-item"; return table; }
        return null;
    }
    private static int FindBytes(byte[] data, byte[] pattern, int from, int toExclusive)
    {
        toExclusive = Math.Min(toExclusive, data.Length);
        for (int i = Math.Max(0, from); i <= toExclusive - pattern.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < pattern.Length; j++) if (data[i + j] != pattern[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }
    private static bool IsIdss(byte[] data, int offset)
    {
        if (offset < 0 || offset + 8 > data.Length) return false;
        if (Encoding.ASCII.GetString(data, offset, 4) != "IDSS") return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4));
        if (count == 0 || offset + 8 + count * 8L > data.Length) return false;
        uint firstId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 8));
        uint firstOff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 12));
        return firstOff + 12 <= data.Length && BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)firstOff + 8)) == firstId;
    }
    private static int TryDataSegment(byte[] data, int offset)
    {
        if (offset < 0 || offset + 12 > data.Length) return -1;
        if (Encoding.ASCII.GetString(data, offset, 4) != "DATA") return -1;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4));
        long end = (long)offset + size;
        if (size < 12 || end > data.Length) return -1;
        int pos = offset + 12;
        while (pos < end)
        {
            if (pos + 12 > end) return -1;
            uint entrySize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 4));
            uint vc = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 8));
            if (entrySize != 12 + vc * 8 || vc > 64 || pos + entrySize > end) return -1;
            pos += (int)entrySize;
        }
        return pos == end ? offset : -1;
    }
    private string? LookupResource(byte[] data, long id)
    {
        var table = ParseIndexTable(data);
        if (table == null) return null;
        if (table.Layout == "data-table") return LookupInData(data, table.DataSegmentOffset, id);
        foreach (var v in table.Variants.OrderBy(x => x.QualifierCount == 0 ? 0 : 1))
        {
            int off = v.SegmentOffset;
            if (!IsIdss(data, off)) continue;
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 4));
            for (int i = 0; i < count; i++)
            {
                int p = off + 8 + i * 8;
                if (p + 8 > data.Length) break;
                if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p)) == id)
                {
                    int recOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p + 4));
                    var rec = ReadRecord(data, recOff, id);
                    if (rec != null) return rec.Value.Value;
                }
            }
        }
        return null;
    }
    private (long Id, int Type, string Value, string Name)? ReadRecord(byte[] data, int offset, long expectedId)
    {
        if (offset < 0 || offset + 16 > data.Length) return null;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
        int type = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4));
        uint id = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 8));
        if (expectedId >= 0 && id != expectedId) return null;
        long recEnd = (long)offset + 4 + size;
        if (size < 14 || recEnd > data.Length) return null;
        int valueLen = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 12));
        int valueStart = offset + 14;
        if (valueLen == 0 || valueStart + valueLen + 2 > recEnd) return null;
        string value = DecodeNul(data, valueStart, valueLen);
        int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(valueStart + valueLen));
        string name = "";
        int nameStart = valueStart + valueLen + 2;
        if (nameLen > 0)
        {
            if (nameStart + nameLen > recEnd) return null;
            name = DecodeNul(data, nameStart, nameLen);
        }
        return (id, type, value, name);
    }
    private static string DecodeNul(byte[] data, int start, int len)
    {
        int end = start + len;
        while (end > start && data[end - 1] == 0) end--;
        return Encoding.UTF8.GetString(data, start, end - start);
    }
    private static string? LookupInData(byte[] data, int segOff, long id)
    {
        long end = segOff + BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(segOff + 4));
        int pos = segOff + 12;
        while (pos + 12 <= end)
        {
            uint entrySize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 4));
            if (entrySize < 12 || pos + entrySize > end) return null;
            uint vc = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 8));
            if (vc == 0) { pos += (int)entrySize; continue; }
            if (vc > 64) return null;
            if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos)) == id)
            {
                uint chosenStart = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 16));
                for (int v = 0; v < vc; v++)
                {
                    uint tag = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 12 + v * 8));
                    if (tag == 0) { chosenStart = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 16 + v * 8)); break; }
                }
                if (chosenStart + 2 > data.Length) return null;
                int len = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)chosenStart));
                if (len == 0 || chosenStart + 2 + len > data.Length) return null;
                return Encoding.UTF8.GetString(data, (int)chosenStart + 2, len);
            }
            pos += (int)entrySize;
        }
        return null;
    }

    // ================= 文件树 =================
    private void BuildFileTree(ZipArchive zip, PackageSummary summary, bool skipNestedHaps)
    {
        var root = new HapFileNode { Name = summary.FileName, Path = "", IsDirectory = true };
        var dirs = new Dictionary<string, HapFileNode> { [""] = root };
        foreach (var e in zip.Entries.OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
        {
            var path = e.FullName.Replace('\\', '/').TrimEnd('/');
            if (path == "") continue;
            var parts = path.Split('/');
            string cur = "";
            for (int i = 0; i < parts.Length; i++)
            {
                var parentPath = cur;
                cur = cur == "" ? parts[i] : cur + "/" + parts[i];
                bool isDir = i < parts.Length - 1 || e.FullName.EndsWith("/");
                if (!dirs.TryGetValue(cur, out var node))
                {
                    node = new HapFileNode { Name = parts[i], Path = cur, IsDirectory = isDir, Size = isDir ? 0 : e.Length };
                    dirs[cur] = node;
                    if (dirs.TryGetValue(parentPath, out var parent)) parent.Children.Add(node);
                }
                else if (!isDir) { node.IsDirectory = false; node.Size = e.Length; }
            }
        }
        // 压缩目录（单子节点递归合并）
        summary.FileTree.Add(Compact(root));
    }
    private HapFileNode Compact(HapFileNode node)
    {
        if (!node.IsDirectory) return node;
        foreach (var c in node.Children) Compact(c);
        if (node.Children.Count == 1 && node.Children[0].IsDirectory)
        {
            var child = node.Children[0];
            child.Name = node.Name + "/" + child.Name;
            return child;
        }
        return node;
    }

    // ================= 签名信息解析（移植自原版 hap-signature-util.ts） =================
    public SignatureInfo? ParseSignature(string filePath)
    {
        try
        {
            using var fs = File.OpenRead(filePath);
            if (fs.Length < 100) return null;
            int tailSize = (int)Math.Min(65536, fs.Length);
            var tail = new byte[tailSize]; fs.Position = fs.Length - tailSize; fs.ReadExactly(tail);
            int cdOffset = -1;
            for (int i = tail.Length - 4; i >= 0; i--)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) == 0x06054b50) { cdOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 16)); break; }
            }
            if (cdOffset <= 0) return null;
            int searchSize = Math.Min(256 * 1024, cdOffset);
            var buf = new byte[searchSize]; fs.Position = cdOffset - searchSize; fs.ReadExactly(buf);
            int anchor = FindBytes(buf, Encoding.UTF8.GetBytes("\"bundle-info\""), 0, buf.Length);
            if (anchor < 0) return null;
            int marker = FindEnclosingObjectStart(buf, anchor);
            if (marker < 0) return null;
            int depth = 0, end = marker;
            for (int i = marker; i < buf.Length; i++)
            {
                if (buf[i] == (byte)'{') depth++;
                else if (buf[i] == (byte)'}') { depth--; if (depth == 0) { end = i + 1; break; } }
            }
            var profileText = Encoding.UTF8.GetString(buf, marker, end - marker);
            using var doc = JsonDocument.Parse(profileText);
            var root = doc.RootElement;
            var info = new SignatureInfo { Signed = true };
            info.ProfileType = Get(root, "type");
            info.DistributionType = root.TryGetProperty("app-distribution-type", out var dt) ? dt.GetString() ?? "" : "";
            info.ProfileIssuer = root.TryGetProperty("issuer", out var iss) ? iss.GetString() ?? "" : "";
            info.Uuid = root.TryGetProperty("uuid", out var uu) ? uu.GetString() ?? "" : "";
            if (root.TryGetProperty("bundle-info", out var bi))
            {
                info.BundleName = Get(bi, "bundle-name");
                info.Apl = Get(bi, "apl");
                info.AppFeature = Get(bi, "app-feature");
                info.AppIdentifier = Get(bi, "app-identifier");
                info.DeveloperId = Get(bi, "developer-id");
                var pem = Get(bi, "distribution-certificate");
                if (string.IsNullOrEmpty(pem)) pem = Get(bi, "development-certificate");
                if (!string.IsNullOrEmpty(pem)) info.Certificates = ParseCertificateChain(pem);
            }
            if (root.TryGetProperty("validity", out var val))
            {
                info.ProfileValidFrom = FormatTimestamp(val.TryGetProperty("not-before", out var nb) && nb.TryGetInt64(out var n1) ? n1 : 0);
                info.ProfileValidTo = FormatTimestamp(val.TryGetProperty("not-after", out var na) && na.TryGetInt64(out var n2) ? n2 : 0);
            }
            var allowed = GetStringArray(root, "acls", "allowed-acls");
            var restricted = GetStringArray(root, "permissions", "restricted-permissions");
            if (allowed != null) info.AllowedAcls = allowed;
            if (restricted != null) info.RestrictedPermissions = restricted;
            var debugIds = GetStringArray(root, "debug-info", "device-ids");
            if (debugIds != null) info.DebugDeviceIds = debugIds;
            bool profileExpired = false;
            if (DateTime.TryParse(info.ProfileValidTo, out var pv)) profileExpired = pv < DateTime.UtcNow;
            bool certExpired = info.Certificates.Any(c => c.DaysUntilExpiry < 0);
            info.Expired = profileExpired || certExpired;
            return info;
        }
        catch (Exception ex) { AppLog.Debug("HapParser", "签名解析失败：" + ex.Message); return null; }
    }
    private static int FindEnclosingObjectStart(byte[] buf, int position)
    {
        int depth = 0;
        for (int i = position - 1; i >= 0; i--)
        {
            if (buf[i] == (byte)'}') depth++;
            else if (buf[i] == (byte)'{')
            {
                if (depth == 0) return i;
                depth--;
            }
        }
        return -1;
    }
    private static string FormatTimestamp(long sec)
    {
        if (sec <= 0) return "";
        try { return DateTimeOffset.FromUnixTimeSeconds(sec).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss"); } catch { return sec.ToString(); }
    }
    private static List<string>? GetStringArray(JsonElement root, string objName, string arrName)
    {
        if (!root.TryGetProperty(objName, out var obj) || obj.ValueKind != JsonValueKind.Object) return null;
        if (!obj.TryGetProperty(arrName, out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        return arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").Where(s => s.Trim() != "").ToList();
    }
    private static List<CertInfo> ParseCertificateChain(string pem)
    {
        var result = new List<CertInfo>();
        const string begin = "-----BEGIN CERTIFICATE-----";
        foreach (var block in pem.Split(begin).Skip(1))
        {
            try
            {
                var full = begin + block;
                var cert = X509Certificate2.CreateFromPem(full);
                var keyAlg = cert.PublicKey.Oid?.FriendlyName ?? cert.PublicKey.Oid?.Value ?? "";
                string keyDetails = "";
                try
                {
                    using var rsa = cert.GetRSAPublicKey();
                    if (rsa != null) { keyAlg = "rsa"; keyDetails = rsa.KeySize + " bit"; }
                    using var ecdsa = cert.GetECDsaPublicKey();
                    if (ecdsa != null) { keyAlg = "ec"; keyDetails = ecdsa.KeySize + " bit"; }
                }
                catch { }
                int days = (int)Math.Floor((cert.NotAfter.ToUniversalTime() - DateTime.UtcNow).TotalDays);
                var ci = new CertInfo
                {
                    Subject = FormatDn(cert.SubjectName.Name),
                    Issuer = FormatDn(cert.IssuerName.Name),
                    ValidFrom = cert.NotBefore.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    ValidTo = cert.NotAfter.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    SerialNumber = cert.SerialNumber,
                    Sha1 = cert.Thumbprint,
                    Sha256 = Convert.ToHexString(SHA256.HashData(cert.RawData)),
                    KeyAlgorithm = keyAlg,
                    KeyDetails = keyDetails,
                    IsCa = cert.Extensions.OfType<X509BasicConstraintsExtension>().Any(b => b.CertificateAuthority),
                    DaysUntilExpiry = days
                };
                result.Add(ci);
            }
            catch (Exception ex) { AppLog.Debug("HapParser", "证书解析跳过：" + ex.Message); }
        }
        return result;
    }
    private static string FormatDn(string? dn) => (dn ?? "").Replace("\\,", ",").Replace("\\\\", "\\").Trim();

    // ================= 安全审计 =================
    private void BuildAudit(PackageSummary s)
    {
        var list = s.Audit;
        void Add(string cat, string title, string detail, string sev) => list.Add(new AuditItem { Category = cat, Title = title, Detail = detail, Severity = sev });
        if (!s.Signature.Signed)
        {
            Add("签名校验", "安装包未签名或签名格式无法识别", "未检测到 HarmonyOS 签名 Profile，可能无法直接安装或存在被篡改风险。", "high");
        }
        else
        {
            var sig = s.Signature;
            if (sig.Expired) Add("签名校验", "签名已过期", $"Profile 有效期至 {sig.ProfileValidTo}，证书或授权文件已过期，请重新签名。", "high");
            else Add("签名校验", "签名结构完整", $"Profile 类型 {sig.ProfileType}，分发方式：{sig.DistributionLabel}。", "pass");
            if (sig.DistributionType is "development" or "debug")
                Add("分发方式", "调试/开发签名", "调试签名仅能安装到 Profile 白名单绑定的设备（UDID）。", "medium");
            if (sig.DebugDeviceIds.Count > 0)
                Add("设备白名单", $"绑定了 {sig.DebugDeviceIds.Count} 台调试设备", string.Join("、", sig.DebugDeviceIds.Take(5)) + (sig.DebugDeviceIds.Count > 5 ? "…" : ""), "info");
            if (!string.IsNullOrEmpty(sig.BundleName) && !string.IsNullOrEmpty(s.BundleName) && sig.BundleName != s.BundleName)
                Add("一致性", "签名与清单包名不一致", $"签名 Profile 包名 {sig.BundleName}，module.json 包名 {s.BundleName}，安装器将拒绝安装。", "high");
            var leaf = sig.Certificates.FirstOrDefault();
            if (leaf != null)
            {
                if (leaf.DaysUntilExpiry >= 0 && leaf.DaysUntilExpiry < 60) Add("证书状态", $"证书将在 {leaf.DaysUntilExpiry} 天后过期", "请尽快更新证书并重新签名。", "medium");
                if (leaf.KeyAlgorithm == "rsa" && leaf.KeyDetails.StartsWith("1024")) Add("证书状态", "证书密钥强度偏低", "RSA 1024 位证书安全性不足，建议使用 2048 位及以上密钥。", "low");
            }
        }
        if (s.Debug) Add("发布配置", "安装包处于 debug 模式", "module.json 中 debug=true，包含调试信息，发布前应关闭。", "medium");
        if (s.BundleType is "app" or "" && s.Format == "APP" && s.Modules.Count == 0) Add("包结构", "APP 中未解析到模块", "未找到可识别的 .hap 模块条目。", "medium");
        var apiNum = int.TryParse(s.TargetApiVersion, out var n) ? n : 0;
        if (apiNum > 0 && apiNum < 12) Add("兼容性", $"目标 API 版本较低（API {apiNum}）", "旧版本目标 API 可能无法充分利用新系统特性，部分新设备上兼容性需实机验证。", "low");
        if (s.Permissions.Count > 10) Add("权限申请", $"申请了 {s.Permissions.Count} 项权限", "权限数量较多，建议在隐私政策中说明各权限用途。", "low");
        var risky = new Dictionary<string, string>
        {
            ["ohos.permission.READ_CONTACTS"] = "读取联系人", ["ohos.permission.WRITE_CONTACTS"] = "修改联系人",
            ["ohos.permission.LOCATION"] = "精确位置", ["ohos.permission.APPROXIMATELY_LOCATION"] = "模糊位置",
            ["ohos.permission.CAMERA"] = "相机", ["ohos.permission.MICROPHONE"] = "麦克风",
            ["ohos.permission.READ_MEDIA"] = "读取媒体", ["ohos.permission.WRITE_MEDIA"] = "写入媒体",
            ["ohos.permission.READ_CALENDAR"] = "读取日历", ["ohos.permission.WRITE_CALENDAR"] = "写入日历",
            ["ohos.permission.READ_MESSAGES"] = "读取短信", ["ohos.permission.SEND_MESSAGES"] = "发送短信",
            ["ohos.permission.READ_CALL_LOG"] = "读取通话记录", ["ohos.permission.MANAGE_DISTRIBUTED_KEYS"] = "分布式密钥",
            ["ohos.permission.DISTRIBUTED_DATASYNC"] = "分布式数据同步"
        };
        foreach (var p in s.Permissions)
        {
            if (!risky.TryGetValue(p.Name, out var label)) continue;
            string sev = p.Name.Contains("CONTACTS") || p.Name.Contains("CAMERA") || p.Name.Contains("MICROPHONE") || p.Name.Contains("LOCATION") || p.Name.Contains("MESSAGES") || p.Name.Contains("CALL_LOG") ? "medium" : "low";
            if (!p.IsUserGrant && (p.Name.Contains("READ_MESSAGES") || p.Name.Contains("SEND_MESSAGES") || p.Name.Contains("CALL_LOG"))) sev = "high";
            Add("敏感权限", $"申请「{label}」权限", p.Name + (p.IsUserGrant ? "（用户授权）" : "（安装时授权）") + (p.Reason != "" ? "：" + p.Reason : ""), sev);
        }
        foreach (var p in s.Permissions.Where(p => p.IsRestricted))
        {
            bool aclOk = s.Signature.Signed && (s.Signature.AllowedAcls.Count == 0 || s.Signature.AllowedAcls.Contains(p.Name));
            if (!aclOk) Add("ACL 权限", $"受限权限未在 Profile 中授权：{p.Name}", "该权限属于受限权限，需要在 Profile 的 allowed-acls 中声明，否则运行时申请会失败。", "high");
        }
        if (s.Permissions.Any(p => p.Name == "ohos.permission.INTERNET")) Add("权限申请", "申请网络访问权限", "应用可访问网络，请确认网络行为符合预期。", "info");
        if (s.NativeLibs.Count > 0) Add("原生代码", $"包含 {s.NativeLibs.Count} 个原生库", "包含 .so 动态库，建议关注其来源与安全性。", "info");
        if (s.Format == "HSP" || s.Modules.Any(m => m.ModuleType == "shared")) Add("模块类型", "共享包（HSP）", "共享库包不能直接安装，需要由依赖它的应用一同打包。", "info");
        if (s.Modules.Any(m => m.ModuleType == "atomicService") || s.BundleType == "atomicService") Add("模块类型", "元服务（Atomic Service）", "该包为元服务形态，安装与分发方式与普通应用不同。", "info");
        if (s.Capabilities.Any(c => c.Key.Contains("inputmethod"))) Add("扩展能力", "输入法扩展", "该应用提供输入法扩展能力。", "info");
        if (s.Capabilities.Any(c => c.Key.Contains("accessibility"))) Add("扩展能力", "无障碍扩展", "该应用提供无障碍服务能力，权限较大，请谨慎启用。", "medium");
        if (s.Capabilities.Any(c => c.Key.Contains("deviceAdmin"))) Add("扩展能力", "设备管理扩展", "该应用提供设备管理能力。", "medium");
        if (s.Capabilities.Any(c => c.Key.Contains("backgroundTask"))) Add("扩展能力", "后台任务扩展", "该应用声明了后台任务扩展。", "info");
        if (s.Permissions.Count == 0) Add("权限申请", "未申请任何权限", "未声明 requestPermissions。", "info");
    }
}