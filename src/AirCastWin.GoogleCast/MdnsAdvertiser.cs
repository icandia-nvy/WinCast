using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using AirCastWin.Core.Models;
using Makaretu.Dns;

namespace AirCastWin.GoogleCast;

public sealed class MdnsAdvertiser : IDisposable
{
    private ServiceDiscovery? _sd;
    private ServiceProfile? _profile;
    private readonly string _deviceId = Guid.NewGuid().ToString("N");
    private readonly Action<string> _log;

    public MdnsAdvertiser(Action<string> log)
    {
        _log = log;
    }

    public void Start(string friendlyName, ushort castPort, ReceptionMode mode)
    {
        Stop();

        try
        {
            _sd = new ServiceDiscovery();
            var instanceName = SanitizeInstanceName(friendlyName);
            _profile = new ServiceProfile(instanceName, "_googlecast._tcp", castPort);

            // ca=5 -> Video + Audio (Chromecast estándar), ca=4 -> Solo Audio (Chromecast Audio)
            string capabilities = mode == ReceptionMode.AudioOnly ? "4" : "5";

            _profile.AddProperty("id", _deviceId);
            _profile.AddProperty("cd", _deviceId[..16]);
            _profile.AddProperty("rm", "");
            _profile.AddProperty("ve", "05");
            _profile.AddProperty("md", "WinCast Receiver");
            _profile.AddProperty("ic", "/setup/icon.png");
            _profile.AddProperty("fn", friendlyName);
            _profile.AddProperty("ca", capabilities);
            _profile.AddProperty("st", "0");
            _profile.AddProperty("bs", "FA8FCA7A1B2C");
            _profile.AddProperty("nf", "1");
            _profile.AddProperty("rs", "");

            _sd.Advertise(_profile);
            _log($"[GoogleCast] Anuncio mDNS activo: _googlecast._tcp como \"{friendlyName}\" (ca={capabilities}, puerto {castPort}).");
        }
        catch (Exception ex)
        {
            _log($"[GoogleCast] Error al anunciar mDNS: {ex.Message}");
        }
    }

    public void Stop()
    {
        if (_sd is not null && _profile is not null)
        {
            try
            {
                _sd.Unadvertise(_profile);
            }
            catch
            {
                // Ignorar
            }
        }
        _sd?.Dispose();
        _sd = null;
        _profile = null;
    }

    public static IPAddress GetPreferredLocalIPv4()
    {
        IPAddress? fallback = null;

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            var desc = $"{nic.Name} {nic.Description}";
            bool isVirtual =
                desc.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("WSL", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("Tailscale", StringComparison.OrdinalIgnoreCase);

            var props = nic.GetIPProperties();
            bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork);

            foreach (var unicast in props.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                    IPAddress.IsLoopback(unicast.Address))
                    continue;

                // Ignorar direcciones APIPA 169.254.x.x
                var bytes = unicast.Address.GetAddressBytes();
                if (bytes[0] == 169 && bytes[1] == 254) continue;

                if (!isVirtual && hasGateway)
                {
                    return unicast.Address;
                }

                fallback ??= unicast.Address;
            }
        }

        return fallback ?? IPAddress.Loopback;
    }

    private static string SanitizeInstanceName(string name)
    {
        var clean = new string(name.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == ' ').ToArray()).Trim();
        return string.IsNullOrWhiteSpace(clean) ? "WinCast" : clean;
    }

    public void Dispose() => Stop();
}
