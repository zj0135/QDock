using System.Runtime.InteropServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using QDock.Core.Orchestration;

namespace QDock.Worker;

/// <summary>
/// 轻量级宿主机资源监控服务：零第三方依赖跨平台采集 CPU 使用率与内存用量，定期经 IHostMetricsNotifier 广播。
/// </summary>
public sealed class HostMetricsService(
    IHostMetricsNotifier metricsNotifier,
    ILogger<HostMetricsService> logger) : BackgroundService
{
    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(3);

    private readonly record struct CpuSample(ulong Total, ulong Idle);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 启动时先采集一次 CPU 基线，避免首个广播周期缺少基线而产生垃圾值。
        var previousCpuSample = TryReadCpuSample();
        using var timer = new PeriodicTimer(SampleInterval);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var currentCpuSample = TryReadCpuSample();
                    var cpuUsage = CalculateCpuUsage(ref previousCpuSample, currentCpuSample);
                    var memory = HostQuotaGuard.DetectHostMemoryUsage();

                    await metricsNotifier.HostMetricsUpdatedAsync(
                        cpuUsage,
                        memory.UsedMb,
                        memory.TotalMb,
                        stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Host metrics collection failed; will retry on next tick.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal application shutdown.
        }
    }

    private static double CalculateCpuUsage(ref CpuSample? previous, CpuSample? current)
    {
        if (current is not { } cur)
        {
            return 0d;
        }

        if (previous is not { } prev)
        {
            previous = cur;
            return 0d;
        }

        previous = cur;

        // 防止计数器回退或重置导致无符号下溢。
        if (cur.Total < prev.Total || cur.Idle < prev.Idle)
        {
            return 0d;
        }

        var totalDiff = cur.Total - prev.Total;
        if (totalDiff == 0)
        {
            return 0d;
        }

        var idleDiff = cur.Idle - prev.Idle;
        var busyDiff = totalDiff > idleDiff ? totalDiff - idleDiff : 0UL;
        var usage = busyDiff * 100d / totalDiff;
        return Math.Round(Math.Clamp(usage, 0d, 100d), 1);
    }

    private static CpuSample? TryReadCpuSample()
    {
        if (OperatingSystem.IsWindows())
        {
            return TryReadWindowsCpuSample();
        }

        if (OperatingSystem.IsLinux())
        {
            return TryReadLinuxCpuSample();
        }

        return null;
    }

    private static CpuSample? TryReadWindowsCpuSample()
    {
        try
        {
            if (!GetSystemTimes(out var idleTime, out var kernelTime, out var userTime))
            {
                return null;
            }

            // Windows 的 kernelTime 已包含 idleTime，因此 total = kernelTime + userTime。
            var idle = idleTime.ToUInt64();
            var kernel = kernelTime.ToUInt64();
            var user = userTime.ToUInt64();
            return new CpuSample(kernel + user, idle);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static CpuSample? TryReadLinuxCpuSample()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/stat"))
            {
                if (!line.StartsWith("cpu ", StringComparison.Ordinal))
                {
                    continue;
                }

                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                // 至少包含 user nice system idle 4 个计数列（parts[0] 为 "cpu"）。
                if (parts.Length < 5)
                {
                    return null;
                }

                // 最多累加前 8 列（user..steal），避免重复计入 guest / guest_nice。
                var count = Math.Min(parts.Length - 1, 8);
                ulong total = 0;
                ulong idle = 0;

                for (var i = 0; i < count; i++)
                {
                    if (!ulong.TryParse(parts[i + 1], out var value))
                    {
                        return null;
                    }

                    total += value;
                    if (i is 3 or 4) // idle + iowait
                    {
                        idle += value;
                    }
                }

                return new CpuSample(total, idle);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Transient /proc/stat read error; caller keeps previous baseline.
        }

        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;

        public readonly ulong ToUInt64() => ((ulong)HighDateTime << 32) | LowDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(
        out FileTime idleTime,
        out FileTime kernelTime,
        out FileTime userTime);
}
