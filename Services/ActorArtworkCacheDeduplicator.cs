using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

public sealed record ActorArtworkDuplicate(string PersonId, IReadOnlyList<string> Paths);
public sealed record ActorArtworkDedupResult(int Inspected, int Removed, int Errors, bool Deferred);

/// <summary>Same logical portrait/source/variant AND exact bytes, bounded IO,
/// and fail-closed reference validation. Unknown legacy naming is not proof
/// of redundancy; useful resolutions and original images are never merged.
/// This same detector is used by the health center; analysis never deletes.</summary>
public static partial class ActorArtworkCacheDeduplicator
{
    private static readonly TimeSpan MaintenanceBudget = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan FileBudget = TimeSpan.FromSeconds(3);
    private const long MaximumImageBytes = 32 * 1024 * 1024;
    [GeneratedRegex(@"^person-(?<id>\d+)-(?<source>[a-f0-9]{16})-(?<variant>w\d+)(?: \(\d+\)|-copy(?:-\d+)?)?\.(?<format>jpe?g|png|webp|bmp|gif)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PersonFilePattern();
    [GeneratedRegex(@"person-[\w.-]+(?: \(\d+\)\.[A-Za-z0-9]+)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReferencedFilePattern();
    private sealed record ArtworkKey(string PersonId, string Source, string Role, string Variant, string Format);
    private sealed record Candidate(string Path, ArtworkKey Key, long Length, long Modified)
    {
        public string PersonId => Key.PersonId;
    }

    private static ArtworkKey? KeyFor(string path)
    {
        var match = PersonFilePattern().Match(Path.GetFileName(path));
        return !match.Success ? null : new(match.Groups["id"].Value,
            match.Groups["source"].Value.ToUpperInvariant(), "portrait",
            match.Groups["variant"].Value.ToLowerInvariant(), match.Groups["format"].Value.ToLowerInvariant());
    }

    // Cheap structural validation for old diagnostic snapshots. Byte equality
    // alone cannot make different logical variants into an actionable issue.
    internal static bool SameLogicalVariant(IReadOnlyList<string> paths) => paths.Count > 1 &&
        KeyFor(paths[0]) is { } key && paths.All(path => KeyFor(path) == key);

    private static Candidate Canonical(IEnumerable<Candidate> items, IReadOnlySet<string> references) =>
        items.OrderByDescending(item => references.Contains(Path.GetFileName(item.Path)))
            .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase).First();

    public static void DeduplicateConfirmed(string imagesDirectory,
        CancellationToken cancellationToken = default) =>
        DeduplicateConfirmedAsync(imagesDirectory, cancellationToken).GetAwaiter().GetResult();

    public static async Task<ActorArtworkDedupResult> DeduplicateConfirmedAsync(
        string imagesDirectory, CancellationToken cancellationToken = default)
    {
        var scheduler = BackgroundTaskScheduler.Shared;
        var errors = 0;
        var inspected = 0;
        var removed = 0;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(MaintenanceBudget);
        var token = budget.Token;
        void Failure(string item, Exception error)
        {
            errors++;
            scheduler.WarnCurrentWork($"Un élément du cache a été conservé : {error.Message}");
            BackgroundSchedulerTrace.Event("ACTOR_CACHE_DEDUP_ITEM_FAILED", $"item={item} error={error}");
        }
        BackgroundSchedulerTrace.Event("ACTOR_CACHE_DEDUP_START", $"directory={imagesDirectory}");
        try
        {
            if (!Directory.Exists(imagesDirectory)) return new(0, 0, 0, false);
            scheduler.ReportCurrentWork("Calcul du volume…", item: imagesDirectory);
            var candidates = EnumerateCandidates(imagesDirectory, token, Failure);
            var groups = candidates.GroupBy(item => (item.Key, item.Length))
                .Where(group => group.Count() > 1).Select(group => group.ToArray()).ToArray();
            var total = groups.Sum(group => group.Length);
            scheduler.ReportCurrentWork("Vérification des images", 0, total, "images");
            if (total == 0) return new(0, 0, errors, false);
            using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
            connection.DefaultTimeout = 2;
            var revision = DataVersion(connection);
            var legacyPaths = LegacyPaths(imagesDirectory);
            var legacyStamps = legacyPaths.Select(Stamp).ToArray();
            // One catalogue pass and one pass per legacy file, not a full SQL
            // scan + JSON reread for each duplicate (quadratic old behaviour).
            scheduler.ReportCurrentWork("Vérification des références SQL et des préférences", 0, total, "images");
            var references = await ReadReferencesAsync(connection, legacyPaths, token).ConfigureAwait(false);
            foreach (var group in groups)
            {
                token.ThrowIfCancellationRequested();
                var hashes = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);
                foreach (var candidate in group)
                {
                    token.ThrowIfCancellationRequested();
                    scheduler.ReportCurrentWork("Vérification des images", inspected, total, "images", candidate.Path);
                    try
                    {
                        var hash = await HashAsync(candidate, token).ConfigureAwait(false);
                        if (!hashes.TryGetValue(hash, out var identical)) hashes[hash] = identical = [];
                        identical.Add(candidate);
                    }
                    catch (Exception error) when (IsItemFailure(error, token)) { Failure(candidate.Path, error); }
                    inspected++;
                    scheduler.ReportCurrentWork("Vérification des images", inspected, total, "images", candidate.Path);
                    if (inspected % 32 == 0 || inspected == total)
                        BackgroundSchedulerTrace.Event("ACTOR_CACHE_DEDUP_PROGRESS", $"completed={inspected} total={total} failed={errors}");
                }
                foreach (var identical in hashes.Values.Where(items => items.Count > 1))
                {
                    var canonical = Canonical(identical, references);
                    if (!CanonicalDecodes(canonical.Path)) continue;
                    foreach (var redundant in identical.Where(item => item != canonical))
                    {
                        token.ThrowIfCancellationRequested();
                        if (references.Contains(Path.GetFileName(redundant.Path))) continue;
                        // New references invalidate the proof of non-use.
                        if (revision != DataVersion(connection) || !legacyStamps.SequenceEqual(legacyPaths.Select(Stamp)))
                        {
                            scheduler.WarnCurrentWork("Optimisation reportée : les références du catalogue ont changé.");
                            return new(inspected, removed, errors + 1, true);
                        }
                        try
                        {
                            if (Stamp(canonical.Path) != (canonical.Length, canonical.Modified) ||
                                Stamp(redundant.Path) != (redundant.Length, redundant.Modified))
                                throw new IOException("Image modifiée pendant la vérification; copie conservée.");
                            File.Delete(redundant.Path);
                            removed++;
                            BackgroundSchedulerTrace.Event("ACTOR_CACHE_DEDUPLICATED", $"person={redundant.PersonId} removed={redundant.Path}");
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Failure(redundant.Path, error); }
                    }
                }
            }
            return new(inspected, removed, errors, false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            scheduler.WarnCurrentWork("Optimisation du cache reportée : limite de durée atteinte. Le catalogue est conservé.");
            BackgroundSchedulerTrace.Event("ACTOR_CACHE_DEDUP_STALLED", $"budget_seconds={MaintenanceBudget.TotalSeconds} inspected={inspected}");
            return new(inspected, removed, errors + 1, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or TimeoutException)
        {
            Failure(imagesDirectory, error);
            return new(inspected, removed, errors, true);
        }
        finally
        {
            BackgroundSchedulerTrace.Event("ACTOR_CACHE_DEDUP_COMPLETE", $"inspected={inspected} removed={removed} errors={errors} canceled={token.IsCancellationRequested}");
        }
    }

    public static IReadOnlyList<ActorArtworkDuplicate> FindConfirmedDuplicates(
        string imagesDirectory, CancellationToken cancellationToken = default,
        IReadOnlySet<int>? personIds = null, Action? playbackCheckpoint = null)
    {
        if (!Directory.Exists(imagesDirectory)) return [];
        var duplicates = new List<ActorArtworkDuplicate>();
        var groups = EnumerateCandidates(imagesDirectory, cancellationToken,
                     (item, error) => BackgroundSchedulerTrace.Event("ACTOR_CACHE_DEDUP_ITEM_FAILED", $"item={item} error={error.Message}"),
                     personIds, playbackCheckpoint)
                     .GroupBy(item => (item.Key, item.Length)).Where(group => group.Count() > 1).ToArray();
        if (groups.Length == 0) return [];
        HashSet<string> references;
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
            connection.DefaultTimeout = 2;
            references = ReadReferencesAsync(connection, LegacyPaths(imagesDirectory), cancellationToken).GetAwaiter().GetResult();
        }
        catch (Exception error) when (IsItemFailure(error, cancellationToken) || error is SqliteException)
        {
            BackgroundSchedulerTrace.Event("ACTOR_CACHE_DEDUP_ITEM_FAILED", $"reference_validation_failed={error.Message}");
            return []; // No proof that an unused, reconstructible copy exists.
        }
        foreach (var group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            playbackCheckpoint?.Invoke();
            var hashes = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);
            foreach (var item in group)
            {
                playbackCheckpoint?.Invoke();
                try
                {
                    var hash = HashAsync(item, cancellationToken).GetAwaiter().GetResult();
                    if (!hashes.TryGetValue(hash, out var paths)) hashes[hash] = paths = [];
                    paths.Add(item);
                }
                catch (Exception error) when (IsItemFailure(error, cancellationToken))
                { BackgroundSchedulerTrace.Event("ACTOR_CACHE_DEDUP_ITEM_FAILED", $"item={item.Path} error={error.Message}"); }
            }
            foreach (var identical in hashes.Values.Where(items => items.Count > 1))
            {
                var canonical = Canonical(identical, references);
                if (!CanonicalDecodes(canonical.Path)) continue;
                var redundant = identical.Where(item => item != canonical &&
                    !references.Contains(Path.GetFileName(item.Path))).ToArray();
                if (redundant.Length > 0)
                    duplicates.Add(new(group.Key.Key.PersonId, new[] { canonical.Path }
                        .Concat(redundant.Select(item => item.Path)).ToArray()));
            }
        }
        return duplicates;
    }

    private static bool CanonicalDecodes(string path)
    {
        // The shared maintenance engine also runs outside WPF. Use the same
        // image library as thumbnail preparation, without loading UI services.
        // An unsupported/corrupt format fails closed: retain every copy.
        try
        {
            using var image = System.Drawing.Image.FromFile(path, useEmbeddedColorManagement: true);
            using var decoded = image.GetThumbnailImage(64, 64, null, IntPtr.Zero);
            return image.Width > 0 && image.Height > 0 && decoded.Width > 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            System.Runtime.InteropServices.ExternalException or OutOfMemoryException) { return false; }
    }

    private static List<Candidate> EnumerateCandidates(string directory, CancellationToken token, Action<string, Exception> failed,
        IReadOnlySet<int>? personIds = null, Action? playbackCheckpoint = null)
    {
        var result = new List<Candidate>();
        foreach (var path in Directory.EnumerateFiles(directory, "person-*", SearchOption.TopDirectoryOnly))
        {
            token.ThrowIfCancellationRequested();
            playbackCheckpoint?.Invoke();
            var name = Path.GetFileName(path);
            var key = KeyFor(path);
            if (key is null) continue;
            if (personIds is not null && (!int.TryParse(key.PersonId, out var personId) || !personIds.Contains(personId))) continue;
            try
            {
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > MaximumImageBytes) continue;
                result.Add(new(path, key, info.Length, info.LastWriteTimeUtc.Ticks));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failed(path, error); }
        }
        return result;
    }
    private static bool IsItemFailure(Exception error, CancellationToken token) =>
        error is IOException or UnauthorizedAccessException or TimeoutException || error is OperationCanceledException && !token.IsCancellationRequested;
    private static async Task<string> HashAsync(Candidate item, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(FileBudget);
        await using var stream = new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        var length = 0L;
        int count;
        while ((count = await stream.ReadAsync(buffer, deadline.Token).AsTask()
                   .WaitAsync(FileBudget, deadline.Token).ConfigureAwait(false)) > 0)
        {
            length += count;
            if (length > MaximumImageBytes) throw new IOException("Image trop volumineuse pour la maintenance légère.");
            hash.AppendData(buffer, 0, count);
        }
        if (length != item.Length || Stamp(item.Path) != (item.Length, item.Modified)) throw new IOException("Image modifiée pendant le calcul de signature.");
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    private static async Task<HashSet<string>> ReadReferencesAsync(SqliteConnection connection, string[] legacyPaths, CancellationToken token)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string text)
        {
            token.ThrowIfCancellationRequested();
            foreach (Match match in ReferencedFilePattern().Matches(text)) result.Add(match.Value);
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandTimeout = 2;
            command.CommandText = "SELECT payload FROM media_metadata UNION ALL SELECT summary_payload FROM media_metadata UNION ALL SELECT payload FROM person_metadata";
            using var reader = command.ExecuteReader();
            while (reader.Read()) { token.ThrowIfCancellationRequested(); if (!reader.IsDBNull(0)) Add(reader.GetString(0)); }
        }
        foreach (var path in legacyPaths)
        {
            if (!File.Exists(path)) continue;
            // An unreadable configuration aborts deletion, never proof of non-use.
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(stream);
            var buffer = new char[65536];
            var overlap = "";
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), token).AsTask()
                       .WaitAsync(FileBudget, token).ConfigureAwait(false)) > 0)
            {
                token.ThrowIfCancellationRequested();
                var text = overlap + new string(buffer, 0, count);
                Add(text);
                overlap = text.Length > 512 ? text[^512..] : text;
            }
        }
        return result;
    }
    private static long DataVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandTimeout = 2;
        command.CommandText = "PRAGMA data_version";
        return Convert.ToInt64(command.ExecuteScalar());
    }
    private static (long Length, long Modified) Stamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? (file.Length, file.LastWriteTimeUtc.Ticks) : (-1, 0);
    }
    private static string[] LegacyPaths(string imagesDirectory)
    {
        var metadata = Path.GetDirectoryName(imagesDirectory)!;
        var root = Path.GetDirectoryName(metadata)!;
        return new[] { Path.Combine(metadata, "tmdb-metadata.json"), Path.Combine(root, "session.json"), Path.Combine(root, "session.json.bak"),
            Path.Combine(StorageRootService.Root, "session.json"), Path.Combine(StorageRootService.Root, "session.json.bak") }
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
