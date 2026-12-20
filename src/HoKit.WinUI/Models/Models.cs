using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace HoKit.WinUI.Models;

public sealed class Capabilities
{
    public string Tier { get; set; } = "WinUI 3";
    public int MaxFps { get; set; } = 120;
    public double MaxScale { get; set; } = 1.0;
    public long MaxBitrate { get; set; } = 30_000_000;
    public int MaxSessions { get; set; } = 100;
    public bool EnableFullIme { get; set; } = true;
    public bool EnableAudio { get; set; } = true;
    public bool EnableWebCasting { get; set; } = true;
    public bool CacheExpired { get; set; } = false;
}

public sealed class AppSettings
{
    public string Theme { get; set; } = "Dark"; // Dark / Light / System
    public bool MinimizeToTray { get; set; } = false;
    public double UiScale { get; set; } = 1.0;
    public string HapOpenTarget { get; set; } = "inspect"; // inspect / signing / quicksign
    public string Region { get; set; } = "cn";
    public string HdcPath { get; set; } = "";
    public string JavaHome { get; set; } = "";
    public string LogLevel { get; set; } = "info";
    public bool CleanupHdcOnExit { get; set; } = true;
    public bool AutoCheckUpdate { get; set; } = false;
    public string DownloadDir { get; set; } = "";
    public string OutputDir { get; set; } = "";
    public string LastReadAnnouncementId { get; set; } = "";
    public string WirelessHistoryRaw { get; set; } = "";
    public List<string> WirelessHistory { get; set; } = new();
    public List<string> RecentResign { get; set; } = new();
    public CastingPreferences Casting { get; set; } = new();
    public WebCastingPreferences WebCasting { get; set; } = new();
    public HidPreferences Hid { get; set; } = new();
    public Dictionary<string, CastOptions> CastingConfigs { get; set; } = new();
    public double MainWindowWidth { get; set; } = 1220;
    public double MainWindowHeight { get; set; } = 800;
    public bool StartMinimized { get; set; } = false;
    public bool AlwaysOnTop { get; set; } = false;
    public string SynergyPcName { get; set; } = "";
    public bool ClipboardSyncEnabled { get; set; } = true;
}

public sealed class CastingPreferences
{
    public string DefaultMode { get; set; } = "jpeg"; // h264 / jpeg
    public bool ForceRepushSo { get; set; } = false;
    public string ScrcpySoVersion { get; set; } = "auto";
    public int WheelDirection { get; set; } = 1;
    public bool MouseModeDefault { get; set; } = false;
    public int VideoBufferMs { get; set; } = 0;
    public double InitialWindowRatio { get; set; } = 0.62;
    public bool BoundsRemember { get; set; } = true;
    public string CaptureDir { get; set; } = "";
    public bool RecordAudio { get; set; } = false;
    public bool RecordFormatMp4 { get; set; } = true;
    public int JpegQualityScale { get; set; } = 99;
}

public sealed class WebCastingPreferences
{
    public bool RequireApproval { get; set; } = false;
    public int ApprovalTimeoutSec { get; set; } = 60;
    public int Port { get; set; } = 0;
    public int MaxViewers { get; set; } = 32;
    public bool AllowControl { get; set; } = true;
    public double DefaultExpiresHours { get; set; } = 8;
}

public sealed class HidPreferences
{
    public double MouseSensitivity { get; set; } = 1.0;
    public int ScrollDirection { get; set; } = 1;
}

public sealed class CastOptions
{
    public string Mode { get; set; } = "jpeg";
    public int ScreenId { get; set; } = -1;
    public int FrameRate { get; set; } = 120;
    public int BitrateMbps { get; set; } = 30;
    public double Scale { get; set; } = 1.0;
    public string ScrcpySoVersion { get; set; } = "auto";
}

public sealed class DeviceDetails
{
    public string Name { get; set; } = "鸿蒙设备";
    public string Model { get; set; } = "Unknown";
    public string OsVersion { get; set; } = "HarmonyOS";
    public string SoftwareVersion { get; set; } = "";
    public int ProtocolVersion { get; set; } = 1;
    public string AbiType { get; set; } = "arm64-v8a";
    public string DeviceType { get; set; } = "设备";
    public string ApiVersion { get; set; } = "";
    public int BatteryLevel { get; set; } = 100;
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }
    public string UiTestVersion { get; set; } = "未知";
    public bool SupportScreencast { get; set; } = true;
    public bool IsOpenHarmony { get; set; }
    public string Udid { get; set; } = "";
    public string WifiIpAddress { get; set; } = "";
    public bool IsFoldable { get; set; }
    public string FoldStatus { get; set; } = "";
}

