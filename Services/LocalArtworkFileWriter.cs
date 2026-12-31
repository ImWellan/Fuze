using System.IO;

namespace FusePlayer.Services;

internal static class LocalArtworkFileWriter
{
    internal static async Task<long> PublishAsync(Stream source, string destination,
        Func<long, bool> quota, CancellationToken ct)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = File.Create(temporary))
            {
                await source.CopyToAsync(output, ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            var length = new FileInfo(temporary).Length;
            if (length == 0 || !LibraryThumbnailStore.IsImageReadable(temporary))
                throw new IOException("L’image téléchargée est vide ou non décodable ; l’ancienne image est conservée.");
            if (!quota(length)) throw new IOException("Quota de cache atteint ; téléchargement à réessayer.");
            File.Move(temporary, destination, true);
            return length;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
