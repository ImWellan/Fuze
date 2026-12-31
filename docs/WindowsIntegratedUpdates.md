# Installation et mises à jour de Fuze Windows

La version stable installée vérifie imwellan.com après son démarrage, sans bloquer
l’ouverture. Elle propose un installateur plus récent une fois par lancement,
hors lecture et après la fermeture des autres fenêtres. Un refus ne déclenche
aucun téléchargement. **Aide → Vérifier les mises à jour** reste accessible
sur les canaux de travail; un ancien ZIP n’est jamais présenté comme un setup.

Fuze lit `https://imwellan.com/downloads/fuze-windows/latest.json` et en vérifie
la signature RSA-PSS/SHA-256 avec la clé publique intégrée. La fiche authentifiée
donne la version, le nom exact du setup, la taille, le SHA-256 et les dates de
validité. Fuze ne suit pas de redirection, refuse les fiches expirées et ne
propose que des versions plus récentes. Le setup est vérifié pendant le
téléchargement, puis relu avant l’ouverture demandée par l’utilisateur.
La marque Internet de Windows est conservée, donc ses avertissements restent
possibles. Aucun setup n’est exécuté sans un clic.

## Assistant

- Installation par utilisateur distincte des binaires de travail, sous
  `%LocalAppData%\Programs\Fuze`. Fermer Fuze normalement avant l’installation.
- La page « Données et réglages de Fuze » ne s’affiche que si l’assistant
  trouve une installation Fuze ou un profil conservé. Elle est masquée
  sur un PC sans installation ni profil Fuze. Les médiathèques, réglages
  et données de visionnement sont conservés par défaut.
  « Repartir avec un profil neuf » archive le profil par défaut dans un dossier
  voisin `Fuze-backup-AAAAMMJJ-HHMMSS`. Les stockages personnalisés restent en
  place; leurs réglages de connexion restent dans l’archive. Un profil portable
  propre à l’installation, un transfert actif ou un profil lié bloque l’archivage.
- Les tâches supplémentaires offrent le raccourci Bureau et l’ouverture à la
  connexion Windows. Le raccourci au menu Démarrer est créé automatiquement.
- À la fin, l’ouverture de Fuze est cochée à la première installation et
  décochée en mise à jour. On peut ouvrir les réglages des applications par
  défaut de Windows, demander l’épinglage à la barre des tâches ou ouvrir
  le guide de démarrage (les nouveautés en mise à jour). Si l’épinglage
  est coché, l’installateur ouvre une petite fenêtre de Fuze qui envoie
  la demande à Windows. Si Windows refuse la demande ou que cette fonction
  n’est pas disponible, Fuze l’indique. Aucun changement d’association ni
  aucun épinglage ne sont imposés.
- L’installation et la désinstallation ne suppriment pas les données.
  Une ancienne copie portable en dehors du répertoire d’installation n’est
  pas migrée; ses données portables restent à leur emplacement d’origine.

## Préparer une version

Pour une compilation locale sans Codex, double-cliquez sur
[Compilateur Fuze.cmd](../Compilateur%20Fuze.cmd), entrez un numéro de version
ou appuyez sur **Entrée** pour utiliser celui du projet. Ensuite, choisissez
le dossier de destination : touche **Entrée** pour enregistrer directement dans
`Travail\Fuze.exe` dans l’arborescence locale, **P** pour parcourir les dossiers,
ou collez un chemin. Il réutilise le dossier `Fuze.exe` s’il est sélectionné,
sinon il crée ce sous-dossier dans le dossier choisi. Le compilateur y dépose
par exemple `Fuze V1.0.0.exe`. Si ce fichier existe, le compilateur demande
de le remplacer : **Entrée** ou **N** le conserve. Même après un **Oui**,
l’ancien EXE reste intact jusqu’à ce que la nouvelle compilation réussisse.
Si un autre fichier arrive à ce chemin pendant la compilation, une
nouvelle confirmation est demandée. Le lanceur trouve Inno Setup
quand il est déjà installé, compile le lecteur, les deux composants de médiathèque et le relais en Release x64 et
sélectionne l’installateur créé dans l’Explorateur. L’EXE contient toutes les
dépendances nécessaires à l’installation ; ni l’application ni l’installateur
ne sont exécutés par le lanceur. Aucun envoi vers GitHub ou le site n’est fait.

Le numéro choisi est appliqué automatiquement au lecteur, à **À propos**, aux
composants livrés, à l’installateur et à la fiche de mise à jour signée en mode
stable. Le ZIP automatique utilise aussi ce numéro comme défaut pour une
recompilation. Les sources de travail ne sont pas modifiées par ce choix.
L’identité Windows et le raccourci de Fuze restent les mêmes d’une version
à l’autre. L’assistant reconnaît la version installée d’après les propriétés
de l’EXE, même si le fichier de l’installateur a été renommé.

