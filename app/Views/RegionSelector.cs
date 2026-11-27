using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using ScrRecorder.Models;

namespace ScrRecorder.Views;

/// <summary>A native, physical-pixel overlay; WPF device-independent coordinates never enter the selection.</summary>
public static class RegionSelector
{
    private const string ClassName = "ScrRecorder.PhysicalRegionSelector";
    private static readonly WindowProcedure Procedure = WindowMessage;
    private static bool _registered;
    private static SelectionSession? _active;

    public static void Cancel() => _active?.Completion.TrySetResult(null);

    public static async Task<CaptureRegion?> SelectAsync()
    {
        if (_active is not null) throw new InvalidOperationException("영역 선택이 이미 열려 있습니다.");
        var session = new SelectionSession();
        _active = session;
        try
        {
            session.Show();
            return await session.Completion.Task;
        }
        finally
        {
            session.Close();
            _active = null;
        }
    }

    private static IntPtr WindowMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (_active is { } session && session.ProcessMessage(window, message, wParam)) return IntPtr.Zero;
        }
        catch (Exception error)
        {
            _active?.Completion.TrySetException(error);
        }
        return DefWindowProc(window, message, wParam, lParam);
    }

    private sealed class SelectionSession
    {
        public TaskCompletionSource<CaptureRegion?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IntPtr _window;
        private int _left, _top, _width, _height;
        private NativePoint _anchor, _current;
        private bool _dragging;
        private string _hint = "드래그하여 녹화 영역 선택 · 최소 16 × 16 · Esc 취소";

        public void Show()
        {
            // The HWND and all drawing use native physical pixels, including on mixed-DPI displays.
            IntPtr previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
            try
            {
                IntPtr instance = GetModuleHandle(null);
                if (!_registered)
                {
                    var windowClass = new NativeWindowClass
                    {
                        Size = (uint)Marshal.SizeOf<NativeWindowClass>(),
                        Procedure = Procedure,
                        Instance = instance,
                        Cursor = LoadCursor(IntPtr.Zero, new IntPtr(32515)),
                        ClassName = ClassName
                    };
                    if (RegisterClassEx(ref windowClass) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                    _registered = true;
                }
                _left = GetSystemMetrics(76);
                _top = GetSystemMetrics(77);
                _width = GetSystemMetrics(78);
                _height = GetSystemMetrics(79);
                if (_width < 16 || _height < 16) throw new InvalidOperationException("선택할 데스크톱 영역을 찾지 못했습니다.");
                _window = CreateWindowEx(0x00080088, ClassName, "SCR Recorder · 영역 선택", 0x80000000,
                    _left, _top, _width, _height, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
                if (_window == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                if (!SetLayeredWindowAttributes(_window, 0x00FF00FF, 150, 3)) throw new Win32Exception(Marshal.GetLastWin32Error());
                _ = SetWindowDisplayAffinity(_window, 0x11);
                ShowWindow(_window, 5);
                _ = SetForegroundWindow(_window);
                _ = SetFocus(_window);
            }
            finally
            {
                if (previousDpi != IntPtr.Zero) _ = SetThreadDpiAwarenessContext(previousDpi);
            }
        }

        public bool ProcessMessage(IntPtr window, uint message, IntPtr wParam)
        {
            switch (message)
            {
                case 0x0010: // WM_CLOSE
                    Completion.TrySetResult(null);
                    return true;
                case 0x0100: // WM_KEYDOWN
                case 0x0104: // WM_SYSKEYDOWN
                    if (wParam.ToInt32() == 27) { Completion.TrySetResult(null); return true; }
                    break;
                case 0x0201: // WM_LBUTTONDOWN
                    _anchor = CursorPosition();
                    _current = _anchor;
                    _dragging = true;
                    _ = SetCapture(window);
                    _ = InvalidateRect(window, IntPtr.Zero, false);
                    return true;
                case 0x0200: // WM_MOUSEMOVE
                    if (_dragging)
                    {
                        _current = CursorPosition();
                        _ = InvalidateRect(window, IntPtr.Zero, false);
                    }
                    return true;
                case 0x0202: // WM_LBUTTONUP
                    if (_dragging)
                    {
                        _current = CursorPosition();
                        CaptureRegion selected = CurrentRegion();
                        _dragging = false;
                        _ = ReleaseCapture();
                        if (selected.Width >= 16 && selected.Height >= 16) Completion.TrySetResult(selected);
                        else
                        {
                            _hint = "영역이 너무 작습니다. 16 × 16 픽셀 이상으로 다시 드래그하세요 · Esc 취소";
                            _ = InvalidateRect(window, IntPtr.Zero, false);
                        }
                    }
                    return true;
                case 0x0215: // WM_CAPTURECHANGED
                    if (_dragging) { _dragging = false; _ = InvalidateRect(window, IntPtr.Zero, false); }
                    return true;
                case 0x0014: // WM_ERASEBKGND
                    return true;
                case 0x000F: // WM_PAINT
                    Paint(window);
                    return true;
                case 0x02E0: // WM_DPICHANGED: do not let an OS suggested DIP-sized rectangle replace the virtual desktop.
                    return true;
            }
            return false;
        }

        private NativePoint CursorPosition()
        {
            if (!GetCursorPos(out NativePoint point)) throw new Win32Exception(Marshal.GetLastWin32Error());
            point.X = Math.Clamp(point.X, _left, _left + _width);
            point.Y = Math.Clamp(point.Y, _top, _top + _height);
            return point;
        }

        private CaptureRegion CurrentRegion() => new CaptureRegion(Math.Min(_anchor.X, _current.X), Math.Min(_anchor.Y, _current.Y),
            Math.Abs(_current.X - _anchor.X), Math.Abs(_current.Y - _anchor.Y)).EvenSize();

        private void Paint(IntPtr window)
        {
            IntPtr dc = BeginPaint(window, out PaintData paint);
            if (dc == IntPtr.Zero) return;
            try
            {
                var desktop = new NativeRect { Right = _width, Bottom = _height };
                _ = FillRect(dc, ref desktop, GetStockObject(4)); // BLACK_BRUSH
                if (_dragging)
                {
                    CaptureRegion region = CurrentRegion();
                    var rectangle = new NativeRect { Left = region.X - _left, Top = region.Y - _top,
                        Right = region.X - _left + region.Width, Bottom = region.Y - _top + region.Height };
                    IntPtr transparent = CreateSolidBrush(0x00FF00FF);
                    IntPtr outline = CreateSolidBrush(0x00FFD277);
                    try
                    {
                        _ = FillRect(dc, ref rectangle, transparent);
                        _ = FrameRect(dc, ref rectangle, outline);
                        rectangle.Left++; rectangle.Top++; rectangle.Right--; rectangle.Bottom--;
                        if (rectangle.Right > rectangle.Left && rectangle.Bottom > rectangle.Top) _ = FrameRect(dc, ref rectangle, outline);
                    }
                    finally { _ = DeleteObject(transparent); _ = DeleteObject(outline); }
                    string label = $" {region.Width} × {region.Height} px  ·  ({region.X}, {region.Y}) ";
                    DrawLabel(dc, Math.Clamp(region.X - _left, 8, Math.Max(8, _width - 330)),
                        Math.Clamp(region.Y - _top - 30, 8, Math.Max(8, _height - 28)), label);
                }
                // Anchor instructions on the monitor under the pointer, not at a potentially invisible virtual-desktop corner.
                if (GetCursorPos(out NativePoint cursor))
                {
                    IntPtr monitor = MonitorFromPoint(cursor, 2);
                    var info = new MonitorData { Size = (uint)Marshal.SizeOf<MonitorData>() };
                    if (GetMonitorInfo(monitor, ref info)) DrawLabel(dc, info.Bounds.Left - _left + 24, info.Bounds.Top - _top + 24, _hint);
                }
            }
            finally { _ = EndPaint(window, ref paint); }
        }

        private static void DrawLabel(IntPtr dc, int x, int y, string text)
        {
            IntPtr previous = SelectObject(dc, GetStockObject(17)); // DEFAULT_GUI_FONT
            _ = SetTextColor(dc, 0x00FFFFFF);
            _ = SetBkColor(dc, 0);
            _ = TextOut(dc, x, y, text, text.Length);
            _ = SelectObject(dc, previous);
        }

        public void Close()
        {
            if (_window == IntPtr.Zero) return;
            _ = DestroyWindow(_window);
            _window = IntPtr.Zero;
        }
    }

    private delegate IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeWindowClass
    {
        public uint Size, Style;
        public WindowProcedure Procedure;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
        public IntPtr SmallIcon;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorData { public uint Size; public NativeRect Bounds, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PaintData
    {
        public IntPtr Dc;
        public int Erase;
        public NativeRect Paint;
        public int Restore, IncUpdate;
        public long Reserved1, Reserved2, Reserved3, Reserved4;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref NativeWindowClass windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern bool InvalidateRect(IntPtr window, IntPtr rect, bool erase);
    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr window, out PaintData paint);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr window, ref PaintData paint);
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr dc, ref NativeRect rect, IntPtr brush);
    [DllImport("user32.dll")] private static extern int FrameRect(IntPtr dc, ref NativeRect rect, IntPtr brush);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetLayeredWindowAttributes(IntPtr window, uint colorKey, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursor);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorData info);
    [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int index);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr dc, uint color);
    [DllImport("gdi32.dll")] private static extern uint SetBkColor(IntPtr dc, uint color);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern bool TextOut(IntPtr dc, int x, int y, string text, int length);
}
