#ifndef FuzeVersion
  #error FuzeVersion is required
#endif
#ifndef FuzePayload
  #error FuzePayload is required
#endif
#ifndef FuzeOutput
  #error FuzeOutput is required
#endif
#ifndef FuzeNotesRoot
  #error FuzeNotesRoot is required
#endif
#define FuzeAppUserModelID "ImWeLLaN.Fuze.Windows"

[Setup]
AppId={{B52221EA-FF17-4A1D-9ACC-F5A34B3EFC76}
AppName=Fuze
AppVersion={#FuzeVersion}
AppVerName=Fuze V{#FuzeVersion}
AppPublisher=ImWeLLaN
VersionInfoCopyright=Copyright © 2026 ImWeLLaN (original contributions)
AppPublisherURL=https://imwellan.com/projets/fuze-windows/
AppUpdatesURL=https://github.com/ImWellan/Fuze/releases
VersionInfoVersion={#FuzeVersion}
VersionInfoProductVersion={#FuzeVersion}
VersionInfoProductTextVersion={#FuzeVersion}
VersionInfoDescription=Fuze V{#FuzeVersion} Setup
DefaultDirName={localappdata}\Programs\Fuze
DefaultGroupName=Fuze
UsePreviousAppDir=no
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableWelcomePage=no
DisableReadyPage=no
DisableStartupPrompt=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
SetupIconFile=..\Assets\Fuse.ico
UninstallDisplayIcon={app}\Fuze.exe
WizardStyle=modern dark
SetupMutex=Local\Fuze.Stable.Setup
CloseApplications=yes
RestartApplications=no
ChangesAssociations=yes
OutputDir={#FuzeOutput}
OutputBaseFilename=Fuze-Setup-{#FuzeVersion}-win-x64
Compression=lzma2/fast
SolidCompression=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl"

[CustomMessages]
english.ProfileTitle=Fuze data and settings
french.ProfileTitle=Données et réglages de Fuze
english.ProfileDescription=Choose what to do with your existing Fuze data.
french.ProfileDescription=Choisissez quoi faire de vos données Fuze existantes.
english.ProfilePrompt=None of these options deletes or moves your media files.
french.ProfilePrompt=Aucune option ne supprime ni ne déplace vos fichiers médias.
english.ProfileKeep=Keep my libraries, watch history and settings (recommended)
french.ProfileKeep=Conserver mes médiathèques, mon historique et mes réglages (recommandé)
english.ProfileFresh=Start with a new profile (keep the old one as a backup)
french.ProfileFresh=Repartir avec un profil neuf (archiver l’ancien)
english.ProfileFreshExport=Back up to a folder I choose and start fresh
french.ProfileFreshExport=Sauvegarder dans un dossier choisi et repartir à neuf
english.ProfileBackupTitle=Save the Fuze profile
french.ProfileBackupTitle=Sauvegarder le profil Fuze
english.ProfileBackupDescription=Choose where to save your settings and media library data.
french.ProfileBackupDescription=Choisissez où enregistrer vos réglages et les données de vos médiathèques.
english.ProfileBackupPrompt=Setup keeps a separate copy of your settings and catalogue. Your videos and other media files are not copied or moved.
french.ProfileBackupPrompt=L’installateur conserve une copie des réglages et du catalogue. Vos vidéos et autres fichiers multimédias ne sont ni copiés ni déplacés.
english.ProfileBackupInvalid=Choose an existing folder to hold the backup.
french.ProfileBackupInvalid=Choisissez un dossier existant pour y placer la sauvegarde.
english.ProfileBackupFailed=The backup could not be completed. The profile has not been reset. Choose another writable folder outside the Fuze folders and try again.
french.ProfileBackupFailed=La sauvegarde n’a pas pu être terminée. Le profil n’a pas été réinitialisé. Choisissez un autre dossier accessible en écriture, en dehors des dossiers de Fuze, puis réessayez.
english.ProfileBackupSuccess=Your profile backup is ready:%n%1
french.ProfileBackupSuccess=Votre sauvegarde est disponible dans :%n%1
english.DesktopShortcut=Create a desktop shortcut
french.DesktopShortcut=Créer un raccourci sur le Bureau
english.StartWithWindows=Open Fuze when I sign in to Windows
french.StartWithWindows=Ouvrir Fuze à l’ouverture de ma session Windows
english.LaunchFuze=Open Fuze after installation
french.LaunchFuze=Ouvrir Fuze à la fin de l’installation
english.DefaultPlayer=Choose Fuze as the default player in Windows Settings
french.DefaultPlayer=Choisir Fuze comme lecteur par défaut dans les paramètres Windows
english.PinFuze=Pin Fuze to the taskbar (Windows confirmation)
french.PinFuze=Épingler Fuze à la barre des tâches (confirmation Windows)
english.PinStart=Pin Fuze to Start
french.PinStart=Épingler Fuze au menu Démarrer
english.PinStartNotConfirmed=Windows did not confirm that Fuze was pinned. You can still find it in the Start menu under All apps.
french.PinStartNotConfirmed=Windows n’a pas confirmé l’épinglage de Fuze. L’application reste disponible dans Démarrer → Toutes les applications.
english.GettingStarted=Open the Fuze getting started guide
french.GettingStarted=Ouvrir le guide de démarrage de Fuze
english.ReleaseNotes=See what's new in Fuze
french.ReleaseNotes=Voir les nouveautés de Fuze
english.MediaFile=Fuze media file
french.MediaFile=Fichier multimédia Fuze
english.ApplicationDescription=Fuze media player
french.ApplicationDescription=Lecteur multimédia Fuze
english.RelayStillOpen=In Fuze, go to Settings > Phone pairing > Experimental remote relay and disable the relay, then try again. Setup will not stop a running relay.
french.RelayStillOpen=Dans Fuze, ouvrez Paramètres > Connexion téléphone > Relais à distance expérimental et désactivez le relais, puis réessayez. L’assistant n’arrêtera pas le relais en cours.
english.UnmanagedDirectory=This folder already contains an unmanaged Fuze installation. Move it somewhere safe, then run Setup again.
french.UnmanagedDirectory=Ce dossier contient déjà une copie de Fuze non gérée par cet installateur. Déplacez-la dans un endroit sûr et relancez l’assistant.
english.NewerInstalled=A newer version of Fuze is already installed. Use its current installer instead.
french.NewerInstalled=Une version plus récente de Fuze est déjà installée. Utilisez son programme d’installation.
english.SameVersionInstalled=You already have Fuze V%1 installed.
french.SameVersionInstalled=Vous avez déjà installé Fuze V%1.
english.FuzeStillOpen=Fuze is still running. Close it normally, then try again.
french.FuzeStillOpen=Fuze est encore ouvert. Fermez-le normalement, puis réessayez.
english.OfferCloseFuze=Close this copy of Fuze and continue installing?%n%n%1%n%nPlayback will stop. If Fuze does not close normally, Setup will force it to close. Unsaved changes may be lost.
french.OfferCloseFuze=Fermer cette copie de Fuze et poursuivre l’installation ?%n%n%1%n%nLa lecture s’arrêtera. Si Fuze ne se ferme pas normalement, l’installateur forcera l’arrêt. Les changements non enregistrés pourraient être perdus.
english.FuzeCloseNotCompleted=Setup could not close this copy of Fuze. Check that it is not running with elevated permissions, or close it yourself, then try again.
french.FuzeCloseNotCompleted=L’installateur n’a pas pu fermer cette copie de Fuze. Vérifiez qu’elle n’est pas lancée en tant qu’administrateur ou fermez-la vous-même, puis réessayez.
english.FuzeCloseNotIdentified=Setup could not uniquely identify the open copy of Fuze. Close it yourself, then try again.
french.FuzeCloseNotIdentified=L’installateur n’a pas pu identifier avec certitude la copie de Fuze ouverte. Fermez-la vous-même, puis réessayez.
english.FuzeCloseTitle=Closing Fuze
french.FuzeCloseTitle=Fermeture de Fuze
english.FuzeCloseWaiting=Waiting for Fuze to close normally. Answer any confirmation in Fuze to continue.
french.FuzeCloseWaiting=En attente de la fermeture normale de Fuze. Répondez à la confirmation dans Fuze pour continuer.
english.FuzeCloseWaitingLegacy=Switch to Fuze and save or cancel any open settings. Setup will close Fuze normally as soon as that window is closed.
french.FuzeCloseWaitingLegacy=Revenez dans Fuze et enregistrez ou annulez les réglages ouverts. L’installateur fermera ensuite Fuze normalement.
english.FuzeCloseSaveFailed=Fuze could not save the settings. Review the settings in Fuze before trying again. Setup did not force it to close.
french.FuzeCloseSaveFailed=Fuze n’a pas pu enregistrer les réglages. Vérifiez-les dans Fuze avant de réessayer. L’installateur n’a pas forcé la fermeture.
english.LibraryBusy=The library service is still busy. Wait for its work to finish, then try again.
french.LibraryBusy=Le moteur de la médiathèque est encore occupé. Attendez la fin de ses tâches, puis réessayez.
english.FreshUnavailable=A portable profile, active migration or linked folder prevents archiving. Keep your data, or resolve this in Fuze before trying again.
french.FreshUnavailable=Un profil portable, un transfert actif ou un dossier lié empêche l’archivage. Conservez vos données ou réglez la situation dans Fuze avant de réessayer.
english.ArchiveFailed=Fuze was installed, but your existing profile could not be archived. All existing data and settings were kept.
french.ArchiveFailed=Fuze est installé, mais l’ancien profil n’a pas pu être archivé. Vos données et réglages ont été conservés.
english.ArchiveSuccess=Your old profile was kept in:%n%1
french.ArchiveSuccess=L’ancien profil a été conservé dans :%n%1

[Tasks]
Name: "desktopicon"; Description: "{cm:DesktopShortcut}"; Flags: unchecked
Name: "pintaskbar"; Description: "{cm:PinFuze}"; Flags: unchecked checkedonce
Name: "pinstart"; Description: "{cm:PinStart}"; Flags: unchecked checkedonce
Name: "startwithwindows"; Description: "{cm:StartWithWindows}"; Flags: unchecked
Name: "defaultplayer"; Description: "{cm:DefaultPlayer}"; Flags: unchecked checkedonce
Name: "gettingstarted"; Description: "{cm:GettingStarted}"; Flags: unchecked checkedonce; Check: IsFirstFuzeSetup
#ifdef FuzeHasReleaseNotes
Name: "releasenotes"; Description: "{cm:ReleaseNotes}"; Flags: unchecked checkedonce; Check: HasExistingFuzeSetup
#endif

[Files]
Source: "FuzeProfileBackup.ps1"; Flags: dontcopy
Source: "{#FuzePayload}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "SetupHelp\english\*.txt"; DestDir: "{app}\SetupHelp"; Flags: ignoreversion; Languages: english
Source: "SetupHelp\french\*.txt"; DestDir: "{app}\SetupHelp"; Flags: ignoreversion; Languages: french
Source: "{#FuzeNotesRoot}\fr\index.html"; DestDir: "{app}\SetupHelp\ReleaseNotes\fr"; Flags: ignoreversion
Source: "{#FuzeNotesRoot}\en\index.html"; DestDir: "{app}\SetupHelp\ReleaseNotes\en"; Flags: ignoreversion

[InstallDelete]
Type: files; Name: "{app}\Gerer-Relais-Fuze.cmd"; Check: HasExistingFuzeSetup

[Icons]
Name: "{userprograms}\Fuze"; Filename: "{app}\Fuze.exe"; WorkingDir: "{app}"; AppUserModelID: "{#FuzeAppUserModelID}"
Name: "{userdesktop}\Fuze"; Filename: "{app}\Fuze.exe"; WorkingDir: "{app}"; AppUserModelID: "{#FuzeAppUserModelID}"; Tasks: desktopicon; Check: CanCreateDesktopShortcut; Flags: uninsneveruninstall

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "FuzeStable"; ValueData: """{app}\Fuze.exe"""; Flags: uninsdeletevalue; Tasks: startwithwindows
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "FuzeStable"; Flags: deletevalue; Tasks: not startwithwindows
; Windows lists Fuze as a candidate without changing any user's defaults.
Root: HKCU; Subkey: "Software\Classes\Fuze.MediaFile"; ValueType: string; ValueData: "{cm:MediaFile}"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Classes\Fuze.MediaFile\DefaultIcon"; ValueType: string; ValueData: """{app}\Fuze.exe"",0"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Classes\Fuze.MediaFile\shell\open\command"; ValueType: string; ValueData: """{app}\Fuze.exe"" ""%1"""; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "Fuze"; ValueData: "Software\Fuze\Capabilities"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "Fuze"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "{cm:ApplicationDescription}"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".mkv"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".mp4"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".avi"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".mov"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".webm"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".m4v"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".ts"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".m2ts"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".mts"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".mpeg"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".mpg"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".vob"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".ogv"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".wmv"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".flv"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".mka"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".mp3"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".m4a"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".flac"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".ogg"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".opus"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".wav"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia
Root: HKCU; Subkey: "Software\Fuze\Capabilities\FileAssociations"; ValueType: string; ValueName: ".aac"; ValueData: "Fuze.MediaFile"; Check: CanRegisterFuzeMedia

[Run]
; Choices made on the tasks page run only after the files have been installed.
Filename: "{app}\Fuze.exe"; Parameters: "{code:PinTaskbarArguments}"; WorkingDir: "{app}"; Tasks: pintaskbar; Flags: runasoriginaluser skipifsilent waituntilterminated
Filename: "{code:DefaultAppsUri}"; Tasks: defaultplayer; Flags: runasoriginaluser shellexec nowait skipifsilent
Filename: "{app}\SetupHelp\getting-started.txt"; Tasks: gettingstarted; Flags: runasoriginaluser shellexec nowait skipifsilent; Check: IsFirstFuzeSetup
#ifdef FuzeHasReleaseNotes
Filename: "{app}\SetupHelp\ReleaseNotes\fr\index.html"; Tasks: releasenotes; Languages: french; Flags: runasoriginaluser shellexec nowait skipifsilent; Check: HasExistingFuzeSetup
Filename: "{app}\SetupHelp\ReleaseNotes\en\index.html"; Tasks: releasenotes; Languages: english; Flags: runasoriginaluser shellexec nowait skipifsilent; Check: HasExistingFuzeSetup
#endif
; Opening Fuze is the only choice offered on the completion page.
Filename: "{app}\Fuze.exe"; WorkingDir: "{app}"; Description: "{cm:LaunchFuze}"; Flags: postinstall nowait skipifsilent; Check: IsFirstFuzeSetup
Filename: "{app}\Fuze.exe"; WorkingDir: "{app}"; Description: "{cm:LaunchFuze}"; Flags: postinstall nowait skipifsilent unchecked; Check: HasExistingFuzeSetup

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File ""{app}\tools\ManageFuzeRelayStartup.ps1"" -Action RemoveIfOwned -ApplicationDirectory ""{app}"""; Flags: runhidden; RunOnceId: "RemoveFuzeRelayTask"

[Code]
const
  AppPresence = 'Local\FuzePlayer.Followed.SingleInstance';
  InstalledHostPresence = 'Local\Fuze.Library.Host.InstalledStable';
  AnyHostPresence = 'Local\Fuze.Library.Host.v1';
  InstalledRelayPresence = 'Local\Fuze.Relay.Installed.Supervisor,Local\Fuze.Relay.Installed.Server';
  MediaClassKey = 'Software\Classes\Fuze.MediaFile';
  RegistrationKey = 'Software\RegisteredApplications';
  CapabilitiesKey = 'Software\Fuze\Capabilities';
  DesktopShortcut = '{userdesktop}\Fuze.lnk';
  LegacyDesktopShortcut = '{userdesktop}\Fuze (Windows).lnk';
  FuzeNormalCloseTimeout = 15000;
  FuzeSettingsCloseTimeout = 120000;

var
  ProfilePage: TInputOptionWizardPage;
  ProfileBackupPage: TInputDirWizardPage;
  ExportedProfilePath: String;
  HasPreviousFuze: Boolean;
  HasPreviousProfile: Boolean;
  HadDesktopShortcut: Boolean;
  CanClaimMediaRegistration: Boolean;
  FuzeCloseForm: TSetupForm;
  FuzeCloseLabel: TNewStaticText;
  FuzeCloseMessage: UINT;
  FuzeCloseStarted: DWORD;
  FuzeClosePhase: Integer; { 0 = initial, 1 = legacy/modal wait, 2 = WM_CLOSE, 3 = settings, 4 = app normal close }
  FuzeCloseOutcome: Integer;
  FuzeCloseError: String;

function GetFileAttributesW(Path: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';

#include "FuzeSetupProcess.iss"
function RegisterWindowMessageW(Name: String): UINT;
  external 'RegisterWindowMessageW@user32.dll stdcall';
function SendMessageTimeoutW(Window: HWND; Message: UINT; WParam, LParam: LongInt;
  Flags, Timeout: UINT; var MessageResult: DWORD): LongInt;
  external 'SendMessageTimeoutW@user32.dll stdcall';
function GetLastActivePopup(Window: HWND): HWND;
  external 'GetLastActivePopup@user32.dll stdcall';
function AllowSetForegroundWindow(ProcessId: DWORD): LongInt;
  external 'AllowSetForegroundWindow@user32.dll stdcall';
function SetForegroundWindow(Window: HWND): LongInt;
  external 'SetForegroundWindow@user32.dll stdcall';
function SetTimer(Window: HWND; EventId: UINT_PTR; Elapse: UINT; Callback: DWORD_PTR): UINT_PTR;
  external 'SetTimer@user32.dll stdcall';
function KillTimer(Window: HWND; EventId: UINT_PTR): LongInt;
  external 'KillTimer@user32.dll stdcall';
function GetTickCount: DWORD;
  external 'GetTickCount@kernel32.dll stdcall';

function IsReparsePoint(Path: String): Boolean;
var Attributes: LongWord;
begin
  Attributes := GetFileAttributesW(Path);
  Result := (Attributes <> $FFFFFFFF) and ((Attributes and $400) <> 0);
end;

function IsInstalledDesktopShortcut(Path: String): Boolean;
var Shell, Shortcut: Variant; Target, Arguments: String;
begin
  Result := False;
  if not FileExists(Path) or IsReparsePoint(Path) then Exit;
  try
    Shell := CreateOleObject('WScript.Shell');
    Shortcut := Shell.CreateShortcut(Path);
    Target := Shortcut.TargetPath;
    Arguments := Shortcut.Arguments;
    Result := (CompareText(Target, ExpandConstant('{localappdata}\Programs\Fuze\Fuze.exe')) = 0)
      and (Arguments = '');
  except
    Log('Could not inspect Fuze desktop shortcut: ' + GetExceptionMessage);
  end;
end;

function CanCreateDesktopShortcut: Boolean;
var Path: String;
begin
  Path := ExpandConstant(DesktopShortcut);
  Result := (not FileExists(Path) and not DirExists(Path) and not IsReparsePoint(Path))
    or IsInstalledDesktopShortcut(Path);
  if not Result then Log('Keeping an existing Fuze desktop item that belongs to another copy.');
end;

procedure RemoveInstalledDesktopShortcut(Name: String);
var Path: String;
begin
  Path := ExpandConstant(Name);
  if IsInstalledDesktopShortcut(Path) then
    DeleteFile(Path);
end;

function ProfilePath: String;
begin
  Result := ExpandConstant('{localappdata}\Fuze');
end;

function DetectPreviousProfile: Boolean;
var Profile: String;
begin
  Profile := ProfilePath;
  Result :=
    FileExists(Profile + '\session.json') or
    FileExists(Profile + '\session.json.bak') or
    FileExists(Profile + '\session.json.validated') or
    FileExists(Profile + '\storage-location.json') or
    FileExists(Profile + '\storage-preferences.json') or
    FileExists(Profile + '\metadata\fuze-catalog.db') or
    FileExists(Profile + '\metadata\library-index.json');
end;

function DetectPreviousFuze: Boolean;
var Target: String;
begin
  Target := ExpandConstant('{localappdata}\Programs\Fuze');
  Result := (FileExists(Target + '\Fuze.exe') and FileExists(Target + '\fuze-stable.install')) or
    HasPreviousProfile;
end;

function IsFirstFuzeSetup: Boolean;
begin
  Result := not HasPreviousFuze;
end;

function HasExistingFuzeSetup: Boolean;
begin
  Result := HasPreviousFuze;
end;

function InstalledMediaCommand: String;
begin
  Result := '"' + ExpandConstant('{localappdata}\Programs\Fuze\Fuze.exe') + '" "%1"';
end;

function CanRegisterFuzeMedia: Boolean;
begin
  Result := CanClaimMediaRegistration;
end;

function DefaultAppsUri(Param: String): String;
var Version: TWindowsVersion;
begin
  GetWindowsVersionEx(Version);
  Result := 'ms-settings:defaultapps';
  if (Version.Build >= 22000) and CanClaimMediaRegistration then
    Result := Result + '?registeredAppUser=Fuze';
end;

function PinTaskbarArguments(Param: String): String;
begin
  Result := '--setup-pin-taskbar-en';
  if ActiveLanguage = 'french' then
    Result := '--setup-pin-taskbar-fr';
end;

function InstalledVersionBlocker(Target: String): String;
var InstalledVersion, SetupVersion: Int64; Comparison: Integer;
begin
  Result := '';
  { Only a managed installation, not a portable copy or a profile alone, counts. }
  if IsReparsePoint(Target) or IsReparsePoint(ExtractFileDir(Target)) or
    not FileExists(Target + '\fuze-stable.install') then Exit;
  if not GetPackedVersion(Target + '\Fuze.exe', InstalledVersion) or
    not StrToVersion('{#FuzeVersion}.0', SetupVersion) then Exit;
  Comparison := ComparePackedVersion(InstalledVersion, SetupVersion);
  if Comparison = 0 then
    Result := FmtMessage(CustomMessage('SameVersionInstalled'), ['{#FuzeVersion}'])
  else if Comparison > 0 then
    Result := CustomMessage('NewerInstalled');
end;

function InitializeSetup: Boolean;
var Blocker: String;
begin
  Blocker := InstalledVersionBlocker(ExpandConstant('{localappdata}\Programs\Fuze'));
  Result := Blocker = '';
  if not Result then
  begin
    Log(Blocker);
    if not WizardSilent then SuppressibleMsgBox(Blocker, mbInformation, MB_OK, IDOK);
  end;
end;

procedure AdjustOptionSpacing(Options: TNewCheckListBox);
begin
  { Reserve space for the styled glyph and give each choice a taller row.
    Apply before populating the list so wrapped labels are measured correctly. }
  Options.Offset := ScaleX(12);
  Options.MinItemHeight := ScaleY(26);
end;

procedure InitializeWizard;
var ExistingCommand, ExistingCapabilities, SetupFilename: String;
begin
  SetupFilename := ChangeFileExt(ExtractFileName(ExpandConstant('{srcexe}')), '');
  { Keep the signed-feed filename compatible without exposing it as the display label. }
  if (CompareText(SetupFilename, 'Fuze-Setup-{#FuzeVersion}-win-x64') = 0) or
    (CompareText(SetupFilename, 'Fuze-Setup-{#FuzeVersion}-win-x64-preview') = 0) or
    (CompareText(SetupFilename, 'Fuze {#FuzeVersion}') = 0) then
    SetupFilename := 'Fuze V{#FuzeVersion}';
  WizardForm.Caption := FmtMessage(SetupMessage(msgSetupWindowTitle), [SetupFilename]);
  AdjustOptionSpacing(WizardForm.TasksList);
  AdjustOptionSpacing(WizardForm.RunList);
  HasPreviousProfile := DetectPreviousProfile;
  HasPreviousFuze := DetectPreviousFuze;
  { A portable or developer copy may already own the per-user Fuze identity. }
  CanClaimMediaRegistration :=
    (not RegQueryStringValue(HKCU, MediaClassKey + '\shell\open\command', '', ExistingCommand) or
      (CompareText(ExistingCommand, InstalledMediaCommand) = 0)) and
    (not RegQueryStringValue(HKCU, RegistrationKey, 'Fuze', ExistingCapabilities) or
      (CompareText(ExistingCapabilities, CapabilitiesKey) = 0));
  HadDesktopShortcut := GetPreviousData('desktopShortcut', 'no') = 'yes';
  ProfilePage := CreateInputOptionPage(wpSelectDir, CustomMessage('ProfileTitle'),
    CustomMessage('ProfileDescription'), CustomMessage('ProfilePrompt'), True, False);
  AdjustOptionSpacing(ProfilePage.CheckListBox);
  ProfilePage.Add(CustomMessage('ProfileKeep'));
  ProfilePage.Add(CustomMessage('ProfileFresh'));
  ProfilePage.Add(CustomMessage('ProfileFreshExport'));
  ProfilePage.Values[0] := True;
  ProfileBackupPage := CreateInputDirPage(ProfilePage.ID, CustomMessage('ProfileBackupTitle'),
    CustomMessage('ProfileBackupDescription'), CustomMessage('ProfileBackupPrompt'), False, '');
  ProfileBackupPage.Add('');
  ProfileBackupPage.Values[0] := ExpandConstant('{userdocs}');
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PageID = ProfilePage.ID) and not HasPreviousProfile;
  if PageID = ProfileBackupPage.ID then
    Result := not HasPreviousProfile or not ProfilePage.Values[2];
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  if WizardIsTaskSelected('desktopicon') then
    SetPreviousData(PreviousDataKey, 'desktopShortcut', 'yes')
  else
    SetPreviousData(PreviousDataKey, 'desktopShortcut', 'no');
end;

function WantsFreshProfile: Boolean;
begin
  Result := HasPreviousProfile and not WizardSilent and (ProfilePage.Values[1] or ProfilePage.Values[2]);
end;

function CanArchiveProfile: Boolean;
begin
  Result := not IsReparsePoint(ProfilePath) and
    not FileExists(ProfilePath + '.storage-migration.pending.json') and
    not FileExists(ExpandConstant('{app}\fuse-portable.json'));
end;

function QueryFuzeClose(Action: LongInt): DWORD;
var Reply: DWORD;
begin
  Result := 0;
  if (FuzeCloseMessage <> 0) and IsSetupPlayerWindow(SetupPlayerWindow) and
    (SendMessageTimeoutW(SetupPlayerWindow, FuzeCloseMessage, Action, 0, 2, 250, Reply) <> 0) then
    Result := Reply; { SMTO_ABORTIFHUNG }
end;

procedure CompleteFuzeCloseWait(Outcome: Integer);
begin
  FuzeCloseOutcome := Outcome;
  FuzeCloseForm.Close;
end;

procedure PollInstalledFuzeClose(Window: HWND; Message: UINT; EventId: UINT_PTR; Now: DWORD);
var Popup: HWND; State, Timeout: DWORD;
begin
  if FuzeCloseOutcome <> 0 then Exit;
  if WaitForSingleObject(SetupPlayerProcess, 0) = WaitSignaled then
  begin
    if CheckForMutexes(AppPresence) then CompleteFuzeCloseWait(IDABORT)
    else CompleteFuzeCloseWait(IDOK);
    Exit;
  end;
  if (FuzeClosePhase = 0) and IsSetupPlayerWindow(SetupPlayerWindow) then
  begin
    AllowSetForegroundWindow(SetupPlayerProcessId);
    Popup := GetLastActivePopup(SetupPlayerWindow);
    if IsSetupPlayerWindow(Popup) then SetForegroundWindow(Popup);
    State := QueryFuzeClose(1);
    if State = 1 then FuzeClosePhase := 3
    else if State = 2 then FuzeClosePhase := 4
    else
    begin
      FuzeClosePhase := 1;
      if IsWindowEnabled(SetupPlayerWindow) = 0 then
        FuzeCloseLabel.Caption := CustomMessage('FuzeCloseWaitingLegacy');
    end;
  end;
  if (FuzeClosePhase = 3) or (FuzeClosePhase = 4) then
  begin
    State := QueryFuzeClose(2);
    if State = 2 then CompleteFuzeCloseWait(IDCANCEL)
    else if State = 3 then
    begin
      FuzeCloseError := CustomMessage('FuzeCloseSaveFailed');
      CompleteFuzeCloseWait(IDABORT);
    end;
  end
  else if (FuzeClosePhase = 1) and IsSetupPlayerWindow(SetupPlayerWindow) and
    (IsWindowEnabled(SetupPlayerWindow) <> 0) then
  begin
    FuzeCloseLabel.Caption := CustomMessage('FuzeCloseWaiting');
    if PostMessage(SetupPlayerWindow, CloseWindowMessage, 0, 0) then FuzeClosePhase := 2;
  end;
  Timeout := FuzeNormalCloseTimeout;
  if FuzeClosePhase = 3 then Timeout := FuzeSettingsCloseTimeout;
  if (FuzeCloseOutcome = 0) and (DWORD(Now - FuzeCloseStarted) >= Timeout) then
    CompleteFuzeCloseWait(IDRETRY); { Force only after the approved waiting period. }
end;

function CloseApprovedFuze: Boolean;
var StopButton: TNewButton; TimerId: UINT_PTR;
begin
  Result := True;
  if not CheckForMutexes(AppPresence) then Exit;
  FuzeCloseError := CustomMessage('FuzeCloseNotCompleted');
  FuzeClosePhase := 0;
  FuzeCloseOutcome := 0;
  Result := False;
  if (SetupPlayerProcess = 0) or (WaitForSingleObject(SetupPlayerProcess, 0) = WaitSignaled) then Exit;
#if Ver >= EncodeVer(6, 6, 0)
    FuzeCloseForm := CreateCustomForm(400, 125, True, True);
#else
    FuzeCloseForm := CreateCustomForm;
    FuzeCloseForm.ClientWidth := ScaleX(400);
    FuzeCloseForm.ClientHeight := ScaleY(125);
#endif
    try
      FuzeCloseForm.Caption := CustomMessage('FuzeCloseTitle');
      FuzeCloseForm.Position := poScreenCenter;
      FuzeCloseLabel := TNewStaticText.Create(FuzeCloseForm);
      FuzeCloseLabel.Parent := FuzeCloseForm;
      FuzeCloseLabel.SetBounds(ScaleX(16), ScaleY(16), FuzeCloseForm.ClientWidth - ScaleX(32), ScaleY(57));
      FuzeCloseLabel.AutoSize := False;
      FuzeCloseLabel.WordWrap := True;
      FuzeCloseLabel.Caption := CustomMessage('FuzeCloseWaiting');
      StopButton := TNewButton.Create(FuzeCloseForm);
      StopButton.Parent := FuzeCloseForm;
      StopButton.SetBounds(FuzeCloseForm.ClientWidth - ScaleX(104),
        FuzeCloseForm.ClientHeight - ScaleY(40), ScaleX(88), ScaleY(24));
      StopButton.Caption := SetupMessage(msgButtonCancel);
      StopButton.Cancel := True;
      StopButton.ModalResult := IDCANCEL;
      FuzeCloseMessage := RegisterWindowMessageW('ImWeLLaN.Fuze.Setup.PrepareClose.v1');
      FuzeCloseStarted := GetTickCount;
      TimerId := SetTimer(FuzeCloseForm.Handle, 1, 350, CreateCallback(@PollInstalledFuzeClose));
      if TimerId = 0 then Exit;
      try
        FuzeCloseForm.ShowModal;
      finally
        KillTimer(FuzeCloseForm.Handle, TimerId);
      end;
      Result := (FuzeCloseOutcome = IDOK) and not CheckForMutexes(AppPresence);
      if FuzeCloseOutcome = IDRETRY then
        Result := ForceSetupPlayerClose and not CheckForMutexes(AppPresence);
      if not Result and ((FuzeClosePhase = 3) or (FuzeClosePhase = 4)) then QueryFuzeClose(4);
      if (FuzeCloseOutcome = 0) or (FuzeCloseOutcome = IDCANCEL) then FuzeCloseError := '';
    finally
      FuzeCloseForm.Free;
    end;
end;

function StopInstalledHost: Boolean;
var ExitCode, Attempt: Integer; Host: String;
begin
  Result := True;
  if not CheckForMutexes(InstalledHostPresence) then Exit;
  Host := ExpandConstant('{app}\Runtime\FuzeLibrary\FuzeLibrary.exe');
  Result := False;
  if not FileExists(Host) then Exit;
  if not Exec(Host, '--shutdown', ExtractFileDir(Host), SW_HIDE, ewWaitUntilTerminated, ExitCode) then Exit;
  if ExitCode <> 0 then Exit;
  for Attempt := 1 to 50 do
  begin
    if not CheckForMutexes(InstalledHostPresence) then
    begin
      Result := True;
      Exit;
    end;
    Sleep(100);
  end;
end;

function ValidateSetupTarget(Target: String): String;
var Expected: String;
begin
  Expected := ExpandConstant('{localappdata}\Programs\Fuze');
  if (CompareText(Target, Expected) <> 0) or IsReparsePoint(Target) or
     IsReparsePoint(ExtractFileDir(Target)) or
     ((FileExists(Target + '\Fuze.exe') or FileExists(Target + '\unins000.exe')) and
      not FileExists(Target + '\fuze-stable.install')) then
  begin
    Result := CustomMessage('UnmanagedDirectory');
    Exit;
  end;
  Result := InstalledVersionBlocker(Target);
  if Result <> '' then Exit;
  if CheckForMutexes(InstalledRelayPresence) then
    Result := CustomMessage('RelayStillOpen')
  else if WantsFreshProfile and not CanArchiveProfile then
    Result := CustomMessage('FreshUnavailable');
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var Target: String;
begin
  Result := True;
  if CurPageID = ProfileBackupPage.ID then
  begin
    Result := DirExists(Trim(ProfileBackupPage.Values[0]));
    if not Result then MsgBox(CustomMessage('ProfileBackupInvalid'), mbError, MB_OK);
    Exit;
  end;
  if (CurPageID <> wpReady) or WizardSilent or not CheckForMutexes(AppPresence) then Exit;
  Target := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  if ValidateSetupTarget(Target) <> '' then Exit; { Let PrepareToInstall report the blocker. }
  Result := False;
  if not FindSetupPlayer(Target + '\Fuze.exe', 'Fuze', True) then
  begin
    Result := not CheckForMutexes(AppPresence);
    if not Result then SuppressibleMsgBox(CustomMessage('FuzeCloseNotIdentified'), mbError, MB_OK, IDOK);
    Exit;
  end;
  try
    if SuppressibleMsgBox(FmtMessage(CustomMessage('OfferCloseFuze'), [SetupPlayerImage]), mbConfirmation,
      MB_YESNO or MB_DEFBUTTON2, IDNO) <> IDYES then Exit;
    Result := CloseApprovedFuze;
    if not Result and (FuzeCloseError <> '') then
      SuppressibleMsgBox(FuzeCloseError, mbError, MB_OK, IDOK);
  finally
    ReleaseSetupPlayer;
  end;
end;

function ExportPreviousProfile: Boolean;
var Parent, Base, Destination, ScriptPath, PowerShell, Args: String; ExitCode, Suffix: Integer;
begin
  Result := False;
  Parent := Trim(ProfileBackupPage.Values[0]);
  if not DirExists(Parent) then Exit;
  Base := AddBackslash(Parent) + 'Fuze-backup-' + GetDateTimeString('yyyymmdd-hhnnss', '-', ':');
  Destination := Base;
  Suffix := 0;
  while DirExists(Destination) or FileExists(Destination) do
  begin
    Suffix := Suffix + 1;
    Destination := Base + '-' + IntToStr(Suffix);
  end;
  try
    ScriptPath := ExpandConstant('{tmp}\FuzeProfileBackup.ps1');
    if not FileExists(ScriptPath) then ExtractTemporaryFile('FuzeProfileBackup.ps1');
    PowerShell := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
    Args := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ScriptPath +
      '" -ProfileRoot "' + ProfilePath + '" -InstallRoot "' + ExpandConstant('{app}') +
      '" -Destination "' + Destination + '"';
    Result := Exec(PowerShell, Args, ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, ExitCode) and
      (ExitCode = 0) and DirExists(Destination);
    if Result then ExportedProfilePath := Destination
    else Log('Fuze profile export did not complete. PowerShell result: ' + IntToStr(ExitCode));
  except
    Log('Fuze profile export failed: ' + GetExceptionMessage);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  ExportedProfilePath := '';
  Result := ValidateSetupTarget(RemoveBackslashUnlessRoot(ExpandConstant('{app}')));
  if Result <> '' then Exit;
  { Keep blocking silent installs and catch Fuze being reopened after the prompt. }
  if CheckForMutexes(AppPresence) then
    Result := CustomMessage('FuzeStillOpen')
  else if not StopInstalledHost or (WantsFreshProfile and CheckForMutexes(AnyHostPresence)) then
    Result := CustomMessage('LibraryBusy')
  else if WantsFreshProfile and ProfilePage.Values[2] then
  begin
    if not ExportPreviousProfile then
      Result := CustomMessage('ProfileBackupFailed')
    else if CheckForMutexes(AppPresence) or CheckForMutexes(AnyHostPresence) then
      Result := CustomMessage('FreshUnavailable');
  end;
end;

procedure PinToStartIfSelected;
var ExitCode: Integer; Done: Boolean;
begin
  if WizardSilent or not WizardIsTaskSelected('pinstart') then Exit;
  Done := False;
  try
    { The x64 helper talks to the current user's Windows Shell, without opening the player. }
    Done := ExecAsOriginalUser(ExpandConstant('{app}\Fuze.exe'), '--setup-pin-start',
      ExpandConstant('{app}'), SW_SHOWNORMAL, ewWaitUntilTerminated, ExitCode) and (ExitCode = 0);
  except
    Log('Start menu pin failed: ' + GetExceptionMessage);
  end;
  if not Done then SuppressibleMsgBox(CustomMessage('PinStartNotConfirmed'), mbInformation, MB_OK, IDOK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var OldPath, BackupPath: String; Suffix: Integer;
begin
  if CurStep = ssDone then PinToStartIfSelected;
  if CurStep <> ssPostInstall then Exit;
  RemoveInstalledDesktopShortcut(LegacyDesktopShortcut);
  if HadDesktopShortcut and not WizardIsTaskSelected('desktopicon') then
    RemoveInstalledDesktopShortcut(DesktopShortcut);
  if not WantsFreshProfile then Exit;
  OldPath := ProfilePath;
  if not DirExists(OldPath) then Exit;
  if not CanArchiveProfile or CheckForMutexes(AppPresence) or CheckForMutexes(AnyHostPresence) then
  begin
    MsgBox(CustomMessage('ArchiveFailed'), mbError, MB_OK);
    Exit;
  end;
  BackupPath := OldPath + '-backup-' + GetDateTimeString('yyyymmdd-hhnnss', '-', ':');
  Suffix := 0;
  while DirExists(BackupPath) or FileExists(BackupPath) do
  begin
    Suffix := Suffix + 1;
    BackupPath := OldPath + '-backup-' + GetDateTimeString('yyyymmdd-hhnnss', '-', ':') + '-' + IntToStr(Suffix);
  end;
  if RenameFile(OldPath, BackupPath) then
  begin
    if ExportedProfilePath = '' then
      MsgBox(FmtMessage(CustomMessage('ArchiveSuccess'), [BackupPath]), mbInformation, MB_OK)
    else
      MsgBox(FmtMessage(CustomMessage('ProfileBackupSuccess'), [ExportedProfilePath]), mbInformation, MB_OK);
  end
  else
    MsgBox(CustomMessage('ArchiveFailed'), mbError, MB_OK);
end;

function InitializeUninstall: Boolean;
begin
  Result := False;
  if CheckForMutexes(AppPresence) then
  begin
    SuppressibleMsgBox(CustomMessage('FuzeStillOpen'), mbError, MB_OK, IDOK);
    Exit;
  end;
  if CheckForMutexes(InstalledRelayPresence) then
  begin
    MsgBox(CustomMessage('RelayStillOpen'), mbError, MB_OK);
    Exit;
  end;
  Result := StopInstalledHost;
  if not Result then MsgBox(CustomMessage('LibraryBusy'), mbError, MB_OK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var ExistingCommand, Capabilities: String;
begin
  if CurUninstallStep <> usUninstall then Exit;
  RemoveInstalledDesktopShortcut(DesktopShortcut);
  RemoveInstalledDesktopShortcut(LegacyDesktopShortcut);
  if not RegQueryStringValue(HKCU, MediaClassKey + '\shell\open\command', '',
    ExistingCommand) or (CompareText(ExistingCommand, InstalledMediaCommand) <> 0) then Exit;
  if RegQueryStringValue(HKCU, RegistrationKey, 'Fuze', Capabilities) and
    (CompareText(Capabilities, CapabilitiesKey) = 0) then
  begin
    RegDeleteValue(HKCU, RegistrationKey, 'Fuze');
    RegDeleteKeyIncludingSubkeys(HKCU, CapabilitiesKey);
  end;
  RegDeleteKeyIncludingSubkeys(HKCU, MediaClassKey);
end;
