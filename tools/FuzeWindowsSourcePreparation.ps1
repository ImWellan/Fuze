# Original Fuze contributions: Copyright (c) 2026 ImWeLLaN.

function New-FuzeWindowsReleaseNotes([string]$ProjectRoot, [string]$StagedNotes, [string]$Version) {
    $notes = Join-Path $ProjectRoot 'installer/SetupHelp/ReleaseNotes'
    $expected = '\bV' + [regex]::Escape($Version) + '(?![\d.])'
    $pages = [ordered]@{}
    foreach ($lang in @('fr','en')) {
        $specific = Join-Path $notes "$lang/V$Version.html"
        $legacy = Join-Path $notes "$lang/index.html"
        $source = if ([IO.File]::Exists($specific)) { $specific } else { $legacy }
        if (![IO.File]::Exists($source)) { continue }
        $html = [IO.File]::ReadAllText($source).Replace('{{FUZE_VERSION}}', $Version)
        if ($source -eq $specific) {
            # The selected file name identifies the changelog. Only update its
            # title and heading, not references to past releases in the body.
            $html = [regex]::Replace($html, '(?is)<(title|h1)\b[^>]*>[^<]*</\1>', [Text.RegularExpressions.MatchEvaluator]{
                param($heading)
                [regex]::Replace($heading.Value, '(?i)\bV\d+(?:\.\d+){2,3}(?![\d.])', "V$Version")
            })
        }
        if ($html -notmatch 'name="fuze-release-notes" content="unavailable"' -and
            $html -match "(?is)<title\b[^>]*>[^<]*$expected[^<]*</title>" -and
            $html -match "(?is)<h1\b[^>]*>[^<]*$expected[^<]*</h1>") {
            $pages[$lang] = $html
        }
    }
    $hasBoth = $pages.Count -eq 2
    foreach ($lang in @('fr','en')) {
        $path = Join-Path $StagedNotes "$lang/index.html"
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $path))
        $html = $pages[$lang]
        if (!$html) {
            $other = if ($lang -eq 'fr') { 'en' } else { 'fr' }
            $otherLabel = if ($lang -eq 'fr') { 'English' } else { 'Fran&ccedil;ais' }
            $heading = if ($lang -eq 'fr') { "Nouveaut&eacute;s de Fuze V$Version" } else { "What's new in Fuze V$Version" }
            $message = if ($lang -eq 'fr') { 'Aucune note de version fournie.' } else { 'No release notes provided.' }
            $html = @"
<!doctype html>
<html lang="$lang">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <meta name="color-scheme" content="light dark">
  <meta name="fuze-release-notes" content="unavailable">
  <title>$heading</title>
</head>
<body>
  <nav><a href="../$other/index.html" lang="$other" hreflang="$other">$otherLabel</a></nav>
  <main><h1>$heading</h1><p>$message</p></main>
</body>
</html>
"@
        }
        [IO.File]::WriteAllText($path, $html, [Text.UTF8Encoding]::new($false))
    }
    return $hasBoth
}

