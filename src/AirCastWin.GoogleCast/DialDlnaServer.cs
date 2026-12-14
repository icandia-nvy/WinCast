using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using AirCastWin.Core.Interfaces;
using AirCastWin.Core.Models;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace AirCastWin.GoogleCast;

public sealed record DlnaPlaybackControl(
    Func<Task> PlayAsync,
    Func<Task> PauseAsync,
    Func<TimeSpan, Task> SeekAsync,
    Func<double, Task> SetVolumeAsync,
    Func<bool, Task> SetMuteAsync,
    Func<(string State, TimeSpan Position, TimeSpan Duration, double Volume, bool Muted)> GetState);

public sealed class DialYouTubeSession : ICastSession
{
    public const string SmartTvUserAgent =
        "Mozilla/5.0 (SMART-TV; LINUX; Tizen 7.0) AppleWebKit/537.36 (KHTML, like Gecko) 94.0.4606.31/7.0 TV Safari/537.36";

    private readonly Action _onDisconnect;
    private bool _disposed;

    public string SessionId { get; }
    public string DeviceName { get; }
    public ReceiverProtocol Protocol => ReceiverProtocol.DialYouTube;
    public bool SupportsInputControl => false;
    public InputControlState InputControlStatus => InputControlState.NotSupportedByProtocol;
    public string InputControlSummary => "Control desde app YouTube";
    public IMediaPlaybackSource? MediaSource => null;
    public string? WebViewerUrl { get; }
    public string? CustomUserAgent => SmartTvUserAgent;
    public ReceptionMode CurrentMode { get; private set; }

    public event EventHandler<string>? Disconnected;

    public DialYouTubeSession(string launchUrl, ReceptionMode initialMode, Action onDisconnect)
    {
        SessionId = $"dial-yt-{Guid.NewGuid():N}"[..16];
        DeviceName = "YouTube TV";
        WebViewerUrl = launchUrl;
        CurrentMode = initialMode;
        _onDisconnect = onDisconnect;
    }

    public Task ApplyReceptionModeAsync(ReceptionMode mode, CancellationToken ct = default)
    {
        CurrentMode = mode;
        return Task.CompletedTask;
    }

    public Task DisconnectAsync()
    {
        NotifyDisconnected();
        return Task.CompletedTask;
    }

    internal void NotifyDisconnected()
    {
        if (_disposed) return;
        _disposed = true;
        _onDisconnect();
        Disconnected?.Invoke(this, SessionId);
    }

    public void Dispose() => NotifyDisconnected();
}

public sealed class DlnaMediaSession : ICastSession
{
    private readonly Action _onDisconnect;
    private bool _disposed;

    public string SessionId { get; }
    public string DeviceName { get; }
    public string MediaUri { get; }
    public ReceiverProtocol Protocol => ReceiverProtocol.Dlna;
    public bool SupportsInputControl => false;
    public InputControlState InputControlStatus => InputControlState.NotSupportedByProtocol;
    public string InputControlSummary => "Control desde app DLNA";
    public IMediaPlaybackSource? MediaSource { get; }
    public string? WebViewerUrl => null;
    public string? CustomUserAgent => null;
    public ReceptionMode CurrentMode { get; private set; }

    public event EventHandler<string>? Disconnected;

    public DlnaMediaSession(string uri, string title, ReceptionMode initialMode, Action onDisconnect)
    {
        SessionId = $"dlna-{Guid.NewGuid():N}"[..16];
        MediaUri = uri;
        DeviceName = string.IsNullOrWhiteSpace(title) ? "Reproducción DLNA" : title;
        MediaSource = Windows.Media.Core.MediaSource.CreateFromUri(new Uri(uri));
        CurrentMode = initialMode;
        _onDisconnect = onDisconnect;
    }

    public Task ApplyReceptionModeAsync(ReceptionMode mode, CancellationToken ct = default)
    {
        CurrentMode = mode;
        return Task.CompletedTask;
    }

