using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AirCastWin.Core.Interfaces;
using AirCastWin.Core.Models;
using QRCoder;
using Windows.Media.Playback;

namespace AirCastWin.GoogleCast;

public sealed class WebRtcUniversalSession : ICastSession
{
    private readonly Func<ReceptionMode, Task> _onModeChanged;
    private readonly Func<Task> _onDisconnect;
    private bool _disposed;

    public string SessionId { get; }
    public string DeviceName { get; }
    public ReceiverProtocol Protocol => ReceiverProtocol.WebRtcUniversal;
    public bool SupportsInputControl => false;
    public InputControlState InputControlStatus => InputControlState.NotSupportedByProtocol;
    public string InputControlSummary => "UIBC: Solo Miracast";
    public IMediaPlaybackSource? MediaSource => null;
    public string? WebViewerUrl { get; }
    public string? CustomUserAgent => null;
    public ReceptionMode CurrentMode { get; private set; }

    public event EventHandler<string>? Disconnected;

    public WebRtcUniversalSession(
        string sessionId,
        string deviceName,
        string viewerUrl,
        ReceptionMode initialMode,
        Func<ReceptionMode, Task> onModeChanged,
        Func<Task> onDisconnect)
    {
        SessionId = sessionId;
        DeviceName = deviceName;
        WebViewerUrl = viewerUrl;
        CurrentMode = initialMode;
        _onModeChanged = onModeChanged;
        _onDisconnect = onDisconnect;
    }

    public async Task ApplyReceptionModeAsync(ReceptionMode mode, CancellationToken ct = default)
    {
        CurrentMode = mode;
        await _onModeChanged(mode);
    }

    public async Task DisconnectAsync()
    {
        await _onDisconnect();
        NotifyDisconnected();
    }

    internal void NotifyDisconnected()
    {
        if (_disposed) return;
        _disposed = true;
        Disconnected?.Invoke(this, SessionId);
    }

    public void Dispose() => NotifyDisconnected();
}

/// <summary>
/// Puente universal local HTTP + WebSocket (RFC 6455) + WebRTC usando TcpListener directo.
/// Se enlaza siempre a la IP LAN real del equipo sin requerir permisos de Administrador ni URLACL.
/// </summary>
public sealed class UniversalWebRtcBridge : IDisposable
{
    private const string WsMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly Func<bool> _isBusyBlocked;
    private readonly Action<string> _log;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private X509Certificate2? _httpsCert;
    private int _boundPort = 8088;
    private string _localIp = "127.0.0.1";

    private WebSocket? _senderSocket;
    private WebSocket? _viewerSocket;
    private WebRtcUniversalSession? _activeSession;
    private ReceptionMode _currentMode = ReceptionMode.VideoAndAudio;
    private string _friendlyName = "WinCast";
    private bool _requireApproval;

    public string LocalUrl { get; private set; } = string.Empty;
    public string ViewerUrl { get; private set; } = string.Empty;
    public byte[]? QrCodePng { get; private set; }
    public bool HasActiveSession => _activeSession is not null;

    public event EventHandler<PendingConnectionRequest>? SessionConnecting;
    public event EventHandler<ICastSession>? SessionConnected;
    public event EventHandler<string>? SessionDisconnected;
    public Func<PendingConnectionRequest, Task<bool>>? OnApprovalRequestedAsync { get; set; }

    public void UpdateRequireApproval(bool requireApproval) => _requireApproval = requireApproval;

    public UniversalWebRtcBridge(Func<bool> isBusyBlocked, Action<string> log)
    {
        _isBusyBlocked = isBusyBlocked;
        _log = log;
    }

    public void Start(string friendlyName, ReceptionMode initialMode, int port = 8088)
    {
        Stop();
        _friendlyName = friendlyName;
        _currentMode = initialMode;
        _cts = new CancellationTokenSource();

        _boundPort = port;
        try
        {
            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Start();
            _boundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }
        catch
        {
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start();
            _boundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        var ipObj = MdnsAdvertiser.GetPreferredLocalIPv4();
        _localIp = ipObj.ToString();
        _httpsCert?.Dispose();
        _httpsCert = CreateLanHttpsCertificate(ipObj);

        LocalUrl = $"https://{_localIp}:{_boundPort}/";
        ViewerUrl = $"http://127.0.0.1:{_boundPort}/viewer";
        QrCodePng = GenerateQrPng(LocalUrl);

        _ = AcceptLoopAsync(_cts.Token);
        _log($"[Cast Universal QR] Puente HTTPS/WebRTC activo en {LocalUrl}");
    }

    public async Task ApplyReceptionModeAsync(ReceptionMode mode)
    {
        _currentMode = mode;
        var payload = JsonSerializer.Serialize(new
        {
            type = "mode",
            audioOnly = mode == ReceptionMode.AudioOnly,
            muteAudio = mode == ReceptionMode.VideoOnlyNoAudio
        });
        await SendTextAsync(_viewerSocket, payload);
        await SendTextAsync(_senderSocket, payload);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = HandleTcpClientAsync(client, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log($"[Cast Universal QR] Error de conexión: {ex.Message}");
            }
        }
    }

