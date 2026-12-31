param(
    [Parameter(Mandatory = $true)][string]$ProfileRoot,
    [Parameter(Mandatory = $true)][string]$InstallRoot,
    [Parameter(Mandatory = $true)][string]$Destination
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-LocalPath([string]$Path) {
    if ($Path -notmatch '^[A-Za-z]:\\' -or $Path.Substring(2).Contains(':')) {
        throw 'The backup requires a fully qualified local path.'
    }
    $full = [IO.Path]::GetFullPath($Path)
    if ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($full)).DriveType -notin 'Fixed', 'Removable') {
        throw 'Use a local disk or removable drive.'
    }
    return $full
}

function Assert-NoRedirect([string]$Path) {
    for ($part = $Path; $part; $part = [IO.Path]::GetDirectoryName($part)) {
        if ([IO.File]::GetAttributes($part) -band [IO.FileAttributes]::ReparsePoint) {
            throw 'A backup path contains a filesystem redirect.'
        }
    }
}

function Test-Inside([string]$Path, [string]$Root) {
    $base = $Root.TrimEnd('\')
    return $Path.TrimEnd('\').Equals($base, [StringComparison]::OrdinalIgnoreCase) -or
        $Path.StartsWith($base + '\', [StringComparison]::OrdinalIgnoreCase)
}

function Test-ProfileFile([string]$Path) {
    try { $attributes = [IO.File]::GetAttributes($Path) }
    catch [IO.FileNotFoundException] { return $false }
    catch [IO.DirectoryNotFoundException] { return $false }
    Assert-NoRedirect $Path
    if ($attributes -band [IO.FileAttributes]::Directory) { throw 'A profile file is a directory.' }
    return $true
}

function Copy-VerifiedFile([string]$Source, [string]$Target) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Target))
    # Refuse to read files still being written instead of saving an inconsistent copy.
    $inputStream = [IO.File]::Open($Source, 'Open', 'Read', 'Read')
    try {
        $outputStream = [IO.File]::Open($Target, 'CreateNew', 'Write', 'None')
        try {
            $inputStream.CopyTo($outputStream)
            $outputStream.Flush($true)
        } finally { $outputStream.Dispose() }
        $inputStream.Position = 0
        if ((Get-FileHash -InputStream $inputStream -Algorithm SHA256).Hash -cne
            (Get-FileHash -LiteralPath $Target -Algorithm SHA256).Hash) {
            throw 'A copied file did not pass verification.'
        }
    } finally { $inputStream.Dispose() }
}

try {
    $profile = Get-LocalPath $ProfileRoot
    $install = Get-LocalPath $InstallRoot
    $destinationPath = Get-LocalPath $Destination
    Assert-NoRedirect $profile
    Assert-NoRedirect ([IO.Path]::GetDirectoryName($destinationPath))
    $sourceRoot = $profile
    $bootstrap = Join-Path $profile 'storage-location.json'
    $custom = $false
    if (Test-ProfileFile $bootstrap) {
        $location = Get-Content -LiteralPath $bootstrap -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($location.Version -ne 1 -or $location.Mode -notin 0, 2) {
            throw 'The storage location is not supported for this backup.'
        }
        if ($location.Mode -eq 2) {
            $custom = $true
            $sourceRoot = Get-LocalPath $location.CustomRoot
            Assert-NoRedirect $sourceRoot
        }
    }
    foreach ($root in @($profile, $install, $sourceRoot)) {
        if (Test-Inside $destinationPath $root) { throw 'The backup destination overlaps Fuze.' }
    }
    if ([IO.Directory]::Exists($destinationPath) -or [IO.File]::Exists($destinationPath)) {
        throw 'The backup destination already exists.'
    }
    $relativeFiles = @(
        'session.json', 'session.json.bak', 'session.json.validated', 'storage-root.json',
        'backup-preferences.json', 'storage-preferences.json',
        'metadata\fuze-catalog.db', 'metadata\fuze-catalog.db-wal',
        'metadata\fuze-catalog.db-shm', 'metadata\fuze-catalog.db-journal',
        'metadata\library-index.json', 'metadata\tmdb-metadata.json',
        'metadata\tmdb-series-seasons.json', 'metadata\sync-problems.json',
        'metadata\sync-problems-ignored.json'
    )
    $files = @($relativeFiles | Where-Object { Test-ProfileFile (Join-Path $sourceRoot $_) })
    if (@($files | Where-Object { $_ -ne 'storage-root.json' }).Count -eq 0) {
        throw 'No settings or library data were found.'
    }

    # An incomplete copy is never presented as a finished backup and never overwrites another folder.
    $staging = $destinationPath + '.partial-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    [void][IO.Directory]::CreateDirectory($staging)
    foreach ($relative in $files) {
        Copy-VerifiedFile (Join-Path $sourceRoot $relative) (Join-Path $staging $relative)
    }
    if ($custom) {
        Copy-VerifiedFile $bootstrap (Join-Path $staging 'stockage-original.json')
    }
    $readme = @'
Sauvegarde locale de Fuze / Local Fuze profile backup

Contient les reglages et le catalogue local, pas les videos, les jetons, ni le cache.
Pour une restauration manuelle, fermez Fuze et sauvegardez d'abord le profil
actuel. Les fichiers sont ranges selon leur chemin relatif dans le profil.
Le profil par defaut est %LOCALAPPDATA%\Fuze. Si le profil utilisait un dossier
personnalise, stockage-original.json indique son ancien emplacement.
Ce dossier ne s'importe pas comme un fichier .fuzebackup.

Contains settings and the local catalogue, not videos, tokens or cache.
For manual recovery, close Fuze and back up the current profile first. Files
retain their relative paths within the profile. The default profile is
%LOCALAPPDATA%\Fuze. For a custom profile, stockage-original.json records
its former location. This is not an importable .fuzebackup file.
'@
    Set-Content -LiteralPath (Join-Path $staging 'LISEZ-MOI - README.txt') -Value $readme -Encoding UTF8
    [IO.Directory]::Move($staging, $destinationPath)
    exit 0
} catch {
    Write-Error -Message $_.Exception.Message -ErrorAction Continue
    exit 1
}
