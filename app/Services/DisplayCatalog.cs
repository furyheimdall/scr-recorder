using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ScrRecorder.Models;

namespace ScrRecorder.Services;

public static class DisplayCatalog
{
    private const int NotFound = unchecked((int)0x887A0002);

    public static IReadOnlyList<DisplayInfo> GetDisplays()
    {
        // DXGI's adapter/output order is the order D3D11 and ddagrab actually use.
        // A temporary per-monitor DPI context prevents virtualized desktop coordinates.
        nint previousDpi = SetThreadDpiAwarenessContext(new nint(-4));
        nint factory = 0;
        var displays = new List<DisplayInfo>();
        try
        {
            Guid iid = new("770aae78-f26f-4dba-a829-253c83d1b387");
            Marshal.ThrowExceptionForHR(CreateDXGIFactory1(ref iid, out factory));
            EnumItem enumerateAdapters = Method<EnumItem>(factory, 12);
            for (uint adapterIndex = 0; ; adapterIndex++)
            {
                int hr = enumerateAdapters(factory, adapterIndex, out nint adapter);
                if (hr == NotFound) break;
                Marshal.ThrowExceptionForHR(hr);
                try
                {
                    EnumItem enumerateOutputs = Method<EnumItem>(adapter, 7);
                    for (uint outputIndex = 0; ; outputIndex++)
                    {
                        hr = enumerateOutputs(adapter, outputIndex, out nint output);
                        if (hr == NotFound) break;
                        Marshal.ThrowExceptionForHR(hr);
                        try
                        {
                            Marshal.ThrowExceptionForHR(Method<GetOutputDescription>(output, 7)(output, out OutputDescription description));
                            if (description.AttachedToDesktop == 0) continue;
                            int width = description.Bounds.Right - description.Bounds.Left;
                            int height = description.Bounds.Bottom - description.Bounds.Top;
                            if (width < 2 || height < 2) continue;
                            string device = description.DeviceName;
                            displays.Add(new DisplayInfo(device,
                                $"{device.Replace("\\\\.\\", string.Empty, StringComparison.Ordinal)} · {width} × {height}",
                                description.Bounds.Left, description.Bounds.Top, width, height,
                                checked((int)adapterIndex), checked((int)outputIndex)));
                        }
                        finally { Marshal.Release(output); }
                    }
                }
                finally { Marshal.Release(adapter); }
            }
            // Remote desktops can expose a real GDI monitor without a DXGI output.
            // Such monitors support screen/region capture, not Desktop Duplication.
            if (!EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (!GetMonitorInfo(monitor, ref info)) return true;
                if (displays.Exists(item => string.Equals(item.DeviceName, info.DeviceName, StringComparison.OrdinalIgnoreCase))) return true;
                int width = info.Bounds.Right - info.Bounds.Left;
                int height = info.Bounds.Bottom - info.Bounds.Top;
                if (width >= 2 && height >= 2)
                    displays.Add(new DisplayInfo(info.DeviceName, $"{info.DeviceName} · {width} × {height} · GDI",
                        info.Bounds.Left, info.Bounds.Top, width, height, -1, -1));
                return true;
            }, 0) && displays.Count == 0)
                throw new InvalidOperationException("Windows에서 사용 가능한 모니터를 찾지 못했습니다.");
        }
        finally
        {
            if (factory != 0) Marshal.Release(factory);
            if (previousDpi != 0) SetThreadDpiAwarenessContext(previousDpi);
        }
        if (displays.Count == 0)
            throw new InvalidOperationException("캡처할 수 있는 Windows 디스플레이가 없습니다. 로컬 데스크톱 세션에서 실행하세요.");
        return displays.AsReadOnly();
    }

    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * nint.Size));

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumItem(nint instance, uint index, out nint result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetOutputDescription(nint instance, out OutputDescription description);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rectangle
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OutputDescription
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public Rectangle Bounds;
        public int AttachedToDesktop;
        public uint Rotation;
        public nint Monitor;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public Rectangle Bounds, WorkArea;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }
    private delegate bool MonitorCallback(nint monitor, nint dc, nint bounds, nint data);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid iid, out nint factory);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SetThreadDpiAwarenessContext(nint dpiContext);
}
