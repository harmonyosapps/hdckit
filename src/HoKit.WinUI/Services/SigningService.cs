using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HoKit.WinUI.Models;

namespace HoKit.WinUI.Services;

public sealed class ResignOptions
{
    public string InputPath { get; set; } = "";
    public string OutputPath { get; set; } = "";
    public string? ProvisionP7bPath { get; set; }
    public string? AppCertPath { get; set; }
    /// <summary>true = 登录华为账号后，从华为开发者服务器获取证书、注册调试设备并申请调试 Profile（原版重签名流程）。</summary>
    public bool CloudSigning { get; set; }
    /// <summary>华为云端证书 ID；为空时自动选用/申请 hokit_debug 调试证书。</summary>
    public string CertificateId { get; set; } = "";
    /// <summary>目标设备 64 位 UDID；为空时 Profile 包含华为云端所有已注册设备。</summary>
    public string DeviceUdid { get; set; } = "";
    /// <summary>Online device snapshot taken on the UI thread (serial / name / 64-char UDID) for cloud auto-registration.</summary>
    public List<OnlineDeviceInfo> OnlineDevices { get; set; } = new();
    /// <summary>是否尝试识别 @hms 开放能力并在华为云端自动关联 AGC 应用、订阅免审能力（原版默认开启；关闭则强制走测试 Profile）。</summary>
    public bool EnableCloudCapabilities { get; set; } = true;
    public bool SignCode { get; set; } = true;
    public bool VerifyAfterSign { get; set; } = true;
    public string BundleNameOverride { get; set; } = "";
    public string Apl { get; set; } = "normal";
    public string DistributionType { get; set; } = "development";
    public int ValidityDays { get; set; } = 3650;
    public string KeystorePath { get; set; } = "";
    public string KeyAlias { get; set; } = "";
    public string KeyPwd { get; set; } = "";
    public bool IncludeRestrictedPermissions { get; set; } = true;
    public List<string> AllowedAcls { get; set; } = new();
    public List<string> RestrictedPermissions { get; set; } = new();
}

public sealed class ResignProgress
{
    public int Percent { get; set; }
    public string Message { get; set; } = "";
}

public sealed class ResignResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public string OutputPath { get; set; } = "";
    public bool IsApp { get; set; }
    public string SignedModulesDir { get; set; } = "";
    public List<string> Logs { get; set; } = new();
}

