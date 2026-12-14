using AirCastWin.Core.Interfaces;
using AirCastWin.Core.Models;

namespace AirCastWin.GoogleCast;

public sealed class GoogleCastEngine : IReceiverEngine
{
    private readonly DefaultCastAuthProvider _authProvider;
    private readonly MdnsAdvertiser _mdns;
    private readonly CastV2TlsServer _tlsServer;
    private readonly UniversalWebRtcBridge _webRtcBridge;
    private readonly DialDlnaServer _dialDlnaServer;
    private readonly Func<int>? _globalActiveSessionCountProvider;

    private ConnectionPolicy _policy = new();
    private ReceptionMode _currentMode = ReceptionMode.VideoAndAudio;
    private string _friendlyName = Environment.MachineName;

    public ReceiverProtocol Protocol => ReceiverProtocol.GoogleCast;
    public bool IsRunning { get; private set; }
    public int ActiveSessionCount => (_webRtcBridge.HasActiveSession ? 1 : 0) + (_dialDlnaServer.HasActiveSession ? 1 : 0);

    public DlnaPlaybackControl? DlnaPlaybackControl
    {
        get => _dialDlnaServer.PlaybackControl;
        set => _dialDlnaServer.PlaybackControl = value;
    }

    public ICastSession CreateManualYouTubeSession() => _dialDlnaServer.CreateManualYouTubeSession();

    public event EventHandler<PendingConnectionRequest>? SessionConnecting;
    public event EventHandler<ICastSession>? SessionConnected;
    public event EventHandler<string>? SessionDisconnected;
    public event EventHandler<ReceiverStatus>? StatusChanged;
    public event EventHandler<string>? LogMessage;

    public Func<PendingConnectionRequest, Task<bool>>? OnApprovalRequestedAsync
    {
        get => _webRtcBridge.OnApprovalRequestedAsync;
        set => _webRtcBridge.OnApprovalRequestedAsync = value;
    }

    public GoogleCastEngine(
        Func<int>? globalActiveSessionCountProvider = null,
        string? castPfxPath = null,
        string? castPfxPassword = null)
    {
        _globalActiveSessionCountProvider = globalActiveSessionCountProvider;
        _authProvider = new DefaultCastAuthProvider(castPfxPath, castPfxPassword);
        _mdns = new MdnsAdvertiser(Log);
        _tlsServer = new CastV2TlsServer(_authProvider, IsBusyBlocked, Log);
        _webRtcBridge = new UniversalWebRtcBridge(IsBusyBlocked, Log);
        _dialDlnaServer = new DialDlnaServer(IsBusyBlocked, Log);

        _webRtcBridge.SessionConnecting += (_, r) => SessionConnecting?.Invoke(this, r);
        _webRtcBridge.SessionConnected += (_, s) => SessionConnected?.Invoke(this, s);
        _webRtcBridge.SessionDisconnected += (_, id) => SessionDisconnected?.Invoke(this, id);

        _dialDlnaServer.SessionConnected += (_, s) => SessionConnected?.Invoke(this, s);
        _dialDlnaServer.SessionDisconnected += (_, id) => SessionDisconnected?.Invoke(this, id);
    }

    private bool IsBusyBlocked()
    {
        if (!_policy.BlockNewConnectionsWhenBusy) return false;
        int totalActive = _globalActiveSessionCountProvider?.Invoke() ?? ActiveSessionCount;
        return totalActive > 0;
    }

    public Task<ReceiverStatus> StartAsync(
        string friendlyName,
        ConnectionPolicy policy,
        ReceptionMode initialMode,
        CancellationToken ct = default)
    {
        StopInternal();

        _friendlyName = string.IsNullOrWhiteSpace(friendlyName) ? Environment.MachineName : friendlyName;
        _policy = policy;
        _currentMode = initialMode;

        try
        {
            _tlsServer.Start(8009);
            _mdns.Start(_friendlyName, _tlsServer.Port, _currentMode);
            _webRtcBridge.UpdateRequireApproval(policy.RequireApprovalForNewDevices);
            _webRtcBridge.Start(_friendlyName, _currentMode, 8088);
            _dialDlnaServer.Start(_friendlyName, _currentMode, 8008);

            IsRunning = true;
            var status = new ReceiverStatus(
                ReceiverProtocol.GoogleCast,
                true,
                true,
                "YouTube TV (DIAL) + DLNA + QR HTTPS listos",
                _webRtcBridge.LocalUrl,
                _webRtcBridge.QrCodePng);

            StatusChanged?.Invoke(this, status);
            return Task.FromResult(status);
        }
        catch (Exception ex)
        {
            IsRunning = false;
            var err = new ReceiverStatus(
                ReceiverProtocol.GoogleCast,
                false,
                false,
                $"Error Google Cast: {ex.Message}");
            Log($"[GoogleCast] Error al iniciar: {ex.Message}");
            StatusChanged?.Invoke(this, err);
            return Task.FromResult(err);
        }
    }

    public void UpdatePolicy(ConnectionPolicy policy)
    {
        _policy = policy;
        _webRtcBridge.UpdateRequireApproval(policy.RequireApprovalForNewDevices);
        Log($"[GoogleCast] Política actualizada: Bloquear si está ocupado = {policy.BlockNewConnectionsWhenBusy}.");
    }

    public async Task ApplyReceptionModeAsync(ReceptionMode mode, CancellationToken ct = default)
    {
        _currentMode = mode;
        _dialDlnaServer.UpdateReceptionMode(mode);
        if (IsRunning)
        {
            // Re-anunciar mDNS con capacidad actualizada (ca=5 video+audio vs ca=4 solo audio)
            _mdns.Start(_friendlyName, _tlsServer.Port, mode);
            await _webRtcBridge.ApplyReceptionModeAsync(mode);
        }
    }

    public Task StopAsync()
    {
        StopInternal();
        StatusChanged?.Invoke(this, new ReceiverStatus(
            ReceiverProtocol.GoogleCast,
            false,
            true,
            "Google Cast detenido."));
        return Task.CompletedTask;
    }

    private void StopInternal()
    {
        IsRunning = false;
        _mdns.Stop();
        _tlsServer.Stop();
        _webRtcBridge.Stop();
        _dialDlnaServer.Stop();
    }

    public ValueTask DisposeAsync()
    {
        StopInternal();
        _mdns.Dispose();
        _tlsServer.Dispose();
        _webRtcBridge.Dispose();
        _dialDlnaServer.Dispose();
        return ValueTask.CompletedTask;
    }

    private void Log(string msg) => LogMessage?.Invoke(this, msg);
}
