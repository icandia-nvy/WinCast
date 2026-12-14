using System.Collections.Concurrent;
using AirCastWin.Core.Interfaces;
using AirCastWin.Core.Models;
using Windows.Media.Miracast;

namespace AirCastWin.Miracast;

public sealed class MiracastEngine : IReceiverEngine
{
    private MiracastReceiver? _receiver;
    private MiracastReceiverSession? _session;
    private ConnectionPolicy _policy = new();
    private ReceptionMode _currentMode = ReceptionMode.VideoAudioAndInputControl;

    private readonly ConcurrentDictionary<MiracastReceiverConnection, MiracastSessionAdapter> _sessions = new();
    private readonly ConcurrentDictionary<string, MiracastReceiverConnection> _pendingConnections = new();
    private readonly Func<int>? _globalActiveSessionCountProvider;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    public ReceiverProtocol Protocol => ReceiverProtocol.Miracast;
    public bool IsRunning { get; private set; }
    public int ActiveSessionCount => _sessions.Count;

    public event EventHandler<PendingConnectionRequest>? SessionConnecting;
    public event EventHandler<ICastSession>? SessionConnected;
    public Func<ICastSession, Task>? OnSessionAttachAsync { get; set; }
    public Func<PendingConnectionRequest, Task<bool>>? OnApprovalRequestedAsync { get; set; }
    public event EventHandler<string>? SessionDisconnected;
    public event EventHandler<ReceiverStatus>? StatusChanged;
    public event EventHandler<string>? LogMessage;

    public MiracastEngine(Func<int>? globalActiveSessionCountProvider = null)
    {
        _globalActiveSessionCountProvider = globalActiveSessionCountProvider;
    }

