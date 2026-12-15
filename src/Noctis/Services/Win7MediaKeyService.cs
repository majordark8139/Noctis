using System.Runtime.InteropServices;
using Avalonia.Threading;
using Noctis.ViewModels;

namespace Noctis.Services;

/// <summary>
/// Hardware media key integration for Windows 7 / 8 / 8.1 (where Windows 10+'s WinRT
/// <see cref="SmtcService"/> is unavailable): registers global <c>VK_MEDIA_*</c> hotkeys
/// on the main window HWND and intercepts focused/HID <c>WM_APPCOMMAND</c> messages so
/// <c>Fn + Play/Pause</c> and dedicated media keys control playback reliably.
/// </summary>
internal sealed class Win7MediaKeyService : IDisposable
{
    internal enum MediaKeyAction
    {
        None = 0,
        PlayPause,
        PlayOnly,
        PauseOnly,
        NextTrack,
        PreviousTrack,
        Stop,
    }

    internal const uint WmHotkey = 0x0312;
    internal const uint WmAppCommand = 0x0319;
    internal const uint WmNcDestroy = 0x0082;
    internal const uint ModNoRepeat = 0x4000;

    internal const uint VkMediaNextTrack = 0xB0;
    internal const uint VkMediaPrevTrack = 0xB1;
    internal const uint VkMediaStop = 0xB2;
    internal const uint VkMediaPlayPause = 0xB3;

    internal const int AppCommandMediaNextTrack = 11;
    internal const int AppCommandMediaPreviousTrack = 12;
    internal const int AppCommandMediaStop = 13;
    internal const int AppCommandMediaPlayPause = 14;
    internal const int AppCommandMediaPlay = 46;
    internal const int AppCommandMediaPause = 47;

    internal const int HotkeyIdPlayPause = 0x4E01;
    internal const int HotkeyIdNext = 0x4E02;
    internal const int HotkeyIdPrev = 0x4E03;
    internal const int HotkeyIdStop = 0x4E04;

    private static readonly UIntPtr SubclassId = (UIntPtr)0x4E4F4354; // "NOCT"
    private const double DuplicateWindowMs = 40;

