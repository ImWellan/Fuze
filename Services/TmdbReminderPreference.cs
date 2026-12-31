using System.IO;

namespace FusePlayer.Services;

// This preference is independent of player-session recovery and is not a credential.
internal static class TmdbReminderPreference
{
    private static string MarkerPath => Path.Combine(StorageRootService.ConfigRoot, "tmdb-reminder-disabled");

    internal static bool IsSuppressed => File.Exists(MarkerPath);

    internal static bool TrySave(bool suppress)
    {
        try
        {
            var path = MarkerPath;
            if (suppress)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var marker = File.Open(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
