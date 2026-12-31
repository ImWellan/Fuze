# Fuze Windows V1.0.6 — Sources / Source snapshot

[Français](#français) · [English](#english) · [README](../../../README.md)

## Français

Les fichiers de Fuze Windows proviennent de l’[archive officielle V1.0.6](https://github.com/ImWellan/Fuze/releases/download/v1.0.6/Fuze-1.0.6-source.zip). Le [manifeste SHA-256](../../../APP-SOURCES-SHA256.txt) couvre les sources du produit. Le README bilingue et son historique sont conservés séparément.

Le [lecteur Windows](../../../FusePlayer.csproj) est accompagné du [moteur de médiathèque](../../../FuzeLibraryHost), du [worker](../../../FuzeLibrary), du [relais](../../../FuzeRelay), des [ressources de diffusion](../../../Assets/DesktopCast) et de l’[installateur](../../../installer).

Consulte [SOURCE-RELEASE.txt](../../../SOURCE-RELEASE.txt) et le [manifeste des composants natifs](../../../THIRD-PARTY-SOURCE-MANIFEST.md). Le dossier volumineux `Third-Party Source/` reste dans l’archive officielle. Pour compiler, prépare les trois fichiers indiqués ci-dessous. Les sources ne contiennent pas la clé privée de publication.

## English

The Fuze Windows files come from the [official V1.0.6 source archive](https://github.com/ImWellan/Fuze/releases/download/v1.0.6/Fuze-1.0.6-source.zip). The [SHA-256 manifest](../../../APP-SOURCES-SHA256.txt) covers the product sources. The bilingual README and its history are preserved separately.

The [Windows player](../../../FusePlayer.csproj) is accompanied by the [library host](../../../FuzeLibraryHost), [worker](../../../FuzeLibrary), [relay](../../../FuzeRelay), [casting assets](../../../Assets/DesktopCast) and [installer](../../../installer).

See [SOURCE-RELEASE.txt](../../../SOURCE-RELEASE.txt) and the [native component manifest](../../../THIRD-PARTY-SOURCE-MANIFEST.md). The large `Third-Party Source/` directory remains in the official archive. Prepare the three files below before building. The private release signing key is not included.

## Fichiers requis / Required files

- `Native/libmpv-2.dll`
- `Native/ffmpeg.exe`
- `Native/vulkan-1.dll`

`Fuze-1.0.6-source.zip` SHA-256: `0eb960fcb8a679bbc7c3ae3d173b80bd76fc7edfe4b674a3f461d9522b95f06c`
