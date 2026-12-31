function Get-FuzeBuildVersionArguments([string]$Version) {
    # Pass the same version to managed metadata, the executable and Explorer.
    "-p:VersionPrefix=$Version"
    "-p:Version=$Version"
    "-p:AssemblyVersion=$Version.0"
    "-p:FileVersion=$Version.0"
    "-p:InformationalVersion=$Version"
    '-p:IncludeSourceRevisionInInformationalVersion=false'
}

function Assert-FuzeBuildFileVersion([string]$Path, [string]$Version) {
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    $actual = [version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart)
    if ($actual.ToString() -cne "$Version.0" -or ([string]$info.ProductVersion).Trim() -cne $Version) {
        throw "Version incoherente pour ${Path} : $actual (produit $($info.ProductVersion)), attendu $Version."
    }
}