public sealed class SigningService
{
    public static SigningService Shared { get; } = new();
        private ProcessStartInfo JavaPsi(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ToolLocator.JavaExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = ToolLocator.WorkspaceDir
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    public async Task<(bool Ok, string Output)> RunJavaAsync(IEnumerable<string> args, int timeoutMs = 600000, CancellationToken ct = default)
    {
        try
        {
            using var p = new Process { StartInfo = JavaPsi(args) };
            var sb = new StringBuilder();
            p.OutputDataReceived += (_, e) => { if (e.Data != null) sb.AppendLine(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) sb.AppendLine(e.Data); };
            if (!p.Start()) return (false, "启动 Java 失败");
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (false, ct.IsCancellationRequested ? "操作已取消" : "执行超时"); }
            p.WaitForExit(300);
            var output = sb.ToString();
            bool ok = p.ExitCode == 0 && !output.Contains("ERROR:", StringComparison.OrdinalIgnoreCase) && !output.Contains("Error Message:", StringComparison.OrdinalIgnoreCase);
            return (ok, output.Trim());
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

        private static string Short(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "无输出";
        var lines = s.Split('\n').Select(x => x.Trim()).Where(x => x != "").ToList();
        var err = lines.FirstOrDefault(l => l.Contains("Error Message:") || l.Contains("ERROR"));
        return (err ?? lines.LastOrDefault() ?? "").Replace("Error Message:", "").Trim();
    }

    private sealed record SigningMaterial(string Keystore, string Alias, string Pwd, string Cert, string? ProvisionPath = null, string Kind = "cloud");

    private async Task<SigningMaterial> ResolveSigningMaterialAsync(ResignOptions opt, PackageSummary summary, string bundleName, Action<int, string> report, CancellationToken ct)
    {
        if (opt.CloudSigning)
        {
            // 原版重签名逻辑：从华为开发者服务器获取调试证书 → 申请调试 Profile（.p7b）→ 用随包 ho-kit.p12 私钥本地执行 hap-sign-tool
            var certsDir = Path.Combine(ToolLocator.DataDir, "signing", "certs");
            var provisionsDir = Path.Combine(ToolLocator.DataDir, "signing", "provisions");
            var prepared = await HuaweiCloudSigning.Shared.PrepareResignAsync(
                bundleName,
                summary.Permissions.Select(p => p.Name).ToList(),
                opt.CertificateId,
                opt.DeviceUdid,
                opt.OnlineDevices,
                opt.InputPath,
                opt.EnableCloudCapabilities,
                certsDir,
                provisionsDir,
                report,
                ct);
            report(16, $"华为云端证书与调试授权文件已就绪：{prepared.CertName}，设备 {prepared.DeviceCount} 台");
            return new SigningMaterial(ToolLocator.KeystorePath, "hokit", "hokit9527", prepared.CertPath, prepared.ProvisionPath, "cloud");
        }
        if (!string.IsNullOrWhiteSpace(opt.ProvisionP7bPath) && !string.IsNullOrWhiteSpace(opt.AppCertPath) && File.Exists(opt.ProvisionP7bPath) && File.Exists(opt.AppCertPath))
        {
            if (!string.IsNullOrWhiteSpace(opt.KeystorePath) && File.Exists(opt.KeystorePath))
                return new SigningMaterial(opt.KeystorePath, opt.KeyAlias, opt.KeyPwd, opt.AppCertPath!, null, "external");
            // 使用随包证书与 keystore（对齐原版：HoKit 的 CSR 对应证书 + ho-kit.p12）
            return new SigningMaterial(ToolLocator.KeystorePath, "hokit", "hokit9527", opt.AppCertPath!, null, "external");
        }
        throw new Exception("请先登录华为账号使用华为云证书重签名，或导入外部 .p7b 授权文件与 .cer 应用证书");
    }

    public async Task<ResignResult> ResignAsync(ResignOptions opt, IProgress<ResignProgress>? progress = null, CancellationToken ct = default)
    {
        var result = new ResignResult();
        var logs = result.Logs;
        void Report(int pct, string msg) { progress?.Report(new ResignProgress { Percent = pct, Message = msg }); logs.Add($"[{DateTime.Now:HH:mm:ss}] {msg}"); }
        try
        {
            if (!File.Exists(opt.InputPath)) throw new Exception("输入文件不存在");
            foreach (var tool in new[] { ToolLocator.JavaExe, ToolLocator.HapSignTool }) if (!File.Exists(tool)) throw new Exception("签名工具缺失：" + tool);
            Directory.CreateDirectory(ToolLocator.WorkspaceDir);
            if (string.IsNullOrWhiteSpace(opt.OutputPath))
            {
                var dir = ToolLocator.DefaultOutputDir;
                opt.OutputPath = Path.Combine(dir, Path.GetFileNameWithoutExtension(opt.InputPath) + "_signed" + Path.GetExtension(opt.InputPath));
            }
            Directory.CreateDirectory(Path.GetDirectoryName(opt.OutputPath)!);
            Report(3, "正在解析应用包信息…");
            var summary = await HapParserService.Shared.ParseAsync(opt.InputPath, ct);
            if (!string.IsNullOrEmpty(summary.Error)) throw new Exception(summary.Error);
            bool isApp = summary.Format == "APP";
            result.IsApp = isApp;
            string bundleName = !string.IsNullOrWhiteSpace(opt.BundleNameOverride) ? opt.BundleNameOverride : summary.BundleName;
            if (string.IsNullOrWhiteSpace(bundleName)) throw new Exception("无法读取包名（bundleName），请检查安装包是否完整");
            string workDir = Path.Combine(ToolLocator.WorkspaceDir, "resign_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(workDir);
            string p7b = Path.Combine(workDir, bundleName + ".p7b");
            Report(8, $"包名 {bundleName}，版本 {summary.VersionName} ({summary.VersionCode})，格式 {summary.Format}");
            var material = await ResolveSigningMaterialAsync(opt, summary, bundleName, Report, ct);
            if (material.ProvisionPath != null) p7b = material.ProvisionPath;
            Report(18, material.Kind == "cloud" ? "已从华为服务器获取证书与 Profile，正在准备签名" : "使用外部授权文件与证书");
            int minApi = int.TryParse(summary.MinApiVersion, out var ma) && ma > 0 ? ma : 0;
            if (minApi == 0) minApi = 20000000;

            if (!isApp)
            {
                Report(30, "正在执行应用重签名…");
                var args = new List<string>
                {
                    "-jar", ToolLocator.HapSignTool, "sign-app", "-mode", "localSign",
                    "-keyAlias", material.Alias, "-keyPwd", material.Pwd, "-keystorePwd", material.Pwd,
                    "-signCode", opt.SignCode ? "1" : "0", "-signAlg", "SHA256withECDSA",
                    "-appCertFile", material.Cert, "-profileFile", p7b,
                    "-keystoreFile", material.Keystore, "-inFile", opt.InputPath, "-outFile", opt.OutputPath,
                    "-compatibleVersion", minApi.ToString()
                };
                var r = await RunJavaAsync(args, CalcTimeout(new FileInfo(opt.InputPath).Length), ct);
                logs.Add(r.Output);
                if (!r.Ok) throw new Exception("签名失败：" + Short(r.Output));
                Report(85, "签名完成，正在校验产物…");
                if (opt.VerifyAfterSign)
                {
                    var signed = await HapParserService.Shared.ParseAsync(opt.OutputPath, ct);
                    if (!signed.Signature.Signed) Report(90, "警告：产物签名信息未能回读确认，但签名工具已报告成功");
                    else Report(92, $"校验通过：{signed.Signature.DistributionLabel}，证书 {signed.Signature.Certificates.FirstOrDefault()?.Subject}");
                }
                try { Directory.Delete(workDir, true); } catch { }
                result.Success = true; result.OutputPath = opt.OutputPath; result.Message = "重签名成功";
                Report(100, "重签名成功：" + opt.OutputPath);
                return result;
            }

            // .app 容器：解包 → 逐模块签名 → 重新打包 → 容器签名 → 校验
            Report(22, "检测到 .app 容器包，正在解包模块…");
            var moduleDir = Path.Combine(workDir, "modules");
            Directory.CreateDirectory(moduleDir);
            using (var fs = File.OpenRead(opt.InputPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                foreach (var e in zip.Entries.Where(e => e.FullName.EndsWith(".hap", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".hsp", StringComparison.OrdinalIgnoreCase)))
                {
                    var outPath = Path.Combine(moduleDir, Path.GetFileName(e.FullName));
                    using var es = e.Open(); using var ofs = File.Create(outPath); es.CopyTo(ofs);
                }
            }
            var moduleFiles = Directory.GetFiles(moduleDir).Where(f => f.EndsWith(".hap", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".hsp", StringComparison.OrdinalIgnoreCase)).ToList();
            if (moduleFiles.Count == 0) throw new Exception("APP 中未找到任何 .hap / .hsp 模块");
            int idx = 0;
            foreach (var mf in moduleFiles)
            {
                idx++;
                var ms = await HapParserService.Shared.ParseAsync(mf, ct);
                int mApi = int.TryParse(ms.MinApiVersion, out var v) && v > 0 ? v : minApi;
                var mOut = Path.Combine(moduleDir, "_signed_" + Path.GetFileName(mf));
                Report(25 + (int)(45.0 * idx / moduleFiles.Count), $"正在签名模块 {Path.GetFileName(mf)}（{idx}/{moduleFiles.Count}）…");
                var args = new List<string>
                {
                    "-jar", ToolLocator.HapSignTool, "sign-app", "-mode", "localSign",
                    "-keyAlias", material.Alias, "-keyPwd", material.Pwd, "-keystorePwd", material.Pwd,
                    "-signCode", opt.SignCode ? "1" : "0", "-signAlg", "SHA256withECDSA",
                    "-appCertFile", material.Cert, "-profileFile", p7b,
                    "-keystoreFile", material.Keystore, "-inFile", mf, "-outFile", mOut,
                    "-compatibleVersion", mApi.ToString()
                };
                var mr = await RunJavaAsync(args, CalcTimeout(new FileInfo(mf).Length), ct);
                if (!mr.Ok) throw new Exception($"模块 {Path.GetFileName(mf)} 签名失败：" + Short(mr.Output));
                File.Move(mOut, mf, true);
            }
            Report(72, $"全部 {moduleFiles.Count} 个模块签名成功，正在重新打包 .app…");
            string packInfoPath = Path.Combine(workDir, "pack.info");
            using (var fs = File.OpenRead(opt.InputPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                var pi = zip.GetEntry("pack.info") ?? throw new Exception("原包缺少 pack.info，无法重新打包 .app");
                using var s = pi.Open(); using var ofs = File.Create(packInfoPath); s.CopyTo(ofs);
            }
            var hspFiles = moduleFiles.Where(f => f.EndsWith(".hsp", StringComparison.OrdinalIgnoreCase)).ToList();
            var hapFiles = moduleFiles.Where(f => f.EndsWith(".hap", StringComparison.OrdinalIgnoreCase)).ToList();
            string unsignedApp = Path.Combine(workDir, "packed_unsigned.app");
            var packArgs = new List<string> { "-jar", ToolLocator.PackingTool, "--mode", "app" };
            if (hapFiles.Count > 0) { packArgs.Add("--hap-path"); packArgs.Add(string.Join(",", hapFiles)); }
            if (hspFiles.Count > 0) { packArgs.Add("--hsp-path"); packArgs.Add(string.Join(",", hspFiles)); }
            packArgs.AddRange(new[] { "--pack-info-path", packInfoPath, "--out-path", unsignedApp, "--force", "true", "--replace-pack-info", "false" });
            var pr = await RunJavaAsync(packArgs, 600000, ct);
            logs.Add(pr.Output);
            if (!pr.Ok || !File.Exists(unsignedApp)) throw new Exception("重新打包 .app 失败：" + Short(pr.Output));
            Report(88, "正在为 .app 容器签名…");
            var sargs = new List<string>
            {
                "-jar", ToolLocator.HapSignTool, "sign-app", "-mode", "localSign",
                "-keyAlias", material.Alias, "-keyPwd", material.Pwd, "-keystorePwd", material.Pwd,
                "-signCode", opt.SignCode ? "1" : "0", "-signAlg", "SHA256withECDSA",
                "-appCertFile", material.Cert, "-profileFile", p7b,
                "-keystoreFile", material.Keystore, "-inFile", unsignedApp, "-outFile", opt.OutputPath
            };
            var sr = await RunJavaAsync(sargs, CalcTimeout(new FileInfo(unsignedApp).Length), ct);
            logs.Add(sr.Output);
            if (!sr.Ok) { try { File.Delete(opt.OutputPath); } catch { } throw new Exception("给 .app 容器签名失败：" + Short(sr.Output)); }
            // 模块尺寸一致性校验
            using (var z = ZipFile.OpenRead(opt.OutputPath))
            {
                foreach (var mf in moduleFiles)
                {
                    var basename = Path.GetFileName(mf);
                    var entry = z.Entries.FirstOrDefault(e => Path.GetFileName(e.FullName).Equals(basename, StringComparison.OrdinalIgnoreCase));
                    long expected = new FileInfo(mf).Length;
                    if (entry == null || entry.Length != expected) throw new Exception($"模块 {basename} 在打包后被改动，签名块已失效");
                }
            }
            Report(95, "容器签名与模块一致性校验通过");
            try { Directory.Delete(workDir, true); } catch { }
            result.Success = true; result.OutputPath = opt.OutputPath; result.Message = "容器包重签名成功";
            Report(100, "重签名成功：" + opt.OutputPath);
            return result;
        }
        catch (OperationCanceledException) { result.Success = false; result.Message = "已取消"; return result; }
        catch (Exception ex)
        {
            result.Success = false; result.Message = ex.Message;
            logs.Add("错误：" + ex.Message);
            AppLog.Warn("Signing", "重签名失败：" + ex.Message);
            return result;
        }
    }

    private static int CalcTimeout(long fileSize)
    {
        double mb = fileSize / 1048576.0;
        return (int)Math.Clamp(60000 + mb * 200, 60000, 900000);
    }

    public async Task<(bool Ok, string Message)> VerifyAsync(string filePath)
    {
        try
        {
            var work = Path.Combine(ToolLocator.WorkspaceDir, "verify_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(work);
            var outJson = Path.Combine(work, "verify.json");
            var r = await RunJavaAsync(new[] { "-jar", ToolLocator.HapSignTool, "verify-app", "-inFile", filePath, "-outCertChain", Path.Combine(work, "cert.cer"), "-outProfile", Path.Combine(work, "profile.p7b") }, 120000);
            try { Directory.Delete(work, true); } catch { }
            if (r.Output.Contains("verify-app success", StringComparison.OrdinalIgnoreCase)) return (true, "verify-app 校验通过");
            return (false, Short(r.Output));
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}