public sealed class DeviceItem
{
    public string Serial { get; set; } = "";
    public string State { get; set; } = "Connected";
    public bool IsWifi => Serial.Contains(':') || Serial.Contains('.');
    public bool IsDetecting { get; set; }
    public string? DetectError { get; set; }
    public DeviceDetails Details { get; set; } = new();
    [JsonIgnore] public string DisplayName => string.IsNullOrWhiteSpace(Details.Name) || Details.Name == "鸿蒙设备" ? ModelLabel : Details.Name;
    [JsonIgnore] public string ModelLabel => Details.Model is "" or "Unknown" ? Serial : Details.Model;
}

public sealed class InstalledApp
{
    public string BundleName { get; set; } = "";
    public string Label { get; set; } = "";
    public bool IsSystem { get; set; }
    public bool IsRunning { get; set; }
    public int Pid { get; set; }
    public string VersionName { get; set; } = "";
    public int VersionCode { get; set; }
}

public sealed class PerfSample
{
    public double TimeSeconds { get; set; }
    public double CpuAppPercent { get; set; }
    public double CpuOtherPercent { get; set; }
    public double MemoryPssMb { get; set; }
    public double MemoryRssMb { get; set; }
    public double Fps { get; set; }
    public double BatteryPercent { get; set; }
    public double TemperatureC { get; set; }
    public double CurrentMa { get; set; }
    public double NetUpKbps { get; set; }
    public double NetDownKbps { get; set; }
    public long TimestampMs { get; set; }
}

public sealed class FileEntryItem
{
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public bool IsDirectory { get; set; }
    public long? Size { get; set; }
    public string Permissions { get; set; } = "";
    public string ModifiedTime { get; set; } = "";
    public string Kind { get; set; } = "file";
    public string KindLabel { get; set; } = "文件";
    public string IconGlyph { get; set; } = "\uE7C3";
    public string SizeText => IsDirectory ? "—" : FormatSize(Size ?? 0);
    public static string FormatSize(long b)
    {
        if (b < 1024) return $"{b} B";
        if (b < 1024 * 1024) return $"{b / 1024.0:0.#} KB";
        if (b < 1024L * 1024 * 1024) return $"{b / 1048576.0:0.##} MB";
        return $"{b / 1073741824.0:0.##} GB";
    }
}

public sealed class MediaEntryItem
{
    public string Uri { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public string Kind { get; set; } = "image"; // image / video / audio
    public string ModifiedTime { get; set; } = "";
    public string KindLabel => Kind switch { "image" => "图片", "video" => "视频", "audio" => "音频", _ => "文件" };
    public string IconGlyph => Kind switch { "image" => "\uEB9F", "video" => "\uE714", "audio" => "\uE8D6", _ => "\uE7C3" };
    public string SizeText => FileEntryItem.FormatSize(Size);
}

public sealed class LogEntry
{
    public long Seq { get; set; }
    public string Raw { get; set; } = "";
    public string Level { get; set; } = "I";
    public string Tag { get; set; } = "";
    public int Pid { get; set; }
    public string Message { get; set; } = "";
    public string Time { get; set; } = "";
    public string LevelLabel => Level switch { "F" => "FATAL", "E" => "ERROR", "W" => "WARN", "I" => "INFO", "D" => "DEBUG", _ => Level };
    public string Display => $"{(string.IsNullOrEmpty(Time) ? "" : Time + " ")}{Pid,6} {Level,1} {Tag}: {Message}";
}

// ---------- HAP / APP analysis models ----------

public sealed class HapFileNode
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool IsDirectory { get; set; }
    public long Size { get; set; }
    public string SizeText => IsDirectory ? "" : FileEntryItem.FormatSize(Size);
    public ObservableCollection<HapFileNode> Children { get; set; } = new();
    public string Glyph => IsDirectory ? "\uE8B7" : "\uE7C3";
}