    private async Task HandleTcpClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            if (!LanSecurityFilter.IsPrivateLanAddress(remoteIp))
            {
                _log($"[Cast Universal QR] Conexión rechazada por filtro LAN-Only ({remoteIp}).");
                return;
            }

            client.NoDelay = true;
            await using var netStream = client.GetStream();

            // Detectar si el cliente inició TLS (0x16 = ClientHello) o HTTP plano (WebView2 local)
            var peekBuf = new byte[1];
            int peeked = client.Client.Receive(peekBuf, 1, SocketFlags.Peek);
            if (peeked == 0) return;

            bool isTls = peekBuf[0] == 0x16;
            Stream stream = netStream;
            SslStream? sslStream = null;

            if (isTls && _httpsCert is not null)
            {
                sslStream = new SslStream(netStream, leaveInnerStreamOpen: true);
                try
                {
                    await sslStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _httpsCert,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    }, ct);
                    stream = sslStream;
                }
                catch
                {
                    sslStream.Dispose();
                    return;
                }
            }

            try
            {
                var requestText = await ReadHttpHeaderAsync(stream, ct);
                if (string.IsNullOrEmpty(requestText)) return;

                var lines = requestText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return;

                var requestParts = lines[0].Split(' ');
                if (requestParts.Length < 2) return;

                var rawTarget = requestParts[1];
                if (!isTls && remoteIp is not null && !IPAddress.IsLoopback(remoteIp))
                {
                    var redirect = $"HTTP/1.1 302 Found\r\nLocation: https://{_localIp}:{_boundPort}{rawTarget}\r\nConnection: close\r\n\r\n";
                    var redirBytes = Encoding.ASCII.GetBytes(redirect);
                    await stream.WriteAsync(redirBytes, ct);
                    await stream.FlushAsync(ct);
                    return;
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon > 0)
                    {
                        headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                    }
                }

                string path = rawTarget;
                string query = string.Empty;
                int qIdx = rawTarget.IndexOf('?');
                if (qIdx >= 0)
                {
                    path = rawTarget[..qIdx];
                    query = rawTarget[(qIdx + 1)..];
                }

                if (headers.TryGetValue("Upgrade", out var upgrade) &&
                    upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase) &&
                    headers.TryGetValue("Sec-WebSocket-Key", out var wsKey) &&
                    path.Equals("/ws", StringComparison.OrdinalIgnoreCase))
                {
                    var queryParams = ParseQuery(query);
                    var role = queryParams.GetValueOrDefault("role", "sender");
                    var device = queryParams.GetValueOrDefault("device", "Dispositivo Web");
                    var remoteIpStr = remoteIp?.ToString() ?? "lan";
                    await HandleWebSocketUpgradeAsync(stream, wsKey, role, device, remoteIpStr, ct);
                    return;
                }

                string html = path.Equals("/viewer", StringComparison.OrdinalIgnoreCase)
                    ? BuildViewerHtml()
                    : BuildSenderHtml(_friendlyName, _currentMode == ReceptionMode.AudioOnly);

                await WriteHttpResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", html, ct);
            }
            finally
            {
                if (sslStream is not null)
                {
                    await sslStream.DisposeAsync();
                }
            }
        }
    }

    private async Task HandleWebSocketUpgradeAsync(
        Stream stream,
        string wsKey,
        string role,
        string deviceName,
        string remoteIp,
        CancellationToken ct)
    {
        if (role == "sender" && _isBusyBlocked())
        {
            await WriteHttpResponseAsync(stream, 423, "Locked", "text/plain; charset=utf-8", "Receptor ocupado.", ct);
            _log($"[Cast Universal QR] Emisor '{deviceName}' rechazado: receptor bloqueado por sesión activa.");
            return;
        }

        if (role == "sender" && _requireApproval && OnApprovalRequestedAsync is not null)
        {
            var req = new PendingConnectionRequest($"qr-{remoteIp}", deviceName, ReceiverProtocol.WebRtcUniversal);
            bool approved = await OnApprovalRequestedAsync(req);
            if (!approved)
            {
                await WriteHttpResponseAsync(stream, 403, "Forbidden", "text/plain; charset=utf-8", "Conexión rechazada.", ct);
                _log($"[Cast Universal QR] Emisor '{deviceName}' rechazado por el usuario.");
                return;
            }
        }

        if (role == "sender")
        {
            SessionConnecting?.Invoke(this, new PendingConnectionRequest($"qr-{remoteIp}", deviceName, ReceiverProtocol.WebRtcUniversal));
        }

        string acceptKey = Convert.ToBase64String(SHA1.HashData(Encoding.UTF8.GetBytes(wsKey + WsMagicGuid)));
        string handshake =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";

        var handshakeBytes = Encoding.ASCII.GetBytes(handshake);
        await stream.WriteAsync(handshakeBytes, ct);
        await stream.FlushAsync(ct);

        using var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(5));

        if (role == "viewer")
        {
            _viewerSocket = socket;
            await SendTextAsync(socket, JsonSerializer.Serialize(new
            {
                type = "mode",
                audioOnly = _currentMode == ReceptionMode.AudioOnly,
                muteAudio = _currentMode == ReceptionMode.VideoOnlyNoAudio
            }));
        }
        else
        {
            _senderSocket = socket;
            var sessionId = $"webrtc-{Guid.NewGuid():N}"[..16];
            _activeSession = new WebRtcUniversalSession(
                sessionId,
                deviceName,
                ViewerUrl,
                _currentMode,
                ApplyReceptionModeAsync,
                CloseSenderAsync);

            _log($"[Cast Universal QR] Dispositivo conectado: '{deviceName}'.");
            SessionConnected?.Invoke(this, _activeSession);
        }

        var buffer = new byte[64 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) break;

                var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                if (text.Contains("\"peer_closed\"", StringComparison.Ordinal))
                {
                    break;
                }

                var target = role == "sender" ? _viewerSocket : _senderSocket;
                await SendTextAsync(target, text);
            }
        }
        catch
        {
            // Desconexión normal
        }
        finally
        {
            if (role == "sender")
            {
                _senderSocket = null;
                if (_activeSession is not null)
                {
                    var sid = _activeSession.SessionId;
                    _activeSession.NotifyDisconnected();
                    _activeSession = null;
                    SessionDisconnected?.Invoke(this, sid);
                }
            }
            else if (_viewerSocket == socket)
            {
                _viewerSocket = null;
            }
        }
    }

    private static async Task<string> ReadHttpHeaderAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (n == 0) break;
            total += n;
            var str = Encoding.ASCII.GetString(buffer, 0, total);
            if (str.Contains("\r\n\r\n", StringComparison.Ordinal))
                return str;
        }
        return total > 0 ? Encoding.ASCII.GetString(buffer, 0, total) : string.Empty;
    }

    private static async Task WriteHttpResponseAsync(
        Stream stream,
        int statusCode,
        string reason,
        string contentType,
        string body,
        CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var header =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Connection: close\r\n\r\n";

        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct);
        await stream.WriteAsync(bodyBytes, ct);
        await stream.FlushAsync(ct);
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return dict;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(kv[0]);
            var val = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : string.Empty;
            dict[key] = val;
        }
        return dict;
    }

    private async Task CloseSenderAsync()
    {
        if (_senderSocket is { State: WebSocketState.Open })
        {
            try
            {
                using var timeoutCts = new CancellationTokenSource(300);
                await _senderSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Desconectado", timeoutCts.Token);
            }
            catch { }
        }
    }

    private static async Task SendTextAsync(WebSocket? socket, string text)
    {
        if (socket is not { State: WebSocketState.Open }) return;
        try
        {
            var data = Encoding.UTF8.GetBytes(text);
            await socket.SendAsync(data, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch { }
    }

    private static byte[] GenerateQrPng(string url)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.Q);
        var qr = new PngByteQRCode(data);
        return qr.GetGraphic(8);
    }

    private static X509Certificate2 CreateLanHttpsCertificate(IPAddress lanIp)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            $"CN={lanIp}",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(lanIp);
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));

        var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
        return new X509Certificate2(cert.Export(X509ContentType.Pfx));
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;

        try { _listener?.Stop(); } catch { }
        _listener = null;
        _httpsCert?.Dispose();
        _httpsCert = null;
        _activeSession = null;
    }

    public void Dispose() => Stop();

    private static string BuildSenderHtml(string receiverName, bool defaultAudioOnly) => $$"""
<!DOCTYPE html>
<html lang="es">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>Transmitir a {{WebUtility.HtmlEncode(receiverName)}}</title>
<style>
  * { box-sizing: border-box; }
  body { font-family: system-ui, -apple-system, 'Segoe UI', sans-serif; background: radial-gradient(circle at top, #132038, #080c14 68%); color: #f1f5f9; display:flex; align-items:center; justify-content:center; min-height:100vh; margin:0; padding:18px; }
  .card { background:rgba(15,22,36,.92); border:1px solid #24334d; border-radius:20px; padding:26px; max-width:420px; width:100%; box-shadow:0 20px 50px rgba(0,0,0,.55); }
  .pill { display:inline-flex; align-items:center; gap:8px; background:#122036; border:1px solid #1e3557; color:#38bdf8; border-radius:999px; padding:5px 12px; font-size:.78rem; font-weight:600; margin-bottom:14px; }
  .dot { width:8px; height:8px; border-radius:50%; background:#22c55e; }
  h1 { font-size:1.35rem; margin:0 0 6px; letter-spacing:-.01em; }
  p { color:#94a3b8; font-size:.92rem; line-height:1.45; margin:0 0 20px; }
  button { width:100%; min-height:50px; padding:14px 16px; border-radius:12px; border:0; font-size:1rem; font-weight:600; cursor:pointer; margin-bottom:10px; transition:transform .12s ease, opacity .15s ease; }
  button:active { transform:scale(.98); }
  button:disabled { opacity:.45; cursor:not-allowed; }
  .primary { background:linear-gradient(135deg,#0284c7,#2563eb); color:#fff; }
  .secondary { background:#162033; color:#e2e8f0; border:1px solid #2a3a57; }
  .danger { background:#dc2626; color:#fff; display:none; }
  .hint { display:none; background:#231b12; border:1px solid #593d18; color:#fbbf24; border-radius:10px; padding:11px 13px; font-size:.83rem; line-height:1.4; margin-bottom:14px; }
  #status { margin-top:12px; font-size:.88rem; color:#38bdf8; text-align:center; min-height:22px; }
</style>
</head>
<body>
<div class="card">
  <div class="pill"><span class="dot"></span>WinCast LAN</div>
  <h1>{{WebUtility.HtmlEncode(receiverName)}}</h1>
  <p>Elige qué deseas compartir desde este dispositivo hacia tu computador.</p>
  <div id="capHint" class="hint">Los navegadores móviles (Android/iOS) bloquean la captura de pantalla desde web. Usa <b>Solo Audio</b> o <b>Cámara en Vivo</b> aquí, o proyecta la pantalla completa con <b>Miracast / Smart View</b>.</div>
  <button id="screenBtn" class="primary" onclick="startCast('screen')">Transmitir Pantalla + Audio</button>
  <button class="secondary" onclick="startCast('audio')">Transmitir Solo Audio</button>
  <button id="camBtn" class="secondary" onclick="startCast('camera')">Transmitir Cámara en Vivo</button>
  <button id="stopBtn" class="danger" onclick="stopCast()">Detener Transmisión</button>
  <div id="status">Listo ({{(defaultAudioOnly ? "Modo Solo Audio sugerido" : "Modo Pantalla + Audio")}})</div>
</div>
<script>
let ws, pc, stream, timerId, startTs;
const screenBtn = document.getElementById('screenBtn');
const capHint = document.getElementById('capHint');
const supportsScreen = !!(navigator.mediaDevices && navigator.mediaDevices.getDisplayMedia);
if (!supportsScreen) {
  screenBtn.disabled = true;
  capHint.style.display = 'block';
}
async function startCast(kind) {
  const status = document.getElementById('status');
  try {
    if (kind === 'audio') {
      stream = await navigator.mediaDevices.getUserMedia({ audio: true, video: false });
    } else if (kind === 'camera') {
      stream = await navigator.mediaDevices.getUserMedia({ video: { facingMode: 'environment' }, audio: true });
    } else {
      stream = await navigator.mediaDevices.getDisplayMedia({ video: { frameRate: 60 }, audio: true });
    }
    const dev = encodeURIComponent(navigator.userAgentData?.platform || navigator.platform || 'Dispositivo');
    const wsProto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    ws = new WebSocket(`${wsProto}//${location.host}/ws?role=sender&device=${dev}`);
    pc = new RTCPeerConnection();
    stream.getTracks().forEach(t => {
      pc.addTrack(t, stream);
      t.onended = () => stopCast();
    });
    pc.onicecandidate = e => { if (e.candidate && ws.readyState === 1) ws.send(JSON.stringify({ type:'ice', candidate:e.candidate })); };
    ws.onopen = async () => {
      const offer = await pc.createOffer();
      await pc.setLocalDescription(offer);
      ws.send(JSON.stringify({ type:'offer', sdp: offer }));
      startTs = Date.now();
      document.getElementById('stopBtn').style.display = 'block';
      timerId = setInterval(() => {
        const s = Math.floor((Date.now() - startTs) / 1000);
        const m = String(Math.floor(s / 60)).padStart(2,'0');
        const r = String(s % 60).padStart(2,'0');
        status.textContent = `Transmitiendo en vivo • ${m}:${r}`;
      }, 1000);
    };
    ws.onmessage = async e => {
      const msg = JSON.parse(e.data);
      if (msg.type === 'answer') await pc.setRemoteDescription(msg.sdp);
      if (msg.type === 'ice' && msg.candidate) await pc.addIceCandidate(msg.candidate);
    };
    ws.onerror = () => { status.textContent = 'No se pudo conectar (¿receptor bloqueado o rechazado?).'; };
    ws.onclose = () => stopCast();
  } catch (err) {
    status.textContent = 'Cancelado o sin permiso: ' + err.message;
  }
}
function stopCast() {
  if (timerId) { clearInterval(timerId); timerId = null; }
  if (ws && ws.readyState === 1) ws.send(JSON.stringify({ type:'peer_closed' }));
  if (stream) stream.getTracks().forEach(t => t.stop());
  if (pc) pc.close();
  if (ws) ws.close();
  document.getElementById('stopBtn').style.display = 'none';
  document.getElementById('status').textContent = 'Transmisión detenida.';
}
</script>
</body>
</html>
""";

    private static string BuildViewerHtml() => """
<!DOCTYPE html>
<html lang="es">
<head>
<meta charset="utf-8" />
<style>
  html, body { margin:0; padding:0; width:100%; height:100%; background:#000; overflow:hidden; display:flex; align-items:center; justify-content:center; font-family:system-ui,sans-serif; color:#fff; }
  video { width:100%; height:100%; object-fit:contain; }
  #audioBadge { display:none; flex-direction:column; align-items:center; gap:12px; }
  .pulse { width:96px; height:96px; border-radius:50%; background:radial-gradient(circle,#38bdf8,#1d4ed8); animation:p 1.4s infinite ease-in-out; }
  @keyframes p { 0%,100%{transform:scale(.92);opacity:.75} 50%{transform:scale(1.08);opacity:1} }
</style>
</head>
<body>
<video id="v" autoplay playsinline></video>
<div id="audioBadge"><div class="pulse"></div><div>Modo Solo Audio Activo</div></div>
<script>
const v = document.getElementById('v');
const badge = document.getElementById('audioBadge');
const wsProto = location.protocol === 'https:' ? 'wss:' : 'ws:';
const ws = new WebSocket(`${wsProto}//${location.host}/ws?role=viewer`);
const pc = new RTCPeerConnection();
pc.ontrack = e => { v.srcObject = e.streams[0]; v.play().catch(()=>{}); };
pc.oniceconnectionstatechange = () => {
  if (['disconnected','failed','closed'].includes(pc.iceConnectionState)) {
    if (ws.readyState === 1) ws.send(JSON.stringify({ type:'peer_closed' }));
  }
};
pc.onicecandidate = e => { if (e.candidate && ws.readyState === 1) ws.send(JSON.stringify({ type:'ice', candidate:e.candidate })); };
ws.onmessage = async e => {
  const msg = JSON.parse(e.data);
  if (msg.type === 'offer') {
    await pc.setRemoteDescription(msg.sdp);
    const ans = await pc.createAnswer();
    await pc.setLocalDescription(ans);
    ws.send(JSON.stringify({ type:'answer', sdp: ans }));
  } else if (msg.type === 'ice' && msg.candidate) {
    await pc.addIceCandidate(msg.candidate);
  } else if (msg.type === 'mode') {
    v.style.display = msg.audioOnly ? 'none' : 'block';
    v.muted = !!msg.muteAudio;
    badge.style.display = msg.audioOnly ? 'flex' : 'none';
  }
};
</script>
</body>
</html>
""";
}
