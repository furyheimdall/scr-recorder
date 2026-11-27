using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ScrRecorder.Models;

namespace ScrRecorder.Views;

internal sealed class RecordingOverlay(CaptureRegion region, Action toggle) : IDisposable
{
    private const int WsPopup = unchecked((int)0x80000000), ExTopmost = 8, ExTransparent = 0x20,
        ExToolWindow = 0x80, ExNoActivate = 0x08000000;
    private static readonly SolidColorBrush Red = Brush(208, 55, 65), Outline = Brush(250, 73, 81),
        Surface = Brush(27, 33, 44), Line = Brush(68, 80, 99);
    private readonly List<HwndSource> _windows = new(5);
    private TextBlock? _ready, _clock, _size;
    private Button? _button;
    private bool _shown, _disposed;
    private long _seconds = -1;
    private double _amount = -1;
    private bool _gigabytes;

    internal CaptureRegion Region { get; } = region;
    internal bool ToolbarVisible { get; private set; }
    internal IReadOnlyList<HwndSource> Windows => _windows;

    internal void Show(IReadOnlyList<OverlayPlacement.Display> displays)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_shown) return;
        _shown = true;
        nint old = SetThreadDpiAwarenessContext(-4); // same physical space as desktop duplication
        try
        {
            var layout = OverlayPlacement.Calculate(Region, displays);
            foreach (var strip in layout.Strips)
                Open(strip, "SCR Recorder · 녹화 테두리", new Border { Background = Outline, IsHitTestVisible = false }, true);
            if (layout.Toolbar is { } toolbar)
            {
                Open(toolbar.Bounds, "SCR Recorder · 영역 녹화", CreateToolbar(toolbar.Compact), false);
                ToolbarVisible = true;
            }
        }
        catch { Dispose(); throw; }
        finally { if (old != 0) SetThreadDpiAwarenessContext(old); }
    }

    private void Open(CaptureRegion bounds, string title, FrameworkElement visual, bool passThrough)
    {
        // No WPF Window, HWND owner, caption, drop-shadow class, or minimize relationship to MainWindow.
        var p = new HwndSourceParameters(title, bounds.Width, bounds.Height)
        {
            WindowStyle = WsPopup | 0x10000000, // WS_VISIBLE from creation, including the first HWND in the process
            ExtendedWindowStyle = ExNoActivate | ExToolWindow | ExTopmost | (passThrough ? ExTransparent : 0),
            WindowClassStyle = 0,
            UsesPerPixelTransparency = true,
            PositionX = bounds.X, PositionY = bounds.Y,
            HwndSourceHook = Hook
        };
        var hwnd = new HwndSource(p);
        _windows.Add(hwnd);
        hwnd.SizeToContent = SizeToContent.Manual;
        hwnd.RootVisual = visual;
        _ = SetWindowDisplayAffinity(hwnd.Handle, 0x11); // WDA_EXCLUDEFROMCAPTURE when supported
        if (!SetWindowPos(hwnd.Handle, -1, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0010 | 0x0040))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        nint Hook(nint window, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message == 0x21) { handled = true; return 3; } // WM_MOUSEACTIVATE -> MA_NOACTIVATE (keep click)
            if (message == 0x84 && passThrough) { handled = true; return -1; } // HTTRANSPARENT + layered WS_EX_TRANSPARENT
            if (message == 0x0046 && lParam != 0) // WM_WINDOWPOSCHANGING
            {
                // Pin the outer HWND, not just its visual. In particular, a suggested DPI move/resize
                // must not stretch even one visible pixel into the capture rectangle.
                var pos = Marshal.PtrToStructure<WindowPosition>(lParam);
                pos.X = bounds.X; pos.Y = bounds.Y; pos.Width = bounds.Width; pos.Height = bounds.Height;
                Marshal.StructureToPtr(pos, lParam, false);
            }
            return 0;
        }
    }

    private Border CreateToolbar(bool compact)
    {
        _ready = Label("영역 녹화 대기", "영역 녹화 상태", 14);
        _clock = Label("00:00:00", "녹화 경과 시간", 15);
        _size = Label("0.0 MB", "녹화 파일 크기", 12);
        _button = new Button
        {
            Content = "녹화", Foreground = Brushes.White, Background = Red, BorderThickness = new Thickness(0),
            FontFamily = new FontFamily("Malgun Gothic"), FontSize = 13, FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(6, 1, 6, 1), Focusable = false, IsTabStop = false, IsEnabled = false, Cursor = Cursors.Hand
        };
        AutomationProperties.SetAutomationId(_button, "RegionRecordingToggle");
        _button.Click += ToggleClicked;
        var grid = new Grid();
        if (compact)
        {
            grid.RowDefinitions.Add(new RowDefinition());
            grid.RowDefinitions.Add(new RowDefinition());
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(29) });
            Grid.SetRowSpan(_ready, 2);
            Grid.SetRow(_size, 1); Grid.SetRow(_button, 2);
        }
        else
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
            Grid.SetColumnSpan(_ready, 2);
            Grid.SetColumn(_size, 1); Grid.SetColumn(_button, 2);
            _size.Margin = new Thickness(6, 0, 6, 0);
        }
        grid.Children.Add(_ready); grid.Children.Add(_clock); grid.Children.Add(_size); grid.Children.Add(_button);
        SetState(RecorderState.Idle, false);
        return new Border
        {
            Background = Surface, BorderBrush = Line, BorderThickness = new Thickness(1), Padding = new Thickness(7, 4, 7, 4),
            ClipToBounds = true, UseLayoutRounding = true, Child = grid
        };
    }

    private static TextBlock Label(string text, string name, double fontSize)
    {
        var label = new TextBlock
        {
            Text = text, FontFamily = new FontFamily("Segoe UI"), FontSize = fontSize, Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetHelpText(label, name);
        return label;
    }

    private void ToggleClicked(object sender, RoutedEventArgs e)
    {
        if (!_disposed && _button is { IsEnabled: true }) toggle();
    }

    internal void Update(TimeSpan elapsed, long bytes)
    {
        if (_clock is null || _size is null) return;
        long seconds = Math.Max(0, elapsed.Ticks / TimeSpan.TicksPerSecond);
        if (_seconds != seconds)
        {
            _seconds = seconds;
            _clock.Text = $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";
        }
        bool gb = bytes >= (1L << 30);
        double amount = Math.Round(Math.Max(0, bytes) / (double)(gb ? 1L << 30 : 1L << 20), gb ? 2 : 1);
        if (_gigabytes != gb || _amount != amount)
        {
            _gigabytes = gb; _amount = amount;
            _size.Text = amount.ToString(gb ? "F2" : "F1", CultureInfo.CurrentCulture) + (gb ? " GB" : " MB");
        }
    }

    internal void SetState(RecorderState state, bool canToggle)
    {
        if (_button is null || _ready is null || _clock is null || _size is null) return;
        bool idle = state == RecorderState.Idle;
        _ready.Visibility = idle ? Visibility.Visible : Visibility.Collapsed;
        _clock.Visibility = _size.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
        if (idle) Update(TimeSpan.Zero, 0);
        _button.Content = state switch
        {
            RecorderState.Starting => "시작 중", RecorderState.Recording => "중지",
            RecorderState.Stopping => "중지 중", _ => "녹화"
        };
        AutomationProperties.SetName(_button, idle ? "영역 녹화 시작" : $"영역 녹화 {_button.Content}");
        _button.IsEnabled = canToggle && (idle || state == RecorderState.Recording);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ToolbarVisible = false;
        if (_button is not null) _button.Click -= ToggleClicked;
        for (int i = _windows.Count - 1; i >= 0; i--) _windows[i].Dispose();
        _windows.Clear();
        _ready = _clock = _size = null; _button = null;
    }

    private static SolidColorBrush Brush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b)); brush.Freeze(); return brush;
    }

    internal static List<OverlayPlacement.Display> GetDisplays()
    {
        var displays = new List<OverlayPlacement.Display>();
        nint old = SetThreadDpiAwarenessContext(-4);
        try { EnumDisplayMonitors(0, 0, Add, 0); }
        finally { if (old != 0) SetThreadDpiAwarenessContext(old); }
        return displays;
        bool Add(nint monitor, nint dc, nint rect, nint data)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                int dpi = GetDpiForMonitor(monitor, 0, out uint x, out _) == 0 && x > 0 ? (int)x : 96;
                displays.Add(new(info.Bounds.Pixels, info.Work.Pixels, dpi));
            }
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPosition { public nint Window, InsertAfter; public int X, Y, Width, Height; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly CaptureRegion Pixels => new(Left, Top, Right - Left, Bottom - Top);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Bounds, Work; public uint Flags; }
    private delegate bool MonitorProcedure(nint monitor, nint dc, nint rect, nint data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint dc, nint rect, MonitorProcedure callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int kind, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
}