public sealed class HapPermissionInfo
{
    public string Name { get; set; } = "";
    public bool IsUserGrant { get; set; }
    public bool IsRestricted { get; set; }
    public bool IsAclAllowed { get; set; }
    public string Reason { get; set; } = "";
    public string UsedScene { get; set; } = "";
    public string Group { get; set; } = "";
    public string Label => Name switch
    {
        "ohos.permission.INTERNET" => "网络访问",
        "ohos.permission.READ_MEDIA" => "读取媒体",
        "ohos.permission.WRITE_MEDIA" => "写入媒体",
        "ohos.permission.CAMERA" => "相机",
        "ohos.permission.MICROPHONE" => "麦克风",
        "ohos.permission.LOCATION" => "位置信息",
        "ohos.permission.APPROXIMATELY_LOCATION" => "模糊位置",
        "ohos.permission.READ_CONTACTS" => "读取联系人",
        "ohos.permission.WRITE_CONTACTS" => "写入联系人",
        "ohos.permission.READ_CALENDAR" => "读取日历",
        "ohos.permission.WRITE_CALENDAR" => "写入日历",
        "ohos.permission.DISTRIBUTED_DATASYNC" => "分布式数据同步",
        "ohos.permission.READ_IMAGEVIDEO" => "读取图片视频",
        "ohos.permission.WRITE_IMAGEVIDEO" => "写入图片视频",
        "ohos.permission.READ_AUDIO" => "读取音频",
        "ohos.permission.KEEP_BACKGROUND_RUNNING" => "后台运行",
        _ => ""
    };
}

