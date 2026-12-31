using System.Globalization;
using System.IO;

namespace FusePlayer.Playback;

public sealed partial class MpvPlayer
{
    private const int InitialPlaybackBufferSeconds = 60;
    private const int PlaybackCacheTargetSeconds = 60;
    private const int PlaybackCacheHysteresisSeconds = 0;
    private const int ContinuousPlaybackCacheSeconds = 24 * 60 * 60;
    private const string ContinuousForwardBufferBytes = "4GiB";
    private const string ContinuousBackwardBufferBytes = "512MiB";

    private bool _bufferingEnabled = true;
    private AdaptiveCacheProfile? _appliedCacheProfile;
    private bool _initialCachePauseActive;
    private bool _continuousCachePromoted;

    private readonly record struct AdaptiveCacheProfile(
        bool DirectLocalFile,
        bool CacheOnDisk,
        int ForwardSeconds,
        int HysteresisSeconds,
        string MaximumForwardBytes,
        string MaximumBackwardBytes);

    private void ResetPlaybackCacheProfile(string location)
    {
        _appliedCacheProfile = null;
        _continuousCachePromoted = false;
        _initialCachePauseActive = false;
        ApplyAdaptiveCacheProfile(location);
    }

    public bool SetBufferingEnabled(bool enabled)
    {
        _bufferingEnabled = enabled;
        var directLocalFile = _media is not null &&
            SelectAdaptiveCacheProfile(_media.Location).DirectLocalFile;
        _appliedCacheProfile = null;
        _continuousCachePromoted = false;
        _initialCachePauseActive = enabled && !directLocalFile;
        if (!_initialized)
            return true;

        var cache = SetProperty("cache", enabled ? "yes" : "no");
        var pause = SetProperty("cache-pause", enabled ? "yes" : "no");
        var initial = SetProperty("cache-pause-initial",
            enabled && !directLocalFile ? "yes" : "no");
        SetProperty("cache-pause-wait", InitialPlaybackBufferSeconds.ToString(
            CultureInfo.InvariantCulture));
        return cache && pause && initial;
    }

    private void SetPlaybackCacheOptions()
    {
        SetOption("cache", _bufferingEnabled ? "yes" : "no");
        // Profil de départ court; le profil exact (local/réseau) est appliqué
        // juste avant chaque loadfile sans retarder la première image.
        SetOption("cache-on-disk", "no");
        SetOption("cache-secs", PlaybackCacheTargetSeconds.ToString(
            CultureInfo.InvariantCulture));
        SetOption("demuxer-readahead-secs", PlaybackCacheTargetSeconds.ToString(
            CultureInfo.InvariantCulture));
        SetOption("demuxer-hysteresis-secs", PlaybackCacheHysteresisSeconds.ToString(
            CultureInfo.InvariantCulture));
        SetOption("demuxer-max-bytes", "256MiB");
        SetOption("demuxer-max-back-bytes", "128MiB");
        SetOption("demuxer-donate-buffer", "no");
        SetOption("demuxer-seekable-cache", "yes");
        SetOption("cache-pause", _bufferingEnabled ? "yes" : "no");
        // Le profil propre au fichier est appliqué juste avant loadfile. Le
        // profil global ne doit jamais imposer une attente à un fichier local.
        SetOption("cache-pause-initial", "no");
        SetOption("cache-pause-wait", InitialPlaybackBufferSeconds.ToString(
            CultureInfo.InvariantCulture));
    }

    private void UpdatePlaybackCacheForPauseState(bool paused)
    {
        if (!paused && (!_initialCachePauseActive ||
            GetDouble("cache-buffering-state", 0) >= 100 ||
            GetDouble("demuxer-cache-time", 0) >= InitialPlaybackBufferSeconds))
            PromoteToContinuousCache();
    }

