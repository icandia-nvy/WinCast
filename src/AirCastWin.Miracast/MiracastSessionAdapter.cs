using AirCastWin.Core.Interfaces;
using AirCastWin.Core.Models;
using Windows.Media.Miracast;
using Windows.Media.Playback;

namespace AirCastWin.Miracast;

public sealed class MiracastSessionAdapter : ICastSession
{
    private readonly MiracastReceiverConnection _connection;
    private readonly Action<string> _log;
    private bool _disposed;

    public string SessionId { get; }
    public string DeviceName { get; }
    public ReceiverProtocol Protocol => ReceiverProtocol.Miracast;
    public bool SupportsInputControl => true;
    public InputControlState InputControlStatus { get; private set; } = InputControlState.NotRequestedByTransmitter;
    public string InputControlSummary { get; private set; } = "UIBC: Verificando...";
    public IMediaPlaybackSource? MediaSource { get; }
    public string? WebViewerUrl => null;
    public string? CustomUserAgent => null;
    public ReceptionMode CurrentMode { get; private set; }

    public event EventHandler<string>? Disconnected;

    public MiracastSessionAdapter(
        MiracastReceiverConnection connection,
        IMediaPlaybackSource mediaSource,
        ReceptionMode initialMode,
        Action<string> log)
    {
        _connection = connection;
        MediaSource = mediaSource;
        CurrentMode = initialMode;
        _log = log;

        SessionId = $"miracast-{connection.Transmitter.MacAddress}-{Guid.NewGuid():N}"[..24];
        DeviceName = string.IsNullOrWhiteSpace(connection.Transmitter.Name)
            ? $"Dispositivo Miracast ({connection.Transmitter.MacAddress})"
            : connection.Transmitter.Name;
    }

    internal MiracastReceiverConnection Connection => _connection;

    public Task ApplyReceptionModeAsync(ReceptionMode mode, CancellationToken ct = default)
    {
        CurrentMode = mode;
        if (_disposed) return Task.CompletedTask;

        try
        {
            bool enableInput = mode == ReceptionMode.VideoAudioAndInputControl;
            bool muteAudio = mode == ReceptionMode.VideoOnlyNoAudio;
            var inputDevices = _connection.InputDevices;

            bool kbRequested = false;
            bool gpRequested = false;

            if (inputDevices?.Keyboard is { } keyboard)
            {
                kbRequested = keyboard.IsRequestedByTransmitter;
                keyboard.TransmitInput = enableInput;
            }

            if (inputDevices?.GameController is { } gamepad)
            {
                gpRequested = gamepad.IsRequestedByTransmitter;
                gamepad.TransmitInput = enableInput;
            }

            if (!kbRequested && !gpRequested)
            {
                InputControlStatus = InputControlState.NotRequestedByTransmitter;
                InputControlSummary = "UIBC: No soportado por el móvil";
            }
            else if (!enableInput)
            {
                InputControlStatus = InputControlState.DisabledByUser;
                InputControlSummary = "UIBC: Pausado";
            }
            else
            {
                InputControlStatus = InputControlState.Active;
                InputControlSummary = (kbRequested, gpRequested) switch
                {
                    (true, true) => "UIBC: Teclado + Mando activos",
                    (true, false) => "UIBC: Teclado activo",
                    _ => "UIBC: Mando activo"
                };
            }

            if (_connection.StreamControl is { } streamControl)
            {
                streamControl.MuteAudio = muteAudio;
            }

            _log($"[Miracast] Modo aplicado a '{DeviceName}': {mode} ({InputControlSummary}, MuteAudio={muteAudio}).");
        }
        catch (Exception ex)
        {
            _log($"[Miracast] Aviso al cambiar modo en '{DeviceName}': {ex.Message}");
        }

        return Task.CompletedTask;
    }

    public Task DisconnectAsync()
    {
        if (!_disposed)
        {
            NotifyDisconnected();
            _ = Task.Run(() =>
            {
                try
                {
                    _connection.Disconnect(MiracastReceiverDisconnectReason.DisconnectedByUser);
                }
                catch
                {
                    // Ignorar si ya estaba desconectada
                }
            });
        }
        return Task.CompletedTask;
    }

    internal void NotifyDisconnected()
    {
        if (_disposed) return;
        _disposed = true;
        Disconnected?.Invoke(this, SessionId);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _connection.Dispose();
        }
        catch
        {
            // Ignorar errores al liberar WinRT
        }
    }
}
