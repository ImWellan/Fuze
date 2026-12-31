# Build-time only. Never execute the downloaded installer.
[CmdletBinding()]
param([switch]$Offline)

$ErrorActionPreference = 'Stop'
$native = Join-Path (Split-Path -Parent $PSScriptRoot) 'Native'
# This is a pinned dependency set, independent of the requested build version.
$hashes = @{
    'libmpv-2.dll' = 'F709C7CA8B183BEC76B8158BF0C45C53018C63366750729352612F228FF7BDEA'
    'ffmpeg.exe' = '16080A6A14A2BFB09086EE6CEBE661585CFD01CB4C8B6DEF3D66503F9318F980'
    'vulkan-1.dll' = '5462736E1D95305C7AC8A801804FA40D35F1542E28EAC511B031C767A73C9FDB'
}

function Assert-NativeHash([string]$Path, [string]$Expected) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $stream = [IO.File]::OpenRead($Path)
        try { $digest = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
        finally { $stream.Dispose() }
    }
    finally { $sha.Dispose() }
    if ($digest -ne $Expected) {
        throw "SHA-256 mismatch: $Path. Check the file and move it aside before retrying."
    }
}

function Get-VerifiedDownload([string]$Url, [string]$Path, [string]$Hash) {
    & "$env:SystemRoot\System32\curl.exe" -q --fail --silent --show-error --location --proto '=https' --retry 2 --connect-timeout 25 --max-time 600 --output $Path $Url
    if ($LASTEXITCODE -ne 0) { throw "Download failed ($LASTEXITCODE): $Url" }
    Assert-NativeHash $Path $Hash
}

$missing = @(foreach ($name in $hashes.Keys) {
    $file = Join-Path $native $name
    if ([IO.File]::Exists($file)) { Assert-NativeHash $file $hashes[$name] }
    else { $name }
})
if (!$missing.Count) { return }
if ($Offline -or $env:FUZE_WINDOWS_OFFLINE -eq '1') {
    throw "Offline: supply the verified files in Native: $($missing -join ', ')"
}

# Extract beside the destination so each move is atomic, even on concurrent builds.
[IO.Directory]::CreateDirectory($native) | Out-Null
$stage = Join-Path $native ('.restore-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($stage) | Out-Null
try {
    Write-Host 'Fuze Windows: restoring libmpv, FFmpeg and Vulkan from the V1.0.6 release...'
    $setup = Join-Path $stage 'setup.exe'
    $zip = Join-Path $stage 'innounp.zip'
    $url = 'https://github.com/ImWellan/Fuze/releases/download/v1.0.6/Fuze-Windows-Setup-1.0.6-win-x64.exe'
    Get-VerifiedDownload $url $setup '50C8890B70F51621BDF952968EDC17650975E22813F837C8A3F6E7B721AFA7C4'

    # InnoUnp 2.72.0: pin both the upstream revision and the ZIP digest.
    $url = 'https://raw.githubusercontent.com/jrathlev/InnoUnpacker-Windows-GUI/4bfd070ee6610ba5ed746379b307bf79132c304a/innounp-2/bin/innounp-2.zip'
    Get-VerifiedDownload $url $zip 'D987918FA192BD05C775492BE3F49B73CBA526D74102C6BF7D81839C6CA445FA'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $stage)
    & (Join-Path $stage 'innounp.exe') -e -b -q "-d$stage" $setup 'libmpv-2.dll' 'ffmpeg.exe' 'vulkan-1.dll'
    if ($LASTEXITCODE -ne 0) { throw "InnoUnp failed ($LASTEXITCODE)." }
    foreach ($name in $hashes.Keys) { Assert-NativeHash (Join-Path $stage $name) $hashes[$name] }
    foreach ($name in $missing) {
        $file = Join-Path $native $name
        try { [IO.File]::Move((Join-Path $stage $name), $file) }
        catch [IO.IOException] {
            if (![IO.File]::Exists($file)) { throw }
            Assert-NativeHash $file $hashes[$name]
        }
    }
}
finally {
    if ([IO.Path]::GetDirectoryName($stage) -eq $native -and
        [IO.Path]::GetFileName($stage) -match '^\.restore-[0-9a-f]{32}$' -and
        !([IO.File]::GetAttributes($stage) -band [IO.FileAttributes]::ReparsePoint)) {
        [IO.Directory]::Delete($stage, $true)
    }
}