    public Task DisconnectAsync()
    {
        NotifyDisconnected();
        return Task.CompletedTask;
    }

    internal void NotifyDisconnected()
    {
        if (_disposed) return;
        _disposed = true;
        _onDisconnect();
        Disconnected?.Invoke(this, SessionId);
    }

    public void Dispose()
    {
        NotifyDisconnected();
        if (MediaSource is IDisposable d)
        {
            try { d.Dispose(); } catch { }
        }
    }
}

/// <summary>
/// Servidor combinado SSDP + DIAL (YouTube Cast desde Android/iOS) + DLNA MediaRenderer (VLC, Web Video Caster, Galería).
/// No requiere certificados propietarios de Google.
/// </summary>
public sealed class DialDlnaServer : IDisposable
{
    private const string SsdpMulticastIp = "239.255.255.250";
    private const int SsdpPort = 1900;

    private readonly string _deviceUuid = Guid.NewGuid().ToString();
    private readonly Func<bool> _isBusyBlocked;
    private readonly Action<string> _log;

    private TcpListener? _httpListener;
    private UdpClient? _ssdpUdp;
    private CancellationTokenSource? _cts;

    private string _friendlyName = "WinCast";
    private string _localIp = "127.0.0.1";
    private int _httpPort = 8008;
    private ReceptionMode _currentMode = ReceptionMode.VideoAndAudio;

    private DialYouTubeSession? _activeYouTube;
    private DlnaMediaSession? _activeDlna;
    private string _pendingDlnaUri = string.Empty;
    private string _pendingDlnaTitle = string.Empty;

    public DlnaPlaybackControl? PlaybackControl { get; set; }
    public bool HasActiveSession => _activeYouTube is not null || _activeDlna is not null;

    public event EventHandler<ICastSession>? SessionConnected;
    public event EventHandler<string>? SessionDisconnected;

    public DialDlnaServer(Func<bool> isBusyBlocked, Action<string> log)
    {
        _isBusyBlocked = isBusyBlocked;
        _log = log;
    }

    public void Start(string friendlyName, ReceptionMode initialMode, int preferredPort = 8008)
    {
        Stop();

        _friendlyName = string.IsNullOrWhiteSpace(friendlyName) ? Environment.MachineName : friendlyName;
        _currentMode = initialMode;
        _localIp = MdnsAdvertiser.GetPreferredLocalIPv4().ToString();
        _cts = new CancellationTokenSource();

        try
        {
            _httpListener = new TcpListener(IPAddress.Any, preferredPort);
            _httpListener.Start();
            _httpPort = ((IPEndPoint)_httpListener.LocalEndpoint).Port;
        }
        catch
        {
            _httpListener = new TcpListener(IPAddress.Any, 0);
            _httpListener.Start();
            _httpPort = ((IPEndPoint)_httpListener.LocalEndpoint).Port;
        }

        _ = HttpAcceptLoopAsync(_cts.Token);
        StartSsdp(_cts.Token);

        _log($"[DIAL/DLNA] YouTube TV (DIAL) y DLNA MediaRenderer activos en http://{_localIp}:{_httpPort}/");
    }

    public void UpdateReceptionMode(ReceptionMode mode) => _currentMode = mode;

    public ICastSession CreateManualYouTubeSession()
    {
        _activeYouTube?.NotifyDisconnected();
        var session = new DialYouTubeSession("https://www.youtube.com/tv", _currentMode, () => _activeYouTube = null);
        _activeYouTube = session;
        return session;
    }

    private void StartSsdp(CancellationToken ct)
    {
        try
        {
            _ssdpUdp = new UdpClient();
            _ssdpUdp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _ssdpUdp.ExclusiveAddressUse = false;
            _ssdpUdp.Client.Bind(new IPEndPoint(IPAddress.Any, SsdpPort));
            _ssdpUdp.JoinMulticastGroup(IPAddress.Parse(SsdpMulticastIp));

            _ = SsdpReceiveLoopAsync(ct);
            _ = SendSsdpAliveAsync();
        }
        catch (Exception ex)
        {
            _log($"[DIAL/DLNA] Aviso SSDP (puerto 1900): {ex.Message}");
        }
    }

