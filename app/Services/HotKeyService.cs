using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace ScrRecorder.Services;

public enum RecorderHotKey { ToggleRecording, SelectRegion }

public sealed class HotKeyService : IDisposable
{
    private const int ToggleId = 0x5343;
    private const int RegionId = 0x5344;
    private readonly IntPtr _window;
    private readonly HwndSource _source;
    private bool _disposed;

    public HotKeyService(IntPtr window)
    {
        _window = window;
        _source = HwndSource.FromHwnd(window) ?? throw new InvalidOperationException("창의 단축키 메시지 소스를 찾을 수 없습니다.");
        _source.AddHook(WindowHook);
    }

    public event Action<RecorderHotKey>? Pressed;
    public bool RecordingRegistered { get; private set; }
    public bool RegionRegistered { get; private set; }

    public IReadOnlyList<string> Register()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var errors = new List<string>(2);
        if (!RecordingRegistered)
        {
            RecordingRegistered = RegisterHotKey(_window, ToggleId, 0x4000, 0x78);
            if (!RecordingRegistered)
                errors.Add($"F9 등록 실패: 다른 앱의 단축키 설정을 해제하세요. ({new Win32Exception(Marshal.GetLastWin32Error()).Message})");
        }
        if (!RegionRegistered)
        {
            RegionRegistered = RegisterHotKey(_window, RegionId, 0x4000, 0x79);
            if (!RegionRegistered)
                errors.Add($"F10 등록 실패: 다른 앱의 단축키 설정을 해제하세요. ({new Win32Exception(Marshal.GetLastWin32Error()).Message})");
        }
        return errors;
    }

    private IntPtr WindowHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0312)
        {
            int id = wParam.ToInt32();
            if (id is ToggleId or RegionId)
            {
                handled = true;
                Pressed?.Invoke(id == ToggleId ? RecorderHotKey.ToggleRecording : RecorderHotKey.SelectRegion);
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (RecordingRegistered) UnregisterHotKey(_window, ToggleId);
        if (RegionRegistered) UnregisterHotKey(_window, RegionId);
        _source.RemoveHook(WindowHook);
        RecordingRegistered = false;
        RegionRegistered = false;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
}
