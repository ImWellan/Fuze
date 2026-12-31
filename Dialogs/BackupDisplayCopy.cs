using System.Globalization;
using System.Text.RegularExpressions;
using FusePlayer.Services;

namespace FusePlayer;

/// <summary>Presentation of persisted backup reasons. Localizing the list
/// must not change the manifest, restoration identity or the on-disk name.</summary>
internal static class BackupDisplayCopy
{
    private static readonly Regex RenameCount = new(
        @"^Renommage de ([0-9]+) élément\(s\)$", RegexOptions.CultureInvariant);
    private static readonly Regex PlaylistCount = new(
        @"^Suppression de ([0-9]+) playlist\(s\)$", RegexOptions.CultureInvariant);
    private static readonly (string Prefix, string Key)[] TargetReasons =
    [
        ("Synchronisation de ", "Settings.Backup.Reason.SyncLibrary"),
        ("Désynchronisation de ", "Settings.Backup.Reason.UnsyncLibrary"),
        ("Modification de la playlist ", "Settings.Backup.Reason.EditPlaylist"),
        ("Suppression de la médiathèque ", "Settings.Backup.Reason.RemoveLibrary"),
        ("Réparation des associations de ", "Settings.Backup.Reason.RepairMatches"),
        ("Reconstruction de l’index ", "Settings.Backup.Reason.RebuildIndex"),
        ("Regroupement de versions : ", "Settings.Backup.Reason.GroupVersions"),
        ("Avant restauration de ", "Settings.Backup.Reason.BeforeRestore"),
        ("Annulation de l’opération ", "Settings.Backup.Reason.UndoOperation")
    ];

    internal static string Row(FuzeBackupManifest manifest)
    {
        var kind = manifest.Kind switch
        {
            FuzeBackupKind.Manual => LocalizationService.GetKey("Settings.Backup.Kind.Manual"),
            FuzeBackupKind.PreOperation => LocalizationService.GetKey("Settings.Backup.Kind.PreOperation"),
            _ => LocalizationService.GetKey("Settings.Backup.Kind.Automatic")
        };
        var date = manifest.CreatedUtc.ToLocalTime();
        return string.IsNullOrWhiteSpace(manifest.Reason)
            ? LocalizationService.FormatKey("Settings.Backup.SnapshotWithoutReason", date, kind)
            : LocalizationService.FormatKey("Settings.Backup.SnapshotWithReason", date, kind, Reason(manifest.Reason));
    }

    internal static string Reason(string reason)
    {
        var key = reason switch
        {
            "Créée depuis les paramètres" => "Settings.Backup.Reason.CreatedInSettings",
            "Fréquence programmée" => "Settings.Backup.Reason.Scheduled",
            "Synchronisation globale" => "Settings.Backup.Reason.SyncAll",
            "Anciennes entrées retirées — confirmation utilisateur" => "Settings.Backup.Reason.RemoveOldEntries",
            "Fichiers réellement supprimés — confirmation utilisateur" => "Settings.Backup.Reason.DeleteFiles",
            "Nettoyage ciblé de métadonnées — confirmation utilisateur" => "Settings.Backup.Reason.ClearMetadata",
            "Relocalisation confirmée d’un fichier" => "Settings.Backup.Reason.RelinkFile",
            "Réparation du chemin d’une playlist" => "Settings.Backup.Reason.RepairPlaylist",
            "Annulation d’une opération ciblée sur les fichiers du catalogue" => "Settings.Backup.Reason.UndoCatalogueFiles",
            "Rattachement d’une version de film" => "Settings.Backup.Reason.AttachVersion",
            "Détachement d’une version de film" => "Settings.Backup.Reason.DetachVersion",
            "Déplacement du cache" => "Settings.Backup.Reason.MoveCache",
            "Avant transfert de PC" => "Settings.Backup.Reason.BeforeTransfer",
            _ => null
        };
        if (key is not null) return LocalizationService.GetKey(key);

        if (TryCount(RenameCount, reason, out var count))
            return LocalizationService.FormatKey("Settings.Backup.Reason.RenameItems", count);
        if (TryCount(PlaylistCount, reason, out count))
            return LocalizationService.FormatKey("Settings.Backup.Reason.DeletePlaylists", count);
        foreach (var (prefix, resource) in TargetReasons)
            if (reason.Length > prefix.Length && reason.StartsWith(prefix, StringComparison.Ordinal))
                return LocalizationService.FormatKey(resource, reason[prefix.Length..]);

        // Preserve older/imported reasons that Fuze does not recognize.
        return reason;
    }

    private static bool TryCount(Regex pattern, string reason, out int count) =>
        int.TryParse(pattern.Match(reason).Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out count);
}
