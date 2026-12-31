namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    internal enum CloseActivityKind { Download, Playing, Paused, Cast, RecentStream }
    internal sealed record CloseActivity(string Device, bool Owner, string Title, CloseActivityKind Kind);
    private readonly record struct CloseKey(string Session, string Work, bool Reported);
    private sealed record CloseSignal(CloseActivity Activity, long LastSeen);
    private static readonly object CloseActivityGate = new();
    private static readonly Dictionary<CloseKey, CloseSignal> CloseSignals = [];

    private static bool IsLiveCloseActivity(CloseSignal signal, long now) =>
        now - signal.LastSeen <= (signal.Activity.Kind switch
        {
            CloseActivityKind.Download => 20_000,
            CloseActivityKind.RecentStream or CloseActivityKind.Cast => 45_000,
            _ => 55_000
        });

    private static void RecordCloseActivity(LocalAccounts.ConnectedAccount account, string work,
        string title, CloseActivityKind kind, bool reported = false)
    {
        lock (CloseActivityGate)
        {
            var now = Environment.TickCount64;
            var key = new CloseKey(account.SessionId, work, reported);
            if (!CloseSignals.ContainsKey(key) && CloseSignals.Count >= 256)
            {
                foreach (var old in CloseSignals.Where(entry => !IsLiveCloseActivity(entry.Value, now)).ToArray())
                    CloseSignals.Remove(old.Key);
                if (CloseSignals.Count >= 256)
                    CloseSignals.Remove(CloseSignals.MinBy(entry => entry.Value.LastSeen).Key);
            }
            CloseSignals[key] = new(new(account.DeviceName, account.IsOwner, title, kind), now);
        }
    }

    private static void RecordReportedCloseActivity(LocalAccounts.ConnectedAccount account, string state, string? title)
    {
        if (state is not ("idle" or "playing" or "paused")) return;
        lock (CloseActivityGate)
        {
            var key = new CloseKey(account.SessionId, "", true);
            CloseSignals.Remove(key);
            if (state == "idle")
            {
                foreach (var row in CloseSignals.Where(entry => entry.Key.Session == account.SessionId &&
                    entry.Value.Activity.Kind == CloseActivityKind.RecentStream).ToArray())
                    CloseSignals.Remove(row.Key);
                return;
            }
            if (title is not null) RecordCloseActivity(account, "", title,
                state == "playing" ? CloseActivityKind.Playing : CloseActivityKind.Paused, reported: true);
        }
    }

    private static void ForgetCloseWork(string session, string work)
    {
        lock (CloseActivityGate) CloseSignals.Remove(new(session, work, false));
    }

    private static void ClearCloseActivities()
    {
        lock (CloseActivityGate) CloseSignals.Clear();
    }

    internal static void ForgetDeviceCloseActivity(string session)
    {
        lock (CloseActivityGate)
            foreach (var row in CloseSignals.Keys.Where(key => key.Session == session).ToArray())
                CloseSignals.Remove(row);
    }

    internal static CloseActivity[] GetCloseActivities()
    {
        lock (CloseActivityGate)
        {
            var now = Environment.TickCount64;
            var active = CloseSignals.Where(row => IsLiveCloseActivity(row.Value, now)).ToArray();
            // Keep one row for a title playing on a device even if both the
            // receiver and the phone are still asking for video blocks.
            return active.GroupBy(row => (row.Key.Session, row.Value.Activity.Title,
                    Download: row.Value.Activity.Kind == CloseActivityKind.Download))
                .Select(group => group.OrderBy(row => row.Value.Activity.Kind).ThenByDescending(row => row.Value.LastSeen).First().Value.Activity)
                .OrderBy(row => row.Kind).ThenBy(row => row.Device, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
    }
}