function New-FuzeWindowsBuildSnapshot([string]$ProjectRoot, [string]$SnapshotRoot,
    [string]$Version, [string]$StagedNotes) {
    $inputs = [Collections.Generic.List[string]]::new()
    foreach ($file in (Get-ChildItem -LiteralPath $ProjectRoot -File)) {
        if ($file.Extension -in '.cs','.xaml' -or $file.Name -in @(
                'FusePlayer.csproj', 'Directory.Build.props', 'app.manifest', 'LICENSE.txt', 'ATTRIBUTION.txt', 'COPYRIGHT.txt',
                'THIRD-PARTY-NOTICES.txt', 'THIRD-PARTY-SOURCE-MANIFEST.md',
                'Compilateur Fuze.cmd')) {
            $inputs.Add($file.Name)
        }
    }
    foreach ($dir in @('Controls','Dialogs','Models','Playback','Properties','Services','Themes',
            'FuzeLibrary','FuzeLibraryHost','FuzeRelay','BuildTools/FuseBranding','BuildTools/FuzeSourceArchive')) {
        # Do not walk into bin, obj, work folders or directory links.
        $pending = [Collections.Generic.Stack[string]]::new()
        $pending.Push($dir)
        while ($pending.Count) {
            $relative = $pending.Pop()
            foreach ($entry in (Get-ChildItem -LiteralPath (Join-Path $ProjectRoot $relative) -Force)) {
                if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
                $child = "$relative/$($entry.Name)"
                if ($entry.PSIsContainer) {
                    if ($entry.Name -notin 'bin','obj','.git','.vs','artifacts','publish' -and
                        !($entry.Attributes -band [IO.FileAttributes]::Hidden)) { $pending.Push($child) }
                } elseif ($entry.Extension -in '.cs','.xaml','.csproj','.resx') {
                    $inputs.Add($child)
                }
            }
        }
    }
    foreach ($dir in @('Assets','Assets/Branding','Assets/Branding/Source','Assets/Flags','Assets/Tmdb',
            'Licenses','Licenses/Native','Licenses/Windows')) {
        foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $ProjectRoot $dir) -File)) {
            if ($file.Extension -in '.png','.ico','.svg','.txt','.md') { $inputs.Add("$dir/$($file.Name)") }
        }
    }
    foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $ProjectRoot 'Resources') -File -Filter 'Strings*.resx')) {
        $inputs.Add("Resources/$($file.Name)")
    }
    foreach ($file in @('Resources/FuzeWindowsReleasePublicKey.txt',
            'Assets/DesktopCast/index.html', 'Assets/DesktopCast/control.js', 'Assets/DesktopCast/style.css',
            'installer/FuzeSetup.iss', 'installer/FuzeSetupProcess.iss', 'installer/FuzeProfileBackup.ps1',
            'installer/fuze-stable.install', 'tools/BuildFuzeWindowsSetup.ps1', 'tools/FuzeBuildVersion.ps1',
            'installer/SetupHelp/english/getting-started.txt', 'installer/SetupHelp/english/pin-taskbar.txt',
            'installer/SetupHelp/french/getting-started.txt', 'installer/SetupHelp/french/pin-taskbar.txt',
            'installer/SetupHelp/ReleaseNotes/en/index.html', 'installer/SetupHelp/ReleaseNotes/fr/index.html',
            'tools/FuzeWindowsSourcePreparation.ps1', 'tools/FuzeWindowsReleaseSigning.ps1', 'tools/RestoreFuzeWindowsNative.ps1',
            'tools/ManageFuzeRelayStartup.ps1', 'tools/RegisterFuzeStartMenu.ps1',
            'docs/WindowsIntegratedUpdates.md', 'docs/FuzeWindowsReleaseCompliance.md')) {
        $inputs.Add($file)
    }
    if ([IO.Directory]::Exists($SnapshotRoot) -or [IO.File]::Exists($SnapshotRoot)) {
        throw "L'instantane de compilation existe deja : $SnapshotRoot"
    }
    [void][IO.Directory]::CreateDirectory($SnapshotRoot)
    $checksums = foreach ($relative in ($inputs | Sort-Object -Unique)) {
        $releaseNotesPrefix = 'installer/SetupHelp/ReleaseNotes/'
        $sourcePath = if ($relative.StartsWith($releaseNotesPrefix, [StringComparison]::Ordinal)) {
            Join-Path $StagedNotes ($relative.Substring($releaseNotesPrefix.Length))
        } else { Join-Path $ProjectRoot $relative }
        $source = Get-Item -LiteralPath $sourcePath -Force
        # Include only real, allowlisted files; never resolve junctions or symlinks.
        for ($parent = $source; $parent -and $parent.FullName -ne $ProjectRoot;) {
            if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Lien refuse : $relative" }
            $parent = if ($parent.PSIsContainer) { $parent.Parent } else { $parent.Directory }
        }
        $destination = Join-Path $SnapshotRoot $relative
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $destination))
        if ($relative -eq 'Directory.Build.props') {
            $xml = [Xml.XmlDocument]::new()
            $xml.PreserveWhitespace = $true
            $xml.Load($source.FullName)
            $prefix = $xml.SelectSingleNode('/Project/PropertyGroup/VersionPrefix')
            if (!$prefix) { throw 'VersionPrefix introuvable dans le projet Windows.' }
            $prefix.InnerText = $Version
            $xml.Save($destination)
        } else { [IO.File]::Copy($source.FullName, $destination) }
        $hash = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
        "$hash  $($relative.Replace('\','/'))"
    }
    [IO.File]::WriteAllLines((Join-Path $SnapshotRoot 'APP-SOURCES-SHA256.txt'), [string[]]$checksums, [Text.UTF8Encoding]::new($false))
}

