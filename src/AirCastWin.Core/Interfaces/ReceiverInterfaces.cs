using AirCastWin.Core.Models;
using Windows.Media.Playback;

namespace AirCastWin.Core.Interfaces;

public interface ICastSession : IDisposable
{
    string SessionId { get; }
    string DeviceName { get; }
    ReceiverProtocol Protocol { get; }
    bool SupportsInputControl { get; }
    InputControlState InputControlStatus { get; }
    string InputControlSummary { get; }

    /// <summary>Fuente de medios nativa WinRT (Miracast o Cast RTP decodificado).</summary>
    IMediaPlaybackSource? MediaSource { get; }

    /// <summary>URL local o remota para visor WebView2 (puente QR WebRTC o YouTube TV DIAL).</summary>
    string? WebViewerUrl { get; }

    /// <summary>User-Agent personalizado para WebView2 (ej. Smart TV para youtube.com/tv).</summary>
    string? CustomUserAgent { get; }

    ReceptionMode CurrentMode { get; }

    event EventHandler<string>? Disconnected;

    Task ApplyReceptionModeAsync(ReceptionMode mode, CancellationToken ct = default);
    Task DisconnectAsync();
}

public interface IReceiverEngine : IAsyncDisposable
{
    ReceiverProtocol Protocol { get; }
    bool IsRunning { get; }
    int ActiveSessionCount { get; }

    event EventHandler<PendingConnectionRequest>? SessionConnecting;
    event EventHandler<ICastSession>? SessionConnected;
    event EventHandler<string>? SessionDisconnected;
    event EventHandler<ReceiverStatus>? StatusChanged;
    event EventHandler<string>? LogMessage;

    Func<PendingConnectionRequest, Task<bool>>? OnApprovalRequestedAsync { get; set; }

    Task<ReceiverStatus> StartAsync(
        string friendlyName,
        ConnectionPolicy policy,
        ReceptionMode initialMode,
        CancellationToken ct = default);

    Task StopAsync();
    void UpdatePolicy(ConnectionPolicy policy);
    Task ApplyReceptionModeAsync(ReceptionMode mode, CancellationToken ct = default);
}

public interface ICastAuthProvider
{
    bool HasProvisionedCertificate { get; }
    byte[]? SignDeviceAuthChallenge(byte[] challengeNonce);
    byte[]? GetClientAuthCertificateDer();
}
