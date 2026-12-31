using System.IO;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal enum StartupCriticality { Critical, Recoverable, Secondary }
internal enum StartupDataKind { Infrastructure, UserAuthoritative, Derived, Presentation }
internal enum StartupStepResult { NotStarted, Running, Succeeded, Recovered, Failed, Cancelled, Skipped }
internal sealed record StartupPhaseDefinition(string Id, string Label, string Service,
    StartupCriticality Criticality, StartupDataKind DataKind, string[] Dependencies,
    int MaximumAttempts = 1, int? TimeoutMilliseconds = null, string? Fallback = null);
internal sealed record StartupStepSnapshot(StartupPhaseDefinition Definition, StartupStepResult Result,
    DateTime? StartedUtc = null, double DurationMilliseconds = 0, int Attempt = 0,
    int ThreadId = 0, string? Error = null, string? Recovery = null);

internal static class StartupPhaseCatalog
{
    internal const string Preferences = "LoadCriticalPreferences", Storage = "ResolveStorage",
        RecoveryState = "LoadStartupRecovery", Database = "InitializeDatabase", Session = "LoadUserPreferences",
        Theme = "InitializeTheme", Repository = "InitializeRepository", Navigation = "PrepareNavigation",
        Host = "PrepareLibraryHost", Display = "RecoverDisplay", Shell = "CreateWindowObject",
        Bounds = "RestoreBounds", Chrome = "InitializeChrome", Content = "InitializeWindowContent", Show = "ShowWindow",
        Placement = "ResolveInitialWindow", Splash = "PrepareSplash",
        HomeWindow = "PrepareMaximizedHome",
        Menus = "PrepareMenus", Home = "PrepareHome", Services = "PrepareInteractiveServices",
        Frame = "FinalizeInteractiveState", Commit = "CommitLastKnownGood", Secondary = "SecondaryStartup";

