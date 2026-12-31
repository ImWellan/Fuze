using System.Numerics;

namespace FusePlayer.Services;

internal sealed partial class NavigationService
{
    private BigInteger _recentRetentionDays;

    // Removed identities only. Other content changes send an empty list;
    // subscribers can preserve an open menu's rows and delayed recency.
    internal event Action<IReadOnlyList<NavigationDestinationKey>>? RecentPagesChanged;

    internal void SetRecentRetentionDays(BigInteger days)
    {
        _recentRetentionDays = BigInteger.Max(BigInteger.Zero, days);
        if (PruneExpiredRecentPages() == 0) RecentPagesChanged?.Invoke([]);
    }

    internal static DateTime NormalizeVisitUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value
    };

    private DateTime EffectiveRecentVisitUtc(RecentNavigationPage page)
    {
        var committed = NormalizeVisitUtc(page.VisitedUtc);
        return _pendingRecentVisit is { } visit && visit.EntryId == page.Id &&
            NormalizeVisitUtc(visit.VisitedUtc) > committed
            ? NormalizeVisitUtc(visit.VisitedUtc) : committed;
    }

    internal DateTime? NextRecentExpirationUtc
    {
        get
        {
            if (_recentClosing || _recentRetentionDays.IsZero || _recentPages.Count == 0) return null;
            var lastVisit = _recentPages.Min(EffectiveRecentVisitUtc);
            var availableDays = (DateTime.MaxValue.Ticks - lastVisit.Ticks) / TimeSpan.TicksPerDay;
            // No representable deadline: keep the chosen value intact and
            // avoid scheduling a timer for an expiry that cannot occur.
            return _recentRetentionDays > availableDays ? null
                : lastVisit.AddTicks((long)_recentRetentionDays * TimeSpan.TicksPerDay);
        }
    }

    internal int PruneExpiredRecentPages(DateTime? nowUtc = null)
    {
        if (_recentClosing || _recentRetentionDays.IsZero || _recentPages.Count == 0) return 0;
        var now = NormalizeVisitUtc(nowUtc ?? DateTime.UtcNow);
        if (_recentRetentionDays > now.Ticks / TimeSpan.TicksPerDay) return 0;
        var cutoffTicks = now.Ticks - (long)_recentRetentionDays * TimeSpan.TicksPerDay;
        var expired = _recentPages.Where(page => EffectiveRecentVisitUtc(page).Ticks < cutoffTicks).ToArray();
        if (expired.Length == 0) return 0;
        var ids = expired.Select(page => page.Id).ToHashSet();
        _recentPages.RemoveAll(page => ids.Contains(page.Id)); // Remaining order unchanged.
        if (_pendingRecentVisit is { } pending && ids.Contains(pending.EntryId)) _pendingRecentVisit = null;
        RecentContentVersion++;
        // Checkpoint through the existing coalesced, atomic single writer,
        // before publishing availability to the UI. No synchronous disk I/O.
        QueueRecentSave();
        UiPerformanceTrace.Event("NAV_RECENT_EXPIRED",
            $"removed={expired.Length} remaining={_recentPages.Count} retention_days={_recentRetentionDays}");
        RecentPagesChanged?.Invoke(expired.Select(page => page.Identity).ToArray());
        return expired.Length;
    }
}
