using System.Runtime.InteropServices;

namespace AirCastWin.App.Services;

/// <summary>
/// Evita que Windows atenúe o apague la pantalla o suspenda el equipo mientras AirCastWin está activo.
/// </summary>
public sealed class ScreenWakeLock : IDisposable
{
    [Flags]
    private enum ExecutionState : uint
    {
        EsAwaymodeRequired = 0x00000040,
        EsContinuous = 0x80000000,
        EsDisplayRequired = 0x00000002,
        EsSystemRequired = 0x00000001
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState esFlags);

    private bool _isActive;

    public void Acquire()
    {
        if (_isActive) return;
        SetThreadExecutionState(
            ExecutionState.EsContinuous |
            ExecutionState.EsDisplayRequired |
            ExecutionState.EsSystemRequired);
        _isActive = true;
    }

    public void Release()
    {
        if (!_isActive) return;
        SetThreadExecutionState(ExecutionState.EsContinuous);
        _isActive = false;
    }

    public void Dispose() => Release();
}
