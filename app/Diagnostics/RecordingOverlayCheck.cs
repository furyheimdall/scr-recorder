using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScrRecorder.Models;
using ScrRecorder.Views;

namespace ScrRecorder.Diagnostics;

internal static class RecordingOverlayCheck
{
    internal static async Task<string> RunAsync(string outputDirectory)
    {
        string geometry = OverlayPlacement.CheckPlacement();
        var displays = RecordingOverlay.GetDisplays();
        // Session 0 has no visible desktop ancestor even when a top-level HWND has WS_VISIBLE.
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        bool interactive = process.SessionId != 0 && Environment.UserInteractive;
        if (displays.Count == 0) return geometry + " Live HWND check skipped: Windows reports no monitor in this session.";
        var screen = displays[0].Bounds;
        var region = new CaptureRegion(screen.X + screen.Width / 4, screen.Y + screen.Height / 4, screen.Width / 2, screen.Height / 2);
        var expected = OverlayPlacement.Calculate(region, displays);
        int clicks = 0;
        var handles = new List<nint>();
        string? idleImage = null, recordingImage = null;
        RecordingOverlay? overlay = null;
        using (overlay = new RecordingOverlay(region, () =>
        {
            clicks++;
            overlay!.SetState(clicks == 1 ? RecorderState.Starting : RecorderState.Stopping, false);
        }))
        {
            overlay.Show(displays);
            await Task.Delay(650);
            if (overlay.ToolbarVisible != expected.Toolbar.HasValue || overlay.Windows.Count != expected.Strips.Count + (expected.Toolbar.HasValue ? 1 : 0))
                throw new InvalidOperationException("The expected live overlay windows did not open.");
            Grid? panel = null;
            FrameworkElement? visual = null;
            foreach (var window in overlay.Windows)
            {
                var hwnd = window.Handle;
                handles.Add(hwnd);
                bool toolbar = window.RootVisual is Border { Child: Grid };
                var actual = Bounds(hwnd);
                if ((GetWindowLongPtr(hwnd, -16).ToInt64() & 0x10000000) == 0 || interactive && !IsWindowVisible(hwnd))
                    throw new InvalidOperationException($"Hidden recording HWND at {actual}; style 0x{GetWindowLongPtr(hwnd, -16).ToInt64():x}.");
                if (toolbar ? actual != expected.Toolbar?.Bounds : !expected.Strips.Contains(actual))
                    throw new InvalidOperationException($"Unexpected HWND at {actual}; expected toolbar {expected.Toolbar?.Bounds} or strips {string.Join("; ", expected.Strips)}.");
                long styles = GetWindowLongPtr(hwnd, -20).ToInt64();
                const long required = 0x08000000 | 0x80 | 8; // NOACTIVATE, TOOLWINDOW, TOPMOST
                if ((styles & required) != required || (!toolbar && (styles & 0x80020) != 0x80020) || GetWindow(hwnd, 4) != 0 || GetForegroundWindow() == hwnd)
                    throw new InvalidOperationException("Overlay activation, ownership, topmost or click-through style is incorrect.");
                if (window.RootVisual is Border { Child: Grid controls } root) { panel = controls; visual = root; }
            }
            if (expected.Toolbar.HasValue)
            {
                if (panel is null || visual is null) throw new InvalidOperationException("The live toolbar has no controls.");
                Button? toggle = null;
                foreach (UIElement child in panel.Children)
                    if (child is Button b && AutomationProperties.GetAutomationId(b) == "RegionRecordingToggle") toggle = b;
                if (toggle is null) throw new InvalidOperationException("No live recording toggle button.");
                var invoke = (IInvokeProvider)new ButtonAutomationPeer(toggle);

                overlay.SetState(RecorderState.Idle, false); // encoder/recovery gate
                CheckButton(toggle, "녹화", false);
                overlay.SetState(RecorderState.Idle, true);
                CheckButton(toggle, "녹화", true);
                CheckIdle(panel);
                idleImage = Path.Combine(outputDirectory, "region-idle-toolbar.png");
                SaveToolbar(visual, idleImage);

                await InvokeTwice(invoke, toggle);
                CheckButton(toggle, "시작 중", false);
                if (clicks != 1) throw new InvalidOperationException("Starting accepted more or fewer than one click.");
                overlay.SetState(RecorderState.Recording, true);
                CheckButton(toggle, "중지", true);
                CheckLabels(panel, "00:00:00", 0d.ToString("F1", CultureInfo.CurrentCulture) + " MB");
                overlay.Update(TimeSpan.FromSeconds(62), 5L << 19);
                CheckLabels(panel, "00:01:02", 2.5.ToString("F1", CultureInfo.CurrentCulture) + " MB");
                await Task.Delay(500);
                overlay.Update(new TimeSpan(1, 2, 3), 3L << 29);
                CheckLabels(panel, "01:02:03", 1.5.ToString("F2", CultureInfo.CurrentCulture) + " GB");
                recordingImage = Path.Combine(outputDirectory, "region-recording-toolbar.png");
                SaveToolbar(visual, recordingImage); // render these visuals only; never read desktop pixels

                await InvokeTwice(invoke, toggle);
                CheckButton(toggle, "중지 중", false);
                if (clicks != 2) throw new InvalidOperationException("Stopping accepted more or fewer than one click.");
                overlay.SetState(RecorderState.Idle, true);
                CheckButton(toggle, "녹화", true);
                CheckIdle(panel);
                if (overlay.Windows.Count != handles.Count) throw new InvalidOperationException("Window count changed between states.");
                for (int i = 0; i < handles.Count; i++)
                    if (overlay.Windows[i].Handle != handles[i] || !IsWindow(handles[i]))
                        throw new InvalidOperationException("An overlay HWND was replaced during the recording cycle.");
            }
        }
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        foreach (nint hwnd in handles)
            if (IsWindow(hwnd)) throw new InvalidOperationException("A recording overlay HWND survived disposal.");
        return geometry + (recordingImage is null
            ? " Live outline checked; no safe toolbar slot on this desktop, button cycle skipped."
            : $" Persistent HWND placement/styles, idle → start → recording → stop → ready, MB/GB labels, one-shot button actions and destruction checked ({(interactive ? "interactive desktop" : "noninteractive session; desktop visibility not tested")}). Toolbar-only PNGs: {idleImage}; {recordingImage}");
    }