    private async Task SendSsdpAliveAsync()
    {
        if (_ssdpUdp is null) return;
        var multicastEp = new IPEndPoint(IPAddress.Parse(SsdpMulticastIp), SsdpPort);
        string[] targets =
        [
            "upnp:rootdevice",
            $"uuid:{_deviceUuid}",
            "urn:dial-multiscreen-org:service:dial:1",
            "urn:schemas-upnp-org:device:MediaRenderer:1",
            "urn:schemas-upnp-org:service:AVTransport:1",
            "urn:schemas-upnp-org:service:RenderingControl:1"
        ];

        foreach (var nt in targets)
        {
            var usn = nt.StartsWith("uuid:", StringComparison.Ordinal) ? nt : $"uuid:{_deviceUuid}::{nt}";
            var msg =
                "NOTIFY * HTTP/1.1\r\n" +
                $"HOST: {SsdpMulticastIp}:{SsdpPort}\r\n" +
                "CACHE-CONTROL: max-age=1800\r\n" +
                $"LOCATION: http://{_localIp}:{_httpPort}/ssdp/device-desc.xml\r\n" +
                $"NT: {nt}\r\n" +
                "NTS: ssdp:alive\r\n" +
                "SERVER: Windows/10 UPnP/1.1 WinCast/1.1\r\n" +
                $"USN: {usn}\r\n\r\n";
            try
            {
                var bytes = Encoding.ASCII.GetBytes(msg);
                await _ssdpUdp.SendAsync(bytes, bytes.Length, multicastEp);
            }
            catch { }
        }
    }

