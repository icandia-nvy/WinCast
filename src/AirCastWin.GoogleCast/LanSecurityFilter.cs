using System.Net;
using System.Net.Sockets;

namespace AirCastWin.GoogleCast;

/// <summary>
/// Filtro de seguridad LAN-Only (RFC1918 + Loopback + Link-Local), inspirado en zitlem/AirShow.
/// Rechaza conexiones entrantes provenientes de IPs públicas fuera de la red local.
/// </summary>
public static class LanSecurityFilter
{
    public static bool IsPrivateLanAddress(IPAddress? address)
    {
        if (address is null) return false;

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address)) return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            // 10.0.0.0/8
            if (b[0] == 10) return true;
            // 172.16.0.0/12
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            // 192.168.0.0/16
            if (b[0] == 192 && b[1] == 168) return true;
            // 169.254.0.0/16 (Link-Local)
            if (b[0] == 169 && b[1] == 254) return true;
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal) return true;
            var b = address.GetAddressBytes();
            // fc00::/7 (Unique Local Address)
            return (b[0] & 0xFE) == 0xFC;
        }

        return false;
    }
}
