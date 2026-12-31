using System.Security.Cryptography;
using System.Text;
using System.IO;

namespace FusePlayer.Services;

/// <summary>
/// Stocke le jeton TMDB uniquement pour l'utilisateur Windows courant.
/// Le jeton n'est ni intégré à Fuse, ni exporté, ni écrit dans session.json.
/// </summary>
public sealed class TmdbCredentialStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Fuze.Player.TMDB.v1");
    private readonly string _filePath = Path.Combine(
        StorageRootService.Root, "tmdb-token.dat");

    public bool HasToken => !string.IsNullOrWhiteSpace(LoadToken());

    public string? LoadToken()
    {
        try
        {
            if (!File.Exists(_filePath))
                return null;

            var encrypted = File.ReadAllBytes(_filePath);
            var bytes = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            var token = Encoding.UTF8.GetString(bytes).Trim();
            return string.IsNullOrWhiteSpace(token) ? null : token;
        }
        catch (Exception exception) when (exception is CryptographicException or IOException or
                                          UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool SaveToken(string? token)
    {
        var normalized = token?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
            return DeleteToken();

        var temporaryPath = _filePath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(normalized), Entropy,
                DataProtectionScope.CurrentUser);
            File.WriteAllBytes(temporaryPath, encrypted);
            File.Move(temporaryPath, _filePath, true);
            return true;
        }
        catch (Exception exception) when (exception is CryptographicException or IOException or
                                          UnauthorizedAccessException)
        {
            TryDelete(temporaryPath);
            return false;
        }
    }

    public bool DeleteToken()
    {
        try
        {
            if (File.Exists(_filePath))
                File.Delete(_filePath);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Nettoyage opportuniste uniquement.
        }
    }
}
