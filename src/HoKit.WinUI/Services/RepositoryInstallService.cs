namespace HoKit.WinUI.Services;

/// <summary>应用仓库“下载并安装”的自动签名流程：使用华为云端调试证书与 Profile 重签名，再用 hap-sign-tool 本地签名。</summary>
public static class RepositoryInstallService
{
    public static async Task<string> AutoSignAsync(string inputPath, string serial, string? deviceUdid, IProgress<(int Percent, string Message)>? progress = null, CancellationToken ct = default)
    {
        if (!File.Exists(inputPath)) throw new Exception("待签名文件不存在：" + inputPath);
        HuaweiAccountService.Shared.Initialize();
        if (HuaweiAccountService.Shared.User == null)
            throw new Exception("未登录华为账号，无法自动签名。请先点击左下角登录华为账号，再重新点击“下载并安装”。");

        var online = new List<OnlineDeviceInfo>();
        try
        {
            online = DeviceService.Shared.Devices
                .Select(d => new OnlineDeviceInfo { Serial = d.Serial, Name = d.DisplayName, Udid = d.Details?.Udid ?? "" })
                .Where(d => d.Udid.Length == 64).ToList();
            if (string.IsNullOrWhiteSpace(deviceUdid))
                deviceUdid = DeviceService.Shared.Devices.FirstOrDefault(d => d.Serial == serial)?.Details?.Udid ?? "";
            // 详情尚未拉取时主动补齐目标设备 UDID，避免华为云端报“未找到设备 UDID”
            if (string.IsNullOrWhiteSpace(deviceUdid))
            {
                var details = await DeviceService.Shared.CollectDetailsAsync(serial);
                deviceUdid = details?.Udid ?? "";
            }
            if (!string.IsNullOrWhiteSpace(deviceUdid) && online.All(d => !string.Equals(d.Udid, deviceUdid, StringComparison.OrdinalIgnoreCase)))
            {
                var name = DeviceService.Shared.Devices.FirstOrDefault(d => d.Serial == serial)?.DisplayName ?? serial;
                online.Add(new OnlineDeviceInfo { Serial = serial, Name = name, Udid = deviceUdid });
            }
        }
        catch (Exception ex) { AppLog.Warn("Signing", "读取设备 UDID 失败：" + ex.Message); }
        AppLog.Info("Signing", $"仓库自动签名目标：serial={serial} udidLen={deviceUdid?.Length ?? 0} online={online.Count} account={HuaweiAccountService.Shared.User?.ShowName}");

        var dir = ToolLocator.DefaultOutputDir;
        Directory.CreateDirectory(dir);
        var output = Path.Combine(dir, Path.GetFileNameWithoutExtension(inputPath) + "-signed" + Path.GetExtension(inputPath));
        AppLog.Info("Signing", $"仓库自动签名开始：{Path.GetFileName(inputPath)} → {output}（设备 {serial}）");
        var opt = new ResignOptions
        {
            InputPath = inputPath,
            OutputPath = output,
            CloudSigning = true,
            DeviceUdid = deviceUdid ?? "",
            OnlineDevices = online,
            EnableCloudCapabilities = true,
            SignCode = true,
            VerifyAfterSign = true
        };
        var report = new Progress<ResignProgress>(p => progress?.Report((p.Percent, p.Message)));
        var result = await Task.Run(() => SigningService.Shared.ResignAsync(opt, report, ct), ct);
        if (!result.Success)
        {
            AppLog.Warn("Signing", $"仓库自动签名失败：{result.Message}");
            throw new Exception("自动签名失败：" + result.Message);
        }
        AppLog.Info("Signing", $"仓库自动签名成功：{result.OutputPath}");
        return result.OutputPath;
    }
}