    private delegate IntPtr SubclassProc(
        IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(
        IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(
        IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(
        IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly PlayerViewModel _player;
    private readonly IntPtr _hwnd;
    private readonly List<int> _registeredHotkeyIds = new();
    private SubclassProc? _wndProc;
    private bool _disposed;
    private MediaKeyAction _lastAction;
    private long _lastActionTimestamp;

    private Win7MediaKeyService(PlayerViewModel player, IntPtr hwnd)
    {
        _player = player;
        _hwnd = hwnd;

        _wndProc = WndProc;
        if (!SetWindowSubclass(_hwnd, _wndProc, SubclassId, IntPtr.Zero))
        {
            _wndProc = null;
            return;
        }

        TryRegisterHotkey(HotkeyIdPlayPause, VkMediaPlayPause);
        TryRegisterHotkey(HotkeyIdNext, VkMediaNextTrack);
        TryRegisterHotkey(HotkeyIdPrev, VkMediaPrevTrack);
        TryRegisterHotkey(HotkeyIdStop, VkMediaStop);

        DebugLogger.Info(DebugLogger.Category.Playback, "Win7MediaKeys.Start",
            $"hotkeys={_registeredHotkeyIds.Count}/4");
    }

    public static Win7MediaKeyService? TryStart(PlayerViewModel player, IntPtr hwnd)
    {
        // Windows 10 (1809+) uses WinRT SMTC for global hardware media key routing.
        if (!OperatingSystem.IsWindows() || OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) || hwnd == IntPtr.Zero)
            return null;

        try { return new Win7MediaKeyService(player, hwnd); }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Playback, "Win7MediaKeys.Init", ex.Message);
            return null;
        }
    }

    internal static int ExtractAppCommand(IntPtr lParam) =>
        (int)(((ulong)lParam.ToInt64() >> 16) & 0x0FFF);

    internal static MediaKeyAction MapAppCommand(int command) => command switch
    {
        AppCommandMediaPlayPause => MediaKeyAction.PlayPause,
        AppCommandMediaPlay => MediaKeyAction.PlayOnly,
        AppCommandMediaPause => MediaKeyAction.PauseOnly,
        AppCommandMediaNextTrack => MediaKeyAction.NextTrack,
        AppCommandMediaPreviousTrack => MediaKeyAction.PreviousTrack,
        AppCommandMediaStop => MediaKeyAction.Stop,
        _ => MediaKeyAction.None,
    };

    internal static MediaKeyAction MapHotKeyId(int id) => id switch
    {
        HotkeyIdPlayPause => MediaKeyAction.PlayPause,
        HotkeyIdNext => MediaKeyAction.NextTrack,
        HotkeyIdPrev => MediaKeyAction.PreviousTrack,
        HotkeyIdStop => MediaKeyAction.Stop,
        _ => MediaKeyAction.None,
    };

    private void TryRegisterHotkey(int id, uint vk)
    {
        if (RegisterHotKey(_hwnd, id, ModNoRepeat, vk))
            _registeredHotkeyIds.Add(id);
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr refData)
    {
        if (msg == WmNcDestroy)
        {
            var proc = _wndProc;
            CleanupNative();
            return proc != null ? DefSubclassProc(hWnd, msg, wParam, lParam) : IntPtr.Zero;
        }

        if (msg == WmHotkey)
        {
            var action = MapHotKeyId(wParam.ToInt32());
            if (action != MediaKeyAction.None)
            {
                DispatchAction(action, "hotkey");
                return IntPtr.Zero;
            }
        }
        else if (msg == WmAppCommand)
        {
            var action = MapAppCommand(ExtractAppCommand(lParam));
            if (action != MediaKeyAction.None)
            {
                DispatchAction(action, "appcommand");
                return (IntPtr)1;
            }
        }

        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    private void DispatchAction(MediaKeyAction action, string source)
    {
        if (_disposed) return;

        var now = Helpers.Stopwatch.GetTimestamp();
        if (_lastAction == action && _lastActionTimestamp != 0 &&
            Helpers.Stopwatch.GetElapsedTime(_lastActionTimestamp, now).TotalMilliseconds < DuplicateWindowMs)
        {
            return;
        }

        _lastAction = action;
        _lastActionTimestamp = now;

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            DebugLogger.Info(DebugLogger.Category.Playback, "Win7MediaKeys.Key",
                $"{source}:{action} vmState={_player.State}");
            switch (action)
            {
                case MediaKeyAction.PlayPause:
                    _player.PlayPauseCommand.Execute(null);
                    break;
                case MediaKeyAction.PlayOnly:
                    if (!_player.IsPlaying) _player.PlayPauseCommand.Execute(null);
                    break;
                case MediaKeyAction.PauseOnly:
                    if (_player.IsPlaying) _player.PlayPauseCommand.Execute(null);
                    break;
                case MediaKeyAction.NextTrack:
                    _player.NextCommand.Execute(null);
                    break;
                case MediaKeyAction.PreviousTrack:
                    _player.PreviousCommand.Execute(null);
                    break;
                case MediaKeyAction.Stop:
                    _player.StopPlaybackCommand.Execute(null);
                    break;
            }
        });
    }

    private void CleanupNative()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var hotkeyId in _registeredHotkeyIds)
        {
            try { UnregisterHotKey(_hwnd, hotkeyId); }
            catch { }
        }
        _registeredHotkeyIds.Clear();

        if (_wndProc != null)
        {
            try { RemoveWindowSubclass(_hwnd, _wndProc, SubclassId); }
            catch { }
            _wndProc = null;
        }
    }

    public void Dispose() => CleanupNative();
}
