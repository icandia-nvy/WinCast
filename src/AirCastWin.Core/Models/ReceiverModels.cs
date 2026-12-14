namespace AirCastWin.Core.Models;

public enum ProtocolSelection
{
    Dual = 0,
    MiracastOnly = 1,
    GoogleCastOnly = 2
}

public enum ReceiverProtocol
{
    Miracast,
    GoogleCast,
    WebRtcUniversal,
    DialYouTube,
    Dlna
}

public enum ReceptionMode
{
    /// <summary>Vídeo y audio con control remoto de entrada hacia el dispositivo (UIBC en Miracast).</summary>
    VideoAudioAndInputControl = 0,

    /// <summary>Solo visualización de pantalla y audio (sin reenviar ratón/teclado al dispositivo).</summary>
    VideoAndAudio = 1,

    /// <summary>Solo pantalla sin audio: muestra el vídeo pero silencia por completo el audio entrante.</summary>
    VideoOnlyNoAudio = 2,

    /// <summary>Solo audio: oculta el vídeo y muestra el panel compacto de audio.</summary>
    AudioOnly = 3
}

public enum InputControlState
{
    NotSupportedByProtocol,
    NotRequestedByTransmitter,
    DisabledByUser,
    Active
}

public sealed record ConnectionPolicy
{
    /// <summary>Aceptar conexiones entrantes automáticamente (estilo AirServer).</summary>
    public bool AutoAccept { get; init; } = true;

    /// <summary>Si ya hay un dispositivo conectado, rechazar nuevas conexiones entrantes.</summary>
    public bool BlockNewConnectionsWhenBusy { get; init; } = false;

    /// <summary>Solicitar aprobación manual en pantalla para dispositivos nuevos no recordados.</summary>
    public bool RequireApprovalForNewDevices { get; init; } = false;

    /// <summary>Solicitar PIN en pantalla (opcional).</summary>
    public bool RequirePin { get; init; } = false;
}

public sealed record PendingConnectionRequest(
    string DeviceId,
    string DeviceName,
    ReceiverProtocol Protocol);

public sealed record AudioOutputDevice(string Id, string Name, bool IsDefault = false)
{
    public override string ToString() => IsDefault ? $"{Name} (Predeterminado)" : Name;
}

public sealed record ReceiverStatus(
    ReceiverProtocol Protocol,
    bool IsRunning,
    bool IsSupported,
    string Summary,
    string? LocalUrl = null,
    byte[]? QrCodePng = null);
