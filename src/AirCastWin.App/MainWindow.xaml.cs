using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using AirCastWin.App.Services;
using AirCastWin.Core.Interfaces;
using AirCastWin.Core.Models;
using AirCastWin.GoogleCast;
using AirCastWin.Miracast;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using Windows.System;
using WinRT.Interop;

namespace AirCastWin.App;

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll")]
    private static extern int ShowCursor(bool bShow);

    private readonly MiracastEngine _miracastEngine;
    private readonly GoogleCastEngine _googleCastEngine;
    private readonly MediaPlayer _mediaPlayer;
    private readonly ScreenWakeLock _wakeLock = new();
    private readonly DispatcherTimer _sessionWatchdog = new();
    private readonly DispatcherTimer _hudHideTimer = new();
    private readonly UserSettings _settings;

    private AppWindow? _appWindow;
    private ICastSession? _activeSession;
    private TaskCompletionSource<bool>? _pendingApprovalTcs;
    private PendingConnectionRequest? _pendingApprovalRequest;

    private bool _isFullScreen;
    private bool _isCompactOverlay;
    private bool _isInitializing = true;
    private bool _isHudVisible;
    private bool _isDraggingGear;
    private bool _gearMovedDuringDrag;
    private Windows.Foundation.Point _gearDragStartPoint;
    private double _gearStartX;
    private double _gearStartY;
    private bool _hasPlayedFrames;
    private int _videoRotationAngle;
    private TimeSpan _lastPlaybackPosition = TimeSpan.Zero;
    private int _stalledSeconds;
    private readonly SemaphoreSlim _restartLock = new(1, 1);

    private readonly List<AudioOutputDevice> _audioDevices = new();
    private string? _selectedAudioDeviceId;
    private string? _defaultWebViewUserAgent;
    private List<DiagnosticItem> _lastDiagnostics = new();

    public MainWindow()
    {
        InitializeComponent();

        // Fondo nativo MicaAlt de Windows 11 (con respaldo seguro en Windows 10)
        try
        {
            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        }
        catch { }

        _settings = AppSettingsService.Load();
        _wakeLock.Acquire();

        _sessionWatchdog.Interval = TimeSpan.FromSeconds(1);
        _sessionWatchdog.Tick += SessionWatchdog_Tick;

        _hudHideTimer.Interval = TimeSpan.FromMilliseconds(4000);
        _hudHideTimer.Tick += HudHideTimer_Tick;

        _mediaPlayer = new MediaPlayer
        {
            RealTimePlayback = true,
            AutoPlay = true
        };
        _mediaPlayer.MediaOpened += (mp, args) =>
        {
            Trace("[MediaPlayer] MediaOpened -> invocando Play()");
            try { mp.Play(); } catch { }
            DispatcherQueue.TryEnqueue(() =>
            {
                try { _mediaPlayer.Play(); } catch { }
                LastLogText.Text = "Flujo de vídeo/audio abierto y reproduciendo.";
            });
        };
        _mediaPlayer.MediaEnded += (mp, args) =>
        {
            Trace("[MediaPlayer] MediaEnded -> desconexión rápida.");
            DispatcherQueue.TryEnqueue(() => { _ = ForceCloseActiveSessionAsync("El dispositivo finalizó la transmisión."); });
        };
        _mediaPlayer.MediaFailed += (mp, args) =>
        {
            Trace($"[MediaPlayer] MediaFailed: {args.Error} - {args.ErrorMessage} ({args.ExtendedErrorCode})");
            DispatcherQueue.TryEnqueue(() => { _ = ForceCloseActiveSessionAsync($"Flujo interrumpido ({args.Error})."); });
        };
        _mediaPlayer.PlaybackSession.PlaybackStateChanged += (ps, _) =>
        {
            Trace($"[MediaPlayer] State = {ps.PlaybackState}");
            if (ps.PlaybackState == MediaPlaybackState.Playing)
            {
                _hasPlayedFrames = true;
                _stalledSeconds = 0;
            }
        };
        MiracastPlayerElement.SetMediaPlayer(_mediaPlayer);

        _miracastEngine = new MiracastEngine(GetTotalActiveSessions);
        _miracastEngine.OnSessionAttachAsync = AttachSessionOnUiThreadAsync;
        _miracastEngine.OnApprovalRequestedAsync = RequestApprovalOnUiThreadAsync;

        _googleCastEngine = new GoogleCastEngine(GetTotalActiveSessions);
        _googleCastEngine.OnApprovalRequestedAsync = RequestApprovalOnUiThreadAsync;
        _googleCastEngine.DlnaPlaybackControl = new DlnaPlaybackControl(
            PlayAsync: () => RunOnUiAsync(() => _mediaPlayer.Play()),
            PauseAsync: () => RunOnUiAsync(() => _mediaPlayer.Pause()),
            SeekAsync: pos => RunOnUiAsync(() => _mediaPlayer.PlaybackSession.Position = pos),
            SetVolumeAsync: vol => RunOnUiAsync(() => _mediaPlayer.Volume = vol),
            SetMuteAsync: mute => RunOnUiAsync(() => _mediaPlayer.IsMuted = mute),
            GetState: () =>
            {
                var ps = _mediaPlayer.PlaybackSession;
                string st = ps.PlaybackState switch
                {
                    MediaPlaybackState.Playing => "PLAYING",
                    MediaPlaybackState.Paused => "PAUSED_PLAYBACK",
                    MediaPlaybackState.Buffering or MediaPlaybackState.Opening => "TRANSITIONING",
                    _ => "STOPPED"
                };
                return (st, ps.Position, ps.NaturalDuration, _mediaPlayer.Volume, _mediaPlayer.IsMuted);
            });

        WireEngineEvents(_miracastEngine);
        WireEngineEvents(_googleCastEngine);

        InitializeAppWindow();
        ApplySavedSettingsToUi();

        this.Closed += MainWindow_Closed;
        _isInitializing = false;

        _ = InitializeAsync();
    }

    private void ApplySavedSettingsToUi()
    {
        FriendlyNameBox.Text = _settings.FriendlyName;
        ReceiverNameHero.Text = _settings.FriendlyName;
        MiracastCardToggle.IsOn = _settings.EnableMiracast;
        BlockBusyToggle.IsOn = _settings.BlockNewConnectionsWhenBusy;
        RequireApprovalToggle.IsOn = _settings.RequireApprovalForNewDevices;
        ModeCombo.SelectedIndex = Math.Clamp((int)_settings.ReceptionMode, 0, 3);
        _selectedAudioDeviceId = _settings.SelectedAudioDeviceId;
    }

    private void SaveCurrentSettings()
    {
        _settings.FriendlyName = string.IsNullOrWhiteSpace(FriendlyNameBox.Text)
            ? Environment.MachineName
            : FriendlyNameBox.Text.Trim();
        _settings.EnableMiracast = MiracastCardToggle.IsOn;
        _settings.ReceptionMode = CurrentMode;
        _settings.SelectedAudioDeviceId = _selectedAudioDeviceId ?? string.Empty;
        _settings.BlockNewConnectionsWhenBusy = BlockBusyToggle.IsOn;
        _settings.RequireApprovalForNewDevices = RequireApprovalToggle.IsOn;
        AppSettingsService.Save(_settings);
    }

    private Task RunOnUiAsync(Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            try { action(); tcs.TrySetResult(); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }))
        {
            tcs.TrySetResult();
        }
        return tcs.Task;
    }

    private int GetTotalActiveSessions() => _activeSession is null ? 0 : 1;

    private void InitializeAppWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.Title = "WinCast";
        _appWindow.Resize(new Windows.Graphics.SizeInt32(1140, 720));

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        if (_appWindow.TitleBar is { } tb)
        {
            tb.ButtonBackgroundColor = Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Colors.Transparent;
            tb.ButtonForegroundColor = ColorHelper.FromArgb(255, 203, 213, 225);
            tb.ButtonHoverBackgroundColor = ColorHelper.FromArgb(255, 30, 41, 59);
            tb.ButtonHoverForegroundColor = Colors.White;
        }
    }

    private static void Trace(string msg)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "wincast-trace.log");
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}\n");
        }
        catch { }
    }

    private async Task InitializeAsync()
    {
        Trace("InitializeAsync start");
        var audioTask = LoadAudioOutputDevicesAsync();
        var enginesTask = RestartSelectedEnginesAsync();
        var fwTask = CheckFirewallBannerAsync();
        await Task.WhenAll(audioTask, enginesTask, fwTask);
        Trace("InitializeAsync completed");
    }

    private async Task CheckFirewallBannerAsync()
    {
        bool ok = await FirewallHelper.AreRulesConfiguredAsync();
        DispatcherQueue.TryEnqueue(() =>
        {
            FirewallFixButton.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
        });
    }

    private void WireEngineEvents(IReceiverEngine engine)
    {
        engine.StatusChanged += (_, status) => DispatcherQueue.TryEnqueue(() => UpdateStatusCard(status));
        engine.LogMessage += (_, msg) =>
        {
            Trace(msg);
            DispatcherQueue.TryEnqueue(() => LastLogText.Text = msg);
        };
        engine.SessionConnecting += (_, req) => DispatcherQueue.TryEnqueue(() => ShowConnectingOverlay(req));
        engine.SessionConnected += (_, session) => DispatcherQueue.TryEnqueue(() => _ = OnSessionConnectedAsync(session));
        engine.SessionDisconnected += (_, sessionId) => DispatcherQueue.TryEnqueue(() => OnSessionDisconnected(sessionId));
    }

    private void ShowConnectingOverlay(PendingConnectionRequest req)
    {
        if (_activeSession is not null) return;
        ConnectingDeviceTitle.Text = $"Conectando con {req.DeviceName}...";
        ConnectingSpinner.IsActive = true;
        ConnectingOverlay.Visibility = Visibility.Visible;
    }

    private void HideConnectingOverlay()
    {
        ConnectingSpinner.IsActive = false;
        ConnectingOverlay.Visibility = Visibility.Collapsed;
    }

    private Task<bool> RequestApprovalOnUiThreadAsync(PendingConnectionRequest req)
    {
        if (_settings.TrustedDeviceIds.Contains(req.DeviceId, StringComparer.OrdinalIgnoreCase))
        {
            return Task.FromResult(true);
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        DispatcherQueue.TryEnqueue(() =>
        {
            _pendingApprovalTcs?.TrySetResult(false);
            _pendingApprovalTcs = tcs;
            _pendingApprovalRequest = req;

            string proto = req.Protocol == ReceiverProtocol.Miracast ? "Miracast" : "Cast QR";
            ApprovalDeviceText.Text = $"{req.DeviceName} ({proto}) quiere proyectar en esta pantalla.";
            ApprovalOverlay.Visibility = Visibility.Visible;
        });

        return tcs.Task;
    }

    private void ApproveConnectionButton_Click(object sender, RoutedEventArgs e)
    {
        ApprovalOverlay.Visibility = Visibility.Collapsed;
        if (_pendingApprovalRequest is not null &&
            !_settings.TrustedDeviceIds.Contains(_pendingApprovalRequest.DeviceId, StringComparer.OrdinalIgnoreCase))
        {
            _settings.TrustedDeviceIds.Add(_pendingApprovalRequest.DeviceId);
            SaveCurrentSettings();
        }
        _pendingApprovalTcs?.TrySetResult(true);
        _pendingApprovalTcs = null;
        _pendingApprovalRequest = null;
    }

    private void DenyConnectionButton_Click(object sender, RoutedEventArgs e)
    {
        ApprovalOverlay.Visibility = Visibility.Collapsed;
        _pendingApprovalTcs?.TrySetResult(false);
        _pendingApprovalTcs = null;
        _pendingApprovalRequest = null;
    }

    private Task AttachSessionOnUiThreadAsync(ICastSession session)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool enqueued = DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await OnSessionConnectedAsync(session);
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                Trace($"AttachSessionOnUiThreadAsync error: {ex}");
                tcs.TrySetException(ex);
            }
        });

        if (!enqueued) tcs.TrySetResult();
        return tcs.Task;
    }

    private async Task LoadAudioOutputDevicesAsync()
    {
        try
        {
            _audioDevices.Clear();
            string defaultId = MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default);
            var devices = await DeviceInformation.FindAllAsync(MediaDevice.GetAudioRenderSelector());

            _audioDevices.Add(new AudioOutputDevice(string.Empty, "Salida predeterminada de Windows", true));
            foreach (var dev in devices)
            {
                _audioDevices.Add(new AudioOutputDevice(dev.Id, dev.Name, dev.Id == defaultId));
            }

            AudioOutputCombo.ItemsSource = _audioDevices;

            int savedIndex = 0;
            if (!string.IsNullOrWhiteSpace(_selectedAudioDeviceId))
            {
                int idx = _audioDevices.FindIndex(d => d.Id == _selectedAudioDeviceId);
                if (idx >= 0) savedIndex = idx;
            }
            AudioOutputCombo.SelectedIndex = savedIndex;
        }
        catch (Exception ex)
        {
            LastLogText.Text = $"Aviso enumerando dispositivos de audio: {ex.Message}";
        }
    }

    private ConnectionPolicy CurrentPolicy => new()
    {
        AutoAccept = true,
        BlockNewConnectionsWhenBusy = BlockBusyToggle.IsOn,
        RequireApprovalForNewDevices = RequireApprovalToggle.IsOn,
        RequirePin = false
    };

    private ReceptionMode CurrentMode => ModeCombo.SelectedIndex switch
    {
        0 => ReceptionMode.VideoAudioAndInputControl,
        1 => ReceptionMode.VideoAndAudio,
        2 => ReceptionMode.VideoOnlyNoAudio,
        3 => ReceptionMode.AudioOnly,
        _ => ReceptionMode.VideoAudioAndInputControl
    };

    private void SetCardLoading(bool miracastLoading)
    {
        MiracastSpinner.IsActive = miracastLoading;
        MiracastSpinner.Visibility = miracastLoading ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RestartSelectedEnginesAsync()
    {
        await _restartLock.WaitAsync();
        try
        {
            var name = string.IsNullOrWhiteSpace(FriendlyNameBox.Text)
                ? Environment.MachineName
                : FriendlyNameBox.Text.Trim();

            ReceiverNameHero.Text = name;

            bool enableMiracast = MiracastCardToggle.IsOn;
            var policy = CurrentPolicy;
            var mode = CurrentMode;

            SetCardLoading(enableMiracast);

            var tasks = new List<Task>
            {
                Task.Run(async () =>
                {
                    Trace("Starting YouTube DIAL service...");
                    var st = await _googleCastEngine.StartAsync(name, policy, mode);
                    Trace($"YouTube DIAL status: running={st.IsRunning} summary={st.Summary}");
                })
            };

            if (enableMiracast)
            {
                tasks.Add(Task.Run(async () =>
                {
                    Trace("Starting MiracastEngine...");
                    var st = await _miracastEngine.StartAsync(name, policy, mode);
                    Trace($"MiracastEngine status: running={st.IsRunning} summary={st.Summary}");
                }));
            }
            else
            {
                tasks.Add(_miracastEngine.StopAsync());
            }

            await Task.WhenAll(tasks);
            SetCardLoading(false);
        }
        finally
        {
            _restartLock.Release();
        }
    }

    private void UpdateStatusCard(ReceiverStatus status)
    {
        var dotBrush = new SolidColorBrush(status.IsRunning
            ? ColorHelper.FromArgb(255, 34, 197, 94)
            : status.IsSupported
                ? ColorHelper.FromArgb(255, 100, 116, 139)
                : ColorHelper.FromArgb(255, 239, 68, 68));

        var activeBorder = new SolidColorBrush(ColorHelper.FromArgb(255, 35, 60, 94));
        var idleBorder = new SolidColorBrush(ColorHelper.FromArgb(255, 31, 45, 69));

        if (status.Protocol == ReceiverProtocol.Miracast)
        {
            MiracastDot.Fill = dotBrush;
            MiracastStatusText.Text = status.Summary;
            MiracastCard.BorderBrush = status.IsRunning ? activeBorder : idleBorder;
        }
        else
        {
            YouTubeDot.Fill = dotBrush;
            YouTubeStatusText.Text = status.IsRunning
                ? "Visible en botón Cast de YouTube • Clic para abrir Código TV"
                : status.Summary;
            YouTubeCard.BorderBrush = status.IsRunning ? activeBorder : idleBorder;
        }
    }

    private async Task OnSessionConnectedAsync(ICastSession session)
    {
        HideConnectingOverlay();

        if (CurrentPolicy.BlockNewConnectionsWhenBusy && _activeSession is not null)
        {
            LastLogText.Text = $"Sesión entrante de '{session.DeviceName}' bloqueada (receptor ocupado).";
            await session.DisconnectAsync();
            return;
        }

        if (_activeSession is not null)
        {
            await _activeSession.DisconnectAsync();
        }

        _activeSession = session;
        _videoRotationAngle = 0;
        VideoRotateTransform.Angle = 0;

        ActiveDeviceLabel.Text = session.DeviceName;
        AudioOnlyDeviceText.Text = session.DeviceName;
        HeaderStateBadge.Text = $"Conectado • {session.DeviceName}";
        ActiveProtocolBadge.Text = session.Protocol switch
        {
            ReceiverProtocol.Miracast => "Miracast",
            ReceiverProtocol.DialYouTube => "YouTube TV",
            ReceiverProtocol.Dlna => "DLNA",
            ReceiverProtocol.GoogleCast => "Google Cast",
            _ => "Cast QR"
        };

        UpdateUibcBadge(session);

        IdleStage.Visibility = Visibility.Collapsed;
        ActiveStage.Visibility = Visibility.Visible;

        if (session.MediaSource is not null)
        {
            UniversalWebViewer.Visibility = Visibility.Collapsed;
            MiracastPlayerElement.Visibility = Visibility.Visible;
            await ApplySelectedAudioDeviceAsync();
            _hasPlayedFrames = false;
            _stalledSeconds = 0;
            _lastPlaybackPosition = TimeSpan.Zero;
            _mediaPlayer.AutoPlay = true;
            _mediaPlayer.RealTimePlayback = true;
            _mediaPlayer.IsMuted = CurrentMode == ReceptionMode.VideoOnlyNoAudio;
            _mediaPlayer.Source = session.MediaSource;
            _mediaPlayer.Play();
            if (session.Protocol == ReceiverProtocol.Miracast)
            {
                _sessionWatchdog.Start();
            }
        }
        else if (!string.IsNullOrWhiteSpace(session.WebViewerUrl))
        {
            MiracastPlayerElement.Visibility = Visibility.Collapsed;
            UniversalWebViewer.Visibility = Visibility.Visible;
            await UniversalWebViewer.EnsureCoreWebView2Async();
            _defaultWebViewUserAgent ??= UniversalWebViewer.CoreWebView2.Settings.UserAgent;
            UniversalWebViewer.CoreWebView2.Settings.UserAgent = session.CustomUserAgent ?? _defaultWebViewUserAgent;
            UniversalWebViewer.Source = new Uri(session.WebViewerUrl);
        }

        ApplyActiveStageVisualMode(CurrentMode);
        // Siempre inicia compacto (solo icono de tuerca flotante visible hasta que el usuario haga clic)
        FloatingGearHandle.Visibility = Visibility.Visible;
        HideHud();
        LastLogText.Text = $"Conectado a '{session.DeviceName}' ({ActiveProtocolBadge.Text}) — {session.InputControlSummary}";
    }

    private void UpdateUibcBadge(ICastSession session)
    {
        UibcBadgeText.Text = session.InputControlSummary;

        switch (session.InputControlStatus)
        {
            case InputControlState.Active:
                UibcBadgeBorder.Background = new SolidColorBrush(ColorHelper.FromArgb(255, 16, 42, 30));
                UibcBadgeText.Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 74, 222, 128));
                break;
            case InputControlState.DisabledByUser:
                UibcBadgeBorder.Background = new SolidColorBrush(ColorHelper.FromArgb(255, 42, 33, 16));
                UibcBadgeText.Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 251, 191, 36));
                break;
            default:
                UibcBadgeBorder.Background = new SolidColorBrush(ColorHelper.FromArgb(255, 23, 32, 48));
                UibcBadgeText.Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 203, 213, 225));
                break;
        }
    }

    private void ShowHudTemporarily()
    {
        _isHudVisible = true;
        ActiveHud.Visibility = Visibility.Visible;
        FloatingGearHandle.Visibility = Visibility.Visible;
        _hudHideTimer.Stop();
    }

    private void HideHud()
    {
        _hudHideTimer.Stop();
        _isHudVisible = false;
        ActiveHud.Visibility = Visibility.Collapsed;
        FloatingGearHandle.Visibility = _activeSession is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleHud()
    {
        if (_activeSession is null) return;
        if (_isHudVisible) HideHud();
        else ShowHudTemporarily();
    }

    private void CollapseHudButton_Click(object sender, RoutedEventArgs e) => HideHud();

    private void FloatingGear_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        FloatingGearHandle.Opacity = 1.0;
    }

    private void FloatingGear_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingGear) FloatingGearHandle.Opacity = 0.65;
    }

    private void FloatingGear_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isDraggingGear = true;
        _gearMovedDuringDrag = false;
        _gearDragStartPoint = e.GetCurrentPoint(ActiveStage).Position;
        _gearStartX = FloatingGearTransform.X;
        _gearStartY = FloatingGearTransform.Y;
        FloatingGearHandle.CapturePointer(e.Pointer);
        FloatingGearHandle.Opacity = 1.0;
        e.Handled = true;
    }

    private void FloatingGear_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingGear) return;
        var current = e.GetCurrentPoint(ActiveStage).Position;
        double dx = current.X - _gearDragStartPoint.X;
        double dy = current.Y - _gearDragStartPoint.Y;

        if (!_gearMovedDuringDrag && (Math.Abs(dx) > 5 || Math.Abs(dy) > 5))
        {
            _gearMovedDuringDrag = true;
        }

        if (_gearMovedDuringDrag)
        {
            double maxLeft = -(ActiveStage.ActualWidth - FloatingGearHandle.Width - 32);
            double maxDown = ActiveStage.ActualHeight - FloatingGearHandle.Height - 32;
            FloatingGearTransform.X = Math.Clamp(_gearStartX + dx, Math.Min(0, maxLeft), 0);
            FloatingGearTransform.Y = Math.Clamp(_gearStartY + dy, 0, Math.Max(0, maxDown));
        }
        e.Handled = true;
    }

    private void FloatingGear_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingGear) return;
        _isDraggingGear = false;
        FloatingGearHandle.ReleasePointerCapture(e.Pointer);

        if (!_gearMovedDuringDrag)
        {
            ToggleHud();
        }
        e.Handled = true;
    }

    private void HudHideTimer_Tick(object? sender, object e)
    {
        _hudHideTimer.Stop();
    }

    private void RestoreCursor() { }

    private void ActiveStage_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (_activeSession is null || !_isHudVisible) return;
        if (e.OriginalSource is DependencyObject dep &&
            (IsInsideElement(dep, ActiveHud) || IsInsideElement(dep, FloatingGearHandle))) return;
        HideHud();
    }

    private static bool IsInsideElement(DependencyObject? element, DependencyObject target)
    {
        while (element is not null)
        {
            if (ReferenceEquals(element, target)) return true;
            element = VisualTreeHelper.GetParent(element);
        }
        return false;
    }

    private void ActiveStage_PointerMoved(object sender, PointerRoutedEventArgs e) { }

    private void ActiveStage_PointerExited(object sender, PointerRoutedEventArgs e) { }

    private void SessionWatchdog_Tick(object? sender, object e)
    {
        if (_activeSession is null || _activeSession.MediaSource is null)
        {
            _sessionWatchdog.Stop();
            return;
        }

        var ps = _mediaPlayer.PlaybackSession;
        var state = ps.PlaybackState;
        var pos = ps.Position;

        if (state == MediaPlaybackState.Playing && pos > _lastPlaybackPosition)
        {
            _hasPlayedFrames = true;
            _lastPlaybackPosition = pos;
            _stalledSeconds = 0;
            return;
        }

        if (_hasPlayedFrames)
        {
            _stalledSeconds++;
            if (state == MediaPlaybackState.None || _stalledSeconds >= 3)
            {
                Trace($"[Watchdog] Flujo detenido (state={state}, stalled={_stalledSeconds}s). Cerrando sesión...");
                _ = ForceCloseActiveSessionAsync("Dispositivo desconectado (detección rápida).");
            }
        }
    }

    private Task ForceCloseActiveSessionAsync(string reason)
    {
        var session = _activeSession;
        if (session is null) return Task.CompletedTask;

        var sid = session.SessionId;
        OnSessionDisconnected(sid, reason);

        _ = Task.Run(async () =>
        {
            try { await session.DisconnectAsync(); } catch { }
        });

        return Task.CompletedTask;
    }

    private void OnSessionDisconnected(string sessionId, string? reason = null)
    {
        HideConnectingOverlay();
        if (_activeSession is null || _activeSession.SessionId != sessionId) return;

        _sessionWatchdog.Stop();
        _hudHideTimer.Stop();
        RestoreCursor();
        _hasPlayedFrames = false;
        _stalledSeconds = 0;

        _mediaPlayer.Source = null;
        if (UniversalWebViewer.CoreWebView2 is not null)
        {
            UniversalWebViewer.Source = new Uri("about:blank");
        }

        _activeSession = null;
        HeaderStateBadge.Text = "En espera";
        ActiveStage.Visibility = Visibility.Collapsed;
        FloatingGearHandle.Visibility = Visibility.Collapsed;
        ActiveHud.Visibility = Visibility.Collapsed;
        AudioOnlyOverlay.Visibility = Visibility.Collapsed;
        MutedBadgeBorder.Visibility = Visibility.Collapsed;
        IdleStage.Visibility = Visibility.Visible;
        LastLogText.Text = reason ?? "Dispositivo desconectado. Esperando nueva conexión...";
    }

    private void ApplyActiveStageVisualMode(ReceptionMode mode)
    {
        if (_activeSession is null) return;

        bool audioOnly = mode == ReceptionMode.AudioOnly;
        bool muteAudio = mode == ReceptionMode.VideoOnlyNoAudio;

        AudioOnlyOverlay.Visibility = audioOnly ? Visibility.Visible : Visibility.Collapsed;
        MutedBadgeBorder.Visibility = muteAudio ? Visibility.Visible : Visibility.Collapsed;
        QuickMuteIcon.Glyph = muteAudio ? "\uE74F" : "\uE767";

        if (_activeSession.MediaSource is not null)
        {
            _mediaPlayer.IsMuted = muteAudio;
            MiracastPlayerElement.Visibility = audioOnly ? Visibility.Collapsed : Visibility.Visible;
        }

        UpdateUibcBadge(_activeSession);
    }

    private async Task ApplySelectedAudioDeviceAsync()
    {
        if (string.IsNullOrWhiteSpace(_selectedAudioDeviceId))
        {
            _mediaPlayer.AudioDevice = null;
            return;
        }

        try
        {
            var dev = await DeviceInformation.CreateFromIdAsync(_selectedAudioDeviceId);
            _mediaPlayer.AudioDevice = dev;
        }
        catch (Exception ex)
        {
            LastLogText.Text = $"No se pudo asignar la salida de audio: {ex.Message}";
        }
    }

    private void ToggleFullScreen(bool? forceState = null)
    {
        if (_appWindow is null) return;

        bool target = forceState ?? !_isFullScreen;
        if (target == _isFullScreen) return;

        _isFullScreen = target;
        if (_isFullScreen) _isCompactOverlay = false;

        _appWindow.SetPresenter(_isFullScreen
            ? AppWindowPresenterKind.FullScreen
            : AppWindowPresenterKind.Overlapped);

        TopToolbar.Visibility = _isFullScreen ? Visibility.Collapsed : Visibility.Visible;
        BottomStatusBar.Visibility = _isFullScreen ? Visibility.Collapsed : Visibility.Visible;
        HudExitFsButton.Visibility = _isFullScreen ? Visibility.Visible : Visibility.Collapsed;

        FullScreenIcon.Glyph = _isFullScreen ? "\uE73F" : "\uE740";
        FullScreenLabel.Text = _isFullScreen ? "Salir" : "F11";

        if (_isFullScreen)
        {
            HideHud();
        }
    }

    private void ToggleCompactOverlay()
    {
        if (_appWindow is null) return;

        _isCompactOverlay = !_isCompactOverlay;
        if (_isCompactOverlay)
        {
            _isFullScreen = false;
            _appWindow.SetPresenter(AppWindowPresenterKind.CompactOverlay);
            TopToolbar.Visibility = Visibility.Collapsed;
            BottomStatusBar.Visibility = Visibility.Collapsed;
            HudExitFsButton.Visibility = Visibility.Collapsed;
            HideHud();
        }
        else
        {
            _appWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            TopToolbar.Visibility = Visibility.Visible;
            BottomStatusBar.Visibility = Visibility.Visible;
            RestoreCursor();
        }
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 880;
        DiagnosticTopLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        SettingsLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        PipTopLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.F11)
        {
            ToggleFullScreen();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            if (_isFullScreen)
            {
                ToggleFullScreen(false);
                e.Handled = true;
            }
            else if (_isCompactOverlay)
            {
                ToggleCompactOverlay();
                e.Handled = true;
            }
        }
        else if (e.Key == VirtualKey.P &&
                 (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0)
        {
            ToggleCompactOverlay();
            e.Handled = true;
        }
    }

    private void StageArea_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_activeSession is null) return;
        if (e.OriginalSource is DependencyObject dep &&
            (IsInsideElement(dep, FloatingGearHandle) || IsInsideElement(dep, ActiveHud))) return;
        ToggleFullScreen();
    }

    private void FullScreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();
    private void PipButton_Click(object sender, RoutedEventArgs e) => ToggleCompactOverlay();

    private void RotateVideoButton_Click(object sender, RoutedEventArgs e)
    {
        _videoRotationAngle = (_videoRotationAngle + 90) % 360;
        VideoRotateTransform.Angle = _videoRotationAngle;
        ShowHudTemporarily();
    }

    private void ToggleStretchButton_Click(object sender, RoutedEventArgs e)
    {
        bool isUniform = MiracastPlayerElement.Stretch == Stretch.Uniform;
        MiracastPlayerElement.Stretch = isUniform ? Stretch.UniformToFill : Stretch.Uniform;
        StretchIcon.Glyph = isUniform ? "\uE73F" : "\uE9A6";
        ShowHudTemporarily();
    }

    private void QuickMuteButton_Click(object sender, RoutedEventArgs e)
    {
        ModeCombo.SelectedIndex = CurrentMode == ReceptionMode.VideoOnlyNoAudio ? 1 : 2;
        ShowHudTemporarily();
    }

    private void ProtocolCard_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border border)
        {
            border.Background = new SolidColorBrush(ColorHelper.FromArgb(235, 22, 33, 52));
            border.BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(140, 56, 189, 248));
        }
    }

    private void ProtocolCard_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border border)
        {
            border.Background = new SolidColorBrush(ColorHelper.FromArgb(217, 15, 22, 36));
            border.BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(255, 35, 60, 94));
        }
    }

    private void MiracastCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement fe && IsInsideToggleSwitch(fe)) return;
        MiracastCardToggle.IsOn = !MiracastCardToggle.IsOn;
    }

    private async void DiagnosticButton_Click(object sender, RoutedEventArgs e)
    {
        DiagnosticOverlay.Visibility = Visibility.Visible;
        await RunDiagnosticsToUiAsync();
    }

    private async void RefreshDiagnosticButton_Click(object sender, RoutedEventArgs e)
    {
        await RunDiagnosticsToUiAsync();
    }

    private void CopyDiagnosticButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastDiagnostics.Count == 0) return;
        var dp = new DataPackage();
        dp.SetText(MiracastDiagnosticService.BuildPlainTextReport(_lastDiagnostics));
        Clipboard.SetContent(dp);
        LastLogText.Text = "Reporte de diagnóstico copiado al portapapeles.";
    }

    private void CloseDiagnosticButton_Click(object sender, RoutedEventArgs e)
    {
        DiagnosticOverlay.Visibility = Visibility.Collapsed;
    }

    private async Task RunDiagnosticsToUiAsync()
    {
        DiagnosticSpinner.IsActive = true;
        DiagnosticItemsPanel.Children.Clear();

        _lastDiagnostics = await MiracastDiagnosticService.RunAsync();

        foreach (var item in _lastDiagnostics)
        {
            var dotColor = item.Severity switch
            {
                DiagnosticSeverity.Ok => ColorHelper.FromArgb(255, 34, 197, 94),
                DiagnosticSeverity.Warning => ColorHelper.FromArgb(255, 250, 204, 21),
                _ => ColorHelper.FromArgb(255, 239, 68, 68)
            };

            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var dot = new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 10,
                Height = 10,
                Fill = new SolidColorBrush(dotColor),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 5, 0, 0)
            };
            Grid.SetColumn(dot, 0);

            var textStack = new StackPanel { Spacing = 2 };
            textStack.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 13.5,
                Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 241, 245, 249))
            });
            textStack.Children.Add(new TextBlock
            {
                Text = item.Detail,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 148, 163, 184))
            });
            Grid.SetColumn(textStack, 1);

            row.Children.Add(dot);
            row.Children.Add(textStack);

            DiagnosticItemsPanel.Children.Add(new Border
            {
                Background = new SolidColorBrush(ColorHelper.FromArgb(255, 19, 27, 42)),
                BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(255, 35, 49, 74)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10, 12, 10),
                Child = row
            });
        }

        DiagnosticSpinner.IsActive = false;
    }

    private static bool IsInsideToggleSwitch(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is ToggleSwitch) return true;
            element = VisualTreeHelper.GetParent(element);
        }
        return false;
    }

    private async void ProtocolCardToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        SaveCurrentSettings();
        await RestartSelectedEnginesAsync();
    }

    private async void ModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        SaveCurrentSettings();
        var mode = CurrentMode;
        await _miracastEngine.ApplyReceptionModeAsync(mode);
        await _googleCastEngine.ApplyReceptionModeAsync(mode);
        ApplyActiveStageVisualMode(mode);
    }

    private async void AudioOutputCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (AudioOutputCombo.SelectedItem is AudioOutputDevice dev)
        {
            _selectedAudioDeviceId = dev.Id;
            SaveCurrentSettings();
            await ApplySelectedAudioDeviceAsync();
            LastLogText.Text = $"Salida de audio seleccionada: {dev.Name}";
        }
    }

    private void BlockBusyToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        SaveCurrentSettings();
        var policy = CurrentPolicy;
        _miracastEngine.UpdatePolicy(policy);
        _googleCastEngine.UpdatePolicy(policy);
    }

    private void RequireApprovalToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        SaveCurrentSettings();
        var policy = CurrentPolicy;
        _miracastEngine.UpdatePolicy(policy);
        _googleCastEngine.UpdatePolicy(policy);
    }

    private void ClearTrustedButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.TrustedDeviceIds.Clear();
        SaveCurrentSettings();
        LastLogText.Text = "Lista de dispositivos recordados borrada.";
    }

    private async void ApplyNameButton_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentSettings();
        await RestartSelectedEnginesAsync();
    }

    private async void FirewallFixButton_Click(object sender, RoutedEventArgs e)
    {
        bool ok = await Task.Run(FirewallHelper.LaunchFirewallSetupElevated);
        if (ok)
        {
            FirewallFixButton.Visibility = Visibility.Collapsed;
            LastLogText.Text = "Reglas de Firewall configuradas correctamente.";
        }
        else
        {
            LastLogText.Text = "Permiso cancelado o no se pudo configurar el Firewall.";
        }
    }

    private async void YouTubeCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        var session = _googleCastEngine.CreateManualYouTubeSession();
        await OnSessionConnectedAsync(session);
    }

    private async void DisconnectSessionButton_Click(object sender, RoutedEventArgs e)
    {
        await ForceCloseActiveSessionAsync("Sesión desconectada por el usuario.");
    }

    private void ReturnToVideoButton_Click(object sender, RoutedEventArgs e)
    {
        ModeCombo.SelectedIndex = 0;
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        SaveCurrentSettings();
        RestoreCursor();
        try { _appWindow?.Hide(); } catch { }
        _sessionWatchdog.Stop();
        _hudHideTimer.Stop();
        _wakeLock.Dispose();

        try
        {
            _mediaPlayer.Pause();
            _mediaPlayer.Source = null;
        }
        catch { }

        var cleanup = Task.Run(async () =>
        {
            // Priorizar el cierre limpio de Miracast para que Windows libere CastSrv.exe sin residuos
            try { await _miracastEngine.DisposeAsync(); } catch { }
            try { await _googleCastEngine.DisposeAsync(); } catch { }
        });

        cleanup.Wait(TimeSpan.FromMilliseconds(800));
        Environment.Exit(0);
    }
}