function New-FuzeWindowsSourceArchive(
    [string]$ProjectRoot, [string]$SnapshotRoot, [string]$Destination, [string]$Version,
    [string]$SdkVersion, [string]$InnoVersion, [string]$DotnetExecutable = 'dotnet'
) {
    # A standalone copy may already include these inputs. In this workspace
    # the exact same native build is archived in Fuze Lite, not in mpv-master.
    $archiveReference = [IO.Path]::GetFullPath(
        (Join-Path $ProjectRoot '../../../Fuze Lite/Travail/Version 1.0.0/Fuse Player Code V1.0.0'))
    $reference = @($ProjectRoot, $archiveReference) | Where-Object {
        (Test-Path -LiteralPath (Join-Path $_ 'BUILD-INFO.txt') -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $_ 'Third-Party Source/mpv') -PathType Container)
    } | Select-Object -First 1
    if (!$reference) { throw 'Sources natives correspondantes introuvables dans Travail. Voir docs/FuzeWindowsReleaseCompliance.md.' }
    $records = @('BUILD-INFO.txt','Native Build Logs','Licences Open','Third-Party Source')
    foreach ($record in $records) {
        $item = Get-Item -LiteralPath (Join-Path $reference $record)
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Source native liee : $record" }
    }
    $buildInfo = Get-Content -Raw -LiteralPath (Join-Path $reference 'BUILD-INFO.txt')
    foreach ($tag in @('F709C7CA8B183BEC76B8158BF0C45C53018C63366750729352612F228FF7BDEA',
            '2ee0b2a04b60d9a76ff2be053ba149f935c57855','818cecc6e1afab932cf4d40ef0d7b8cd40311a17','20260814')) {
        if (!$buildInfo.Contains($tag)) { throw "Les sources natives ne correspondent pas a la recette verifiee : $tag" }
    }

    $sourceId = (Get-FileHash -LiteralPath (Join-Path $SnapshotRoot 'APP-SOURCES-SHA256.txt') -Algorithm SHA256).Hash
    $information = @"
Fuze Windows $Version - corresponding source
Product source snapshot SHA-256 (APP-SOURCES-SHA256.txt): $sourceId
Target: win-x64, self-contained .NET, Release
.NET SDK: $SdkVersion
Inno Setup: $InnoVersion

The application, catalogue components and relay are built from the Windows
sources in this ZIP. See docs/WindowsIntegratedUpdates.md for the compiler.
Native build record: BUILD-INFO.txt and Native Build Logs (shared native build;
the old application executable and version in that record refer to Fuze Lite).
See THIRD-PARTY-SOURCE-MANIFEST.md for exact native revisions and binary hashes.
The build runs tools/RestoreFuzeWindowsNative.ps1 to verify the three binaries
in Native/ and restore missing files from the pinned release without installing it.
For offline native builds, set FUZE_WINDOWS_OFFLINE=1 and supply the verified
libmpv-2.dll, ffmpeg.exe and vulkan-1.dll in Native/ first. The native recipe,
sources and patches are included for rebuilding the components.

Local rebuild:
powershell -NoProfile -File tools/BuildFuzeWindowsSetup.ps1 -Version $Version
Stable packaging additionally needs the matching release signing key and
a separate distribution review. No private signing key is in this archive.
"@
    [IO.File]::WriteAllText((Join-Path $SnapshotRoot 'SOURCE-RELEASE.txt'), $information, [Text.UTF8Encoding]::new($false))
    Write-Host 'Preparation du ZIP des sources Windows et natives...'
    $archiver = Join-Path $ProjectRoot 'BuildTools/FuzeSourceArchive/FuzeSourceArchive.csproj'
    & $DotnetExecutable run --project $archiver --configuration Release -- $SnapshotRoot $reference $Destination
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $Destination -PathType Leaf)) {
        throw 'Impossible de preparer le ZIP des sources correspondantes.'
    }
}