    private void ApplyAdaptiveCacheProfile(string location)
    {
        var profile = SelectAdaptiveCacheProfile(location);

        if (!_initialized || !_bufferingEnabled)
            return;
        if (_appliedCacheProfile == profile)
            return;

        // mpv garde le démultiplexage sur son propre thread et remplit une
        // réserve initiale courte. L'hystérésis est nulle : après le démarrage,
        // le remplissage peut donc se poursuivre sans retomber artificiellement
        // par blocs avant de recommencer.
        SetProperty("cache", "yes");
        SetProperty("cache-on-disk", profile.CacheOnDisk ? "yes" : "no");
        SetProperty("cache-secs", profile.ForwardSeconds.ToString(CultureInfo.InvariantCulture));
        SetProperty("demuxer-readahead-secs", profile.ForwardSeconds.ToString(CultureInfo.InvariantCulture));
        SetProperty("demuxer-hysteresis-secs", profile.HysteresisSeconds.ToString(CultureInfo.InvariantCulture));
        SetProperty("demuxer-max-bytes", profile.MaximumForwardBytes);
        SetProperty("demuxer-max-back-bytes", profile.MaximumBackwardBytes);
        SetProperty("demuxer-donate-buffer", "no");
        SetProperty("demuxer-seekable-cache", "yes");
        SetProperty("cache-pause", "yes");
        // Un fichier local est directement cherchable : attendre une réserve
        // initiale avant la première image ne fait qu'ajouter un délai. Il
        // démarre immédiatement pendant que la minute d'avance se remplit.
        // Les sources lentes ou réseau, elles, attendent cette réserve.
        _initialCachePauseActive = !profile.DirectLocalFile;
        SetProperty("cache-pause-initial",
            _initialCachePauseActive ? "yes" : "no");
        SetProperty("cache-pause-wait", InitialPlaybackBufferSeconds.ToString(
            CultureInfo.InvariantCulture));
        _appliedCacheProfile = profile;
    }

    private void PromoteToContinuousCache()
    {
        if (!_initialized || !_bufferingEnabled || _continuousCachePromoted)
            return;

        _continuousCachePromoted = true;
        _initialCachePauseActive = false;

        // La minute initiale n'est qu'un filet de sécurité. Une fois la
        // lecture démarrée, mpv doit alimenter le cache en continu, sans
        // attendre que la réserve retombe à 15 secondes avant de recommencer.
        // Une valeur élevée laisse la limite réelle être déterminée par le
        // budget mémoire/disque plutôt que par des tranches temporelles.
        SetProperty("cache-secs", ContinuousPlaybackCacheSeconds.ToString(
            CultureInfo.InvariantCulture));
        SetProperty("demuxer-readahead-secs", ContinuousPlaybackCacheSeconds.ToString(
            CultureInfo.InvariantCulture));
        SetProperty("demuxer-hysteresis-secs", "0");
        SetProperty("demuxer-max-bytes", ContinuousForwardBufferBytes);
        SetProperty("demuxer-max-back-bytes", ContinuousBackwardBufferBytes);
        SetProperty("cache-pause-initial", "no");
        // Une éventuelle sous-alimentation après le démarrage doit reprendre
        // dès qu'une courte avance est disponible, et non après une nouvelle
        // attente artificielle d'une minute.
        SetProperty("cache-pause-wait", "1");
    }

    private static AdaptiveCacheProfile SelectAdaptiveCacheProfile(string location)
    {
        if (TryGetLocalFilePath(location, out var localPath) &&
            !localPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            try
            {
                var root = Path.GetPathRoot(localPath);
                if (!string.IsNullOrWhiteSpace(root) &&
                    new DriveInfo(root).DriveType == DriveType.Fixed)
                {
                    // Direct Play local : une petite réserve lisse le démarrage
                    // sans obliger mpv à préparer plusieurs minutes avant la
                    // première image. Le fichier reste directement cherchable.
                    return new AdaptiveCacheProfile(
                        DirectLocalFile: true,
                        CacheOnDisk: false,
                        ForwardSeconds: PlaybackCacheTargetSeconds,
                        HysteresisSeconds: PlaybackCacheHysteresisSeconds,
                        MaximumForwardBytes: "256MiB",
                        MaximumBackwardBytes: "128MiB");
                }
            }
            catch (IOException)
            {
                // Une racine indisponible est traitée comme une source lente.
            }
            catch (UnauthorizedAccessException)
            {
                // Même politique prudente si Windows refuse d'interroger le lecteur.
            }
        }

        // Réseau, URL, disque amovible ou source inconnue : le cache sur disque
        // continue de se remplir en arrière-plan, mais l'ouverture ne prépare
        // qu'une courte réserve initiale.
        return new AdaptiveCacheProfile(
            DirectLocalFile: false,
            CacheOnDisk: true,
            ForwardSeconds: PlaybackCacheTargetSeconds,
            HysteresisSeconds: PlaybackCacheHysteresisSeconds,
            MaximumForwardBytes: "512MiB",
            MaximumBackwardBytes: "256MiB");
    }

    internal static bool TryGetLocalFilePath(string location, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(location))
            return false;

        if (Uri.TryCreate(location, UriKind.Absolute, out var uri))
        {
            if (!uri.IsFile)
                return false;

            path = uri.LocalPath;
            return !string.IsNullOrWhiteSpace(path);
        }

        if (!Path.IsPathFullyQualified(location))
            return false;

        path = location;
        return true;
    }
}
