using System.Diagnostics;
using System.Security.Principal;

namespace HoKit.WinUI.Services;

public static class FirewallUtil
{
    public static async Task<(bool ok, string message)> AllowTcpPortAsync(int port)
    {
        if (port <= 0 || port > 65535) return (false, "无效端口");
        try
        {
            string ruleName = $"hdckit WebShare {port}";
            string args = $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow protocol=TCP localport={port} profile=any";
            bool admin = false;
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                admin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { }

            ProcessStartInfo psi;
            if (admin)
                psi = new ProcessStartInfo("netsh", args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            else
            {
                string ps = "Start-Process -FilePath netsh -ArgumentList @('advfirewall','firewall','add','rule','name=hdckit WebShare " + port + "','dir=in','action=allow','protocol=TCP','localport=" + port + "','profile=any') -Verb RunAs -WindowStyle Hidden -Wait";
                psi = new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -Command \"" + ps + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
            }
            using var p = Process.Start(psi);
            if (p == null) return (false, "无法启动防火墙命令");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (false, "防火墙操作超时"); }
            if (p.ExitCode == 0) return (true, $"已放行 TCP {port} 端口");
            string err = "";
            try { err = await p.StandardError.ReadToEndAsync(); } catch { }
            return (false, "未获得管理员授权或放行失败" + (string.IsNullOrWhiteSpace(err) ? "" : "：" + err.Trim()));
        }
        catch (Exception ex)
        {
            return (false, "放行失败：" + ex.Message);
        }
    }
}