public sealed class CertInfo
{
    public string Subject { get; set; } = "";
    public string Issuer { get; set; } = "";
    public string ValidFrom { get; set; } = "";
    public string ValidTo { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public string Sha1 { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string KeyAlgorithm { get; set; } = "";
    public string KeyDetails { get; set; } = "";
    public bool IsCa { get; set; }
    public int DaysUntilExpiry { get; set; }
}

public sealed class SignatureInfo
{
    public bool Signed { get; set; }
    public string ProfileType { get; set; } = "";
    public string BundleName { get; set; } = "";
    public string Apl { get; set; } = "";
    public string AppFeature { get; set; } = "";
    public string AppIdentifier { get; set; } = "";
    public string DeveloperId { get; set; } = "";
    public string ProfileValidFrom { get; set; } = "";
    public string ProfileValidTo { get; set; } = "";
    public string DistributionType { get; set; } = "";
    public string ProfileIssuer { get; set; } = "";
    public string Uuid { get; set; } = "";
    public List<CertInfo> Certificates { get; set; } = new();
    public List<string> AllowedAcls { get; set; } = new();
    public List<string> RestrictedPermissions { get; set; } = new();
    public List<string> DebugDeviceIds { get; set; } = new();
    public bool Expired { get; set; }
    public string DistributionLabel => DistributionType switch
    {
        "app_gallery" => "应用市场 (app_gallery)",
        "enterprise" => "企业分发 (enterprise)",
        "enterprise_normal" => "企业分发 (enterprise_normal)",
        "os_integration" => "系统集成 (os_integration)",
        "crowdtesting" => "众测 (crowdtesting)",
        "development" or "debug" => "开发调试 (development)",
        "none" => "无",
        "" => "未知",
        _ => DistributionType
    };
}

public sealed class AuditItem
{
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Severity { get; set; } = "low"; // high / medium / low / info / pass
    public string SeverityLabel => Severity switch { "high" => "高危", "medium" => "中危", "low" => "低危", "pass" => "通过", _ => "提示" };
    public string SeverityColor => Severity switch { "high" => "#EF4444", "medium" => "#F59E0B", "low" => "#EAB308", "pass" => "#22C55E", _ => "#60A5FA" };
}

public sealed class ModuleInfo
{
    public string Name { get; set; } = "";
    public string ModuleType { get; set; } = "";
    public string Description { get; set; } = "";
    public string MainElement { get; set; } = "";
    public string DeviceTypes { get; set; } = "";
    public string DeliveryWithInstall { get; set; } = "";
    public string InstallationFree { get; set; } = "";
    public string Abilities { get; set; } = "";
    public string ExtensionAbilities { get; set; } = "";
    public string Dependencies { get; set; } = "";
    public string Pages { get; set; } = "";
    public long Size { get; set; }
    public string SizeText => FileEntryItem.FormatSize(Size);
}

public sealed class PackageSummary
{
    public string FilePath { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Format { get; set; } = "HAP"; // HAP / APP / HSP
    public string BundleName { get; set; } = "";
    public string AppName { get; set; } = "";
    public string Vendor { get; set; } = "";
    public string VersionName { get; set; } = "";
    public string VersionCode { get; set; } = "";
    public string MinApiVersion { get; set; } = "";
    public string TargetApiVersion { get; set; } = "";
    public string ApiReleaseType { get; set; } = "";
    public bool Debug { get; set; }
    public string DeviceTypes { get; set; } = "";
    public string BundleType { get; set; } = "";
    public string InstallerType { get; set; } = "";
    public long FileSize { get; set; }
    public long UncompressedSize { get; set; }
    public int FileCount { get; set; }
    public string Sha256 { get; set; } = "";
    public string AppIconPath { get; set; } = "";
    public string LabelResource { get; set; } = "";
    public string IconResource { get; set; } = "";
    public ObservableCollection<ModuleInfo> Modules { get; set; } = new();
    public ObservableCollection<HapPermissionInfo> Permissions { get; set; } = new();
    public SignatureInfo Signature { get; set; } = new();
    public ObservableCollection<AuditItem> Audit { get; set; } = new();
    public ObservableCollection<HapFileNode> FileTree { get; set; } = new();
    public ObservableCollection<KeyValuePair<string, string>> NativeLibs { get; set; } = new();
    public ObservableCollection<KeyValuePair<string, string>> Composition { get; set; } = new();
    public ObservableCollection<KeyValuePair<string, string>> Capabilities { get; set; } = new();
    public ObservableCollection<KeyValuePair<string, string>> ModuleDetails { get; set; } = new();
    public string ResourceLocales { get; set; } = "";
    public bool HasDarkMode { get; set; }
    public string Error { get; set; } = "";
    public int HighRiskCount => Audit.Count(a => a.Severity == "high");
    public int MediumRiskCount => Audit.Count(a => a.Severity == "medium");
    public int LowRiskCount => Audit.Count(a => a.Severity == "low");
    public int Score
    {
        get
        {
            int score = 100;
            foreach (var a in Audit)
            {
                score -= a.Severity switch { "high" => 18, "medium" => 9, "low" => 4, _ => 0 };
            }
            return Math.Clamp(score, 0, 100);
        }
    }
    public string SizeText => FileEntryItem.FormatSize(FileSize);
}

public sealed class RepositoryItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string BundleName { get; set; } = "";
    public string Author { get; set; } = "";
    public string Category { get; set; } = "";
    public string Description { get; set; } = "";
    public string Version { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string IconUrl { get; set; } = "";
    public long Size { get; set; }
    public string AssetName { get; set; } = "";
    public string SizeText => Size > 0 ? FileEntryItem.FormatSize(Size) : "大小未知";
    public string Sha256 { get; set; } = "";
    public long Downloads { get; set; }
    public string UpdatedAt { get; set; } = "";
    public string PublishedAt { get; set; } = "";
    public string RepoUrl { get; set; } = "";
    public string License { get; set; } = "";
    public string TagsText { get; set; } = "";
    public string PermissionsText { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
    public string MinApi { get; set; } = "";
    public string DeviceTypesText { get; set; } = "";
    public bool Featured { get; set; }
    public bool Carousel { get; set; }
    public string DownloadsText => Downloads >= 10000 ? $"{Downloads / 10000.0:0.#} 万" : Downloads.ToString();
    public string DateText => (UpdatedAt ?? "").Length >= 10 ? UpdatedAt[..10] : (UpdatedAt ?? "");
}

public sealed class RepositoryQueryResult
{
    public List<RepositoryItem> Items { get; set; } = new();
    public long Total { get; set; }
    public int Page { get; set; } = 1;
    public int Size { get; set; } = 24;
    public bool HasMore => (long)Page * Size < Total;
}

public sealed class AnnouncementItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public string PublishedAt { get; set; } = "";
    public bool Important { get; set; }
}

public sealed class LanPeerInfo
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string Platform { get; set; } = "";
    public string SharedSecret { get; set; } = "";
    public string LastIp { get; set; } = "";
    public long PairedAt { get; set; }
    public long LastSeenAt { get; set; }
    public bool Online { get; set; }
}

public sealed class ClipboardItemModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "text";
    public string Text { get; set; } = "";
    public string Source { get; set; } = "pc";
    public long CreatedAt { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public string TimeText => DateTimeOffset.FromUnixTimeMilliseconds(CreatedAt).LocalDateTime.ToString("HH:mm:ss");
    public string Preview => Text.Length > 260 ? Text[..260] + "…" : Text.Replace("\r", "").Replace("\n", " ⏎ ");
}

public sealed class ShelfItemModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string Kind { get; set; } = "text";
    public string Text { get; set; } = "";
    public string Source { get; set; } = "pc";
    public long SizeBytes { get; set; }
    public string SizeText => FileEntryItem.FormatSize(SizeBytes);
    public string TimeText => DateTime.Now.ToString("yyyy-MM-dd HH:mm");
}