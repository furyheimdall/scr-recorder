using System;
using System.Collections.Generic;
using ScrRecorder.Models;

namespace ScrRecorder.Views;

// All rectangles are half open, in signed physical desktop pixels. Widen before adding an
// extent: a partly off-screen selection need not have a representable int right/bottom.
internal static class OverlayPlacement
{
    internal readonly record struct Display(CaptureRegion Bounds, CaptureRegion WorkArea, int Dpi);
    internal readonly record struct ToolbarSlot(CaptureRegion Bounds, bool Compact);
    internal sealed record Layout(List<CaptureRegion> Strips, ToolbarSlot? Toolbar);

    private readonly record struct Box(long L, long T, long R, long B)
    {
        internal Box(CaptureRegion r) : this(r.X, r.Y, (long)r.X + r.Width, (long)r.Y + r.Height) { }
        internal bool Empty => L >= R || T >= B;
        internal Box Clip(Box other) => new(Math.Max(L, other.L), Math.Max(T, other.T), Math.Min(R, other.R), Math.Min(B, other.B));
        internal CaptureRegion Pixels() => new(checked((int)L), checked((int)T), checked((int)(R - L)), checked((int)(B - T)));
    }

    // Match the physical desktop, not a saved monitor name. A cross-monitor drag can
    // span a gap, but its bounds must still be supported by the monitors it touches.
    internal static bool IsSelectable(CaptureRegion region, IReadOnlyList<Display> displays)
    {
        if (region.Width is < 16 or > 32768 || region.Height is < 16 or > 32768 ||
            region.X is < -100000 or > 100000 || region.Y is < -100000 or > 100000) return false;
        var capture = new Box(region);
        long left = long.MaxValue, top = long.MaxValue, right = long.MinValue, bottom = long.MinValue;
        for (int i = 0; i < displays.Count; i++)
        {
            var screen = new Box(displays[i].Bounds);
            if (capture.Clip(screen).Empty) continue;
            left = Math.Min(left, screen.L); top = Math.Min(top, screen.T);
            right = Math.Max(right, screen.R); bottom = Math.Max(bottom, screen.B);
        }
        return capture.L >= left && capture.T >= top && capture.R <= right && capture.B <= bottom;
    }

    internal static Layout Calculate(CaptureRegion region, IReadOnlyList<Display> displays)
    {
        var capture = new Box(region);
        var strips = new List<CaptureRegion>(displays.Count * 4);
        if (capture.Empty || displays.Count == 0) return new(strips, null);
        long mostArea = -1;
        int home = 0;
        for (int i = 0; i < displays.Count; i++)
        {
            var screen = new Box(displays[i].Bounds);
            var overlap = screen.Clip(capture);
            long area = overlap.Empty ? 0 : (overlap.R - overlap.L) * (overlap.B - overlap.T);
            if (area > mostArea) { mostArea = area; home = i; }
            long t = Scale(3, displays[i].Dpi);
            AddStrip(new(capture.L - t, capture.T - t, capture.R + t, capture.T));
            AddStrip(new(capture.L - t, capture.B, capture.R + t, capture.B + t));
            AddStrip(new(capture.L - t, capture.T, capture.L, capture.B));
            AddStrip(new(capture.R, capture.T, capture.R + t, capture.B));
            void AddStrip(Box strip)
            {
                var visible = strip.Clip(screen);
                if (!visible.Empty) strips.Add(visible.Pixels());
            }
        }

        // Stay off taskbars when possible. Within each pass prefer the recording monitor.
        for (int pass = 0; pass < 2; pass++)
        for (int n = 0; n < displays.Count; n++)
        {
            var display = displays[(home + n) % displays.Count];
            var screen = new Box(display.Bounds);
            var available = pass == 0 ? screen.Clip(new Box(display.WorkArea)) : screen;
            if (PlaceToolbar(capture, available, display.Dpi) is { } slot) return new(strips, slot);
        }
        return new(strips, null);
    }

    private static int Scale(int dips, int dpi) => checked((int)((dips * (long)Math.Max(1, dpi) + 95) / 96));

