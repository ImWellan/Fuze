# Fuze Windows — avant une distribution publique

La compilation de travail et un **installateur d’aperçu local** ne sont pas
une validation de distribution. Ne pas publier ni partager de binaire de
cette édition tant que les points ci-dessous ne sont pas résolus.

## À décider et à faire vérifier

1. **Licence choisie : GPLv3 ou ultérieure pour les contributions
   originales à Fuze dont ImWeLLaN détient les droits nécessaires.**
   Voir [LICENSE.txt](../LICENSE.txt) et [ATTRIBUTION.txt](../ATTRIBUTION.txt).
   Le lecteur appelle directement la DLL native GPL-3.0-or-later. Avant
   diffusion, confirmer la provenance et la compatibilité du reste du
   lecteur et des composants livrés. Achever la cartographie des fichiers :
   identifier les portions originales et ajouter les renvois de section 7
   aux fichiers concernés, sans remplacer les avis des autres titulaires.
   Les permissions déjà accordées sur Fuze Lite ne sont pas retirées.
2. **Renommage.** Revoir les sections référencées dans
   [RenameManager302.md](RenameManager302.md). Le projet amont est
   [GPL-2.0-only selon son mainteneur](https://help.mkvtoolnix.download/t/question-about-license/1597).
   Identifier les contributions Batch dont Wellan contrôle effectivement la
   licence, et distinguer les idées/comportements des reprises de code. Ne
   pas supposer qu’un avis du fork rend le code amont compatible GPLv3.
   En cas de code amont couvert : autorisation compatible ou remplacement
   par une implémentation indépendante documentée et revue.
3. **Nom et logo.** Faire vérifier la disponibilité et le risque de confusion
   au Canada et dans les marchés visés par un agent de marques. Première
   recherche : [FUZE 1692054](https://ised-isde.canada.ca/cipo/trademark-search/1692054?wbdisable=true)
   et [FUSE 1885510](https://ised-isde.canada.ca/opic/recherche-marques/pdf/1885510?lang=fre#page=1).
   Ne pas revendiquer une marque enregistrée. Confirmer les titulaires et
   les permissions sur les logos, les autres visuels et toute contribution
   externe. Un avis de copyright ne vaut pas une autorisation de marque.
4. **TMDB et installateur.** Le logo d’attribution n’accorde pas un usage
   commercial de l’API. Vérifier [les conditions TMDB](https://developer.themoviedb.org/docs/faq)
   avant monétisation, et les conditions de la version d’Inno Setup utilisée.
   Les affiches/TMDB dans le marketing nécessitent une revue distincte.

## Préparer les sources correspondantes

- À partir d’un instantané propre de **cette** version de Fuze, préparer le
  code Windows, les ressources dont la redistribution est permise, les
  projets `FuzeLibrary` et `FuzeLibraryHost`, les fichiers d’installation
  et les outils/scripts nécessaires à la construction. Ne pas archiver
  tout le dossier de travail : écarter les secrets, certificats et clés
  d’accès, profils, bibliothèques média, journaux d’utilisation,
  sauvegardes, données personnelles et les autres produits.
- Les sources natives **exactes** et les journaux sont disponibles dans la
  copie de référence **Fuze Lite / Travail / Version 1.0.0 / Fuse Player Code V1.0.0** :
  `Third-Party Source/`, `Native Build Logs/` et `BUILD-INFO.txt`.
  Son binaire natif correspond exactement à
  [l’empreinte documentée](../THIRD-PARTY-SOURCE-MANIFEST.md). Prendre les
  arbres actifs, correctifs et scripts de build ; les vieilles archives
  signalées comme historiques ne doivent pas servir de sources
  correspondantes. Garder les avis d’origine. Ne pas utiliser le code
  applicatif de Fuze Lite comme source de la nouvelle édition.
- Le mode stable de `tools/BuildFuzeWindowsSetup.ps1` prépare automatiquement
  le ZIP et compile le même instantané Windows. Il ajoute les sources et
  journaux natifs de référence et génère `SOURCE-RELEASE.txt` et les
  empreintes des fichiers Windows. Aucun fichier de profil, média, clé de
  signature privée ou historique Git n'est ajouté par le compilateur.
  En ligne de commande, `-ComplianceReviewed` suffit après la revue;
  `-CorrespondingSourceArchive` reste une option de remplacement explicite.
  La revue de la licence, des avis et des ressources reste à faire avant
  toute mise en ligne : leur présence dans le ZIP ne constitue pas une revue.
- Sur GitHub et sur le site, offrir le **ZIP correspondant à côté du
  binaire** sans frais additionnels pour les sources, et maintenir le lien
  aussi longtemps que le téléchargement du binaire est proposé.
  [FAQ GNU : sources et binaires en ligne](https://www.gnu.org/licenses/gpl-faq.html#SourceAndBinaryOnDifferentSites).
- Afficher sur les publications officielles le crédit « © 2026 ImWeLLaN —
  contributions originales à Fuze » avec les liens vers les sources et
  les avis. Le paquet et l’écran « À propos » portent aussi le crédit.
  Les conditions de redistribution n’imposent pas de mention dans chaque
  annonce promotionnelle.

Les textes des dépendances correspondent aux versions auditées du projet
principal et des deux composants Windows. En cas de changement de runtime,
de NuGet ou de moteur natif, mettre à jour ce périmètre et ses avis avant
la diffusion.
