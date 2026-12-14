using System.Threading.RateLimiting;

namespace Civiti.Mcp.Authorization;

/// <summary>
/// Per-admin limits on the admin write tools (tool-inventory.md, rate class <c>write.admin</c>):
/// at most 10 proposals and 10 confirms a minute, and 60 of each an hour, per admin.
/// <para>
/// Kept in process, like the per-user limit on <c>generate_petition_body</c>. Civiti-MCP runs a
/// single replica on Railway; with more, each would keep its own count and the effective limit
/// would multiply.
/// </para>
/// </summary>
public sealed class AdminWriteRateLimits : IDisposable
{
    public const int PerMinute = 10;
    public const int PerHour = 60;

    public PartitionedRateLimiter<Guid> Propose { get; } = Create();

    public PartitionedRateLimiter<Guid> Confirm { get; } = Create();

    private static PartitionedRateLimiter<Guid> Create() => PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<Guid, Guid>(adminId => RateLimitPartition.GetSlidingWindowLimiter(adminId,
            _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = PerMinute,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6,
                QueueLimit = 0
            })),
        PartitionedRateLimiter.Create<Guid, Guid>(adminId => RateLimitPartition.GetFixedWindowLimiter(adminId,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = PerHour,
                Window = TimeSpan.FromHours(1),
                QueueLimit = 0
            })));

    public void Dispose()
    {
        Propose.Dispose();
        Confirm.Dispose();
    }
}
