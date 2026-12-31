# Original Fuze contributions: Copyright (c) 2026 ImWeLLaN.
# The private key lives in the current Windows user's CNG store, never in this project.
function Open-FuzeWindowsReleaseSigner([string]$PublicKeyPath) {
    $provider = [System.Security.Cryptography.CngProvider]::MicrosoftSoftwareKeyStorageProvider
    $keyName = 'ImWellan.Fuze.Windows.Release.v1'
    if (![System.Security.Cryptography.CngKey]::Exists($keyName, $provider)) {
        throw 'Cle de publication Fuze absente sur ce compte Windows. Une nouvelle cle ne sera pas creee automatiquement.'
    }
    $key = [System.Security.Cryptography.CngKey]::Open($keyName, $provider)
    $signer = $null
    try {
        $signer = [System.Security.Cryptography.RSACng]::new($key)
        $public = $signer.ExportParameters($false)
        $expected = (Get-Content -Raw -LiteralPath $PublicKeyPath).Trim()
        if ($signer.KeySize -ne 3072 -or [Convert]::ToBase64String($public.Modulus) -cne $expected -or
            [Convert]::ToBase64String($public.Exponent) -cne 'AQAB') {
            throw 'La cle de signature locale ne correspond pas a la cle publique integree a Fuze.'
        }
        $result = $signer
        $signer = $null
        return $result
    }
    finally {
        if ($signer) { $signer.Dispose() }
        $key.Dispose()
    }
}

function Write-FuzeWindowsUpdateManifest(
    [string]$Installer,
    [string]$Version,
    [string]$OutputPath,
    [System.Security.Cryptography.RSA]$Signer
) {
    $name = "Fuze-Setup-$Version-win-x64.exe"
    if ([IO.Path]::GetFileName($Installer) -cne $name) { throw 'Nom de l installateur Fuze invalide.' }
    $utcNow = [DateTimeOffset]::UtcNow
    $source = [IO.File]::Open($Installer, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($source.Length -le 0 -or $source.Length -gt 768MB) { throw 'Taille de l installateur Fuze invalide.' }
        $payload = [ordered]@{
            product = 'Fuze-Windows'
            channel = 'stable-v1'
            version = $Version
            filename = $name
            size = $source.Length
            sha256 = (Get-FileHash -InputStream $source -Algorithm SHA256).Hash
            issuedUtc = $utcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
            expiresUtc = $utcNow.AddDays(90).ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        } | ConvertTo-Json -Compress
        $bytes = [Text.Encoding]::UTF8.GetBytes($payload)
        $signature = $Signer.SignData($bytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.RSASignaturePadding]::Pss)
        $envelope = [ordered]@{
            payload = [Convert]::ToBase64String($bytes)
            signature = [Convert]::ToBase64String($signature)
        } | ConvertTo-Json -Compress
        [IO.File]::WriteAllText($OutputPath, $envelope, [Text.UTF8Encoding]::new($false))
    }
    finally { $source.Dispose() }
}
