namespace FusePlayer.Services;

// Keep the original lease columns for old binaries and pairing history.
// The permanent grant is separate and never overrides a revoked authorization.
internal static class PairedDeviceLifetime
{
    internal const long LegacyTicks = 30L * TimeSpan.TicksPerDay;
    internal const string PermanentPrefix = "mobile_permanent_session:";
    internal const string PermanentSql =
        "EXISTS (SELECT 1 FROM catalog_state permanent WHERE permanent.key=$permanent || s.id AND permanent.value='1')";
    internal const string ActiveSql = "(s.expires_utc>$now OR " + PermanentSql + ")";
}