La tâche **Épingler Fuze au menu Démarrer** est distincte de la barre des tâches.
Si elle est cochée, l’installateur lance la commande d’épinglage de Windows sur
son propre raccourci. Si Windows ne confirme pas l’action, l’application reste
disponible dans **Démarrer → Toutes les applications**.

Pour fournir un changelog, ajouter `installer/SetupHelp/ReleaseNotes/fr/Vx.y.z.html`
et `installer/SetupHelp/ReleaseNotes/en/Vx.y.z.html`, en UTF‑8. On peut mettre
`V{{FUZE_VERSION}}` dans le `<title>` et le `<h1>` : le compilateur insère le
numéro choisi dans la copie livrée. Les notes historiques `index.html` sont
utilisées seulement si leurs titres correspondent à cette version. Quand une
traduction manque, l’assistant n’offre pas d’ouvrir les notes. Le compilateur
n’invente pas de nouveautés et ne reprend pas celles d’une publication précédente.

Le setup installe aussi `Tools/ffmpeg.exe`, utilisé pour la conversion vidéo et
l’analyse audio locale. Il n’est pas nécessaire de l’ajouter au PATH ni de
l’installer séparément. Le setup inclut un chargeur Vulkan de secours pour le
lecteur et FFmpeg. Aucun SDK Vulkan ni changement système n’est nécessaire
pour charger ces composants. Voir la [provenance](../THIRD-PARTY-SOURCE-MANIFEST.md).

Le relais est inclus mais reste inactif tant que l’utilisateur ne l’active
pas via **Paramètres → Connexion téléphone → Relais à distance expérimental**.
Cette section affiche l’état du relais, son emplacement, l’adresse temporaire
quand elle est confirmée et l’état du démarrage avec Windows. Fuze peut y
activer ou désactiver le relais et retirer sa tâche de démarrage, sans ouvrir
de console. Les commandes ne s’appliquent qu’au relais de cette installation.
Le connecteur officiel Cloudflare est téléchargé et contrôlé par empreinte
lors de l’activation, dans le profil de l’utilisateur. Il ne modifie pas une
installation Cloudflare existante. Avant une mise à jour ou une désinstallation,
désactivez le relais de cette installation s’il tourne. Le jumelage est
conservé, même si vous retirez la tâche de démarrage.

La même compilation se lance sans interaction depuis PowerShell :

```powershell
.\tools\BuildFuzeWindowsSetup.ps1 -OutputDirectory 'C:\Mes compilations'
```

Si Inno Setup n’est pas détecté, ajoutez `-InnoCompiler 'C:\chemin\ISCC.exe'`.

Le mode **1** produit un aperçu local, sans fiche signée ni vérification
automatique au démarrage. Le mode **2** prépare automatiquement le ZIP des
sources depuis les dossiers de travail, puis compile le même instantané.
Il ne demande aucun chemin de ZIP. La console affiche l’inventaire, puis le
pourcentage de données sources traitées et le nombre de fichiers pendant
la compression. Cette étape peut prendre plusieurs minutes.
En ligne de commande, passez
`-ComplianceReviewed` après la [revue de publication](FuzeWindowsReleaseCompliance.md).

Le mode stable prépare aussi, séparément dans `artifacts/windows-setup-…`,
le paquet officiel : `Fuze-Setup-<version>-win-x64.exe`, le ZIP correspondant
et `latest.json`. Le nom officiel reste inchangé pour la mise à jour automatique.
Seule la fiche est signée. La clé privée non exportable se trouve dans le magasin
CNG de l’utilisateur Windows qui l’a créée. Le lanceur refuse de signer si
elle manque ou si elle ne correspond pas à la clé publique de Fuze. Ne jamais
générer ou installer cette clé sur le serveur. La perte du profil ou de la clé
nécessite une nouvelle clé et un premier installateur à distribuer manuellement.

Pour activer la version, placez l’installateur sous son nom officiel et les sources correspondantes
dans `dist/downloads/fuze-windows/` sur le site. Rendez les sources accessibles
depuis la page du projet et publiez `latest.json` en dernier, d’un seul
remplacement, après avoir vérifié le setup servi. La fiche expire après
90 jours : publier une nouvelle version ou renouveler la fiche pour l’EXE exact.
Ne jamais réutiliser un numéro déjà publié pour un fichier différent. La
première installation du canal stable se fait avec le setup officiel.

Avant de publier, vérifier la boîte de confirmation, le téléchargement,
le refus d’une fiche ou d’un EXE modifié, l’installation en conservant le profil et le profil neuf
archivé sur une machine de validation. La compilation seule ne valide pas
le comportement de l’assistant ni la mise à jour entre deux versions.
