using HoKit.WinUI.Models;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HoKit.WinUI.Services;

public sealed class EditMetadataItem
{
    public string Name { get; set; } = "";
    public string? Value { get; set; }
    public string? Resource { get; set; }
}

public sealed class EditPermissionItem
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "normal";
    public string Category { get; set; } = "其他";
    public List<string> Modules { get; set; } = new();
}

public sealed class EditExtensionItem
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public bool Exported { get; set; }
    public string ModuleName { get; set; } = "";
}

public sealed class EditAbiItem
{
    public string Abi { get; set; } = "";
    public int FileCount { get; set; }
    public long TotalSize { get; set; }
    public List<string> Modules { get; set; } = new();
    public string SizeText => FileEntryItem.FormatSize(TotalSize);
}

public sealed class EditMultiAppMode
{
    public string MultiAppModeType { get; set; } = "appClone";
    public int MaxCount { get; set; } = 1;
    public string Text => (MultiAppModeType == "appClone" ? "应用分身 appClone" : "多实例 multiInstance") + $" ×{MaxCount}";
}

public sealed class EditMultiAppRequest
{
    public bool Remove { get; set; }
    public string Type { get; set; } = "appClone";
    public int MaxCount { get; set; } = 1;
}

public sealed class EditContainerModuleInfo
{
    public string EntryName { get; set; } = "";
    public string ModuleName { get; set; } = "";
    public string ModuleType { get; set; } = "";
    public bool IsEntry { get; set; }
}

public sealed class PackageEditPlan
{
    public string FilePath { get; set; } = "";
    public string FileName { get; set; } = "";
    public string PackageKind { get; set; } = "hap";
    public string SourceSha256 { get; set; } = "";
    public long FileSize { get; set; }
    public string PackageName { get; set; } = "";
    public string VersionName { get; set; } = "";
    public int? VersionCode { get; set; }
    public int? MinApiVersion { get; set; }
    public string ModuleName { get; set; } = "";
    public string MainAbility { get; set; } = "";
    public string ModuleType { get; set; } = "";
    public bool Debug { get; set; }
    public List<string> DeviceTypes { get; set; } = new();
    public List<string>? SupportWindowMode { get; set; }
    public string? Orientation { get; set; }
    public EditMultiAppMode? MultiAppMode { get; set; }
    public List<EditMetadataItem> Metadata { get; set; } = new();
    public List<EditPermissionItem> Permissions { get; set; } = new();
    public List<EditExtensionItem> Extensions { get; set; } = new();
    public List<EditAbiItem> NativeAbis { get; set; } = new();
    public List<EditContainerModuleInfo> Modules { get; set; } = new();
    public List<string> Notes { get; set; } = new();
    public int AbcCount { get; set; }

    public string NameCurrent { get; set; } = "";
    public List<uint> NameResourceIds { get; set; } = new();
    public List<string> NamePlaintextPaths { get; set; } = new();
    public bool NameEditable { get; set; }
    public string NameReason { get; set; } = "";

    public string IconCurrentPath { get; set; } = "";
    public List<uint> IconResourceIds { get; set; } = new();
    public List<string> IconPlaintextPaths { get; set; } = new();
    public bool IconEditable { get; set; }
    public string IconReason { get; set; } = "";

    public bool BundleEditable { get; set; } = true;
    public string BundleReason { get; set; } = "";

    public string SizeText => FileEntryItem.FormatSize(FileSize);
}

public sealed class PackageEditRequest
{
    public string FilePath { get; set; } = "";
    public string? ExpectedSourceSha256 { get; set; }
    public string? BundleName { get; set; }
    public string? Name { get; set; }
    public string? VersionName { get; set; }
    public int? VersionCode { get; set; }
    public int? MinApiVersion { get; set; }
    public bool? Debug { get; set; }
    public string? IconPath { get; set; }
    public byte[]? IconPng { get; set; }
    public List<string>? DeviceTypes { get; set; }
    public List<string>? SupportWindowMode { get; set; }
    public string? Orientation { get; set; }
    public EditMultiAppRequest? MultiAppMode { get; set; }
    public List<EditMetadataItem>? Metadata { get; set; }
    public List<string>? RemovePermissions { get; set; }
    public List<string>? RemoveExtensions { get; set; }
    public List<string>? RemoveAbis { get; set; }
    public string OutputDir { get; set; } = "";
    public string? OutputFileName { get; set; }
    public bool AllowOverwrite { get; set; }
}

public sealed class PackageEditResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public string OutputPath { get; set; } = "";
    public string FileName { get; set; } = "";
    public long FileSize { get; set; }
    public string Sha256 { get; set; } = "";
    public string PackageKind { get; set; } = "hap";
    public List<string> Summary { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public string SizeText => FileEntryItem.FormatSize(FileSize);
}

/// <summary>应用改包：预检、修改显示名/图标/包名/版本/设备类型/权限/组件/ABI/元数据并重写归档，移植自原版 hap-core package-edit。</summary>
public sealed class PackageEditService
{
    public static PackageEditService Shared { get; } = new();

