[CmdletBinding(DefaultParameterSetName = 'CommandLine')]
param(
    [Parameter(ParameterSetName = 'CommandLine')]
    [ValidatePattern('^[Vv]?[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}$')]
    [string]$Version,
    [Parameter(ParameterSetName = 'CommandLine')]
    [string]$InnoCompiler,
    [Parameter(ParameterSetName = 'CommandLine')]
    [string]$CorrespondingSourceArchive,
    [Parameter(ParameterSetName = 'CommandLine')]
    [switch]$ComplianceReviewed,
    [Parameter(ParameterSetName = 'CommandLine')]
    [string]$OutputDirectory,
    [Parameter(ParameterSetName = 'CommandLine')]
    [switch]$Overwrite,
    [Parameter(Mandatory, ParameterSetName = 'Interactive')]
    [switch]$Interactive
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$versionProperties = [xml](Get-Content -Raw -LiteralPath (Join-Path $root 'Directory.Build.props'))
$defaultVersion = [string]$versionProperties.Project.PropertyGroup.VersionPrefix
if ($defaultVersion -notmatch '^[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}$') {
    throw 'Numero de version de reference introuvable dans Directory.Build.props.'
}

function Find-InnoCompiler([string]$ProjectRoot) {
    $compilerOnPath = Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($compilerOnPath) { return $compilerOnPath.Source }

    $installedAppPaths = @(
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*',
        'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*'
    )
    foreach ($app in (Get-ItemProperty -Path $installedAppPaths -ErrorAction SilentlyContinue)) {
        if ($app.DisplayName -notlike 'Inno Setup*' -or !($app.InstallLocation)) { continue }
        $candidate = Join-Path $app.InstallLocation 'ISCC.exe'
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }

    $artifacts = Join-Path $ProjectRoot 'artifacts'
    if (Test-Path -LiteralPath $artifacts -PathType Container) {
        $bundledTools = Get-ChildItem -LiteralPath $artifacts -Directory -Filter 'windows-setup-*' |
            Sort-Object LastWriteTime -Descending
        foreach ($folder in $bundledTools) {
            $candidate = Join-Path $folder.FullName 'build-tools/InnoSetup/ISCC.exe'
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
        }
    }
}

function Select-OutputFolder([string]$DefaultFolder) {
    Add-Type -AssemblyName System.Windows.Forms
    $picker = New-Object System.Windows.Forms.FolderBrowserDialog
    try {
        $picker.Description = 'Choisissez le dossier Fuze.exe ou son dossier parent.'
        $picker.SelectedPath = $DefaultFolder
        $picker.ShowNewFolderButton = $true
        if ($picker.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) {
            return $picker.SelectedPath
        }
    }
    finally { $picker.Dispose() }
}

function Confirm-InstallerReplacement([string]$Destination) {
    if (!$Interactive) {
        throw "L'installateur existe deja : $Destination. Choisissez un autre dossier ou passez -Overwrite."
    }
    Write-Host "Fichier actuel : $Destination"
    $answer = ([string](Read-Host 'Remplacer le fichier actuel ? (O/N, Entree = Non)')).Trim()
    return $answer -in 'o','oui'
}

$requestedVersion = $Version
$publisher = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Application/Codex/FusePlayer/Publication/Publier.ps1'
$canPublish = ($root -ieq [IO.Path]::GetFullPath((Join-Path (Split-Path $publisher) '../Fuze/Travail/Projet Windows'))) -and [IO.File]::Exists($publisher)
if ($Interactive) {
    Write-Host 'Compilateur Fuze'
    Write-Host 'Aucune publication sans confirmation finale.'
    Write-Host ''
    # $Version has ValidatePattern; applying it to raw input rejected Enter or Q.
    $requestedVersion = ([string](Read-Host "Numero de version (Entree = V$defaultVersion, Q = quitter)")).Trim()
    if ($requestedVersion -ieq 'Q') { return }
    $choice = if ($canPublish) { '2 = publication GitHub + imwellan.com' } else { '2 = preparer une version stable locale' }
    $mode = ([string](Read-Host "1 = travail local (defaut), $choice")).Trim()
    if ($mode -eq '2') {
        Write-Host 'Le ZIP des sources sera prepare automatiquement depuis Travail.'
        $ComplianceReviewed = $true
    } elseif ($mode -notin @('', '1')) {
        throw 'Choisissez 1 ou 2.'
    }
}
if ([string]::IsNullOrWhiteSpace($requestedVersion)) { $requestedVersion = $defaultVersion }
$requestedVersion = $requestedVersion -replace '^[Vv]', ''
try { $parsedVersion = [version]$requestedVersion }
catch { throw 'Entrez un numero de version au format V1.0.0 ou 1.0.0.' }
if ($parsedVersion.Build -lt 0 -or $parsedVersion.Revision -ge 0 -or
        $parsedVersion.ToString(3) -cne $requestedVersion -or
        @($parsedVersion.Major, $parsedVersion.Minor, $parsedVersion.Build).Where({ $_ -gt 65534 }).Count) {
    throw 'Entrez trois nombres de 0 a 65534, sans zero devant (ex. 1.0.0).'
}
$Version = $requestedVersion
. (Join-Path $PSScriptRoot 'FuzeBuildVersion.ps1')
$buildVersionArguments = @(Get-FuzeBuildVersionArguments $Version)

# Keep local outputs with work files by default. The actual publish bundle,
# including the updater-compatible basename, is still prepared in artifacts.
$parent = Split-Path -Parent $root
$defaultParent = if ((Split-Path -Leaf $root) -eq 'Projet Windows' -and
    (Split-Path -Leaf $parent) -eq 'Travail') { $parent } else { Join-Path $root 'artifacts' }
$defaultOutput = Join-Path $defaultParent 'Fuze.exe'
if ($Interactive) {
    Write-Host ''
    Write-Host "Dossier par defaut : $defaultOutput"
    $OutputDirectory = ([string](Read-Host 'Dossier de destination (Entree = defaut, P = Parcourir)')).Trim()
    if ($OutputDirectory -ieq 'P') {
        $browseStart = $defaultOutput
        if (![IO.Directory]::Exists($browseStart)) { $browseStart = $defaultParent }
        if (![IO.Directory]::Exists($browseStart)) { $browseStart = $root }
        $OutputDirectory = Select-OutputFolder $browseStart
        if (!$OutputDirectory) { return }
    }
}
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) { $OutputDirectory = $defaultOutput }
$provider = $drive = $null
$chosenFolder = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath(
    $OutputDirectory.Trim().Trim('"'), [ref]$provider, [ref]$drive)
