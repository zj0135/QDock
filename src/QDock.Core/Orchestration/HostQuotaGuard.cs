using System.Runtime.InteropServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QDock.Core.Configuration;
using QDock.Core.Domain;
using QDock.Core.Persistence;

namespace QDock.Core.Orchestration;

public sealed record QuotaEvaluation(
    bool Allowed,
    long ActiveMemoryMb,
    long EffectiveMemoryLimitMb,
    int ActiveSystemInstances,
    int MaxSystemInstances,
    string? RejectionReason,
    Guid? ReservationId = null,
    bool IsConflict = false);

/// <summary>
/// 宿主机资源配额卫士：通过 SemaphoreSlim 串行化创建/重启阶段的配额预扣，防止并发请求超卖。
/// 活跃实例口径：数据库处于 Provisioning / Starting / Running / Stopping 的实例，加上尚未落库为活跃态的在途预扣。
/// </summary>
public sealed class HostQuotaGuard(
    IServiceScopeFactory scopeFactory,
    IOptions<QDockOptions> options,
    ILogger<HostQuotaGuard> logger) : IDisposable
{
    private sealed record Reservation(Guid ReservationId, string InstanceId, RuntimeMode Mode, long MemoryMb);

    private sealed record ActiveInstanceRow(string Id, RuntimeMode Mode, long MemoryMb);

    private readonly QDockOptions _options = options.Value;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Reservation> _reservations = new(StringComparer.Ordinal);
    private readonly Lazy<long> _hostTotalMemoryMb = new(DetectHostTotalMemoryMb);

    public long HostTotalMemoryMb => _hostTotalMemoryMb.Value;

    public void Dispose() => _gate.Dispose();

    /// <summary>
    /// 纯计算评估函数（便于单元测试）：检查系统级并发上限与内存配额。
    /// </summary>
    public static QuotaEvaluation Evaluate(
        long hostTotalMemoryMb,
        double maxMemoryRatio,
        int maxSystemInstances,
        long activeMemoryMb,
        int activeSystemInstances,
        RuntimeMode requestedMode,
        long requestedMemoryMb)
    {
        var ratio = double.IsFinite(maxMemoryRatio) ? Math.Clamp(maxMemoryRatio, 0d, 1d) : 0d;
        var effectiveLimitMb = (long)Math.Floor(Math.Max(hostTotalMemoryMb, 0) * ratio);
        var effectiveSystemLimit = Math.Max(maxSystemInstances, 0);
        var safeActiveMemoryMb = Math.Max(activeMemoryMb, 0);
        var safeRequestedMemoryMb = Math.Max(requestedMemoryMb, 0);

        if (requestedMode == RuntimeMode.SystemModeDesktop &&
            activeSystemInstances >= effectiveSystemLimit)
        {
            return new QuotaEvaluation(
                false,
                safeActiveMemoryMb,
                effectiveLimitMb,
                activeSystemInstances,
                effectiveSystemLimit,
                $"系统级实例并发数已达上限（{activeSystemInstances}/{effectiveSystemLimit}）。");
        }

        if (safeRequestedMemoryMb > effectiveLimitMb - safeActiveMemoryMb)
        {
            return new QuotaEvaluation(
                false,
                safeActiveMemoryMb,
                effectiveLimitMb,
                activeSystemInstances,
                effectiveSystemLimit,
                $"宿主机内存配额不足：活跃实例已分配 {safeActiveMemoryMb} MB，本次请求 {safeRequestedMemoryMb} MB，" +
                $"超过上限 {effectiveLimitMb} MB（宿主机总内存 {hostTotalMemoryMb} MB × {ratio * 100:0.#}%）。");
        }

        return new QuotaEvaluation(
            true,
            safeActiveMemoryMb,
            effectiveLimitMb,
            activeSystemInstances,
            effectiveSystemLimit,
            null);
    }

    /// <summary>
    /// 尝试为指定实例预扣配额。成功返回 Allowed=true 及唯一 ReservationId；同一实例已有在途预扣时返回冲突，防止并发重复操作互相干扰。
    /// </summary>
    public async Task<QuotaEvaluation> TryReserveAsync(
        string instanceId,
        RuntimeMode mode,
        long memoryMb,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var activeRows = await LoadActiveInstancesAsync(ct);
            long activeMemoryMb = 0;
            var activeSystemInstances = 0;

            // 数据库活跃实例与在途预扣可能指向同一实例（例如刚迁移到 Running 但尚未释放预扣），按实例去重统计。
            foreach (var row in activeRows)
            {
                if (_reservations.ContainsKey(row.Id))
                {
                    continue;
                }

                activeMemoryMb += row.MemoryMb;
                if (row.Mode == RuntimeMode.SystemModeDesktop)
                {
                    activeSystemInstances++;
                }
            }

            foreach (var reservation in _reservations.Values)
            {
                activeMemoryMb += reservation.MemoryMb;
                if (reservation.Mode == RuntimeMode.SystemModeDesktop)
                {
                    activeSystemInstances++;
                }
            }

            var effectiveLimitMb = (long)Math.Floor(
                HostTotalMemoryMb * (double.IsFinite(_options.MaxMemoryRatio) ? Math.Clamp(_options.MaxMemoryRatio, 0d, 1d) : 0d));
            if (_reservations.ContainsKey(instanceId))
            {
                return new QuotaEvaluation(
                    false,
                    activeMemoryMb,
                    effectiveLimitMb,
                    activeSystemInstances,
                    Math.Max(_options.MaxSystemInstances, 0),
                    $"实例 '{instanceId}' 正在执行创建或启动，请勿重复操作。",
                    IsConflict: true);
            }

            var evaluation = Evaluate(
                HostTotalMemoryMb,
                _options.MaxMemoryRatio,
                _options.MaxSystemInstances,
                activeMemoryMb,
                activeSystemInstances,
                mode,
                memoryMb);

            if (!evaluation.Allowed)
            {
                logger.LogWarning(
                    "Quota reservation rejected for instance {InstanceId} ({Mode}, {MemoryMb} MB): {Reason}",
                    instanceId, mode, memoryMb, evaluation.RejectionReason);
                return evaluation;
            }

            var reservationId = Guid.NewGuid();
            _reservations[instanceId] = new Reservation(reservationId, instanceId, mode, memoryMb);
            logger.LogInformation(
                "Quota reserved for instance {InstanceId} ({Mode}, {MemoryMb} MB); active {ActiveMemoryMb}/{LimitMb} MB",
                instanceId, mode, memoryMb, activeMemoryMb, evaluation.EffectiveMemoryLimitMb);
            return evaluation with { ReservationId = reservationId };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 释放指定预扣租约（按 ReservationId 校验，防止并发冲突请求误释放其他请求的在途预扣）。
    /// </summary>
    public async Task ReleaseAsync(string instanceId, Guid? reservationId)
    {
        if (reservationId is null)
        {
            return;
        }

        await _gate.WaitAsync();
        try
        {
            if (_reservations.TryGetValue(instanceId, out var existing) &&
                existing.ReservationId == reservationId.Value)
            {
                _reservations.Remove(instanceId);
                logger.LogDebug("Quota reservation released for instance {InstanceId}", instanceId);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<ActiveInstanceRow>> LoadActiveInstancesAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();
        return await db.Instances
            .AsNoTracking()
            .Where(i =>
                i.Status == InstanceStatus.Provisioning ||
                i.Status == InstanceStatus.Starting ||
                i.Status == InstanceStatus.Running ||
                i.Status == InstanceStatus.Stopping)
            .Select(i => new ActiveInstanceRow(i.Id, i.Mode, i.MemoryMb))
            .ToListAsync(ct);
    }

    /// <summary>
    /// 跨平台获取宿主机物理内存总量（MB）：Linux 读取 /proc/meminfo 并结合 .NET cgroup 感知视图取较小值，
    /// Windows 调用 GlobalMemoryStatusEx，失败时回退 GC 视图。
    /// </summary>
    public static long DetectHostTotalMemoryMb()
    {
        var availableBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var gcTotalMb = availableBytes > 0 ? availableBytes / (1024L * 1024L) : 0;

        if (OperatingSystem.IsLinux())
        {
            var linuxTotal = TryReadLinuxMemTotalMb();
            if (linuxTotal is > 0)
            {
                return gcTotalMb > 0 ? Math.Min(linuxTotal.Value, gcTotalMb) : linuxTotal.Value;
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            var windowsTotal = TryReadWindowsTotalMemoryMb();
            if (windowsTotal is > 0)
            {
                return windowsTotal.Value;
            }
        }

        return gcTotalMb;
    }

    private static long? TryReadLinuxMemTotalMb()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (!line.StartsWith("MemTotal:", StringComparison.Ordinal))
                {
                    continue;
                }

                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && long.TryParse(parts[1], out var kilobytes) && kilobytes > 0)
                {
                    return kilobytes / 1024L;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fall back to GC memory info.
        }

        return null;
    }

    private static long? TryReadWindowsTotalMemoryMb()
    {
        try
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status) || status.TotalPhys == 0)
            {
                return null;
            }

            return (long)(status.TotalPhys / (1024UL * 1024UL));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
