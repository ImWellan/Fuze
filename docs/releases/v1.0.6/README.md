# Fuze Windows V1.0.6 — Sources / Source snapshot

[Français](#français) · [English](#english) · [README](../../../README.md)

## Français

Les fichiers de Fuze Windows proviennent de l’[archive officielle V1.0.6](https://github.com/ImWellan/Fuze/releases/download/v1.0.6/Fuze-1.0.6-source.zip). Le [manifeste SHA-256](../../../APP-SOURCES-SHA256.txt) couvre les sources du produit. Le README bilingue et son historique sont conservés séparément.

Le [lecteur Windows](../../../FusePlayer.csproj) est accompagné du [moteur de médiathèque](../../../FuzeLibraryHost), du [worker](../../../FuzeLibrary), du [relais](../../../FuzeRelay), des [ressources de diffusion](../../../Assets/DesktopCast) et de l’[installateur](../../../installer).

Le manifeste des sources et [SOURCE-RELEASE.txt](../../../SOURCE-RELEASE.txt) décrivent la [copie originale V1.0.6](https://github.com/ImWellan/Fuze/tree/39dbcbc12a5a2572d4463aeb14ab435ed2bd1bb8), avant les corrections de compilation. Le dossier volumineux `Third-Party Source/` reste dans l’archive officielle. Les sources ne contiennent pas la clé privée de publication.

### Compiler le lecteur

Sous Windows x64 avec le SDK .NET 10, Windows PowerShell 5.1 et `curl.exe`, lance `dotnet build FusePlayer.csproj -c Release` à la racine du dépôt.

S’il manque un [composant natif](../../../THIRD-PARTY-SOURCE-MANIFEST.md), le [script de préparation](../../../tools/RestoreFuzeWindowsNative.ps1) télécharge l’installateur officiel V1.0.6 et InnoUnp (environ 260 Mo). Il vérifie leurs empreintes SHA-256, extrait les fichiers sans lancer l’installateur et vérifie chaque fichier avant de le conserver dans `Native/`. Les compilations suivantes réutilisent ces fichiers après vérification.

Pour interdire ce téléchargement, définis `$env:FUZE_WINDOWS_OFFLINE='1'` dans PowerShell et fournis les trois fichiers ci-dessous. Les dépendances NuGet se gèrent séparément. Si une empreinte ne correspond pas, la compilation s’arrête sans écraser le fichier : vérifie-le et déplace-le avant de réessayer.

## English

The Fuze Windows files come from the [official V1.0.6 source archive](https://github.com/ImWellan/Fuze/releases/download/v1.0.6/Fuze-1.0.6-source.zip). The [SHA-256 manifest](../../../APP-SOURCES-SHA256.txt) covers the product sources. The bilingual README and its history are preserved separately.

The [Windows player](../../../FusePlayer.csproj) is accompanied by the [library host](../../../FuzeLibraryHost), [worker](../../../FuzeLibrary), [relay](../../../FuzeRelay), [casting assets](../../../Assets/DesktopCast) and [installer](../../../installer).

The source manifest and [SOURCE-RELEASE.txt](../../../SOURCE-RELEASE.txt) describe the [original V1.0.6 snapshot](https://github.com/ImWellan/Fuze/tree/39dbcbc12a5a2572d4463aeb14ab435ed2bd1bb8) before the build fixes. The large `Third-Party Source/` directory remains in the official archive. The private release signing key is not included.

### Build the player

On Windows x64 with the .NET 10 SDK, Windows PowerShell 5.1 and `curl.exe`, run `dotnet build FusePlayer.csproj -c Release` from the repository root.

If a [native component](../../../THIRD-PARTY-SOURCE-MANIFEST.md) is missing, the [restore script](../../../tools/RestoreFuzeWindowsNative.ps1) downloads the official V1.0.6 installer and InnoUnp (about 260 MB). It verifies both SHA-256 hashes, extracts the files without running the installer and verifies each file before keeping it in `Native/`. Subsequent builds verify and reuse these files.

To disable this download, set `$env:FUZE_WINDOWS_OFFLINE='1'` in PowerShell and supply the three files below. NuGet packages are restored separately. A hash mismatch stops the build without overwriting the file. Inspect it and move it aside before retrying.

## Fichiers requis / Required files

- `Native/libmpv-2.dll`
- `Native/ffmpeg.exe`
- `Native/vulkan-1.dll`

`Fuze-1.0.6-source.zip` SHA-256: `0eb960fcb8a679bbc7c3ae3d173b80bd76fc7edfe4b674a3f461d9522b95f06c`
