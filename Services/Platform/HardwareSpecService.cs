using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Zapret2UI.Services.Platform;

/// <summary>
/// Evaluates system hardware specs (RAM, CPU logical cores)
/// to detect if the machine is a low-spec / weak computer.
/// </summary>
public static class HardwareSpecService
{
    private static bool? _cachedIsWeak;
    private static long? _cachedRamMb;

    public static bool IsWeakHardware()
    {
        if (_cachedIsWeak.HasValue) return _cachedIsWeak.Value;

        bool isWeak = DetectWeakHardware();
        _cachedIsWeak = isWeak;
        return isWeak;
    }

    private static bool DetectWeakHardware()
    {
        try
        {
            // 1. Check logical processor cores
            int cores = Environment.ProcessorCount;
            if (cores <= 2) return true; // 1 or 2 logical cores is definitely a weak CPU

            // 2. Check total physical RAM
            long totalRamMb = GetTotalPhysicalMemoryMb();
            if (totalRamMb is > 0 and <= 6144) return true; // <= 6 GB RAM

            // The GPU tier is deliberately NOT part of this. RenderCapability.Tier is filled in by WPF's
            // render thread once it has looked at the device; read from the view model's constructor —
            // before any window — it came back below 2 and flagged a 12-thread, 16 GB, RTX 3050 PC as weak.
            // A machine without usable graphics is handled by MainWindow.Render.cs anyway: it stays in
            // software rendering with the wave throttled.
        }
        catch { }

        return false;
    }

    public static string GetHardwareSummary()
    {
        // No GPU tier here: reading RenderCapability.Tier makes WPF bring up Direct3D (~22 MB, measured),
        // which in lite mode — software rendering — would be loaded just to print a line.
        int cores = Environment.ProcessorCount;
        long ramMb = GetTotalPhysicalMemoryMb();
        string ramStr = ramMb > 0 ? $"{Math.Round(ramMb / 1024.0, 1)} ГБ" : "N/A";
        return $"{cores} ядер, {ramStr} ОЗУ";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
        public MEMORYSTATUSEX() => dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    public static long GetTotalPhysicalMemoryMb()
    {
        if (_cachedRamMb.HasValue) return _cachedRamMb.Value;
        try
        {
            var status = new MEMORYSTATUSEX();
            if (GlobalMemoryStatusEx(status))
            {
                long mb = (long)(status.ullTotalPhys / (1024 * 1024));
                _cachedRamMb = mb;
                return mb;
            }
        }
        catch { }
        return 0;
    }
}