    public async Task<ReceiverStatus> StartAsync(
        string friendlyName,
        ConnectionPolicy policy,
        ReceptionMode initialMode,
        CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            return await StartInternalAsync(friendlyName, policy, initialMode, ct);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task<ReceiverStatus> StartInternalAsync(
        string friendlyName,
        ConnectionPolicy policy,
        ReceptionMode initialMode,
        CancellationToken ct)
    {
        await StopInternalAsync();

        _policy = policy;
        _currentMode = initialMode;

        try
        {
            _receiver = new MiracastReceiver();
            _receiver.StatusChanged += OnReceiverStatusChanged;
            var hwStatus = _receiver.GetStatus();

            if (hwStatus.WiFiStatus == MiracastReceiverWiFiStatus.MiracastNotSupported)
            {
                var unsupported = new ReceiverStatus(
                    ReceiverProtocol.Miracast,
                    false,
                    false,
                    "Adaptador Wi-Fi/GPU no soporta Miracast Sink.");
                StatusChanged?.Invoke(this, unsupported);
                return unsupported;
            }

            var settings = _receiver.GetDefaultSettings();
            settings.FriendlyName = string.IsNullOrWhiteSpace(friendlyName) ? Environment.MachineName : friendlyName;
            settings.ModelName = "WinCast Receiver";
            settings.ModelNumber = "1.0";
            settings.AuthorizationMethod = policy.RequirePin
                ? MiracastReceiverAuthorizationMethod.PinDisplayIfRequested
                : MiracastReceiverAuthorizationMethod.None;
            settings.RequireAuthorizationFromKnownTransmitters = policy.RequirePin;

            var updateResult = await _receiver.DisconnectAllAndApplySettingsAsync(settings);
            if (updateResult.Status != MiracastReceiverApplySettingsStatus.Success)
            {
                Log($"[Miracast] Aviso al aplicar ajustes: {updateResult.Status}");
            }

            _session = await _receiver.CreateSessionAsync(null);
            _session.AllowConnectionTakeover = !policy.BlockNewConnectionsWhenBusy;
            _session.MaxSimultaneousConnections = policy.BlockNewConnectionsWhenBusy ? 1 : 2;

            _session.ConnectionCreated += OnConnectionCreated;
            _session.MediaSourceCreated += OnMediaSourceCreated;
            _session.Disconnected += OnConnectionDisconnected;

            var startResult = await _session.StartAsync();
            if (startResult.Status != MiracastReceiverSessionStartStatus.Success)
            {
                var failed = new ReceiverStatus(
                    ReceiverProtocol.Miracast,
                    false,
                    true,
                    $"No se pudo iniciar Miracast: {startResult.Status}");
                Log($"[Miracast] Error al iniciar sesión: {startResult.Status} ({startResult.ExtendedError?.Message})");
                StatusChanged?.Invoke(this, failed);
                return failed;
            }

            IsRunning = true;
            var ready = new ReceiverStatus(
                ReceiverProtocol.Miracast,
                true,
                true,
                $"Miracast listo como \"{settings.FriendlyName}\" (Wi-Fi Direct / LAN)");
            Log($"[Miracast] Receptor iniciado como \"{settings.FriendlyName}\".");
            StatusChanged?.Invoke(this, ready);
            return ready;
        }
        catch (Exception ex)
        {
            IsRunning = false;
            var errorStatus = new ReceiverStatus(
                ReceiverProtocol.Miracast,
                false,
                false,
                $"Error Miracast: {ex.Message}");
            Log($"[Miracast] Excepción: {ex.Message}");
            StatusChanged?.Invoke(this, errorStatus);
            return errorStatus;
        }
    }

    public void UpdatePolicy(ConnectionPolicy policy)
    {
        _policy = policy;
        if (_session is null) return;

        try
        {
            _session.AllowConnectionTakeover = !policy.BlockNewConnectionsWhenBusy;
            _session.MaxSimultaneousConnections = policy.BlockNewConnectionsWhenBusy ? 1 : 2;
            Log($"[Miracast] Política actualizada: Bloquear si está ocupado = {policy.BlockNewConnectionsWhenBusy}.");
        }
        catch (Exception ex)
        {
            Log($"[Miracast] No se pudo actualizar la política en vivo: {ex.Message}");
        }
    }

    public async Task ApplyReceptionModeAsync(ReceptionMode mode, CancellationToken ct = default)
    {
        _currentMode = mode;
        foreach (var adapter in _sessions.Values)
        {
            await adapter.ApplyReceptionModeAsync(mode, ct);
        }
    }

    private void OnReceiverStatusChanged(MiracastReceiver sender, object args)
    {
        try
        {
            var status = sender.GetStatus();
            if (status.ListeningStatus != MiracastReceiverListeningStatus.Connected && !_sessions.IsEmpty)
            {
                Log($"[Miracast] Estado del receptor cambió a {status.ListeningStatus} -> cerrando sesión inmediatamente.");
                foreach (var kv in _sessions.ToArray())
                {
                    if (_sessions.TryRemove(kv.Key, out var adapter))
                    {
                        adapter.NotifyDisconnected();
                        SessionDisconnected?.Invoke(this, adapter.SessionId);
                    }
                }
            }
        }
        catch { }
    }

    private async void OnConnectionCreated(MiracastReceiverSession sender, MiracastReceiverConnectionCreatedEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var conn = args.Connection;
            var mac = conn.Transmitter?.MacAddress ?? Guid.NewGuid().ToString("N");
            var deviceName = string.IsNullOrWhiteSpace(conn.Transmitter?.Name)
                ? $"Dispositivo Miracast ({mac})"
                : conn.Transmitter.Name;

            int activeCount = _globalActiveSessionCountProvider?.Invoke() ?? _sessions.Count;
            if (_policy.BlockNewConnectionsWhenBusy && activeCount > 0)
            {
                Log($"[Miracast] Conexión de '{deviceName}' rechazada: el receptor ya tiene un dispositivo activo.");
                try { conn.Disconnect(MiracastReceiverDisconnectReason.DisconnectedByUser); } catch { }
                return;
            }

            var req = new PendingConnectionRequest(mac, deviceName, ReceiverProtocol.Miracast);

            if (_policy.RequireApprovalForNewDevices && OnApprovalRequestedAsync is not null)
            {
                bool approved = await OnApprovalRequestedAsync(req);
                if (!approved)
                {
                    Log($"[Miracast] Conexión de '{deviceName}' rechazada por el usuario.");
                    try { conn.Disconnect(MiracastReceiverDisconnectReason.DisconnectedByUser); } catch { }
                    return;
                }
            }

            // Mantener referencia fuerte a la conexión hasta que llegue MediaSourceCreated
            _pendingConnections[mac] = conn;
            SessionConnecting?.Invoke(this, req);

            if (!string.IsNullOrEmpty(args.Pin))
            {
                Log($"[Miracast] PIN de emparejamiento para '{deviceName}': {args.Pin}");
            }
            else
            {
                Log($"[Miracast] Conexión entrante aceptada de '{deviceName}' ({mac}). Negociando flujo A/V...");
            }
        }
        catch (Exception ex)
        {
            Log($"[Miracast] Error en ConnectionCreated: {ex.Message}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void OnMediaSourceCreated(MiracastReceiverSession sender, MiracastReceiverMediaSourceCreatedEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var conn = args.Connection;
            var mac = conn.Transmitter?.MacAddress ?? string.Empty;
            _pendingConnections.TryRemove(mac, out _);

            Log($"[Miracast] MediaSourceCreated recibido de '{conn.Transmitter?.Name}'. Adjuntando reproductor...");
            var adapter = new MiracastSessionAdapter(conn, args.MediaSource, _currentMode, Log);
            _sessions[conn] = adapter;

            await adapter.ApplyReceptionModeAsync(_currentMode);

            // IMPORTANTE: Esperar a que el MediaPlayer de la UI enlace MediaSource y llame a Play()
            // ANTES de completar el deferral, o Windows puede cancelar/detener la negociación RTSP.
            if (OnSessionAttachAsync is not null)
            {
                await OnSessionAttachAsync(adapter);
            }
            else
            {
                SessionConnected?.Invoke(this, adapter);
            }

            Log($"[Miracast] Flujo multimedia activo para '{adapter.DeviceName}'.");
        }
        catch (Exception ex)
        {
            Log($"[Miracast] Error al crear fuente de medios: {ex.Message}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnConnectionDisconnected(MiracastReceiverSession sender, MiracastReceiverDisconnectedEventArgs args)
    {
        var mac = args.Connection?.Transmitter?.MacAddress ?? string.Empty;
        _pendingConnections.TryRemove(mac, out _);

        if (args.Connection is not null && _sessions.TryRemove(args.Connection, out var adapter))
        {
            Log($"[Miracast] Dispositivo desconectado: '{adapter.DeviceName}'.");
            adapter.NotifyDisconnected();
            SessionDisconnected?.Invoke(this, adapter.SessionId);
        }
        else
        {
            Log($"[Miracast] Conexión pendiente desconectada ({args.Connection?.Transmitter?.Name ?? mac}).");
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopInternalAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private Task StopInternalAsync()
    {
        IsRunning = false;
        _pendingConnections.Clear();

        foreach (var kv in _sessions.ToArray())
        {
            if (_sessions.TryRemove(kv.Key, out var adapter))
            {
                adapter.NotifyDisconnected();
                adapter.Dispose();
            }
        }

        if (_session is not null)
        {
            try
            {
                _session.ConnectionCreated -= OnConnectionCreated;
                _session.MediaSourceCreated -= OnMediaSourceCreated;
                _session.Disconnected -= OnConnectionDisconnected;
                _session.Dispose();
            }
            catch
            {
                // Ignorar
            }
            _session = null;
        }

        if (_receiver is not null)
        {
            try { _receiver.StatusChanged -= OnReceiverStatusChanged; } catch { }
            _receiver = null;
        }

        StatusChanged?.Invoke(this, new ReceiverStatus(
            ReceiverProtocol.Miracast,
            false,
            true,
            "Miracast detenido."));

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private void Log(string msg) => LogMessage?.Invoke(this, msg);
}
