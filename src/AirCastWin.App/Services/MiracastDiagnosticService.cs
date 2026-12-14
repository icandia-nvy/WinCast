using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Windows.Media.Miracast;

namespace AirCastWin.App.Services;

public enum DiagnosticSeverity
{
    Ok,
    Warning,
    Error
}

public sealed record DiagnosticItem(
    string Title,
    DiagnosticSeverity Severity,
    string Detail);

public static class MiracastDiagnosticService
{
    public static Task<List<DiagnosticItem>> RunAsync()
    {
        return Task.Run(() =>
        {
            var items = new List<DiagnosticItem>();

            // 1. Hardware & Driver Miracast
            try
            {
                var receiver = new MiracastReceiver();
                var st = receiver.GetStatus();
                if (st.WiFiStatus == MiracastReceiverWiFiStatus.MiracastNotSupported)
                {
                    items.Add(new DiagnosticItem(
                        "Hardware Miracast",
                        DiagnosticSeverity.Error,
                        "El adaptador Wi-Fi o controlador gráfico no soporta Miracast Sink."));
                }
                else
                {
                    items.Add(new DiagnosticItem(
                        "Hardware Miracast",
                        DiagnosticSeverity.Ok,
                        $"Compatible (Estado Wi-Fi: {st.WiFiStatus}, Escucha: {st.ListeningStatus})."));
                }
            }
            catch (Exception ex)
            {
                items.Add(new DiagnosticItem(
                    "Hardware Miracast",
                    DiagnosticSeverity.Error,
                    $"No se pudo consultar MiracastReceiver: {ex.Message}"));
            }

            // 2. Adaptadores VPN / Túneles activos
            try
            {
                var activeVpns = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                                n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .Where(n =>
                    {
                        var text = $"{n.Name} {n.Description}";
                        return text.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
                               text.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
                               text.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase) ||
                               text.Contains("OpenVPN", StringComparison.OrdinalIgnoreCase) ||
                               text.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase) ||
                               text.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
                               text.Contains("Cloudflare", StringComparison.OrdinalIgnoreCase);
                    })
                    .Select(n => n.Name)
                    .ToList();

                if (activeVpns.Count > 0)
                {
                    items.Add(new DiagnosticItem(
                        "VPN / Túneles de red",
                        DiagnosticSeverity.Warning,
                        $"Detectada VPN activa ({string.Join(", ", activeVpns)}). Puede bloquear la negociación RTSP de Miracast; desconéctala para probar."));
                }
                else
                {
                    items.Add(new DiagnosticItem(
                        "VPN / Túneles de red",
                        DiagnosticSeverity.Ok,
                        "No se detectaron túneles VPN activos interfiriendo."));
                }
            }
            catch (Exception ex)
            {
                items.Add(new DiagnosticItem("VPN / Túneles de red", DiagnosticSeverity.Warning, ex.Message));
            }

            // 3. Adaptador virtual Wi-Fi Direct
            try
            {
                var wfd = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (wfd.Count == 0)
                {
                    items.Add(new DiagnosticItem(
                        "Adaptador Wi-Fi Direct",
                        DiagnosticSeverity.Warning,
                        "No hay adaptador virtual Wi-Fi Direct visible aún (se crea al iniciar Miracast o conectar un móvil)."));
                }
                else
                {
                    var ips = wfd
                        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(a => a.Address.ToString())
                        .ToList();

                    bool onlyApipa = ips.Count > 0 && ips.All(ip => ip.StartsWith("169.254.", StringComparison.Ordinal));
                    if (onlyApipa)
                    {
                        items.Add(new DiagnosticItem(
                            "Adaptador Wi-Fi Direct",
                            DiagnosticSeverity.Warning,
                            $"IP APIPA detectada ({string.Join(", ", ips)}). Si se queda esperando y falla, apaga y vuelve a encender el Wi-Fi de Windows."));
                    }
                    else
                    {
                        items.Add(new DiagnosticItem(
                            "Adaptador Wi-Fi Direct",
                            DiagnosticSeverity.Ok,
                            ips.Count > 0
                                ? $"Activo con IP: {string.Join(", ", ips)}"
                                : "Adaptador detectado y listo para conexiones entrantes."));
                    }
                }
            }
            catch (Exception ex)
            {
                items.Add(new DiagnosticItem("Adaptador Wi-Fi Direct", DiagnosticSeverity.Warning, ex.Message));
            }

            // 4. Servicios clave de Windows y CastSrv.exe
            try
            {
                string wlanState = GetServiceStatus("WlanSvc");
                string icsState = GetServiceStatus("SharedAccess");
                int castSrvCount = Process.GetProcessesByName("CastSrv").Length;

                var sev = wlanState == "Running" ? DiagnosticSeverity.Ok : DiagnosticSeverity.Error;
                items.Add(new DiagnosticItem(
                    "Servicios de sistema",
                    sev,
                    $"WlanSvc: {wlanState} | SharedAccess (ICS): {icsState} | CastSrv.exe activos: {castSrvCount}"));
            }
            catch (Exception ex)
            {
                items.Add(new DiagnosticItem("Servicios de sistema", DiagnosticSeverity.Warning, ex.Message));
            }

            // 5. Firewall de Windows para Miracast
            try
            {
                bool fwOk = FirewallHelper.AreRulesConfiguredAsync().GetAwaiter().GetResult();
                items.Add(fwOk
                    ? new DiagnosticItem(
                        "Firewall de Windows",
                        DiagnosticSeverity.Ok,
                        "Regla 'WinCast - Miracast App' configurada para el ejecutable actual.")
                    : new DiagnosticItem(
                        "Firewall de Windows",
                        DiagnosticSeverity.Warning,
                        "Falta la regla de permiso en perfil Público/Privado para este ejecutable. Usa 'Habilitar Firewall (1 clic)'."));
            }
            catch (Exception ex)
            {
                items.Add(new DiagnosticItem("Firewall de Windows", DiagnosticSeverity.Warning, ex.Message));
            }

            // 6. Último evento en wincast-trace.log
            try
            {
                var tracePath = Path.Combine(AppContext.BaseDirectory, "wincast-trace.log");
                if (File.Exists(tracePath))
                {
                    var lastLines = File.ReadLines(tracePath)
                        .Where(l => l.Contains("[Miracast]", StringComparison.Ordinal) ||
                                    l.Contains("[MediaPlayer]", StringComparison.Ordinal))
                        .TakeLast(3)
                        .ToList();

                    items.Add(new DiagnosticItem(
                        "Últimos eventos del log",
                        DiagnosticSeverity.Ok,
                        lastLines.Count > 0
                            ? string.Join("\n", lastLines)
                            : "Sin eventos de conexión registrados aún."));
                }
            }
            catch { }

            return items;
        });
    }

    public static string BuildPlainTextReport(IEnumerable<DiagnosticItem> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== Diagnóstico WinCast ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
        foreach (var item in items)
        {
            sb.AppendLine($"[{item.Severity}] {item.Title}: {item.Detail}");
        }
        return sb.ToString();
    }

    private static string GetServiceStatus(string serviceName)
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe", $"query {serviceName}")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return "No disponible";
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(2000);
            if (output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)) return "Running";
            if (output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase)) return "Stopped";
            return p.ExitCode == 0 ? "Activo" : "No disponible";
        }
        catch
        {
            return "No disponible";
        }
    }
}
