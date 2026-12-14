using System.Diagnostics;

namespace AirCastWin.App.Services;

/// <summary>
/// Verifica y registra en 1 clic las reglas de Firewall de Windows para mDNS (5353/UDP),
/// CastV2 (8009/TCP) y el Puente Universal QR (8088/TCP).
/// </summary>
public static class FirewallHelper
{
    public static Task<bool> AreRulesConfiguredAsync()
    {
        return Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo("netsh", "advfirewall firewall show rule name=\"WinCast - DIAL/DLNA (TCP 8008)\"")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                if (p is null) return true;
                p.WaitForExit(2000);
                return p.ExitCode == 0;
            }
            catch
            {
                return true;
            }
        });
    }

    public static bool LaunchFirewallSetupElevated()
    {
        try
        {
            const string cmd =
                "netsh advfirewall firewall delete rule name=\"WinCast - mDNS (UDP 5353)\" >nul 2>&1 & " +
                "netsh advfirewall firewall add rule name=\"WinCast - mDNS (UDP 5353)\" dir=in action=allow protocol=UDP localport=5353 profile=private & " +
                "netsh advfirewall firewall delete rule name=\"WinCast - SSDP DIAL/DLNA (UDP 1900)\" >nul 2>&1 & " +
                "netsh advfirewall firewall add rule name=\"WinCast - SSDP DIAL/DLNA (UDP 1900)\" dir=in action=allow protocol=UDP localport=1900 profile=private & " +
                "netsh advfirewall firewall delete rule name=\"WinCast - DIAL/DLNA (TCP 8008)\" >nul 2>&1 & " +
                "netsh advfirewall firewall add rule name=\"WinCast - DIAL/DLNA (TCP 8008)\" dir=in action=allow protocol=TCP localport=8008 profile=private & " +
                "netsh advfirewall firewall delete rule name=\"WinCast - Google Cast TLS (TCP 8009)\" >nul 2>&1 & " +
                "netsh advfirewall firewall add rule name=\"WinCast - Google Cast TLS (TCP 8009)\" dir=in action=allow protocol=TCP localport=8009 profile=private & " +
                "netsh advfirewall firewall delete rule name=\"WinCast - Puente Universal QR (TCP 8088)\" >nul 2>&1 & " +
                "netsh advfirewall firewall add rule name=\"WinCast - Puente Universal QR (TCP 8088)\" dir=in action=allow protocol=TCP localport=8088 profile=private";

            var psi = new ProcessStartInfo("cmd.exe", $"/c {cmd}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(5000);
            return proc is { ExitCode: 0 };
        }
        catch
        {
            return false;
        }
    }
}