if ($provider.Name -ne 'FileSystem') { throw 'Choisissez un dossier du systeme de fichiers.' }
$outputFolder = if ((Split-Path -Leaf $chosenFolder.TrimEnd('\','/')) -ieq 'Fuze.exe') {
    $chosenFolder.TrimEnd('\','/')
} else { Join-Path $chosenFolder 'Fuze.exe' }
if ([IO.File]::Exists($outputFolder)) {
    throw "Un fichier occupe le chemin du dossier de sortie : $outputFolder"
}
$exportedInstaller = Join-Path $outputFolder "Fuze V$Version.exe"
if ([IO.Directory]::Exists($exportedInstaller)) {
    throw "Un dossier occupe le chemin de l'installateur : $exportedInstaller"
}
$approvedInstallerHash = $null
if ([IO.File]::Exists($exportedInstaller) -and !$Overwrite) {
    $approvedInstallerHash = (Get-FileHash -LiteralPath $exportedInstaller -Algorithm SHA256).Hash
    if (!(Confirm-InstallerReplacement $exportedInstaller)) {
        Write-Host 'Compilation annulee. Le fichier actuel est conserve.'
        return
    }
    Write-Host 'Le fichier actuel sera remplace uniquement si la compilation reussit.'
}
Write-Host "Sortie : $exportedInstaller"

$dotnet = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue
if (!$dotnet -or !((& $dotnet.Source --list-sdks) -match '^10\.0\.\d+\s')) {
    throw 'SDK .NET 10 introuvable. Installez le SDK .NET 10 x64, puis relancez ce programme.'
}
if (!$InnoCompiler) { $InnoCompiler = Find-InnoCompiler $root }
if (!$InnoCompiler -and $Interactive) {
    $InnoCompiler = (Read-Host 'Chemin de ISCC.exe (Entree pour quitter)').Trim().Trim('"')
    if (!$InnoCompiler) { return }
}
if (!$InnoCompiler) { throw 'Inno Setup introuvable. Installez-le ou passez -InnoCompiler avec le chemin de ISCC.exe.' }

function Assert-FuzeSourceArchive([string]$Path, [bool]$Generated) {
    $sourceArchive = Get-Item -LiteralPath $Path
    if ($sourceArchive.PSIsContainer -or $sourceArchive.Extension -ine '.zip' -or $sourceArchive.Length -eq 0) {
        throw 'The matching source archive must be a non-empty ZIP file.'
    }
    if ($PSVersionTable.PSEdition -eq 'Desktop') { Add-Type -AssemblyName System.IO.Compression.FileSystem }
    $zip = [IO.Compression.ZipFile]::OpenRead($sourceArchive.FullName)
    try {
        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($file in $zip.Entries) {
            $name = $file.FullName.Replace('\','/') -replace '^\./',''
            if ($Generated -and $name -match '(^|/)\.git(/|$)') { throw 'Le ZIP automatique contient des donnees Git privees.' }
            [void]$names.Add($name)
        }
        foreach ($notice in @('FusePlayer.csproj', 'Directory.Build.props', 'FuzeRelay/FuzeRelay.csproj', 'tools/ManageFuzeRelayStartup.ps1',
                'SOURCE-RELEASE.txt', 'LICENSE.txt', 'ATTRIBUTION.txt',
                'COPYRIGHT.txt', 'THIRD-PARTY-NOTICES.txt', 'Licenses/GPL-3.0.txt',
                'installer/FuzeSetup.iss', 'installer/FuzeProfileBackup.ps1', 'installer/SetupHelp/english/getting-started.txt',
                'installer/SetupHelp/english/pin-taskbar.txt', 'installer/SetupHelp/french/getting-started.txt',
                'installer/SetupHelp/french/pin-taskbar.txt', 'installer/SetupHelp/ReleaseNotes/en/index.html',
                'installer/SetupHelp/ReleaseNotes/fr/index.html')) {
            if (!$names.Contains($notice)) { throw "Fichier absent du ZIP des sources : $notice" }
        }
        foreach ($entry in @('Third-Party Source/mpv/meson.build', 'Third-Party Source/mpv/Copyright',
                'Third-Party Source/mpv-winbuild-cmake-20260814-source.zip',
                'Third-Party Source/ffmpeg/fftools/ffmpeg.c', 'Third-Party Source/ffmpeg/COPYING.GPLv3',
                'Third-Party Source/x264/encoder/encoder.c', 'Third-Party Source/x264/COPYING',
                'Third-Party Source/vulkan/loader/loader.c', 'Third-Party Source/vulkan/LICENSE.txt',
                'Third-Party Source/vulkan-header/include/vulkan/vulkan.h')) {
            if (!$names.Contains($entry)) { throw "Source native ou avis absent du ZIP : $entry" }
        }
        if ($Generated) {
            foreach ($entry in @('tools/FuzeBuildVersion.ps1', 'installer/FuzeSetupProcess.iss',
                    'Assets/DesktopCast/index.html', 'Assets/DesktopCast/control.js', 'Assets/DesktopCast/style.css')) {
                if (!$names.Contains($entry)) { throw "Fichier de compilation absent du ZIP des sources : $entry" }
            }
        }
    }
    finally { $zip.Dispose() }
}
$stable = [bool]$ComplianceReviewed
$manualSource = ![string]::IsNullOrWhiteSpace($CorrespondingSourceArchive)
if ($manualSource -and !$stable) { throw 'Un ZIP de remplacement exige aussi -ComplianceReviewed.' }
if ($manualSource) {
    $CorrespondingSourceArchive = (Resolve-Path -LiteralPath $CorrespondingSourceArchive).Path
    Assert-FuzeSourceArchive $CorrespondingSourceArchive $false
}
$compiler = (Resolve-Path -LiteralPath $InnoCompiler).Path
if (!(Test-Path -LiteralPath $compiler -PathType Leaf) -or [IO.Path]::GetFileName($compiler) -ine 'ISCC.exe') {
    throw "Le chemin du compilateur Inno Setup doit designer ISCC.exe : $compiler"
}
$buildFolder = 'windows-setup-' + $Version + '-' + [guid]::NewGuid().ToString('N').Substring(0, 10)
$output = (New-Item -ItemType Directory -Path (Join-Path $root "artifacts/$buildFolder")).FullName
$payload = Join-Path $output 'payload'
$buildRoot = $root
$stagedNotes = Join-Path $output 'release-notes'
. (Join-Path $PSScriptRoot 'FuzeWindowsSourcePreparation.ps1')

function Publish-Component([string]$Project, [string]$Destination, [string[]]$Properties = @()) {
    Write-Host "Compilation Release : $Project"
    & $dotnet.Source publish (Join-Path $buildRoot $Project) -c Release -r win-x64 --self-contained true -o $Destination --nologo @buildVersionArguments @Properties
    if ($LASTEXITCODE -ne 0) { throw "Impossible de publier $Project (sortie $LASTEXITCODE)." }
}

function Export-Installer([string]$Source, [string]$Destination, [bool]$ForceReplace, [string]$ApprovedHash) {
    $folder = Split-Path -Parent $Destination
    [void][IO.Directory]::CreateDirectory($folder)
    $temporary = Join-Path $folder ('.fuze-' + [guid]::NewGuid().ToString('N') + '.tmp')
    try {
        [IO.File]::Copy($Source, $temporary)
        if ([IO.File]::Exists($Destination)) {
            # Another compiler may have created or replaced the file during this build.
            if (!$ForceReplace -and (!$ApprovedHash -or
                (Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash -ne $ApprovedHash) -and
                !(Confirm-InstallerReplacement $Destination)) { return $false }
            [IO.File]::Replace($temporary, $Destination, [NullString]::Value)
        } else {
            [IO.File]::Move($temporary, $Destination)
        }
        return $true
    }
    finally {
        if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
    }
}

Push-Location -LiteralPath $root
$releaseSigner = $null
try {
    Write-Host "Version de tous les composants : Fuze V$Version"
    $hasReleaseNotes = New-FuzeWindowsReleaseNotes $root $stagedNotes $Version
    if ($Interactive -and $stable -and $canPublish -and !$hasReleaseNotes) { throw "Publication impossible : notes FR et EN manquantes pour V$Version." }
    if ($hasReleaseNotes) {
        Write-Host "Nouveautes FR et EN : Fuze V$Version, incluses dans l'installateur."
    } else {
        Write-Warning "Notes FR et EN incompletes pour V$Version. Aucune ancienne note ne sera reutilisee."
        Write-Host "Sources attendues : installer/SetupHelp/ReleaseNotes/{fr,en}/V$Version.html"
    }
    if ($stable) {
        . (Join-Path $PSScriptRoot 'FuzeWindowsReleaseSigning.ps1')
        $releaseSigner = Open-FuzeWindowsReleaseSigner (Join-Path $root 'Resources/FuzeWindowsReleasePublicKey.txt')
        $publishedSource = Join-Path $output "Fuze-$Version-source.zip"
        if ($manualSource) {
            Copy-Item -LiteralPath $CorrespondingSourceArchive -Destination $publishedSource
        } else {
            $buildRoot = Join-Path $output 'windows-source'
            New-FuzeWindowsBuildSnapshot $root $buildRoot $Version $stagedNotes
            $sdkVersion = (& $dotnet.Source --version).Trim()
            $innoVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($compiler).FileVersion
            New-FuzeWindowsSourceArchive $root $buildRoot $publishedSource $Version $sdkVersion $innoVersion $dotnet.Source
            Assert-FuzeSourceArchive $publishedSource $true
            # The archive only holds source. Use the verified native binaries
            # from the work tree when compiling the exact Windows snapshot.
            & (Join-Path $PSScriptRoot 'RestoreFuzeWindowsNative.ps1')
            $snapshotNative = Join-Path $buildRoot 'Native'
            [void][IO.Directory]::CreateDirectory($snapshotNative)
            foreach ($file in @('libmpv-2.dll','ffmpeg.exe','vulkan-1.dll')) {
                Copy-Item -LiteralPath (Join-Path $root "Native/$file") -Destination $snapshotNative
            }
        }
    }
    $channel = if ($stable) { 'site-stable' } else { 'setup-preview' }
    Publish-Component 'FusePlayer.csproj' $payload @("-p:FuzeDistributionChannel=$channel")
    Publish-Component 'FuzeLibrary/FuzeLibrary.csproj' (Join-Path $payload 'Runtime/FuzeWorker')
    Publish-Component 'FuzeLibraryHost/FuzeLibraryHost.csproj' (Join-Path $payload 'Runtime/FuzeLibrary')
    Publish-Component 'FuzeRelay/FuzeRelay.csproj' (Join-Path $payload 'Runtime/FuzeRelay')
    Copy-Item -LiteralPath (Join-Path $buildRoot 'installer/fuze-stable.install') -Destination $payload
    foreach ($profileEntry in @('session.json', 'session.json.bak', 'storage-location.json',
            'fuse-portable.json', 'FuseData', 'metadata/fuze-catalog.db')) {
        if (Test-Path -LiteralPath (Join-Path $payload $profileEntry)) {
            throw "Une compilation ne doit pas inclure de profil Fuze : $profileEntry"
        }
    }
    foreach ($file in @('Fuze.exe', 'Fuze.dll', 'libmpv-2.dll', 'Tools/ffmpeg.exe', 'Runtime/Vulkan/vulkan-1.dll', 'coreclr.dll',
            'fr/Fuze.resources.dll', 'en/Fuze.resources.dll', 'LICENSE.txt', 'ATTRIBUTION.txt',
            'COPYRIGHT.txt', 'THIRD-PARTY-NOTICES.txt',
            'THIRD-PARTY-SOURCE-MANIFEST.md', 'Licenses/GPL-3.0.txt',
            'Licenses/Native/ffmpeg-LICENSE.md', 'Licenses/Native/vulkan-LICENSE.txt',
            'Licenses/Windows/dotnet-runtime-THIRD-PARTY-NOTICES.txt',
            'Licenses/Windows/WPF-THIRD-PARTY-NOTICES.txt', 'Licenses/Windows/aspnetcore-THIRD-PARTY-NOTICES.txt',
            'Licenses/Windows/SQLitePCLRaw-LICENSE.txt', 'Licenses/Windows/QRCoder-LICENSE.txt',
            'Runtime/FuzeWorker/FuzeWorker.exe', 'Runtime/FuzeLibrary/FuzeLibrary.exe',
            'Runtime/FuzeRelay/FuzeRelay.exe', 'Runtime/FuzeRelay/System.Security.Cryptography.ProtectedData.dll',
            'tools/ManageFuzeRelayStartup.ps1', 'fuze-stable.install')) {
        if (-not (Test-Path -LiteralPath (Join-Path $payload $file) -PathType Leaf)) {
            throw "Fichier manquant dans le paquet : $file"
        }
    }
    $dllHash = (Get-FileHash -LiteralPath (Join-Path $payload 'libmpv-2.dll') -Algorithm SHA256).Hash
    if ($dllHash -ne 'F709C7CA8B183BEC76B8158BF0C45C53018C63366750729352612F228FF7BDEA') {
        throw 'Unrecognized libmpv build: verify provenance and licenses and update the native source manifest before packaging.'
    }
    $cliHash = (Get-FileHash -LiteralPath (Join-Path $payload 'Tools/ffmpeg.exe') -Algorithm SHA256).Hash
    if ($cliHash -ne '16080A6A14A2BFB09086EE6CEBE661585CFD01CB4C8B6DEF3D66503F9318F980') {
        throw 'Unrecognized FFmpeg build: verify its corresponding sources and notices before packaging.'
    }
    $vulkanHash = (Get-FileHash -LiteralPath (Join-Path $payload 'Runtime/Vulkan/vulkan-1.dll') -Algorithm SHA256).Hash
    if ($vulkanHash -ne '5462736E1D95305C7AC8A801804FA40D35F1542E28EAC511B031C767A73C9FDB') {
        throw 'Unrecognized Vulkan fallback loader: verify its provenance and notices before packaging.'
    }
    if ($stable) {
        $auditedFrameworks = @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App', 'Microsoft.AspNetCore.App')
        foreach ($relative in @('Fuze.runtimeconfig.json', 'Runtime/FuzeWorker/FuzeWorker.runtimeconfig.json',
                'Runtime/FuzeLibrary/FuzeLibrary.runtimeconfig.json', 'Runtime/FuzeRelay/FuzeRelay.runtimeconfig.json')) {
            $config = Get-Content -Raw -LiteralPath (Join-Path $payload $relative) | ConvertFrom-Json
            $frameworks = @($config.runtimeOptions.includedFrameworks)
            if (!$frameworks.Count -or ($frameworks | Where-Object {
                    $_.name -notin $auditedFrameworks -or $_.version -ne '10.0.10'
                })) {
                throw "New framework version in $relative. Refresh and review the redistribution notices before building a stable setup."
            }
        }
    }
    foreach ($component in @('Fuze', 'Runtime/FuzeWorker/FuzeWorker', 'Runtime/FuzeLibrary/FuzeLibrary', 'Runtime/FuzeRelay/FuzeRelay')) {
        $assembly = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $payload "$component.dll")).Version
        if ($assembly.ToString() -cne "$Version.0") { throw "Version de $component incoherente : $assembly" }
        Assert-FuzeBuildFileVersion (Join-Path $payload "$component.exe") $Version
    }
    $innoArguments = @("/DFuzeVersion=$Version", "/DFuzePayload=$payload", "/DFuzeOutput=$output", "/DFuzeNotesRoot=$stagedNotes")
    if ($hasReleaseNotes) { $innoArguments += '/DFuzeHasReleaseNotes=1' }
    & $compiler @innoArguments (Join-Path $buildRoot 'installer/FuzeSetup.iss')
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup n'a pas pu verifier ou emballer l'installateur (code $LASTEXITCODE). Consultez l'erreur ISCC ci-dessus." }
    $installer = Join-Path $output "Fuze-Setup-$Version-win-x64.exe"
    if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) { throw 'Installateur absent.' }
    Assert-FuzeBuildFileVersion $installer $Version
    if ($stable) {
        Get-FileHash -LiteralPath $publishedSource -Algorithm SHA256
        $manifest = Join-Path $output 'latest.json'
        Write-FuzeWindowsUpdateManifest $installer $Version $manifest $releaseSigner
        Write-Host "Fiche signee : $manifest"
        Write-Host "Distribution officielle : $output"
        if (!$canPublish -or !$Interactive) { Write-Host 'Publier le setup sous son nom d origine et les sources depuis ce dossier, puis latest.json en dernier.' }
    } else {
        $preview = Join-Path $output "Fuze-Setup-$Version-win-x64-preview.exe"
        Move-Item -LiteralPath $installer -Destination $preview
        $installer = $preview
    }
    if (!(Export-Installer $installer $exportedInstaller ([bool]$Overwrite) $approvedInstallerHash)) {
        Write-Host "Fichier actuel conserve. La nouvelle compilation est disponible ici : $installer"
        return
    }
    Get-FileHash -LiteralPath $exportedInstaller -Algorithm SHA256
    if ($Interactive) {
        Write-Host ''
        Write-Host "Installateur local : $exportedInstaller"
        if ($stable -and $canPublish -and !$manualSource) {
            $releaseSigner.Dispose()
            $releaseSigner = $null
            & $publisher -Edition Windows -Version $Version -Build $output
        }
        if (!$stable) { Write-Host 'Cet apercu ne contient pas de fiche signee. Ne pas le publier comme version officielle.' }
        Start-Process -FilePath 'explorer.exe' -ArgumentList ('/select,"{0}"' -f $exportedInstaller)
    }
}
finally {
    if ($releaseSigner) { $releaseSigner.Dispose() }
    Pop-Location
}
