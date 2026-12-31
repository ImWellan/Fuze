# Fuze Windows — provenance du moteur livré

L’empreinte de `Native/libmpv-2.dll` dans Fuze Windows correspond au binaire
documenté et archivé pour Fuze Lite 1.0.0 :

```text
SHA-256 F709C7CA8B183BEC76B8158BF0C45C53018C63366750729352612F228FF7BDEA
mpv     2ee0b2a04b60d9a76ff2be053ba149f935c57855
FFmpeg  818cecc6e1afab932cf4d40ef0d7b8cd40311a17
Recette mpv-winbuild-cmake 20260814 avec les correctifs du build
Cible   x86_64-w64-mingw32, build du 31 août 2026
```

Le rapport d’origine `ffmpeg-configure-out.log` se termine par `License: GPL
version 3 or later`. La DLL combine libmpv, FFmpeg et les bibliothèques
retenues à la compilation. Voir la [liste détaillée et les données de
compilation](https://github.com/ImWellan/Fuze-Lite/blob/main/THIRD-PARTY-SOURCE-MANIFEST.md)
et `Licenses/Native/`. Les textes tiers restent applicables à leurs
composants respectifs.

## FFmpeg en ligne de commande

`Native/ffmpeg.exe` est installé sous `Tools/ffmpeg.exe`. Il provient de la même
compilation du 31 août 2026 : `ffmpeg-build-out.log` indique l’édition de liens et
la suppression des symboles, et `ffmpeg-install-out.log` identifie la copie de
sortie. Version embarquée `N-126337-g818cecc6e`, licence GPL-3.0-or-later.

```text
SHA-256 16080A6A14A2BFB09086EE6CEBE661585CFD01CB4C8B6DEF3D66503F9318F980
```

Les sources correspondantes de FFmpeg (dont `fftools/`), de x264 et des
bibliothèques liées, avec les correctifs et la recette de compilation, doivent
être fournies dans l’archive des sources, comme pour le moteur mpv.
Ce CLI dispose de l’encodeur libx264 mais pas du muxeur Chromaprint. La
détection spectrale de Fuze reste disponible et le muxeur optionnel reste
utilisable avec un FFmpeg externe compatible. Le CLI utilise le chargeur
Vulkan de Windows s’il y en a un, et sinon le chargeur de secours.

## Chargeur Vulkan de secours

`Native/vulkan-1.dll` est installé sous `Runtime/Vulkan/`, jamais dans Windows.
Il correspond à la sortie x64 répertoriée dans `vulkan-install-out.log` du build
du 31 août 2026 (sources Vulkan-Loader `b1d75f38257ffa71d7aa93552d2e2793296309aa`).
Il ne contient pas de pilote graphique. Fuze préfère le chargeur système et
n’utilise ce fichier qu’en secours. En mode graphique automatique, ce secours
choisit Direct3D 11 plutôt que de supposer la présence d’un pilote Vulkan.

```text
SHA-256 5462736E1D95305C7AC8A801804FA40D35F1542E28EAC511B031C767A73C9FDB
```

Conserver `Third-Party Source/vulkan/`, `Third-Party Source/vulkan-header/`
et les avis sous `Licenses/Native/vulkan-LICENSE.txt`.

## Distribution de Fuze Windows

Le manifeste Fuze Lite permet d’identifier le moteur natif, **pas** de
reconstruire l’édition Windows actuelle de Fuze. Le code de cette édition,
les sources natives correspondantes, les correctifs et les scripts de
construction doivent accompagner la publication suivant les modalités de
la licence applicable. Un lien générique vers mpv, les sources d’un autre
binaire ou les archives GitHub automatiques ne remplacent pas ce dossier.

Le projet de renommage a une provenance distincte. Voir
`docs/RenameManager302.md` et le point de contrôle prévu dans
`docs/FuzeWindowsReleaseCompliance.md`.
