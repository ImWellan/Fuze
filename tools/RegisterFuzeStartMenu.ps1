[CmdletBinding()]
param(
    [ValidateSet('Register', 'Status', 'Remove')]
    [string] $Action = 'Register',
    [string] $ApplicationDirectory = (Split-Path -Parent $PSScriptRoot)
)

$ErrorActionPreference = 'Stop'
$comparison = [StringComparison]::OrdinalIgnoreCase
$description = 'Gestionnaire et lecteur multimédia Fuze'
if (-not ('Fuze.Windows.StartMenuFolders' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace Fuze.Windows {
    public static class StartMenuFolders {
        [DllImport("shell32.dll", ExactSpelling = true)]
        static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern void SHChangeNotify(uint eventId, uint flags, string path, IntPtr reserved);

        public static string Resolve(string id, bool create) {
            IntPtr path;
            Guid folder = new Guid(id);
            int hr = SHGetKnownFolderPath(ref folder, create ? 0x8000u : 0u, IntPtr.Zero, out path);
            try {
                Marshal.ThrowExceptionForHR(hr);
                return Marshal.PtrToStringUni(path);
            } finally {
                Marshal.FreeCoTaskMem(path);
            }
        }

        public static void Notify(uint change, string path) {
            SHChangeNotify(change, 0x0005u | 0x2000u, path, IntPtr.Zero); // PATHW | FLUSHNOWAIT
        }
    }
}
'@
}

# FOLDERID_Programs and FOLDERID_CommonPrograms. The common folder is read
# only for conflict detection; no elevation, policy change, or pin is used.
$programs = [Fuze.Windows.StartMenuFolders]::Resolve('A77F5D77-2E2B-44C3-A6A2-ABA601054A51', $Action -eq 'Register')
$commonPrograms = [Fuze.Windows.StartMenuFolders]::Resolve('0139D44E-6AFE-49F2-8690-3DAFCAE6FFB8', $false)
$shortcutPath = Join-Path $programs 'Fuze.lnk'
$legacyShortcutPath = Join-Path $programs 'Fuse.lnk'
$stateDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Fuze\WindowsIntegration'
$statePath = Join-Path $stateDir 'start-menu.json'
$applicationRoot = [IO.Path]::GetFullPath($ApplicationDirectory).TrimEnd('\')
$executable = Join-Path $applicationRoot 'Fuze.exe'
$shell = New-Object -ComObject WScript.Shell

function Read-ManagedState {
    if (-not [IO.File]::Exists($statePath)) { return $null }
    $state = [IO.File]::ReadAllText($statePath) | ConvertFrom-Json
    if ($state.Version -ne 1 -or $state.Hash -notmatch '^[A-Fa-f0-9]{64}$' -or
        $state.Target -isnot [string] -or $state.Shortcut -isnot [string]) {
        throw 'Le registre du raccourci Fuze est illisible. Aucun raccourci ne sera écrasé ni supprimé.'
    }
    return $state
}

function Is-ManagedLink($state, [string] $path = $shortcutPath) {
    return $null -ne $state -and
        [string]::Equals($state.Shortcut, $path, $comparison) -and
        [IO.File]::Exists($path) -and
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -eq $state.Hash
}

function Read-Link([string] $path) {
    $link = $shell.CreateShortcut($path)
    try {
        [pscustomobject]@{ Target = $link.TargetPath; Arguments = $link.Arguments
            WorkingDirectory = $link.WorkingDirectory; Icon = $link.IconLocation; Description = $link.Description }
    }
    finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($link) }
}

function Show-Status($state) {
    $link = if ([IO.File]::Exists($shortcutPath)) { Read-Link $shortcutPath }
    $targetExists = $null -ne $link -and [IO.File]::Exists($link.Target)
    $iconPath = if ($link.Icon) { ($link.Icon -replace ',\s*-?\d+$', '').Trim('"') }
    try {
        $indexed = @(Get-StartApps -Name 'Fuze' -ErrorAction Stop | Where-Object { $_.Name -eq 'Fuze' -and $_.AppID })
    }
    catch {
        $indexed = @()
        Write-Warning ('Le catalogue Démarrer ne peut pas être interrogé : ' + $_.Exception.Message)
    }
    [pscustomobject]@{
        Name = 'Fuze'; Shortcut = $shortcutPath; Exists = $null -ne $link; Managed = Is-ManagedLink $state
        Target = $link.Target; TargetExists = $targetExists; WorkingDirectory = $link.WorkingDirectory
        Icon = $link.Icon; IconFileExists = $iconPath -and [IO.File]::Exists($iconPath); Description = $link.Description
        StartAppsMatches = $indexed.Count; AppIds = ($indexed.AppID -join ', ')
    }
}

function Assert-InstalledApplication {
    $scriptRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot)).TrimEnd('\')
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
    $isTemporary = $applicationRoot.Equals($tempRoot, $comparison) -or $applicationRoot.StartsWith($tempRoot + '\', $comparison)
    $isStaged = $applicationRoot.StartsWith($scriptRoot + '\', $comparison) -and
        $applicationRoot.Substring($scriptRoot.Length + 1) -match '^(artifacts|obj|bin|publish)(\\|$)'
    if ($isTemporary -or $isStaged) { throw 'Choisissez le dossier final de Fuze, pas une sortie de compilation ou un dossier temporaire.' }
    foreach ($relative in @('Fuze.exe', 'Fuze.dll', 'Runtime\FuzeLibrary\FuzeLibrary.exe', 'Runtime\FuzeWorker\FuzeWorker.exe')) {
        if (-not [IO.File]::Exists((Join-Path $applicationRoot $relative))) {
            throw "Installation Fuze incomplète dans $applicationRoot : $relative est introuvable."
        }
    }
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($executable).ProductName -notin @('Fuze', 'Fuse')) {
        throw 'La cible ne correspond pas au produit Fuze.'
    }
}

function Find-OtherFuzeLink([bool] $migrateLegacy) {
    foreach ($folder in @($programs, $commonPrograms) | Select-Object -Unique) {
        foreach ($item in Get-ChildItem -LiteralPath $folder -File -Filter '*.lnk' -Recurse) {
            if ($item.FullName.Equals($shortcutPath, $comparison)) { continue }
            if ($migrateLegacy -and $item.FullName.Equals($legacyShortcutPath, $comparison)) { continue }
            if ($item.BaseName -match '^(Fuse|Fuze)(\.exe| Release| App)?$') { return $item.FullName }
            try { $other = Read-Link $item.FullName }
            catch { continue } # An unrelated, unreadable shortcut is never modified.
            if ([IO.Path]::GetFileName($other.Target) -in @('Fuze.exe', 'Fuse.exe')) { return $item.FullName }
        }
    }
    return $null
}

try {
    $state = Read-ManagedState
    if ($Action -eq 'Status') { Show-Status $state; return }
    $managed = Is-ManagedLink $state
    if ($Action -eq 'Remove') {
        if (-not $managed -or -not [string]::Equals($state.Target, $executable, $comparison)) {
            Write-Output 'Aucun raccourci appartenant à cette installation à retirer.'
            return
        }
        # Recheck the exact managed file before removing it; no other link
        # or application files are part of this action.
        if (-not (Is-ManagedLink $state)) { throw 'Le raccourci a changé ; retrait annulé.' }
        [IO.File]::Delete($shortcutPath)
        [IO.File]::Delete($statePath)
        [Fuze.Windows.StartMenuFolders]::Notify(4, $shortcutPath) # SHCNE_DELETE
        Write-Output 'Raccourci Démarrer géré retiré.'
        return
    }

    Assert-InstalledApplication
    $exists = [IO.File]::Exists($shortcutPath)
    $migrateLegacy = -not $exists -and (Is-ManagedLink $state $legacyShortcutPath)
    $icon = "$executable,0"
    if ($exists) {
        $previous = Read-Link $shortcutPath
        $sameTarget = [string]::Equals($previous.Target, $executable, $comparison) -and
            [string]::IsNullOrEmpty($previous.Arguments)
        if (-not $managed) {
            if (-not $sameTarget) { throw "Un raccourci non géré existe : $shortcutPath. Il est conservé." }
            Write-Output 'Le raccourci personnel existant cible déjà cette installation. Il est conservé.'
            return
        }
        if ($sameTarget -and [string]::Equals($previous.WorkingDirectory, $applicationRoot, $comparison) -and
            ($previous.Icon -replace ',\s*0$', ',0').Equals($icon, $comparison) -and
            $previous.Description -eq $description) {
            Write-Output 'Le raccourci Fuze est déjà à jour.'
            return
        }
    }
    else {
        $other = Find-OtherFuzeLink $migrateLegacy
        if ($other) { throw "Une autre entrée Fuze existe déjà : $other. Aucun doublon n’a été créé." }
    }

    [void][IO.Directory]::CreateDirectory($stateDir)
    $nonce = [Guid]::NewGuid().ToString('N')
    $preparedLink = Join-Path $stateDir "$nonce.lnk"
    $preparedState = Join-Path $stateDir "$nonce.json.tmp"
    $candidate = Join-Path $programs ".$nonce.tmp"
    $backup = Join-Path $programs ".$nonce.bak"
    $committedLink = $false
    $legacyMoved = $false
    $keepBackup = $false
    try {
        $link = $shell.CreateShortcut($preparedLink)
        try {
            $link.TargetPath = $executable
            $link.Arguments = ''
            $link.WorkingDirectory = $applicationRoot
            $link.IconLocation = $icon
            $link.Description = $description
            $link.Save()
        }
        finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($link) }
        $verified = Read-Link $preparedLink
        if (-not [string]::Equals($verified.Target, $executable, $comparison) -or $verified.Arguments -or
            -not [string]::Equals($verified.WorkingDirectory, $applicationRoot, $comparison) -or
            -not ($verified.Icon -replace ',\s*0$', ',0').Equals($icon, $comparison) -or
            $verified.Description -ne $description) { throw 'Les propriétés du raccourci préparé ne sont pas valides.' }
        $hash = (Get-FileHash -LiteralPath $preparedLink -Algorithm SHA256).Hash
        $metadata = @{ Version = 1; Shortcut = $shortcutPath; Target = $executable; Hash = $hash } | ConvertTo-Json
        [IO.File]::WriteAllText($preparedState, $metadata)
        [IO.File]::Copy($preparedLink, $candidate)
        if ($exists) {
            if (-not (Is-ManagedLink $state)) { throw 'Le raccourci a changé ; remplacement annulé.' }
            [IO.File]::Replace($candidate, $shortcutPath, $backup)
        }
        else {
            if ($migrateLegacy) {
                if (-not (Is-ManagedLink $state $legacyShortcutPath)) { throw 'Le raccourci précédent a changé ; migration annulée.' }
                [IO.File]::Move($legacyShortcutPath, $backup)
                $legacyMoved = $true
            }
            [IO.File]::Move($candidate, $shortcutPath) # Never overwrite a concurrently created link.
        }
        $committedLink = $true
        if ([IO.File]::Exists($statePath)) { [IO.File]::Replace($preparedState, $statePath, [NullString]::Value) }
        else { [IO.File]::Move($preparedState, $statePath) }
    }
    catch {
        if ($committedLink -or $legacyMoved) {
            try {
                if ($committedLink) {
                    if ((Get-FileHash -LiteralPath $shortcutPath -Algorithm SHA256).Hash -ne $hash) {
                        throw 'Le raccourci a changé après la copie ; il est conservé.'
                    }
                    if ($exists) { [IO.File]::Replace($backup, $shortcutPath, [NullString]::Value) }
                    else { [IO.File]::Delete($shortcutPath) }
                }
                if ($legacyMoved) { [IO.File]::Move($backup, $legacyShortcutPath) }
            }
            catch {
                $keepBackup = $true
                Write-Warning "Restauration du raccourci non terminée : $($_.Exception.Message)"
            }
        }
        throw
    }
    finally {
        foreach ($file in @($preparedLink, $preparedState, $candidate)) { [IO.File]::Delete($file) }
        if (-not $keepBackup) { [IO.File]::Delete($backup) }
    }
    $change = if ($exists) { 0x00002000 } else { 2 } # SHCNE_UPDATEITEM or SHCNE_CREATE
    if ($legacyMoved) { [Fuze.Windows.StartMenuFolders]::Notify(4, $legacyShortcutPath) }
    [Fuze.Windows.StartMenuFolders]::Notify($change, $shortcutPath)
    Write-Output "Raccourci Fuze enregistré : $shortcutPath"
}
finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shell) }
