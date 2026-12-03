using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace WinModes.Core.Monitoring;

/// <summary>Read-only figures shown in the app header: memory, process count and running services.</summary>
public sealed record SystemSnapshot(double TotalMemoryGb, double UsedMemoryGb, int ProcessCount, int RunningServiceCount)
{
    public double UsedMemoryPercent => TotalMemoryGb <= 0 ? 0 : UsedMemoryGb / TotalMemoryGb * 100;
    public double FreeMemoryGb => TotalMemoryGb - UsedMemoryGb;

    public static SystemSnapshot Capture()
    {
        var memory = SystemMonitor.SampleMemory();
        var processCount = ReadProcessCount();
        var services = ServiceController.GetServices();
        try
        {
            return new SystemSnapshot(
                memory.TotalGb,
                memory.UsedGb,
                processCount,
                services.Count(service => service.Status == ServiceControllerStatus.Running));
        }
        finally
        {
            foreach (var service in services)
            {
                service.Dispose();
            }
        }
    }

    private static int ReadProcessCount()
    {
        var info = new PerformanceInformation { Size = (uint)Marshal.SizeOf<PerformanceInformation>() };
        if (!GetPerformanceInfo(ref info, info.Size))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return (int)info.ProcessCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Size;
        public nuint CommitTotal;
        public nuint CommitLimit;
        public nuint CommitPeak;
        public nuint PhysicalTotal;
        public nuint PhysicalAvailable;
        public nuint SystemCache;
        public nuint KernelTotal;
        public nuint KernelPaged;
        public nuint KernelNonpaged;
        public nuint PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(ref PerformanceInformation information, uint size);
}