    private static async Task InvokeTwice(IInvokeProvider invoke, Button button)
    {
        invoke.Invoke();
        try { invoke.Invoke(); }
        catch (ElementNotEnabledException) when (!button.IsEnabled) { /* First invocation was synchronous. */ }
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static void CheckButton(Button button, string text, bool enabled)
    {
        if (!Equals(button.Content, text) || button.IsEnabled != enabled || button.Visibility != Visibility.Visible)
            throw new InvalidOperationException($"Expected live button '{text}', enabled={enabled}.");
    }

    private static void CheckIdle(Grid panel)
    {
        bool ready = false;
        foreach (UIElement child in panel.Children)
            if (child is TextBlock { Visibility: Visibility.Visible } label)
            {
                if (label.Text != "영역 녹화 대기") throw new InvalidOperationException("Idle HUD shows stale recording metrics.");
                ready = true;
            }
        if (!ready) throw new InvalidOperationException("Missing idle region preview.");
    }

    private static void CheckLabels(Grid panel, string time, string size)
    {
        bool sawTime = false, sawSize = false;
        foreach (UIElement child in panel.Children)
            if (child is TextBlock { Visibility: Visibility.Visible } label) { sawTime |= label.Text == time; sawSize |= label.Text == size; }
        if (!sawTime || !sawSize) throw new InvalidOperationException("The live toolbar did not display " + time + " and " + size);
    }

    private static void SaveToolbar(FrameworkElement visual, string path)
    {
        visual.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(visual);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(visual.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static CaptureRegion Bounds(nint hwnd)
    {
        nint old = SetThreadDpiAwarenessContext(-4);
        try
        {
            if (!GetWindowRect(hwnd, out var r)) throw new InvalidOperationException("Cannot inspect the recording HWND.");
            return new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }
        finally { if (old != 0) SetThreadDpiAwarenessContext(old); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
}
