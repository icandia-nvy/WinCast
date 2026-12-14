using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace AirCastWin.GoogleCast;

/// <summary>
/// Servidor TCP/TLS en puerto 8009 para apretón de manos CastV2.
/// </summary>
public sealed class CastV2TlsServer : IDisposable
{
    private readonly DefaultCastAuthProvider _authProvider;
    private readonly Func<bool> _isBusyBlocked;
    private readonly Action<string> _log;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    public ushort Port { get; private set; } = 8009;

    public CastV2TlsServer(
        DefaultCastAuthProvider authProvider,
        Func<bool> isBusyBlocked,
        Action<string> log)
    {
        _authProvider = authProvider;
        _isBusyBlocked = isBusyBlocked;
        _log = log;
    }

    public void Start(ushort preferredPort = 8009)
    {
        Stop();
        _cts = new CancellationTokenSource();

        try
        {
            _listener = new TcpListener(IPAddress.Any, preferredPort);
            _listener.Start();
            Port = (ushort)((IPEndPoint)_listener.LocalEndpoint).Port;
        }
        catch
        {
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start();
            Port = (ushort)((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        _ = AcceptLoopAsync(_cts.Token);
        _log($"[GoogleCast] Servidor TLS CastV2 escuchando en puerto TCP {Port}.");
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = HandleClientAsync(client, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log($"[GoogleCast] Error aceptando conexión CastV2: {ex.Message}");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            var endpoint = client.Client.RemoteEndPoint?.ToString() ?? "desconocido";

            if (!LanSecurityFilter.IsPrivateLanAddress(remoteIp))
            {
                _log($"[GoogleCast] Conexión bloqueada por filtro LAN-Only (IP no privada: {endpoint}).");
                return;
            }

            if (_isBusyBlocked())
            {
                _log($"[GoogleCast] Conexión CastV2 desde {endpoint} rechazada: receptor ocupado.");
                return;
            }

            try
            {
                await using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                var sslOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = _authProvider.GetTlsCertificate(),
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                };

                await ssl.AuthenticateAsServerAsync(sslOptions, ct);
                _log($"[GoogleCast] Sesión TLS CastV2 establecida con {endpoint} (Certificado provisionado: {_authProvider.HasProvisionedCertificate}).");

                // Lectura básica de tramas CastV2 (4 bytes big-endian de longitud + payload Protobuf)
                var header = new byte[4];
                while (!ct.IsCancellationRequested)
                {
                    int read = await ReadExactAsync(ssl, header, ct);
                    if (read == 0) break;

                    int len = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
                    if (len <= 0 || len > 1024 * 1024) break;

                    var payload = new byte[len];
                    int payloadRead = await ReadExactAsync(ssl, payload, ct);
                    if (payloadRead == 0) break;
                }
            }
            catch (Exception ex)
            {
                _log($"[GoogleCast] Conexión CastV2 ({endpoint}) cerrada: {ex.Message}");
            }
        }
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (n == 0) return 0;
            total += n;
        }
        return total;
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;

        try { _listener?.Stop(); } catch { }
        _listener = null;
    }

    public void Dispose() => Stop();
}