    private static ToolbarSlot? PlaceToolbar(Box c, Box a, int dpi)
    {
        if (a.Empty) return null;
        // The compact stack lets a side margin host the controls when a full row won't fit.
        for (int form = 0; form < 2; form++)
        {
            int w = Scale(form == 0 ? 256 : 112, dpi), h = Scale(form == 0 ? 44 : 100, dpi);
            if (w > a.R - a.L || h > a.B - a.T) continue;
            long x = Math.Clamp(c.L, a.L, a.R - w), y = Math.Clamp(c.T, a.T, a.B - h);
            for (int pass = 0; pass < 2; pass++)
            {
                int gap = pass == 0 ? Scale(6, dpi) : 0;
                long top = Math.Min(a.B, c.T - gap) - h;
                if (top >= a.T) return Slot(x, top);
                long bottom = Math.Max(a.T, c.B + gap);
                if (bottom <= a.B - h) return Slot(x, bottom);
                long left = Math.Min(a.R, c.L - gap) - w;
                if (left >= a.L) return Slot(left, y);
                long right = Math.Max(a.L, c.R + gap);
                if (right <= a.R - w) return Slot(right, y);
            }
            ToolbarSlot Slot(long sx, long sy) => new(new(checked((int)sx), checked((int)sy), w, h), form != 0);
        }
        return null;
    }

    // Headless diagnostic: no HWNDs, input, or dependency on the machine's connected screens.
    internal static string CheckPlacement()
    {
        Display Screen(int x, int y, int w, int h, int dpi = 96) => new(new(x, y, w, h), new(x, y, w, h), dpi);
        var main = Screen(0, 0, 1920, 1080);
        var left = Screen(-1600, -180, 1600, 900, 144);
        Display[] desktop = [left, main];
        if (!IsSelectable(new(-300, 60, 800, 600), desktop) || !IsSelectable(main.Bounds, desktop) ||
            IsSelectable(new(-1650, 100, 200, 300), desktop) || IsSelectable(new(-800, 780, 400, 240), desktop) ||
            IsSelectable(new(1920, 50, 400, 200), desktop) || IsSelectable(default, desktop))
            throw new InvalidOperationException("Restored region validation accepted a stale region or rejected a visible one.");
        Layout Check(CaptureRegion capture, bool toolbar, params Display[] screens)
        {
            var plan = Calculate(capture, screens);
            if (plan.Toolbar.HasValue != toolbar) throw new InvalidOperationException("Unexpected recording toolbar visibility: " + capture);
            foreach (var strip in plan.Strips) Verify(strip);
            if (plan.Toolbar is { } slot) Verify(slot.Bounds);
            return plan;
            void Verify(CaptureRegion bounds)
            {
                var box = new Box(bounds);
                if (box.Empty || !box.Clip(new Box(capture)).Empty || !Array.Exists(screens, s => box.Clip(new Box(s.Bounds)) == box))
                    throw new InvalidOperationException("Unsafe recording overlay bounds: " + bounds);
            }
        }
        var centered = Check(new(200, 100, 800, 600), true, main);
        if (centered.Strips.Count != 4 || centered.Toolbar!.Value.Bounds.Y >= 100) throw new InvalidOperationException("Missing top toolbar or outline.");
        Check(new(-1800, -300, 1500, 800), true, left, main);
        var other = Check(main.Bounds, true, main, left);
        if (other.Toolbar!.Value.Bounds.Width != 384) throw new InvalidOperationException("Incorrect secondary monitor DPI.");
        if (Check(main.Bounds, false, main).Strips.Count != 0) throw new InvalidOperationException("Fullscreen outline must not enter capture.");
        Check(new(-30, -30, 2000, 1170), false, main);
        var side = Check(new(0, 0, 1808, 1080), true, main);
        if (!side.Toolbar!.Value.Compact || side.Toolbar.Value.Bounds.X != 1808) throw new InvalidOperationException("Exact-fit side placement failed.");
        Check(new(0, 0, 1920, 1040), false, main);
        Check(new(int.MaxValue - 640, 40, 1600, 440), true, Screen(int.MaxValue - 1000, 0, 1000, 600));
        Check(new(int.MinValue, -40, 500, 840), true, Screen(int.MinValue, 0, 1000, 600));
        return "Overlay placement: all rectangles outside capture on clipped, fullscreen, mixed-DPI, exact-fit and signed-coordinate cases.";
    }
}
