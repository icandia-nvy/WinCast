using System.Diagnostics;
using System.Text;

namespace AirCastWin.App.Services;

/// <summary>
/// Verifica y registra en 1 clic las reglas de Firewall de Windows para Miracast (Wi-Fi Direct usa perfil Público),
/// mDNS (5353/UDP), SSDP (1900/UDP), DIAL/DLNA (8008/TCP), CastV2 (8009/TCP) y Puente QR (8088/TCP).
/// </summary>
public static class FirewallHelper
{
    public static Task<bool> AreRulesConfiguredAsync()
    {
        return Task.Run(() =>
        {
            try
            {
                var exePath = Environment.ProcessPath ?? string.Empty;
                // Usar 'verbose' para que netsh incluya la línea "Programa:" con la ruta exacta del ejecutable
                var psi = new ProcessStartInfo("netsh", "advfirewall firewall show rule name=\"WinCast - Miracast App\" verbose")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                if (p is null) return true;
                var output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(3000);

                if (p.ExitCode != 0) return false;
                if (!string.IsNullOrEmpty(exePath) && !output.Contains(exePath, StringComparison.OrdinalIgnoreCase))
                    return false;

                return true;
            }
            catch
            {
                return true;
            }
        });
    }

    public static bool LaunchFirewallSetupElevated()
    {
        string? tempScript = null;
        try
        {
            var exePath = (Environment.ProcessPath ?? string.Empty).Replace("'", "''");
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
            sb.AppendLine("Get-NetFirewallRule | Where-Object { $_.DisplayName -match '^WinCast$' -and $_.Action -eq 'Block' } | Remove-NetFirewallRule");
            sb.AppendLine("Get-NetFirewallRule -DisplayName 'WinCast - Miracast App' | Remove-NetFirewallRule");
            if (!string.IsNullOrEmpty(exePath))
            {
                sb.AppendLine($"New-NetFirewallRule -DisplayName 'WinCast - Miracast App' -Direction Inbound -Action Allow -Program '{exePath}' -Profile Any | Out-Null");
            }
            sb.AppendLine("$ports = @(");
            sb.AppendLine("  @{ Name = 'WinCast - mDNS (UDP 5353)'; Protocol = 'UDP'; Port = 5353 },");
            sb.AppendLine("  @{ Name = 'WinCast - SSDP DIAL/DLNA (UDP 1900)'; Protocol = 'UDP'; Port = 1900 },");
            sb.AppendLine("  @{ Name = 'WinCast - DIAL/DLNA (TCP 8008)'; Protocol = 'TCP'; Port = 8008 },");
            sb.AppendLine("  @{ Name = 'WinCast - Google Cast TLS (TCP 8009)'; Protocol = 'TCP'; Port = 8009 },");
            sb.AppendLine("  @{ Name = 'WinCast - Puente Universal QR (TCP 8088)'; Protocol = 'TCP'; Port = 8088 }");
            sb.AppendLine(")");
            sb.AppendLine("foreach ($r in $ports) {");
            sb.AppendLine("  Remove-NetFirewallRule -DisplayName $r.Name");
            sb.AppendLine("  New-NetFirewallRule -DisplayName $r.Name -Direction Inbound -Action Allow -Protocol $r.Protocol -LocalPort $r.Port -Profile Private | Out-Null");
            sb.AppendLine("}");
            sb.AppendLine("exit 0");

            tempScript = Path.Combine(Path.GetTempPath(), $"wincast-fw-{Guid.NewGuid():N}.ps1");
            File.WriteAllText(tempScript, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{tempScript}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.WaitForExit(15000);
            return proc.HasExited && proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (tempScript is not null)
            {
                try { File.Delete(tempScript); } catch { }
            }
        }
    }
}