    internal static readonly StartupPhaseDefinition[] All =
    [
        new(Preferences, "Lire les préférences essentielles", "SessionStore.Theme", StartupCriticality.Recoverable, StartupDataKind.Presentation, [], Fallback: "Thème Fuze par défaut, préférence originale conservée"),
        new(Storage, "Accéder aux données locales", "StorageRootService", StartupCriticality.Critical, StartupDataKind.UserAuthoritative, []),
        new(RecoveryState, "Examiner le démarrage précédent", "SafeModeService", StartupCriticality.Recoverable, StartupDataKind.Infrastructure, [Storage], Fallback: "État temporaire en mémoire"),
        new(Database, "Ouvrir le catalogue", "FuzeCatalogDatabase", StartupCriticality.Critical, StartupDataKind.UserAuthoritative, [Storage], MaximumAttempts: 3),
        new(Session, "Charger les préférences", "SessionStore", StartupCriticality.Recoverable, StartupDataKind.UserAuthoritative, [Storage], Fallback: "Sauvegarde validée ou mode sécurisé sans écriture"),
        new(Theme, "Préparer le thème", "ThemeService", StartupCriticality.Recoverable, StartupDataKind.Presentation, [Preferences], Fallback: "Palette minimale locale"),
        new(Placement, "Résoudre le moniteur et l’état initial", "InitialWindowPlacement", StartupCriticality.Recoverable, StartupDataKind.Presentation, [Preferences], Fallback: "Moniteur Windows et fenêtre maximisée par défaut"),
        new(Splash, "Préparer l’animation Fuze intégrée", "MainWindow/StartupScreen", StartupCriticality.Critical, StartupDataKind.Presentation, [Chrome]),
        new(Repository, "Préparer les médias", "MediaRepository", StartupCriticality.Critical, StartupDataKind.UserAuthoritative, [Database, Session]),
        new(Navigation, "Préparer la navigation", "NavigationService", StartupCriticality.Recoverable, StartupDataKind.UserAuthoritative, [Session], Fallback: "Historique en mémoire, original sauvegardé"),
        new(Host, "Connecter le moteur de médiathèque", "LibraryHostStartupClient", StartupCriticality.Secondary, StartupDataKind.Infrastructure, [Database], Fallback: "Catalogue local hors ligne"),
        new(Display, "Restaurer l’affichage", "DisplayRefreshService", StartupCriticality.Recoverable, StartupDataKind.Infrastructure, [Storage], Fallback: "Géométrie Windows actuelle ; journal de restauration conservé"),
        new(Shell, "Construire la fenêtre principale minimale", "MainWindow.SingleWindowStartup", StartupCriticality.Critical, StartupDataKind.Presentation, [Theme, Placement]),
        new(Bounds, "Restaurer la géométrie de fenêtre", "InitialWindowPlacement", StartupCriticality.Recoverable, StartupDataKind.Presentation, [Shell], Fallback: "Géométrie Windows sûre, préférence conservée"),
        new(Chrome, "Préparer le chrome de fenêtre", "WindowChrome/Caption", StartupCriticality.Critical, StartupDataKind.Presentation, [Bounds]),
        new(Content, "Initialiser le contenu de fenêtre", "MainWindow.InitializeStartupView/InitializeStartupContent", StartupCriticality.Critical, StartupDataKind.Presentation, [Show, Repository, Navigation]),
        new(Show, "Afficher le shell et l’animation intégrée", "MainWindow.ShowStartupAsync", StartupCriticality.Critical, StartupDataKind.Presentation, [Splash]),
        new(Menus, "Préparer les menus", "ContextMenuCatalog", StartupCriticality.Recoverable, StartupDataKind.Presentation, [Shell], Fallback: "Menu Fuze de secours et icône d’information"),
        new(Home, "Préparer l’Accueil", "HomeViewModel/LibraryHomeSnapshotStore", StartupCriticality.Recoverable, StartupDataKind.Derived, [Shell, Repository], Fallback: "Accueil minimal, médiathèques et données conservées"),
        new(Services, "Préparer les services interactifs", "AudioEndpointMonitor/WindowCommands", StartupCriticality.Recoverable, StartupDataKind.Infrastructure, [Shell], Fallback: "Services optionnels différés à leur première utilisation"),
        new(HomeWindow, "Préparer l’Accueil maximisé", "App/WindowChrome/HomeLayout", StartupCriticality.Recoverable, StartupDataKind.Presentation, [Show, Home, Services], Fallback: "Fenêtre valide si Windows refuse la maximisation"),
        new(Frame, "Valider le premier affichage", "WPF/WindowChrome/DWM", StartupCriticality.Critical, StartupDataKind.Presentation, [HomeWindow, Menus, Home, Services]),
        new(Commit, "Enregistrer le démarrage réussi", "SafeModeService/StartupDiagnosticStore", StartupCriticality.Secondary, StartupDataKind.Infrastructure, [Frame], Fallback: "Application utilisable ; diagnostic d’écriture"),
        new(Secondary, "Préparer les tâches secondaires", "BackgroundTaskScheduler", StartupCriticality.Secondary, StartupDataKind.Derived, [Frame], Fallback: "Tâches différées sans bloquer l’ouverture")
    ];

    internal static StartupPhaseDefinition Get(string id) => All.Single(phase => phase.Id == id);

    // Retry only recognizable lock/sharing failures. Never re-run a schema,
    // XAML, JSON, permissions or programming error as though it were transient.
    internal static bool IsTransient(Exception error)
    {
        while (error.InnerException is { } inner) error = inner;
        return error is SqliteException { SqliteErrorCode: 5 or 6 } ||
               error is IOException && (error.HResult & 0xffff) is 32 or 33;
    }
}

internal sealed class StartupPhaseException(StartupPhaseDefinition phase, Exception error)
    : Exception($"{phase.Label} ({phase.Service}) : {error.Message}", error)
{
    internal StartupPhaseDefinition Definition { get; } = phase;
}