    private async Task SsdpReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _ssdpUdp is not null)
        {
            try
            {
                var res = await _ssdpUdp.ReceiveAsync(ct);
                if (!LanSecurityFilter.IsPrivateLanAddress(res.RemoteEndPoint.Address)) continue;

                var text = Encoding.ASCII.GetString(res.Buffer);
                if (!text.StartsWith("M-SEARCH", StringComparison.OrdinalIgnoreCase)) continue;

                var stMatch = Regex.Match(text, @"^ST:\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (!stMatch.Success) continue;

                var st = stMatch.Groups[1].Value.Trim();
                string[] replyTargets = st switch
                {
                    "ssdp:all" =>
                    [
                        "urn:dial-multiscreen-org:service:dial:1",
                        "urn:schemas-upnp-org:device:MediaRenderer:1",
                        "urn:schemas-upnp-org:service:AVTransport:1",
                        "urn:schemas-upnp-org:service:RenderingControl:1"
                    ],
                    "urn:dial-multiscreen-org:service:dial:1" => ["urn:dial-multiscreen-org:service:dial:1"],
                    "urn:schemas-upnp-org:device:MediaRenderer:1" => ["urn:schemas-upnp-org:device:MediaRenderer:1"],
                    "urn:schemas-upnp-org:service:AVTransport:1" => ["urn:schemas-upnp-org:service:AVTransport:1"],
                    "urn:schemas-upnp-org:service:RenderingControl:1" => ["urn:schemas-upnp-org:service:RenderingControl:1"],
                    "upnp:rootdevice" => ["upnp:rootdevice"],
                    _ => []
                };

                foreach (var target in replyTargets)
                {
                    var reply =
                        "HTTP/1.1 200 OK\r\n" +
                        "CACHE-CONTROL: max-age=1800\r\n" +
                        $"DATE: {DateTime.UtcNow:R}\r\n" +
                        "EXT:\r\n" +
                        $"LOCATION: http://{_localIp}:{_httpPort}/ssdp/device-desc.xml\r\n" +
                        "SERVER: Windows/10 UPnP/1.1 WinCast/1.1\r\n" +
                        $"ST: {target}\r\n" +
                        $"USN: uuid:{_deviceUuid}::{target}\r\n" +
                        "BOOTID.UPNP.ORG: 1\r\n\r\n";

                    var bytes = Encoding.ASCII.GetBytes(reply);
                    await _ssdpUdp.SendAsync(bytes, bytes.Length, res.RemoteEndPoint);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    private async Task HttpAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _httpListener is not null)
        {
            try
            {
                var client = await _httpListener.AcceptTcpClientAsync(ct);
                _ = HandleHttpClientAsync(client, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }
            catch { }
        }
    }

    private async Task HandleHttpClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            if (!LanSecurityFilter.IsPrivateLanAddress(remoteIp)) return;

            client.NoDelay = true;
            await using var stream = client.GetStream();

            var (method, path, headers, body) = await ReadHttpRequestAsync(stream, ct);
            if (string.IsNullOrEmpty(method)) return;

            // 1. UPnP + DIAL Device Description XML
            if (method == "GET" && path.Equals("/ssdp/device-desc.xml", StringComparison.OrdinalIgnoreCase))
            {
                var xml = BuildDeviceDescriptionXml();
                await WriteHttpAsync(stream, 200, "OK", "application/xml; charset=utf-8", xml,
                    extraHeaders: $"Application-URL: http://{_localIp}:{_httpPort}/apps/\r\n", ct);
                return;
            }

            // 2. DIAL: YouTube status / launch / stop
            if (path.Equals("/apps/YouTube", StringComparison.OrdinalIgnoreCase))
            {
                if (method == "GET")
                {
                    bool running = _activeYouTube is not null;
                    var xml = BuildYouTubeDialXml(running);
                    await WriteHttpAsync(stream, 200, "OK", "application/xml; charset=utf-8", xml,
                        extraHeaders: "Access-Control-Allow-Origin: *\r\n", ct);
                    return;
                }

                if (method == "POST")
                {
                    if (_isBusyBlocked() && _activeYouTube is null)
                    {
                        await WriteHttpAsync(stream, 503, "Service Unavailable", "text/plain", "Receptor ocupado", null, ct);
                        return;
                    }

                    var launchUrl = BuildYouTubeLaunchUrl(body);
                    _activeYouTube?.NotifyDisconnected();
                    var session = new DialYouTubeSession(launchUrl, _currentMode, () => _activeYouTube = null);
                    _activeYouTube = session;

                    _log($"[DIAL YouTube] Lanzando YouTube TV desde dispositivo LAN ({remoteIp})...");
                    SessionConnected?.Invoke(this, session);

                    await WriteHttpAsync(stream, 201, "Created", "text/plain", string.Empty,
                        extraHeaders: $"LOCATION: http://{_localIp}:{_httpPort}/apps/YouTube/run\r\nAccess-Control-Allow-Origin: *\r\n", ct);
                    return;
                }
            }

            if (method == "DELETE" && path.StartsWith("/apps/YouTube/", StringComparison.OrdinalIgnoreCase))
            {
                if (_activeYouTube is not null)
                {
                    var sid = _activeYouTube.SessionId;
                    _activeYouTube.NotifyDisconnected();
                    _activeYouTube = null;
                    SessionDisconnected?.Invoke(this, sid);
                }
                await WriteHttpAsync(stream, 200, "OK", "text/plain", string.Empty, null, ct);
                return;
            }

            // 3. DLNA SCPD XMLs
            if (method == "GET" && path.Equals("/dlna/avt/scpd.xml", StringComparison.OrdinalIgnoreCase))
            {
                await WriteHttpAsync(stream, 200, "OK", "text/xml; charset=utf-8", BuildAvtScpdXml(), null, ct);
                return;
            }

            if (method == "GET" && path.Equals("/dlna/rc/scpd.xml", StringComparison.OrdinalIgnoreCase))
            {
                await WriteHttpAsync(stream, 200, "OK", "text/xml; charset=utf-8", BuildRcScpdXml(), null, ct);
                return;
            }

            // 4. DLNA AVTransport SOAP Control
            if (method == "POST" && path.Equals("/dlna/avt/control", StringComparison.OrdinalIgnoreCase))
            {
                var action = headers.GetValueOrDefault("SOAPACTION", string.Empty);
                var soapResp = await HandleAvTransportSoapAsync(action, body);
                await WriteHttpAsync(stream, 200, "OK", "text/xml; charset=utf-8", soapResp, null, ct);
                return;
            }

            // 5. DLNA RenderingControl SOAP Control
            if (method == "POST" && path.Equals("/dlna/rc/control", StringComparison.OrdinalIgnoreCase))
            {
                var action = headers.GetValueOrDefault("SOAPACTION", string.Empty);
                var soapResp = await HandleRenderingControlSoapAsync(action, body);
                await WriteHttpAsync(stream, 200, "OK", "text/xml; charset=utf-8", soapResp, null, ct);
                return;
            }

            await WriteHttpAsync(stream, 404, "Not Found", "text/plain", "Not Found", null, ct);
        }
    }

    private async Task<string> HandleAvTransportSoapAsync(string soapAction, string body)
    {
        if (soapAction.Contains("SetAVTransportURI", StringComparison.OrdinalIgnoreCase))
        {
            var rawUri = ExtractXmlTag(body, "CurrentURI");
            var rawMeta = ExtractXmlTag(body, "CurrentURIMetaData");
            _pendingDlnaUri = WebUtility.HtmlDecode(rawUri).Trim();
            var decodedMeta = WebUtility.HtmlDecode(rawMeta);
            _pendingDlnaTitle = WebUtility.HtmlDecode(ExtractXmlTag(decodedMeta, "dc:title")).Trim();

            _log($"[DLNA] Medio recibido: {(_pendingDlnaTitle.Length > 0 ? _pendingDlnaTitle : _pendingDlnaUri)}");
            return WrapSoap("SetAVTransportURIResponse", "urn:schemas-upnp-org:service:AVTransport:1", string.Empty);
        }

        if (soapAction.Contains("#Play", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(_pendingDlnaUri) &&
                (_activeDlna is null || !_activeDlna.MediaUri.Equals(_pendingDlnaUri, StringComparison.Ordinal)))
            {
                if (_isBusyBlocked() && _activeDlna is null)
                {
                    _log("[DLNA] Reproducción rechazada: receptor bloqueado por sesión activa.");
                }
                else
                {
                    _activeDlna?.NotifyDisconnected();
                    var session = new DlnaMediaSession(_pendingDlnaUri, _pendingDlnaTitle, _currentMode, () => _activeDlna = null);
                    _activeDlna = session;
                    SessionConnected?.Invoke(this, session);
                }
            }
            else if (PlaybackControl is not null)
            {
                await PlaybackControl.PlayAsync();
            }

            return WrapSoap("PlayResponse", "urn:schemas-upnp-org:service:AVTransport:1", string.Empty);
        }

        if (soapAction.Contains("#Pause", StringComparison.OrdinalIgnoreCase))
        {
            if (PlaybackControl is not null) await PlaybackControl.PauseAsync();
            return WrapSoap("PauseResponse", "urn:schemas-upnp-org:service:AVTransport:1", string.Empty);
        }

        if (soapAction.Contains("#Stop", StringComparison.OrdinalIgnoreCase))
        {
            if (_activeDlna is not null)
            {
                var sid = _activeDlna.SessionId;
                _activeDlna.NotifyDisconnected();
                _activeDlna = null;
                SessionDisconnected?.Invoke(this, sid);
            }
            return WrapSoap("StopResponse", "urn:schemas-upnp-org:service:AVTransport:1", string.Empty);
        }

        if (soapAction.Contains("#Seek", StringComparison.OrdinalIgnoreCase))
        {
            var target = ExtractXmlTag(body, "Target");
            if (TimeSpan.TryParse(target, out var ts) && PlaybackControl is not null)
            {
                await PlaybackControl.SeekAsync(ts);
            }
            return WrapSoap("SeekResponse", "urn:schemas-upnp-org:service:AVTransport:1", string.Empty);
        }

        if (soapAction.Contains("GetTransportInfo", StringComparison.OrdinalIgnoreCase))
        {
            var state = PlaybackControl?.GetState().State ?? (_activeDlna is not null ? "PLAYING" : "STOPPED");
            return WrapSoap("GetTransportInfoResponse", "urn:schemas-upnp-org:service:AVTransport:1",
                $"<CurrentTransportState>{state}</CurrentTransportState><CurrentTransportStatus>OK</CurrentTransportStatus><CurrentSpeed>1</CurrentSpeed>");
        }

        if (soapAction.Contains("GetPositionInfo", StringComparison.OrdinalIgnoreCase))
        {
            var st = PlaybackControl?.GetState() ?? ("STOPPED", TimeSpan.Zero, TimeSpan.Zero, 1.0, false);
            var dur = FormatHms(st.Duration);
            var pos = FormatHms(st.Position);
            var uriEsc = WebUtility.HtmlEncode(_pendingDlnaUri);
            return WrapSoap("GetPositionInfoResponse", "urn:schemas-upnp-org:service:AVTransport:1",
                $"<Track>1</Track><TrackDuration>{dur}</TrackDuration><TrackMetaData></TrackMetaData><TrackURI>{uriEsc}</TrackURI><RelTime>{pos}</RelTime><AbsTime>{pos}</AbsTime><RelCount>2147483647</RelCount><AbsCount>2147483647</AbsCount>");
        }

        if (soapAction.Contains("GetMediaInfo", StringComparison.OrdinalIgnoreCase))
        {
            var st = PlaybackControl?.GetState() ?? ("STOPPED", TimeSpan.Zero, TimeSpan.Zero, 1.0, false);
            var dur = FormatHms(st.Duration);
            var uriEsc = WebUtility.HtmlEncode(_pendingDlnaUri);
            return WrapSoap("GetMediaInfoResponse", "urn:schemas-upnp-org:service:AVTransport:1",
                $"<NrTracks>1</NrTracks><MediaDuration>{dur}</MediaDuration><CurrentURI>{uriEsc}</CurrentURI><CurrentURIMetaData></CurrentURIMetaData><NextURI></NextURI><NextURIMetaData></NextURIMetaData><PlayMedium>NETWORK</PlayMedium><RecordMedium>NOT_IMPLEMENTED</RecordMedium><WriteStatus>NOT_IMPLEMENTED</WriteStatus>");
        }

        return WrapSoap("Response", "urn:schemas-upnp-org:service:AVTransport:1", string.Empty);
    }

    private async Task<string> HandleRenderingControlSoapAsync(string soapAction, string body)
    {
        if (soapAction.Contains("GetVolume", StringComparison.OrdinalIgnoreCase))
        {
            int vol = (int)Math.Round((PlaybackControl?.GetState().Volume ?? 1.0) * 100);
            return WrapSoap("GetVolumeResponse", "urn:schemas-upnp-org:service:RenderingControl:1", $"<CurrentVolume>{vol}</CurrentVolume>");
        }

        if (soapAction.Contains("SetVolume", StringComparison.OrdinalIgnoreCase))
        {
            if (int.TryParse(ExtractXmlTag(body, "DesiredVolume"), out int vol) && PlaybackControl is not null)
            {
                await PlaybackControl.SetVolumeAsync(Math.Clamp(vol / 100.0, 0.0, 1.0));
            }
            return WrapSoap("SetVolumeResponse", "urn:schemas-upnp-org:service:RenderingControl:1", string.Empty);
        }

        if (soapAction.Contains("GetMute", StringComparison.OrdinalIgnoreCase))
        {
            bool muted = PlaybackControl?.GetState().Muted ?? false;
            return WrapSoap("GetMuteResponse", "urn:schemas-upnp-org:service:RenderingControl:1", $"<CurrentMute>{(muted ? 1 : 0)}</CurrentMute>");
        }

        if (soapAction.Contains("SetMute", StringComparison.OrdinalIgnoreCase))
        {
            var val = ExtractXmlTag(body, "DesiredMute").Trim();
            bool mute = val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase);
            if (PlaybackControl is not null) await PlaybackControl.SetMuteAsync(mute);
            return WrapSoap("SetMuteResponse", "urn:schemas-upnp-org:service:RenderingControl:1", string.Empty);
        }

        return WrapSoap("Response", "urn:schemas-upnp-org:service:RenderingControl:1", string.Empty);
    }

    private static string BuildYouTubeLaunchUrl(string formBody)
    {
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(formBody))
        {
            foreach (var part in formBody.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                query[Uri.UnescapeDataString(kv[0])] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : string.Empty;
            }
        }

        var qp = new List<string>();
        if (query.TryGetValue("pairingCode", out var pairingCode) && !string.IsNullOrWhiteSpace(pairingCode))
            qp.Add($"pairingCode={Uri.EscapeDataString(pairingCode)}");
        if (query.TryGetValue("v", out var videoId) && !string.IsNullOrWhiteSpace(videoId))
            qp.Add($"v={Uri.EscapeDataString(videoId)}");
        if (query.TryGetValue("t", out var startSec) && !string.IsNullOrWhiteSpace(startSec))
            qp.Add($"t={Uri.EscapeDataString(startSec)}");
        if (query.TryGetValue("theme", out var theme) && !string.IsNullOrWhiteSpace(theme))
            qp.Add($"theme={Uri.EscapeDataString(theme)}");

        return qp.Count > 0
            ? $"https://www.youtube.com/tv?{string.Join("&", qp)}"
            : "https://www.youtube.com/tv";
    }

    private static string ExtractXmlTag(string xml, string tag)
    {
        if (string.IsNullOrEmpty(xml)) return string.Empty;
        var m = Regex.Match(xml, $@"<{Regex.Escape(tag)}[^>]*>(.*?)</{Regex.Escape(tag)}>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : string.Empty;
    }

    private static string FormatHms(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private static string WrapSoap(string responseTag, string serviceType, string innerXml) =>
        $"""<?xml version="1.0" encoding="utf-8"?><s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body><u:{responseTag} xmlns:u="{serviceType}">{innerXml}</u:{responseTag}></s:Body></s:Envelope>""";

    private string BuildDeviceDescriptionXml() => $"""
<?xml version="1.0" encoding="utf-8"?>
<root xmlns="urn:schemas-upnp-org:device-1-0">
  <specVersion><major>1</major><minor>0</minor></specVersion>
  <device>
    <deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>
    <friendlyName>{WebUtility.HtmlEncode(_friendlyName)}</friendlyName>
    <manufacturer>WinCast</manufacturer>
    <modelName>WinCast Smart TV</modelName>
    <UDN>uuid:{_deviceUuid}</UDN>
    <serviceList>
      <service>
        <serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType>
        <serviceId>urn:upnp-org:serviceId:AVTransport</serviceId>
        <controlURL>/dlna/avt/control</controlURL>
        <eventSubURL>/dlna/avt/event</eventSubURL>
        <SCPDURL>/dlna/avt/scpd.xml</SCPDURL>
      </service>
      <service>
        <serviceType>urn:schemas-upnp-org:service:RenderingControl:1</serviceType>
        <serviceId>urn:upnp-org:serviceId:RenderingControl</serviceId>
        <controlURL>/dlna/rc/control</controlURL>
        <eventSubURL>/dlna/rc/event</eventSubURL>
        <SCPDURL>/dlna/rc/scpd.xml</SCPDURL>
      </service>
    </serviceList>
  </device>
</root>
""";

    private static string BuildYouTubeDialXml(bool running) => $"""
<?xml version="1.0" encoding="UTF-8"?>
<service xmlns="urn:dial-multiscreen-org:schemas:dial" dialVer="2.1">
  <name>YouTube</name>
  <options allowStop="true"/>
  <state>{(running ? "running" : "stopped")}</state>
  {(running ? "<link rel=\"run\" href=\"run\"/>" : "")}
</service>
""";

    private static string BuildAvtScpdXml() => """
<?xml version="1.0" encoding="utf-8"?>
<scpd xmlns="urn:schemas-upnp-org:service-1-0">
  <specVersion><major>1</major><minor>0</minor></specVersion>
  <actionList>
    <action><name>SetAVTransportURI</name></action>
    <action><name>Play</name></action>
    <action><name>Pause</name></action>
    <action><name>Stop</name></action>
    <action><name>Seek</name></action>
    <action><name>GetTransportInfo</name></action>
    <action><name>GetPositionInfo</name></action>
    <action><name>GetMediaInfo</name></action>
  </actionList>
  <serviceStateTable />
</scpd>
""";

    private static string BuildRcScpdXml() => """
<?xml version="1.0" encoding="utf-8"?>
<scpd xmlns="urn:schemas-upnp-org:service-1-0">
  <specVersion><major>1</major><minor>0</minor></specVersion>
  <actionList>
    <action><name>GetVolume</name></action>
    <action><name>SetVolume</name></action>
    <action><name>GetMute</name></action>
    <action><name>SetMute</name></action>
  </actionList>
  <serviceStateTable />
</scpd>
""";

    private static async Task<(string Method, string Path, Dictionary<string, string> Headers, string Body)> ReadHttpRequestAsync(Stream stream, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var buf = new byte[16 * 1024];
        int total = 0;
        int headerEnd = -1;

        while (total < buf.Length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct);
            if (n == 0) break;
            total += n;
            var s = Encoding.UTF8.GetString(buf, 0, total);
            headerEnd = s.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0) return (string.Empty, string.Empty, headers, string.Empty);

        var headerText = Encoding.UTF8.GetString(buf, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return (string.Empty, string.Empty, headers, string.Empty);

        var parts = lines[0].Split(' ');
        if (parts.Length < 2) return (string.Empty, string.Empty, headers, string.Empty);

        var method = parts[0].ToUpperInvariant();
        var path = parts[1].Split('?')[0];

        for (int i = 1; i < lines.Length; i++)
        {
            int c = lines[i].IndexOf(':');
            if (c > 0) headers[lines[i][..c].Trim()] = lines[i][(c + 1)..].Trim();
        }

        int bodyStartByte = Encoding.UTF8.GetByteCount(headerText) + 4;
        int contentLength = headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var parsed) ? parsed : 0;

        using var ms = new MemoryStream();
        if (total > bodyStartByte)
        {
            ms.Write(buf, bodyStartByte, total - bodyStartByte);
        }

        while (ms.Length < contentLength && ms.Length < 256 * 1024)
        {
            int remaining = (int)Math.Min(buf.Length, contentLength - ms.Length);
            int n = await stream.ReadAsync(buf.AsMemory(0, remaining), ct);
            if (n == 0) break;
            ms.Write(buf, 0, n);
        }

        return (method, path, headers, Encoding.UTF8.GetString(ms.ToArray()));
    }

    private static async Task WriteHttpAsync(
        Stream stream,
        int statusCode,
        string reason,
        string contentType,
        string body,
        string? extraHeaders,
        CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var header =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            (extraHeaders ?? string.Empty) +
            "Connection: close\r\n\r\n";

        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct);
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes, ct);
        }
        await stream.FlushAsync(ct);
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;

        try { _ssdpUdp?.Close(); _ssdpUdp?.Dispose(); } catch { }
        _ssdpUdp = null;

        try { _httpListener?.Stop(); } catch { }
        _httpListener = null;

        _activeYouTube = null;
        _activeDlna = null;
    }

    public void Dispose() => Stop();
}