    private const string IconResourceDir = "resources/base/media/";
    private const int MaxNameChars = 64;
    private const int MaxVersionCode = int.MaxValue;
    private const int MaxMinApi = 999_999_999;
    private static readonly Regex DeviceTypePattern = new(@"^[a-z0-9_]{1,32}$");
    private static readonly Regex OrientationPattern = new(@"^[a-z][a-z0-9_]{1,47}$");
    private static readonly Regex AbiPattern = new(@"^[A-Za-z0-9._-]{1,32}$");
    private static readonly Regex BundlePattern = new(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$");
    private static readonly HashSet<string> WindowModes = new() { "fullscreen", "split", "floating" };

    // ================= 公共预检 API =================
    public PackageEditPlan LoadPlan(string filePath)
    {
        if (!File.Exists(filePath)) throw new InvalidOperationException("文件不存在：" + filePath);
        var sha = HdcParsing.Sha256File(filePath);
        long size = new FileInfo(filePath).Length;
        using var fs = File.OpenRead(filePath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
        bool hasModuleRoot = names.Any(n => n.Equals("module.json", StringComparison.OrdinalIgnoreCase) || n.EndsWith("/module.json", StringComparison.OrdinalIgnoreCase));
        var hapEntries = names.Where(n => n.EndsWith(".hap", StringComparison.OrdinalIgnoreCase) && !n.EndsWith("/")).ToList();
        if (hasModuleRoot)
        {
            var single = LoadSingle(zip);
            var plan = BuildPlan(single, filePath, "hap", "hap", sha, size);
            plan.PackageKind = "hap";
            plan.AbcCount = single.AbcEntries.Count;
            return plan;
        }
        if (hapEntries.Count > 0)
        {
            return LoadAppPlan(zip, hapEntries, filePath, sha, size);
        }
        throw new InvalidOperationException("无法识别的安装包形态（既不是 HAP/HSP，也不是包含 .hap 的 .app 容器）");
    }

    // ================= 加载单模块 =================
    private sealed class SingleLoad
    {
        public JsonObject Root = new();
        public string Raw = "";
        public string ModuleEntry = "module.json";
        public byte[]? ResourcesIndex;
        public string? ResourcesIndexEntry;
        public string? PackInfoRaw;
        public string? PackInfoEntry;
        public List<string> AbcEntries = new();
        public List<string> ProfileEntries = new();
        public Dictionary<string, List<string>> NativeByAbi = new();
        public string ModuleName = "";
        public string ModuleType = "";
        public string MainAbility = "";
    }

    private static string ReadText(ZipArchive zip, ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        using var sr = new StreamReader(s, Encoding.UTF8, true);
        return sr.ReadToEnd();
    }

    private static byte[] ReadBytes(ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static SingleLoad LoadSingle(ZipArchive zip)
    {
        var entries = zip.Entries.Where(e => !e.FullName.EndsWith("/")).ToList();
        var names = entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
        string? moduleName = names.FirstOrDefault(n => n.Equals("module.json", StringComparison.OrdinalIgnoreCase));
        if (moduleName == null)
        {
            var cands = names.Where(n => n.EndsWith("/module.json", StringComparison.OrdinalIgnoreCase)).OrderBy(n => n.Length).ToList();
            if (cands.Count > 0) moduleName = cands[0];
        }
        if (moduleName == null) throw new InvalidOperationException("包内缺少 module.json");
        var moduleEntry = entries.First(e => e.FullName.Replace('\\', '/') == moduleName);
        var raw = ReadText(zip, moduleEntry);
        JsonObject root;
        try { root = JsonNode.Parse(raw) as JsonObject ?? throw new Exception("module.json 根节点不是对象"); }
        catch (Exception ex) { throw new InvalidOperationException("module.json 解析失败：" + ex.Message); }

        var load = new SingleLoad { Root = root, Raw = raw, ModuleEntry = moduleName };
        var mod = root["module"] as JsonObject;
        load.ModuleName = Str(mod?["name"]);
        load.ModuleType = Str(mod?["type"]);
        var mainEl = Str(mod?["mainElement"]);
        load.MainAbility = mainEl;

        string? idxName = names.FirstOrDefault(n => n.Equals("resources.index", StringComparison.OrdinalIgnoreCase))
                          ?? names.Where(n => n.EndsWith("/resources.index", StringComparison.OrdinalIgnoreCase)).OrderBy(n => n.Length).FirstOrDefault();
        if (idxName != null)
        {
            load.ResourcesIndexEntry = idxName;
            load.ResourcesIndex = ReadBytes(entries.First(e => e.FullName.Replace('\\', '/') == idxName));
        }
        string? packName = names.FirstOrDefault(n => n.Equals("pack.info", StringComparison.OrdinalIgnoreCase))
                           ?? names.Where(n => n.EndsWith("/pack.info", StringComparison.OrdinalIgnoreCase)).OrderBy(n => n.Length).FirstOrDefault();
        if (packName != null)
        {
            load.PackInfoEntry = packName;
            load.PackInfoRaw = ReadText(zip, entries.First(e => e.FullName.Replace('\\', '/') == packName));
        }
        foreach (var n in names)
        {
            if (n.EndsWith(".abc", StringComparison.OrdinalIgnoreCase)) load.AbcEntries.Add(n);
            if (Regex.IsMatch(n, @"^resources/[^/]+/profile/[^/]+\.json$", RegexOptions.IgnoreCase)) load.ProfileEntries.Add(n);
            if (n.StartsWith("libs/", StringComparison.OrdinalIgnoreCase))
            {
                var parts = n.Split('/');
                if (parts.Length >= 3)
                {
                    var abi = parts[1];
                    if (!load.NativeByAbi.TryGetValue(abi, out var list)) { list = new List<string>(); load.NativeByAbi[abi] = list; }
                    list.Add(n);
                }
            }
        }
        return load;
    }

    private static List<string> PlaintextPathsFor(JsonObject root, string field, string idField)
    {
        var paths = new List<string>();
        var app = root["app"] as JsonObject;
        var v = Str(app?[field]);
        if (v.Length > 0 && !v.StartsWith("$")) paths.Add("app." + field);
        var mod = root["module"] as JsonObject;
        if (mod?["abilities"] is JsonArray abs)
        {
            foreach (var ab in abs.OfType<JsonObject>())
            {
                var abName = Str(ab["name"]);
                var lv = Str(ab[field]);
                if (abName.Length > 0 && lv.Length > 0 && !lv.StartsWith("$")) paths.Add($"module.abilities.{abName}.{field}");
            }
        }
        return paths;
    }

    private static List<uint> ResourceIdsFor(JsonObject root, string field, string idField, out bool hasNamedRef)
    {
        hasNamedRef = false;
        var ids = new List<uint>();
        var app = root["app"] as JsonObject;
        var v = app?[field];
        if (v is JsonValue jv)
        {
            if (jv.TryGetValue<uint>(out var u)) { if (!ids.Contains(u)) ids.Add(u); }
            else if (jv.TryGetValue<int>(out var i) && i >= 0) { if (!ids.Contains((uint)i)) ids.Add((uint)i); }
            else if (jv.TryGetValue<string>(out var s))
            {
                var m = Regex.Match(s.Trim(), @"^\$[a-z]+:(\d+)$", RegexOptions.IgnoreCase);
                if (m.Success && uint.TryParse(m.Groups[1].Value, out var pid)) { if (!ids.Contains(pid)) ids.Add(pid); }
                else if (s.Trim().StartsWith("$")) hasNamedRef = true;
            }
        }
        var idVal = app?[idField];
        if (idVal is JsonValue iv)
        {
            if (iv.TryGetValue<uint>(out var u2)) { if (!ids.Contains(u2)) ids.Add(u2); }
            else if (iv.TryGetValue<int>(out var i2) && i2 >= 0) { if (!ids.Contains((uint)i2)) ids.Add((uint)i2); }
        }
        return ids;
    }

    private static string ClassifyPermissionKind(string name)
    {
        if (name.Contains("MANAGE", StringComparison.OrdinalIgnoreCase) || name.StartsWith("ohos.permission.ACCESS_", StringComparison.OrdinalIgnoreCase) && name.Contains("SYSTEM")) return "system";
        if (name.Contains("READ_WRITE", StringComparison.OrdinalIgnoreCase) || name.Contains("GET_ACCOUNT", StringComparison.OrdinalIgnoreCase) || name.Contains("LOCATION", StringComparison.OrdinalIgnoreCase) || name.Contains("CAMERA", StringComparison.OrdinalIgnoreCase) || name.Contains("MICROPHONE", StringComparison.OrdinalIgnoreCase) || name.Contains("CONTACTS", StringComparison.OrdinalIgnoreCase) || name.Contains("CALENDAR", StringComparison.OrdinalIgnoreCase) || name.Contains("MESSAGES", StringComparison.OrdinalIgnoreCase) || name.Contains("CALL_LOG", StringComparison.OrdinalIgnoreCase) || name.Contains("HEALTH", StringComparison.OrdinalIgnoreCase)) return "restricted";
        return "normal";
    }

    private static string ClassifyPermissionCategory(string name)
    {
        if (name.Contains("INTERNET") || name.Contains("NETWORK") || name.Contains("WIFI") || name.Contains("BLUETOOTH") || name.Contains("NFC")) return "网络与连接";
        if (name.Contains("LOCATION")) return "位置";
        if (name.Contains("CAMERA") || name.Contains("MICROPHONE") || name.Contains("MEDIA") || name.Contains("AUDIO")) return "媒体";
        if (name.Contains("CONTACTS") || name.Contains("CALENDAR") || name.Contains("MESSAGES") || name.Contains("CALL") || name.Contains("ACCOUNT")) return "用户数据";
        if (name.Contains("STORAGE") || name.Contains("FILE")) return "存储";
        if (name.Contains("NOTIFICATION") || name.Contains("WINDOW") || name.Contains("SYSTEM")) return "系统";
        return "其他";
    }

    private static PackageEditPlan BuildPlan(SingleLoad load, string filePath, string kind, string moduleLabel, string sha, long size)
    {
        var root = load.Root;
        var app = root["app"] as JsonObject ?? new JsonObject();
        var mod = root["module"] as JsonObject ?? new JsonObject();
        var plan = new PackageEditPlan
        {
            FilePath = filePath,
            FileName = Path.GetFileName(filePath),
            PackageKind = kind,
            SourceSha256 = sha,
            FileSize = size,
            PackageName = Str(app["bundleName"]),
            VersionName = Str(app["versionName"]),
            VersionCode = IntVal(app["versionCode"]),
            MinApiVersion = IntVal(app["minAPIVersion"]),
            ModuleName = Str(mod["name"]),
            ModuleType = Str(mod["type"]),
            MainAbility = Str(mod["mainElement"]),
            Debug = BoolVal(app["debug"]) ?? false
        };
        if (app["multiAppMode"] is JsonObject mam)
        {
            plan.MultiAppMode = new EditMultiAppMode { MultiAppModeType = Str(mam["multiAppModeType"]), MaxCount = IntVal(mam["maxCount"]) ?? 1 };
        }
        if (mod["deviceTypes"] is JsonArray dts) plan.DeviceTypes = dts.Select(x => Str(x)).Where(x => x.Length > 0).Distinct().ToList();
        if (mod["metadata"] is JsonArray meta)
        {
            foreach (var it in meta.OfType<JsonObject>())
            {
                var name = Str(it["name"]);
                if (name.Length == 0) continue;
                plan.Metadata.Add(new EditMetadataItem
                {
                    Name = name,
                    Value = it["value"] is JsonValue vv && vv.TryGetValue<string>(out var vs) ? vs : null,
                    Resource = it["resource"] is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs : null
                });
            }
        }
        string mainAbilityName = plan.MainAbility;
        if (mod["abilities"] is JsonArray abilities)
        {
            var mainAb = abilities.OfType<JsonObject>().FirstOrDefault(a => Str(a["name"]) == mainAbilityName);
            if (mainAb != null)
            {
                if (mainAb["supportWindowMode"] is JsonArray swm) plan.SupportWindowMode = swm.Select(x => Str(x)).Where(x => x.Length > 0).ToList();
                var ori = Str(mainAb["orientation"]);
                if (ori.Length > 0) plan.Orientation = ori;
            }
        }
        plan.NameResourceIds = ResourceIdsFor(root, "label", "labelId", out bool nameNamed);
        plan.NamePlaintextPaths = PlaintextPathsFor(root, "label", "labelId");
        string? resolvedName = null;
        if (load.ResourcesIndex != null)
        {
            foreach (var id in plan.NameResourceIds)
            {
                try { resolvedName = ResourceIndexEditor.LookupDefault(load.ResourcesIndex, id); } catch { }
                if (!string.IsNullOrEmpty(resolvedName)) break;
            }
        }
        plan.NameCurrent = !string.IsNullOrEmpty(resolvedName) ? resolvedName : plan.NamePlaintextPaths.Count > 0 ? Str(app["label"]) : "";
        plan.NameEditable = plan.NameResourceIds.Count > 0 || plan.NamePlaintextPaths.Count > 0;
        if (!plan.NameEditable) plan.NameReason = nameNamed ? "应用名称使用了命名资源引用，暂不支持改写" : "清单中未找到可改写的应用名称字段";

        plan.IconResourceIds = ResourceIdsFor(root, "icon", "iconId", out _);
        plan.IconPlaintextPaths = PlaintextPathsFor(root, "icon", "iconId");
        string? resolvedIcon = null;
        if (load.ResourcesIndex != null)
        {
            foreach (var id in plan.IconResourceIds)
            {
                try { resolvedIcon = ResourceIndexEditor.LookupDefault(load.ResourcesIndex, id); } catch { }
                if (!string.IsNullOrEmpty(resolvedIcon)) break;
            }
        }
        plan.IconCurrentPath = !string.IsNullOrEmpty(resolvedIcon) ? resolvedIcon : Str(app["icon"]);
        plan.IconEditable = plan.IconResourceIds.Count > 0 || plan.IconPlaintextPaths.Count > 0;
        if (!plan.IconEditable) plan.IconReason = "清单中未找到可改写的图标字段";
        if (load.ResourcesIndex == null) plan.Notes.Add("包内缺少 resources.index，无法改写资源字符串（显示名/图标）");
        return plan;
    }

    private static PackageEditPlan LoadAppPlan(ZipArchive zip, List<string> hapEntries, string filePath, string sha, long size)
    {
        var entries = zip.Entries.ToDictionary(e => e.FullName.Replace('\\', '/'), e => e);
        var modules = new List<EditContainerModuleInfo>();
        SingleLoad? entryLoad = null;
        string? entryName = null;
        var loads = new List<(EditContainerModuleInfo Info, SingleLoad Load)>();
        foreach (var hn in hapEntries)
        {
            byte[] bytes = ReadBytes(entries[hn]);
            using var innerStream = new MemoryStream(bytes, false);
            using var innerZip = new ZipArchive(innerStream, ZipArchiveMode.Read);
            SingleLoad il;
            try { il = LoadSingle(innerZip); } catch { continue; }
            var info = new EditContainerModuleInfo { EntryName = hn, ModuleName = il.ModuleName, ModuleType = il.ModuleType, IsEntry = il.ModuleType.Equals("entry", StringComparison.OrdinalIgnoreCase) };
            modules.Add(info);
            loads.Add((info, il));
            if (info.IsEntry && entryLoad == null) { entryLoad = il; entryName = hn; }
        }
        if (entryLoad == null && loads.Count > 0) { entryLoad = loads[0].Load; entryName = loads[0].Info.EntryName; loads[0].Info.IsEntry = true; }
        if (entryLoad == null) throw new InvalidOperationException(".app 容器内未找到可解析的 HAP 模块");
        var plan = BuildPlan(entryLoad, filePath, "app", "app", sha, size);
        plan.Modules = modules;
        plan.AbcCount = loads.Sum(x => x.Load.AbcEntries.Count);
        // 聚合权限 / 扩展组件 / ABI
        var permMap = new Dictionary<string, EditPermissionItem>();
        foreach (var (info, ld) in loads)
        {
            var mod = ld.Root["module"] as JsonObject;
            if (mod?["requestPermissions"] is JsonArray perms)
            {
                foreach (var p in perms.OfType<JsonObject>())
                {
                    var pn = Str(p["name"]).Trim();
                    if (pn.Length == 0) continue;
                    if (!permMap.TryGetValue(pn, out var item))
                    {
                        item = new EditPermissionItem { Name = pn, Kind = ClassifyPermissionKind(pn), Category = ClassifyPermissionCategory(pn) };
                        permMap[pn] = item;
                        plan.Permissions.Add(item);
                    }
                    if (!item.Modules.Contains(info.ModuleName)) item.Modules.Add(info.ModuleName);
                }
            }
            if (mod?["extensionAbilities"] is JsonArray exts)
            {
                foreach (var ex in exts.OfType<JsonObject>())
                {
                    var en = Str(ex["name"]);
                    if (en.Length == 0) continue;
                    plan.Extensions.Add(new EditExtensionItem { Name = en, Type = Str(ex["type"]), Exported = BoolVal(ex["exported"]) ?? false, ModuleName = info.ModuleName });
                }
            }
        }
        var abiMap = new Dictionary<string, EditAbiItem>();
        foreach (var (info, ld) in loads)
        {
            foreach (var kv in ld.NativeByAbi)
            {
                if (!abiMap.TryGetValue(kv.Key, out var abi)) { abi = new EditAbiItem { Abi = kv.Key }; abiMap[kv.Key] = abi; plan.NativeAbis.Add(abi); }
                abi.FileCount += kv.Value.Count;
                abi.TotalSize += kv.Value.Count * 0; // 实际大小在计划加载后按外层条目不精确统计，仅计文件数
                if (!abi.Modules.Contains(info.ModuleName)) abi.Modules.Add(info.ModuleName);
            }
        }
        var ordered = plan.Permissions.OrderBy(p => p.Kind == "system" ? 0 : p.Kind == "restricted" ? 1 : 2).ThenBy(p => p.Name).ToList();
        plan.Permissions = ordered;
        plan.Notes.Add($"多模块 .app 容器：共 {modules.Count} 个模块，入口模块 {entryName}");
        if (plan.NativeAbis.Count > 0) plan.Notes.Add("包含原生库 ABI：" + string.Join("、", plan.NativeAbis.Select(a => a.Abi)));
        return plan;
    }

    // 单 HAP 计划加载后的补充聚合
    private static void CompleteSinglePlan(PackageEditPlan plan, SingleLoad load)
    {
        var mod = load.Root["module"] as JsonObject;
        if (mod?["requestPermissions"] is JsonArray perms)
        {
            foreach (var p in perms.OfType<JsonObject>())
            {
                var pn = Str(p["name"]).Trim();
                if (pn.Length == 0 || plan.Permissions.Any(x => x.Name == pn)) continue;
                plan.Permissions.Add(new EditPermissionItem { Name = pn, Kind = ClassifyPermissionKind(pn), Category = ClassifyPermissionCategory(pn), Modules = new List<string> { plan.ModuleName } });
            }
            plan.Permissions = plan.Permissions.OrderBy(p => p.Kind == "system" ? 0 : p.Kind == "restricted" ? 1 : 2).ThenBy(p => p.Name).ToList();
        }
        if (mod?["extensionAbilities"] is JsonArray exts)
        {
            foreach (var ex in exts.OfType<JsonObject>())
            {
                var en = Str(ex["name"]);
                if (en.Length == 0) continue;
                plan.Extensions.Add(new EditExtensionItem { Name = en, Type = Str(ex["type"]), Exported = BoolVal(ex["exported"]) ?? false, ModuleName = plan.ModuleName });
            }
        }
        foreach (var kv in load.NativeByAbi)
        {
            plan.NativeAbis.Add(new EditAbiItem { Abi = kv.Key, FileCount = kv.Value.Count, Modules = new List<string> { plan.ModuleName } });
        }
        if (plan.NativeAbis.Count > 0) plan.Notes.Add("包含原生库 ABI：" + string.Join("、", plan.NativeAbis.Select(a => a.Abi)));
        if (load.AbcEntries.Count > 0) plan.Notes.Add($"包含 {load.AbcEntries.Count} 个 .abc 字节码文件");
    }

    // ================= JSON 小工具 =================
    private static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    private static int? IntVal(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l) && l >= int.MinValue && l <= int.MaxValue) return (int)l;
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) return p;
        }
        return null;
    }
    private static bool? BoolVal(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static string SerializeLike(string original, JsonNode node)
    {
        if (!original.Contains('\n')) return node.ToJsonString();
        bool trailing = original.EndsWith('\n');
        var text = node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        return trailing ? text + "\n" : text;
    }

    private static bool SetPlaintextField(JsonObject root, string fieldPath, string value)
    {
        var segments = fieldPath.Split('.');
        JsonNode? cursor = root;
        for (int i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            var container = cursor as JsonObject;
            if (container == null) return false;
            if (segment == "abilities" && i + 2 < segments.Length)
            {
                var abilityName = segments[i + 1];
                var key = segments[i + 2];
                if (container["abilities"] is not JsonArray list) return false;
                var hit = list.OfType<JsonObject>().FirstOrDefault(a => Str(a["name"]) == abilityName);
                if (hit == null) return false;
                hit[key] = value;
                return true;
            }
            if (i == segments.Length - 1)
            {
                container[segment] = value;
                return true;
            }
            cursor = container[segment];
        }
        return false;
    }

    private static bool ReplaceBundleInJson(JsonNode node, string oldBundle, string newBundle)
    {
        bool changed = false;
        if (node is JsonObject obj)
        {
            var keys = obj.Select(kv => kv.Key).ToList();
            foreach (var k in keys)
            {
                var child = obj[k];
                if (child is JsonValue v && v.TryGetValue<string>(out var s))
                {
                    if (s.Contains(oldBundle, StringComparison.Ordinal))
                    {
                        obj[k] = s.Replace(oldBundle, newBundle, StringComparison.Ordinal);
                        changed = true;
                    }
                }
                else if (child != null && ReplaceBundleInJson(child, oldBundle, newBundle)) changed = true;
            }
        }
        else if (node is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                var child = arr[i];
                if (child is JsonValue v && v.TryGetValue<string>(out var s))
                {
                    if (s.Contains(oldBundle, StringComparison.Ordinal))
                    {
                        arr[i] = s.Replace(oldBundle, newBundle, StringComparison.Ordinal);
                        changed = true;
                    }
                }
                else if (child != null && ReplaceBundleInJson(child, oldBundle, newBundle)) changed = true;
            }
        }
        return changed;
    }

    private static string? PatchPackInfo(string raw, string? oldBundle, string? newBundle, string? displayName, string? versionName, int? versionCode,
        int? minApiVersion, List<string>? deviceTypes, List<string>? removeExtensions, string? moduleName, string? mainAbility)
    {
        JsonObject? parsed;
        try { parsed = JsonNode.Parse(raw) as JsonObject; } catch { return null; }
        if (parsed == null) return null;
        var root = parsed.DeepClone().AsObject();
        bool changed = false;
        if (!string.IsNullOrEmpty(oldBundle) && !string.IsNullOrEmpty(newBundle) && oldBundle != newBundle)
            changed |= ReplaceBundleInJson(root, oldBundle, newBundle);
        var summary = root["summary"] as JsonObject;
        if (summary != null)
        {
            if (summary["app"] is JsonObject appObj)
            {
                var label = appObj["label"];
                if (displayName != null && label is JsonValue lv && lv.TryGetValue<string>(out var ls))
                {
                    var lt = ls.Trim();
                    if (lt.Length > 0 && !lt.StartsWith("$") && ls != displayName) { appObj["label"] = displayName; changed = true; }
                }
                if (appObj["version"] is JsonObject ver)
                {
                    if (versionCode != null && IntVal(ver["code"]) != versionCode) { ver["code"] = versionCode.Value; changed = true; }
                    if (versionName != null && Str(ver["name"]) != versionName) { ver["name"] = versionName; changed = true; }
                }
            }
            if (summary["modules"] is JsonArray mods)
            {
                foreach (var m in mods.OfType<JsonObject>())
                {
                    var distro = m["distro"] as JsonObject;
                    var modName = Str(distro?["moduleName"]);
                    if (!string.IsNullOrEmpty(moduleName) && modName.Length > 0 && modName != moduleName) continue;
                    if (deviceTypes != null && m["deviceType"] is JsonArray dt)
                    {
                        var prev = dt.Select(x => Str(x)).Where(x => x.Length > 0).ToList();
                        if (!prev.SequenceEqual(deviceTypes)) { var na = new JsonArray(); foreach (var d in deviceTypes) na.Add(d); m["deviceType"] = na; changed = true; }
                    }
                    if (minApiVersion != null && m["apiVersion"] is JsonObject apiVer)
                    {
                        var cv = IntVal(apiVer["compatible"]);
                        if (cv != null)
                        {
                            int nextCompatible = minApiVersion >= 1_000_000 ? minApiVersion.Value % 1000 : minApiVersion.Value;
                            if (cv != nextCompatible) { apiVer["compatible"] = nextCompatible; changed = true; }
                        }
                    }
                    if (removeExtensions != null && removeExtensions.Count > 0 && m["extensionAbilities"] is JsonArray extArr)
                    {
                        var removeSet = new HashSet<string>(removeExtensions.Select(x => x.Trim()));
                        var keep = extArr.Where(x => !(x is JsonObject eo && removeSet.Contains(Str(eo["name"]).Trim()))).ToList();
                        if (keep.Count != extArr.Count)
                        {
                            var na = new JsonArray(); foreach (var k in keep) na.Add(k?.DeepClone()); m["extensionAbilities"] = na; changed = true;
                        }
                    }
                    if (displayName != null && !string.IsNullOrEmpty(mainAbility) && m["abilities"] is JsonArray abs)
                    {
                        foreach (var ab in abs.OfType<JsonObject>())
                        {
                            if (Str(ab["name"]) != mainAbility) continue;
                            var lv = ab["label"];
                            if (lv is JsonValue lvv && lvv.TryGetValue<string>(out var ls))
                            {
                                var lt = ls.Trim();
                                if (lt.Length > 0 && !lt.StartsWith("$") && ls != displayName) { ab["label"] = displayName; changed = true; }
                            }
                        }
                    }
                }
            }
        }
        if (deviceTypes != null && root["packages"] is JsonArray pkgs)
        {
            foreach (var p in pkgs.OfType<JsonObject>())
            {
                if (!string.IsNullOrEmpty(moduleName) && Str(p["moduleName"]).Length > 0 && Str(p["moduleName"]) != moduleName) continue;
                if (p["deviceType"] is JsonArray dt)
                {
                    var prev = dt.Select(x => Str(x)).Where(x => x.Length > 0).ToList();
                    if (!prev.SequenceEqual(deviceTypes)) { var na = new JsonArray(); foreach (var d in deviceTypes) na.Add(d); p["deviceType"] = na; changed = true; }
                }
            }
        }
        return changed ? SerializeLike(raw, root) : null;
    }

    // ================= 归一化输入 =================
    private static string NormalizeName(string raw, string label)
    {
        var name = raw.Trim();
        if (name.Length == 0) throw new InvalidOperationException($"{label}不能为空");
        if (name.EnumerateRunes().Count() > MaxNameChars) throw new InvalidOperationException($"{label}最多 {MaxNameChars} 个字符");
        foreach (var ch in name) if (ch < 0x20 || ch == 0x7f || ch == '\u2028' || ch == '\u2029') throw new InvalidOperationException($"{label}包含控制字符或换行");
        return name;
    }

    private static void ValidatePngIcon(byte[] png)
    {
        if (png.Length < 33) throw new InvalidOperationException("图标不是有效的 PNG 文件");
        byte[] sig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        for (int i = 0; i < sig.Length; i++) if (png[i] != sig[i]) throw new InvalidOperationException("图标不是有效的 PNG 文件");
        if (Encoding.ASCII.GetString(png, 12, 4) != "IHDR") throw new InvalidOperationException("PNG 文件头异常");
        int w = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        int h = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        if (w != 512 || h != 512) throw new InvalidOperationException($"图标必须是 512×512 的 PNG（当前 {w}×{h}）");
    }

    private static string IconEntryName(byte[] iconPng)
    {
        var digest = Convert.ToHexString(SHA256.HashData(iconPng)).ToLowerInvariant();
        return $"hokit_edited_icon_{digest[..8]}.png";
    }

    private static string NextIconResourceValue(string current, string entryName)
    {
        var normalized = current.Replace('\\', '/');
        int marker = normalized.LastIndexOf("resources/", StringComparison.Ordinal);
        if (marker < 0) return IconResourceDir + entryName;
        var file = entryName[(entryName.LastIndexOf('/') + 1)..];
        return normalized[..marker] + IconResourceDir + file;
    }

    // ================= 编辑执行 =================
    private sealed class Edits
    {
        public string OldBundle = "";
        public string? BundleName, Name, IconEntry, NextIconPath, VersionName, Orientation;
        public int? VersionCode, MinApiVersion;
        public bool? Debug;
        public byte[]? IconPng;
        public EditMultiAppRequest? MultiApp;
        public List<string>? DeviceTypes;
        public List<string>? SupportWindowMode;
        public List<EditMetadataItem>? Metadata;
        public List<string> RemovePermissions = new();
        public List<string> RemoveExtensions = new();
        public List<string> RemoveAbis = new();
    }

    private sealed class SingleOutcome
    {
        public bool Changed;
        public string? NextIconPath;
        public List<string> RemovedPermissions = new();
        public List<string> RemovedExtensions = new();
        public List<string> RemovedAbis = new();
        public int AbcFilesUpdated;
        public int ProfileFilesUpdated;
    }

    public PackageEditResult Edit(PackageEditRequest req)
    {
        var result = new PackageEditResult();
        try
        {
            var plan = LoadPlan(req.FilePath);
            if (!string.IsNullOrEmpty(req.ExpectedSourceSha256) && !string.Equals(req.ExpectedSourceSha256, plan.SourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("源包在预检之后被修改或替换，请重新选择并预检");

            // ---- 归一化 ----
            string? bundleName = string.IsNullOrWhiteSpace(req.BundleName) ? null : req.BundleName.Trim();
            if (bundleName != null && !BundlePattern.IsMatch(bundleName)) throw new InvalidOperationException("包名格式不合法（示例：com.example.myapp）");
            string? name = req.Name == null ? null : NormalizeName(req.Name, "应用名称");
            string? versionName = req.VersionName == null ? null : NormalizeName(req.VersionName, "版本名");
            int? versionCode = req.VersionCode;
            if (versionCode != null && (versionCode < 1 || versionCode > MaxVersionCode)) throw new InvalidOperationException($"版本号必须是 1 到 {MaxVersionCode} 的整数");
            int? minApi = req.MinApiVersion;
            if (minApi != null && (minApi < 1 || minApi > MaxMinApi)) throw new InvalidOperationException("最低兼容 API 版本必须是有效正整数");
            List<string>? deviceTypes = null;
            if (req.DeviceTypes != null)
            {
                deviceTypes = new();
                foreach (var raw in req.DeviceTypes)
                {
                    var t = raw.Trim();
                    if (t.Length == 0) continue;
                    if (!DeviceTypePattern.IsMatch(t)) throw new InvalidOperationException($"不支持的设备类型标识：{t}");
                    if (!deviceTypes.Contains(t)) deviceTypes.Add(t);
                }
                if (deviceTypes.Count == 0) throw new InvalidOperationException("至少需要保留一种支持设备类型");
            }
            List<string>? windowModes = null;
            if (req.SupportWindowMode != null)
            {
                windowModes = new();
                foreach (var raw in req.SupportWindowMode)
                {
                    var t = raw.Trim();
                    if (t.Length == 0) continue;
                    if (!WindowModes.Contains(t)) throw new InvalidOperationException($"不支持的窗口形态：{t}");
                    if (!windowModes.Contains(t)) windowModes.Add(t);
                }
                if (windowModes.Count == 0) throw new InvalidOperationException("至少需要保留一种窗口形态");
            }
            string? orientation = null;
            if (!string.IsNullOrWhiteSpace(req.Orientation))
            {
                orientation = req.Orientation.Trim();
                if (!OrientationPattern.IsMatch(orientation)) throw new InvalidOperationException($"不支持的屏幕方向标识：{orientation}");
            }
            List<EditMetadataItem>? metadata = null;
            if (req.Metadata != null)
            {
                metadata = new();
                var seenNames = new HashSet<string>();
                foreach (var it in req.Metadata)
                {
                    var mn = (it.Name ?? "").Trim();
                    if (mn.Length == 0 || mn.Length > 128) throw new InvalidOperationException("元数据键名不能为空且不能超过 128 字符");
                    if (!seenNames.Add(mn)) throw new InvalidOperationException($"元数据键名重复：{mn}");
                    var val = it.Value;
                    if (val != null && val.Length > 2048) throw new InvalidOperationException($"元数据值过长：{mn}");
                    var res = it.Resource?.Trim();
                    if (res != null && res.Length > 256) throw new InvalidOperationException($"元数据资源引用过长：{mn}");
                    metadata.Add(new EditMetadataItem { Name = mn, Value = val, Resource = string.IsNullOrEmpty(res) ? null : res });
                }
            }
            List<string> CleanList(IEnumerable<string>? src) => (src ?? Enumerable.Empty<string>()).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Distinct().ToList();
            var removePerms = CleanList(req.RemovePermissions);
            var removeExts = CleanList(req.RemoveExtensions);
            var removeAbis = CleanList(req.RemoveAbis);
            foreach (var a in removeAbis) if (!AbiPattern.IsMatch(a)) throw new InvalidOperationException($"不支持的 ABI 架构名称：{a}");
            byte[]? iconPng = req.IconPng;
            if (iconPng == null && !string.IsNullOrWhiteSpace(req.IconPath))
            {
                if (!File.Exists(req.IconPath)) throw new InvalidOperationException("图标文件不存在");
                iconPng = File.ReadAllBytes(req.IconPath);
            }
            if (iconPng != null) ValidatePngIcon(iconPng);

            // ---- 过滤无实质变化的字段 ----
            string? effBundle = bundleName != null && bundleName != plan.PackageName ? bundleName : null;
            string? effVersionName = versionName != null && versionName != plan.VersionName ? versionName : null;
            int? effVersionCode = versionCode != null && versionCode != plan.VersionCode ? versionCode : null;
            int? effMinApi = minApi != null && minApi != plan.MinApiVersion ? minApi : null;
            string? effOrientation = orientation != null && plan.Orientation != null && orientation != plan.Orientation ? orientation : null;
            List<string>? effWindowModes = windowModes != null && plan.SupportWindowMode != null && !plan.SupportWindowMode.SequenceEqual(windowModes) ? windowModes : null;
            List<string>? effDeviceTypes = deviceTypes != null && !plan.DeviceTypes.SequenceEqual(deviceTypes) ? deviceTypes : null;
            List<EditMetadataItem>? effMetadata = metadata != null && !SameMetadata(plan.Metadata, metadata) ? metadata : null;
            bool? effDebug = req.Debug != null && req.Debug != plan.Debug ? req.Debug : null;
            EditMultiAppRequest? effMulti = null;
            if (req.MultiAppMode != null)
            {
                if (req.MultiAppMode.Remove)
                {
                    if (plan.MultiAppMode != null) effMulti = req.MultiAppMode;
                }
                else
                {
                    var t = req.MultiAppMode.Type;
                    if (t != "appClone" && t != "multiInstance") throw new InvalidOperationException("不支持的多实例模式类型");
                    if (req.MultiAppMode.MaxCount < 1 || req.MultiAppMode.MaxCount > 5) throw new InvalidOperationException("多实例最大数量必须是 1 到 5 的整数");
                    if (plan.MultiAppMode == null || plan.MultiAppMode.MultiAppModeType != t || plan.MultiAppMode.MaxCount != req.MultiAppMode.MaxCount) effMulti = req.MultiAppMode;
                }
            }
            var declaredPerms = new HashSet<string>(plan.Permissions.Select(p => p.Name));
            var effRemovePerms = removePerms.Where(declaredPerms.Contains).ToList();
            var declaredExts = new HashSet<string>(plan.Extensions.Select(e => e.Name));
            var effRemoveExts = removeExts.Where(declaredExts.Contains).ToList();
            var declaredAbis = new HashSet<string>(plan.NativeAbis.Select(a => a.Abi));
            var effRemoveAbis = removeAbis.Where(declaredAbis.Contains).ToList();
            if (effRemoveAbis.Count > 0 && plan.NativeAbis.Count > 0 && effRemoveAbis.Count >= plan.NativeAbis.Count)
                throw new InvalidOperationException("至少需要保留一种原生库架构（ABI），不能全部移除");
            bool effName = name != null && plan.NameEditable;
            if (name != null && !plan.NameEditable) throw new InvalidOperationException(plan.NameReason.Length > 0 ? plan.NameReason : "该应用包不支持修改应用名称");
            if (name != null && name == plan.NameCurrent) effName = false;
            if (iconPng != null && !plan.IconEditable) throw new InvalidOperationException(plan.IconReason.Length > 0 ? plan.IconReason : "该应用包不支持替换图标");

            if (effBundle == null && !effName && iconPng == null && effVersionName == null && effVersionCode == null && effMinApi == null && effMulti == null
                && effWindowModes == null && effOrientation == null && effDeviceTypes == null && effMetadata == null && effDebug == null
                && effRemovePerms.Count == 0 && effRemoveExts.Count == 0 && effRemoveAbis.Count == 0)
                throw new InvalidOperationException("没有需要修改的字段（所有字段与原包一致）");

            var edits = new Edits
            {
                OldBundle = plan.PackageName,
                BundleName = effBundle,
                Name = effName ? name : null,
                IconPng = iconPng,
                IconEntry = iconPng != null ? IconEntryName(iconPng) : null,
                VersionName = effVersionName,
                VersionCode = effVersionCode,
                MinApiVersion = effMinApi,
                Debug = effDebug,
                MultiApp = effMulti,
                DeviceTypes = effDeviceTypes,
                SupportWindowMode = effWindowModes,
                Orientation = effOrientation,
                Metadata = effMetadata,
                RemovePermissions = effRemovePerms,
                RemoveExtensions = effRemoveExts,
                RemoveAbis = effRemoveAbis
            };

            // ---- 输出路径 ----
            string outputDir = req.OutputDir;
            if (string.IsNullOrWhiteSpace(outputDir))
            {
                outputDir = ToolLocator.DefaultOutputDir;
            }
            Directory.CreateDirectory(outputDir);
            string ext = plan.PackageKind == "app" ? ".app" : ".hap";
            string outFileName;
            if (!string.IsNullOrWhiteSpace(req.OutputFileName))
            {
                var trimmed = req.OutputFileName.Trim();
                if (trimmed is "." or ".." || trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
                    throw new InvalidOperationException("导出文件名不合法");
                outFileName = trimmed.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed + ext;
            }
            else
            {
                outFileName = Path.GetFileNameWithoutExtension(plan.FileName) + "-edited-unsigned" + ext;
            }
            string finalPath = Path.Combine(outputDir, outFileName);
            if (string.Equals(Path.GetFullPath(finalPath), Path.GetFullPath(req.FilePath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("不能覆盖源应用包，请另选文件名或保存位置");
            if (File.Exists(finalPath) && !req.AllowOverwrite) throw new InvalidOperationException("导出目录已有同名文件：" + outFileName);
            string tempPath = Path.Combine(outputDir, ".hokit-edit-" + Guid.NewGuid().ToString("N")[..12] + ".tmp");

            var summary = new List<string>();
            var warnings = new List<string>();
            try
            {
                if (plan.PackageKind == "hap")
                {
                    using var fs = File.OpenRead(req.FilePath);
                    using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
                    var load = LoadSingle(zip);
                    CompleteSinglePlan(plan, load);
                    var outcome = EditSingleModule(() => { var s = new MemoryStream(File.ReadAllBytes(req.FilePath), false); return new ZipArchive(s, ZipArchiveMode.Read); },
                        load, plan, edits, true, tempPath, warnings, plan.ModuleName);
                    if (!outcome.Changed) throw new InvalidOperationException("没有需要修改的字段");
                    BuildSummary(summary, plan, edits, outcome);
                }
                else
                {
                    var outerReplacements = new Dictionary<string, byte[]>();
                    var modifiedModules = new List<string>();
                    var allPerms = new HashSet<string>();
                    var allExts = new HashSet<string>();
                    var allAbis = new HashSet<string>();
                    int abcTotal = 0, profileTotal = 0;
                    string? nextIcon = null;
                    string stageDir = Path.Combine(Path.GetTempPath(), "hokit-app-edit-" + Guid.NewGuid().ToString("N")[..8]);
                    Directory.CreateDirectory(stageDir);
                    try
                    {
                        using (var outerFs = File.OpenRead(req.FilePath))
                        using (var outerZip = new ZipArchive(outerFs, ZipArchiveMode.Read))
                        {
                            var hapEntries = outerZip.Entries.Where(e => e.FullName.Replace('\\', '/').EndsWith(".hap", StringComparison.OrdinalIgnoreCase) && !e.FullName.EndsWith("/")).ToList();
                            string? entryName = null;
                            int index = 0;
                            foreach (var he in hapEntries)
                            {
                                index++;
                                var entryNameNorm = he.FullName.Replace('\\', '/');
                                byte[] innerBytes = ReadBytes(he);
                                SingleLoad innerLoad;
                                using (var ms = new MemoryStream(innerBytes, false))
                                using (var innerZip = new ZipArchive(ms, ZipArchiveMode.Read)) innerLoad = LoadSingle(innerZip);
                                bool isEntry = plan.Modules.Any(m => m.EntryName == entryNameNorm && m.IsEntry);
                                if (isEntry) entryName = entryNameNorm;
                                string outInner = Path.Combine(stageDir, $"out-{index}.hap");
                                var captured = innerBytes;
                                var outcome = EditSingleModule(() => { var s = new MemoryStream(captured, false); return new ZipArchive(s, ZipArchiveMode.Read); },
                                    innerLoad, plan, edits, isEntry, outInner, warnings, innerLoad.ModuleName);
                                if (outcome.Changed)
                                {
                                    outerReplacements[entryNameNorm] = File.ReadAllBytes(outInner);
                                    modifiedModules.Add(entryNameNorm);
                                    if (isEntry && outcome.NextIconPath != null) nextIcon = outcome.NextIconPath;
                                    foreach (var p in outcome.RemovedPermissions) allPerms.Add(p);
                                    foreach (var e2 in outcome.RemovedExtensions) allExts.Add(e2);
                                    foreach (var a in outcome.RemovedAbis) allAbis.Add(a);
                                    abcTotal += outcome.AbcFilesUpdated;
                                    profileTotal += outcome.ProfileFilesUpdated;
                                }
                            }
                            // 外层 pack.info
                            var outerPack = outerZip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').Equals("pack.info", StringComparison.OrdinalIgnoreCase));
                            if (outerPack != null)
                            {
                                var rawPack = ReadText(outerZip, outerPack);
                                var patched = PatchPackInfo(rawPack, edits.OldBundle, edits.BundleName, edits.Name, edits.VersionName, edits.VersionCode, edits.MinApiVersion,
                                    edits.DeviceTypes, allExts.Count > 0 ? allExts.ToList() : null, null, plan.MainAbility);
                                if (patched != null) outerReplacements[outerPack.FullName.Replace('\\', '/')] = Encoding.UTF8.GetBytes(patched);
                            }
                        }
                        if (outerReplacements.Count == 0) throw new InvalidOperationException("没有需要修改的字段");
                        WriteArchive(() => { var s = new MemoryStream(File.ReadAllBytes(req.FilePath), false); return new ZipArchive(s, ZipArchiveMode.Read); }, tempPath, outerReplacements, new Dictionary<string, byte[]>(), new HashSet<string>());
                        var outcomeAll = new SingleOutcome
                        {
                            Changed = true,
                            NextIconPath = nextIcon,
                            RemovedPermissions = allPerms.ToList(),
                            RemovedExtensions = allExts.ToList(),
                            RemovedAbis = allAbis.ToList(),
                            AbcFilesUpdated = abcTotal,
                            ProfileFilesUpdated = profileTotal
                        };
                        BuildSummary(summary, plan, edits, outcomeAll);
                        if (modifiedModules.Count > 0) summary.Add("已重写模块：" + string.Join("、", modifiedModules));
                    }
                    finally { try { Directory.Delete(stageDir, true); } catch { } }
                }
                // 原子发布
                if (File.Exists(finalPath)) File.Delete(finalPath);
                File.Move(tempPath, finalPath);
                var fi = new FileInfo(finalPath);
                result.Success = true;
                result.Message = "改包完成";
                result.OutputPath = finalPath;
                result.FileName = Path.GetFileName(finalPath);
                result.FileSize = fi.Length;
                result.PackageKind = plan.PackageKind;
                result.Sha256 = HdcParsing.Sha256File(finalPath);
                result.Summary = summary;
                result.Warnings = warnings;
                AppLog.Info("PackageEdit", $"改包完成：{finalPath}（{result.SizeText}）");
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
            return result;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Message = ex.Message;
            AppLog.Warn("PackageEdit", "改包失败：" + ex.Message);
            return result;
        }
    }

    private static bool SameMetadata(List<EditMetadataItem> a, List<EditMetadataItem> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i].Name != b[i].Name || a[i].Value != b[i].Value || (a[i].Resource ?? "") != (b[i].Resource ?? "")) return false;
        return true;
    }

    private static void BuildSummary(List<string> summary, PackageEditPlan plan, Edits edits, SingleOutcome outcome)
    {
        if (edits.BundleName != null) summary.Add($"包名：{edits.OldBundle} → {edits.BundleName}（.abc 更新 {outcome.AbcFilesUpdated} 个，profile 更新 {outcome.ProfileFilesUpdated} 个）");
        if (edits.Name != null) summary.Add($"应用名称：{plan.NameCurrent} → {edits.Name}");
        if (edits.IconPng != null) summary.Add($"应用图标：{plan.IconCurrentPath} → {outcome.NextIconPath ?? edits.IconEntry}");
        if (edits.VersionName != null) summary.Add($"版本名：{plan.VersionName} → {edits.VersionName}");
        if (edits.VersionCode != null) summary.Add($"版本号：{plan.VersionCode} → {edits.VersionCode}");
        if (edits.MinApiVersion != null) summary.Add($"最低 API 版本：{plan.MinApiVersion?.ToString() ?? "—"} → {edits.MinApiVersion}");
        if (edits.Debug != null) summary.Add($"调试模式：{(plan.Debug ? "开启" : "关闭")} → {(edits.Debug.Value ? "开启" : "关闭")}");
        if (edits.MultiApp != null) summary.Add(edits.MultiApp.Remove ? "多实例模式：已移除" : $"多实例模式：{edits.MultiApp.Type} ×{edits.MultiApp.MaxCount}");
        if (edits.DeviceTypes != null) summary.Add($"设备类型：{string.Join(",", plan.DeviceTypes)} → {string.Join(",", edits.DeviceTypes!)}");
        if (edits.SupportWindowMode != null) summary.Add($"窗口形态：{string.Join(",", plan.SupportWindowMode ?? new())} → {string.Join(",", edits.SupportWindowMode)}");
        if (edits.Orientation != null) summary.Add($"屏幕方向：{plan.Orientation ?? "unspecified"} → {edits.Orientation}");
        if (edits.Metadata != null) summary.Add($"元数据：已更新（{edits.Metadata.Count} 项）");
        if (outcome.RemovedPermissions.Count > 0) summary.Add("已移除权限：" + string.Join("、", outcome.RemovedPermissions));
        if (outcome.RemovedExtensions.Count > 0) summary.Add("已移除扩展组件：" + string.Join("、", outcome.RemovedExtensions));
        if (outcome.RemovedAbis.Count > 0) summary.Add("已移除原生库 ABI：" + string.Join("、", outcome.RemovedAbis));
    }

    private static SingleOutcome EditSingleModule(Func<ZipArchive> openSource, SingleLoad source, PackageEditPlan plan, Edits edits, bool applyDisplay,
        string tempOutPath, List<string> warnings, string moduleName)
    {
        var outcome = new SingleOutcome();
        var replacements = new Dictionary<string, byte[]>();
        var additions = new Dictionary<string, byte[]>();
        var removals = new HashSet<string>();
        string? resourcesIndexEntry = null;
        byte[]? resourcesIndex = null;
        string? packInfoEntry = null;
        string? packInfoRaw = null;
        List<string> abcEntries = new();
        List<string> profileEntries = new();
        Dictionary<string, List<string>> libsByAbi = new();
        using (var zip = openSource())
        {
            var entries = zip.Entries.Where(e => !e.FullName.EndsWith("/")).ToList();
            var names = entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
            string? idxName = names.FirstOrDefault(n => n.Equals("resources.index", StringComparison.OrdinalIgnoreCase)) ?? names.Where(n => n.EndsWith("/resources.index", StringComparison.OrdinalIgnoreCase)).OrderBy(n => n.Length).FirstOrDefault();
            if (idxName != null)
            {
                resourcesIndexEntry = idxName;
                resourcesIndex = ReadBytes(entries.First(e => e.FullName.Replace('\\', '/') == idxName));
            }
            string? pName = names.FirstOrDefault(n => n.Equals("pack.info", StringComparison.OrdinalIgnoreCase)) ?? names.Where(n => n.EndsWith("/pack.info", StringComparison.OrdinalIgnoreCase)).OrderBy(n => n.Length).FirstOrDefault();
            if (pName != null)
            {
                packInfoEntry = pName;
                packInfoRaw = ReadText(zip, entries.First(e => e.FullName.Replace('\\', '/') == pName));
            }
            foreach (var n in names)
            {
                if (n.EndsWith(".abc", StringComparison.OrdinalIgnoreCase)) abcEntries.Add(n);
                if (Regex.IsMatch(n, @"^resources/[^/]+/profile/[^/]+\.json$", RegexOptions.IgnoreCase)) profileEntries.Add(n);
                if (n.StartsWith("libs/", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = n.Split('/');
                    if (parts.Length >= 3)
                    {
                        if (!libsByAbi.TryGetValue(parts[1], out var l)) { l = new List<string>(); libsByAbi[parts[1]] = l; }
                        l.Add(n);
                    }
                }
            }
            // ---- 1. 显示名 / 图标 ----
            var resourceChanges = new List<(uint Id, string Value)>();
            if (applyDisplay && edits.Name != null)
            {
                var changes = edits.Name;
                foreach (var id in plan.NameResourceIds) resourceChanges.Add((id, changes));
                foreach (var p in plan.NamePlaintextPaths) SetPlaintextField(source.Root, p, changes);
            }
            if (applyDisplay && edits.IconPng != null && edits.IconEntry != null)
            {
                var entryNorm = IconResourceDir + edits.IconEntry;
                var prevPath = plan.IconCurrentPath;
                string nextPath;
                if (!string.IsNullOrEmpty(prevPath) && plan.IconResourceIds.Count > 0)
                {
                    nextPath = NextIconResourceValue(prevPath, entryNorm);
                    foreach (var id in plan.IconResourceIds) resourceChanges.Add((id, nextPath));
                }
                else nextPath = entryNorm;
                outcome.NextIconPath = nextPath;
                additions[entryNorm] = edits.IconPng;
                if (applyDisplay) foreach (var p in plan.IconPlaintextPaths) SetPlaintextField(source.Root, p, nextPath);
            }
            byte[]? workingIndex = resourcesIndex;
            bool indexModified = false;
            if (resourceChanges.Count > 0)
            {
                if (workingIndex == null || resourcesIndexEntry == null) throw new InvalidOperationException("包内缺少 resources.index，无法改写名称/图标");
                var (data, _) = ResourceIndexEditor.ApplyStringValues(workingIndex, resourceChanges);
                workingIndex = data;
                indexModified = true;
            }
            if (edits.BundleName != null && workingIndex != null && resourcesIndexEntry != null)
            {
                var oldB = edits.OldBundle; var newB = edits.BundleName;
                var (data, count) = ResourceIndexEditor.RewriteStrings(workingIndex, v => v.Contains(oldB, StringComparison.Ordinal) ? v.Replace(oldB, newB, StringComparison.Ordinal) : v);
                if (count > 0) { workingIndex = data; indexModified = true; }
            }
            if (indexModified && workingIndex != null && resourcesIndexEntry != null) replacements[resourcesIndexEntry] = workingIndex;

            // ---- 2. module.json ----
            var moduleJson = source.Root.DeepClone().AsObject();
            bool manifestChanged = false;
            var appObj = moduleJson["app"] as JsonObject;
            var modObj = moduleJson["module"] as JsonObject;
            if (appObj == null || modObj == null) throw new InvalidOperationException("module.json 缺少 app 或 module 节点");

            if (applyDisplay && edits.Metadata != null)
            {
                var rawList = modObj["metadata"] as JsonArray;
                var rawByName = new Dictionary<string, JsonObject>();
                if (rawList != null)
                    foreach (var it in rawList.OfType<JsonObject>())
                    {
                        var n = Str(it["name"]);
                        if (n.Length > 0 && !rawByName.ContainsKey(n)) rawByName[n] = it;
                    }
                var nextMeta = new JsonArray();
                foreach (var item in edits.Metadata)
                {
                    if (rawByName.TryGetValue(item.Name, out var existing) && item.Resource != null && Str(existing["resource"]) == item.Resource)
                    {
                        var cloned = existing.DeepClone().AsObject();
                        cloned["name"] = item.Name;
                        if (item.Value == null) cloned.Remove("value"); else cloned["value"] = item.Value;
                        nextMeta.Add(cloned);
                    }
                    else
                    {
                        var ni = new JsonObject { ["name"] = item.Name };
                        if (item.Value != null) ni["value"] = item.Value;
                        if (item.Resource != null) ni["resource"] = item.Resource;
                        nextMeta.Add(ni);
                    }
                }
                if (nextMeta.Count == 0) modObj.Remove("metadata"); else modObj["metadata"] = nextMeta;
                manifestChanged = true;
            }
            if (edits.BundleName != null)
            {
                if (ReplaceBundleInJson(moduleJson, edits.OldBundle, edits.BundleName)) manifestChanged = true;
                if (Str(appObj["bundleName"]) != edits.BundleName) { appObj["bundleName"] = edits.BundleName; manifestChanged = true; }
            }
            if (applyDisplay && edits.IconPng != null && outcome.NextIconPath != null)
            {
                foreach (var p in plan.IconPlaintextPaths) { SetPlaintextField(moduleJson, p, outcome.NextIconPath); manifestChanged = true; }
            }
            if (edits.VersionName != null && Str(appObj["versionName"]) != edits.VersionName) { appObj["versionName"] = edits.VersionName; manifestChanged = true; }
            if (edits.VersionCode != null && IntVal(appObj["versionCode"]) != edits.VersionCode) { appObj["versionCode"] = edits.VersionCode.Value; manifestChanged = true; }
            if (edits.MinApiVersion != null && IntVal(appObj["minAPIVersion"]) != edits.MinApiVersion) { appObj["minAPIVersion"] = edits.MinApiVersion.Value; manifestChanged = true; }
            if (edits.MultiApp != null)
            {
                if (edits.MultiApp.Remove) { if (appObj.Remove("multiAppMode")) manifestChanged = true; }
                else appObj["multiAppMode"] = new JsonObject { ["multiAppModeType"] = edits.MultiApp.Type, ["maxCount"] = edits.MultiApp.MaxCount };
                manifestChanged = true;
            }
            if (edits.Debug != null && (BoolVal(appObj["debug"]) ?? false) != edits.Debug.Value) { appObj["debug"] = edits.Debug.Value; manifestChanged = true; }
            if (edits.DeviceTypes != null)
            {
                var prev = (modObj["deviceTypes"] as JsonArray)?.Select(x => Str(x)).Where(x => x.Length > 0).ToList() ?? new List<string>();
                if (!prev.SequenceEqual(edits.DeviceTypes))
                {
                    var na = new JsonArray(); foreach (var d in edits.DeviceTypes) na.Add(d);
                    modObj["deviceTypes"] = na; manifestChanged = true;
                }
            }
            if (applyDisplay && (edits.SupportWindowMode != null || edits.Orientation != null) && modObj["abilities"] is JsonArray abilities)
            {
                var mainName = Str(modObj["mainElement"]);
                var mainAb = abilities.OfType<JsonObject>().FirstOrDefault(a => mainName.Length > 0 && Str(a["name"]) == mainName);
                if (mainAb != null)
                {
                    if (edits.SupportWindowMode != null)
                    {
                        var na = new JsonArray(); foreach (var m in edits.SupportWindowMode) na.Add(m);
                        mainAb["supportWindowMode"] = na; manifestChanged = true;
                    }
                    if (edits.Orientation != null) { mainAb["orientation"] = edits.Orientation; manifestChanged = true; }
                }
            }
            if (edits.RemovePermissions.Count > 0 && modObj["requestPermissions"] is JsonArray perms)
            {
                var removeSet = new HashSet<string>(edits.RemovePermissions);
                var kept = new List<JsonNode?>();
                foreach (var item in perms)
                {
                    string pn = item is JsonObject po ? Str(po["name"]).Trim() : "";
                    if (pn.Length > 0 && removeSet.Contains(pn))
                    {
                        if (!outcome.RemovedPermissions.Contains(pn)) outcome.RemovedPermissions.Add(pn);
                        continue;
                    }
                    kept.Add(item);
                }
                if (outcome.RemovedPermissions.Count > 0)
                {
                    var na = new JsonArray(); foreach (var k in kept) na.Add(k?.DeepClone() ?? null);
                    modObj["requestPermissions"] = na; manifestChanged = true;
                }
            }
            if (edits.RemoveExtensions.Count > 0 && modObj["extensionAbilities"] is JsonArray exts)
            {
                var removeSet = new HashSet<string>(edits.RemoveExtensions);
                var kept = new List<JsonNode?>();
                foreach (var item in exts)
                {
                    string en = item is JsonObject eo ? Str(eo["name"]).Trim() : "";
                    if (en.Length > 0 && removeSet.Contains(en))
                    {
                        if (!outcome.RemovedExtensions.Contains(en)) outcome.RemovedExtensions.Add(en);
                        continue;
                    }
                    kept.Add(item);
                }
                if (outcome.RemovedExtensions.Count > 0)
                {
                    var na = new JsonArray(); foreach (var k in kept) na.Add(k?.DeepClone() ?? null);
                    modObj["extensionAbilities"] = na; manifestChanged = true;
                }
            }
            if (manifestChanged)
            {
                var text = SerializeLike(source.Raw, moduleJson);
                replacements[source.ModuleEntry] = Encoding.UTF8.GetBytes(text);
            }

            // ---- 3. pack.info ----
            if (packInfoEntry != null && packInfoRaw != null)
            {
                var patched = PatchPackInfo(packInfoRaw, edits.BundleName == null ? null : edits.OldBundle, edits.BundleName,
                    applyDisplay ? edits.Name : null, edits.VersionName, edits.VersionCode, edits.MinApiVersion, edits.DeviceTypes,
                    outcome.RemovedExtensions.Count > 0 ? outcome.RemovedExtensions : null,
                    plan.ModuleName.Length > 0 ? plan.ModuleName : null, plan.MainAbility.Length > 0 ? plan.MainAbility : null);
                if (patched != null) replacements[packInfoEntry] = Encoding.UTF8.GetBytes(patched);
            }

            // ---- 4. 改包名：profile JSON 与 .abc ----
            if (edits.BundleName != null)
            {
                foreach (var pe in profileEntries)
                {
                    var entry = entries.First(e => e.FullName.Replace('\\', '/') == pe);
                    var raw = ReadText(zip, entry);
                    if (!raw.Contains(edits.OldBundle, StringComparison.Ordinal)) continue;
                    var next = raw.Replace(edits.OldBundle, edits.BundleName, StringComparison.Ordinal);
                    if (next != raw) { replacements[pe] = Encoding.UTF8.GetBytes(next); outcome.ProfileFilesUpdated++; }
                }
                var oldBytes = Encoding.UTF8.GetBytes(edits.OldBundle);
                var newBytes = Encoding.UTF8.GetBytes(edits.BundleName);
                int sameLenReplacements = 0;
                var skipped = new List<string>();
                foreach (var ae in abcEntries)
                {
                    var entry = entries.First(e => e.FullName.Replace('\\', '/') == ae);
                    var bytes = ReadBytes(entry);
                    int count = CountOccurrences(bytes, oldBytes);
                    if (count == 0) continue;
                    if (newBytes.Length == oldBytes.Length)
                    {
                        ReplaceOccurrences(bytes, oldBytes, newBytes);
                        replacements[ae] = bytes;
                        sameLenReplacements++;
                        // 同一个 .abc 内多处引用已全部替换
                    }
                    else skipped.Add(ae);
                }
                if (sameLenReplacements > 0) outcome.AbcFilesUpdated += sameLenReplacements;
                if (skipped.Count > 0)
                    warnings.Add($"模块 {moduleName}：{string.Join("、", skipped)} 中包名引用长度发生变化，暂未改写 .abc 字节码内部字符串（清单/资源索引/Profile 已更新），应用运行时读取到的包名可能与新包名不一致");
            }

            // ---- 5. ABI 瘦身 ----
            if (edits.RemoveAbis.Count > 0)
            {
                int abiCount = libsByAbi.Count;
                foreach (var abi in edits.RemoveAbis)
                {
                    if (!libsByAbi.TryGetValue(abi, out var list) || list.Count == 0) continue;
                    foreach (var n in list) removals.Add(n);
                    outcome.RemovedAbis.Add(abi);
                }
                if (outcome.RemovedAbis.Count > 0 && abiCount > 0 && outcome.RemovedAbis.Count >= abiCount)
                    throw new InvalidOperationException($"模块 {moduleName} 至少需要保留一种原生库架构（ABI），不能全部移除");
            }
        }
        if (replacements.Count == 0 && additions.Count == 0 && removals.Count == 0)
        {
            outcome.Changed = false;
            return outcome;
        }
        WriteArchive(openSource, tempOutPath, replacements, additions, removals);
        outcome.Changed = true;
        return outcome;
    }

    private static int CountOccurrences(byte[] data, byte[] pattern)
    {
        int count = 0, idx = 0;
        while (idx <= data.Length - pattern.Length)
        {
            int hit = FindBytes(data, pattern, idx);
            if (hit < 0) break;
            count++;
            idx = hit + pattern.Length;
        }
        return count;
    }

    private static int FindBytes(byte[] data, byte[] pattern, int from)
    {
        for (int i = from; i <= data.Length - pattern.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < pattern.Length; j++) if (data[i + j] != pattern[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }

    private static void ReplaceOccurrences(byte[] data, byte[] oldB, byte[] newB)
    {
        int idx = 0;
        while (idx <= data.Length - oldB.Length)
        {
            int hit = FindBytes(data, oldB, idx);
            if (hit < 0) break;
            Buffer.BlockCopy(newB, 0, data, hit, newB.Length);
            idx = hit + oldB.Length;
        }
    }

    private static void WriteArchive(Func<ZipArchive> openSource, string destPath, Dictionary<string, byte[]> replacements,
        Dictionary<string, byte[]> additions, HashSet<string> removals)
    {
        using var src = openSource();
        using var fs = new FileStream(destPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var dst = new ZipArchive(fs, ZipArchiveMode.Create);
        var seen = new HashSet<string>();
        foreach (var e in src.Entries)
        {
            var name = e.FullName.Replace('\\', '/');
            seen.Add(name);
            if (removals.Contains(name)) continue;
            if (replacements.TryGetValue(name, out var data))
            {
                var ne = dst.CreateEntry(name, CompressionLevel.Optimal);
                using var os = ne.Open();
                os.Write(data, 0, data.Length);
            }
            else
            {
                var ne = dst.CreateEntry(name, CompressionLevel.Optimal);
                try { ne.LastWriteTime = e.LastWriteTime; } catch { }
                if (e.FullName.EndsWith("/")) continue;
                using var si = e.Open();
                using var so = ne.Open();
                si.CopyTo(so);
            }
        }
        foreach (var kv in additions)
        {
            if (seen.Contains(kv.Key)) continue;
            var ne = dst.CreateEntry(kv.Key, CompressionLevel.Optimal);
            using var os = ne.Open();
            os.Write(kv.Value, 0, kv.Value.Length);
        }
    }
}