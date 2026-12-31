[CmdletBinding()]
param(
    [ValidateSet('Activate','Register','Status','Disable','Enable','Remove','RemoveIfOwned')]
    [string] $Action = 'Status',
    [string] $ApplicationDirectory,
    [string] $CloudflaredExecutable,
    [switch] $NoStart
)
$ErrorActionPreference = 'Stop'

# Resolve after parameter binding: Windows PowerShell can leave the script
# path empty while evaluating a parameter default.
if ([string]::IsNullOrWhiteSpace($ApplicationDirectory)) {
    $relayScriptDirectory = $PSScriptRoot
    if (!$relayScriptDirectory -and $PSCommandPath) {
        $relayScriptDirectory = [IO.Path]::GetDirectoryName($PSCommandPath)
    }
    if ($relayScriptDirectory) {
        $ApplicationDirectory = [IO.Path]::GetDirectoryName($relayScriptDirectory)
    }
    if ([string]::IsNullOrWhiteSpace($ApplicationDirectory)) {
        throw 'Dossier de Fuze introuvable. Indiquez -ApplicationDirectory.'
    }
}
$ApplicationDirectory = [IO.Path]::GetFullPath($ApplicationDirectory)
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$taskName = 'Fuze-Relay-' + $identity.User.Value
$relayExecutable = [IO.Path]::GetFullPath((Join-Path $ApplicationDirectory 'Runtime/FuzeRelay/FuzeRelay.exe'))
$relayData = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Fuze/RelayTrial'
$disabled = Join-Path $relayData 'disabled'
$statePath = Join-Path $relayData 'supervisor-state.json'
$task = try {
    Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction Stop
} catch {
    # Only absence is permission to register a new task; a scheduler/access
    # failure must never be treated as an empty task slot.
    if ($_.FullyQualifiedErrorId -ne 'CmdletizationQuery_NotFound,Get-ScheduledTask') { throw }
}
$taskOwner = $null
if ($task) {
    try {
        $taskOwner = if ($task.Principal.UserId.StartsWith('S-1-')) { $task.Principal.UserId }
            else { ([Security.Principal.NTAccount]::new($task.Principal.UserId)).Translate([Security.Principal.SecurityIdentifier]).Value }
    } catch { throw 'Impossible de vérifier le propriétaire de la tâche existante.' }
}
$taskConflict = $task -and ($task.Actions.Count -ne 1 -or
    $task.Actions[0].Execute -ine $relayExecutable -or
    $task.Actions[0].Arguments -notmatch '^--supervise "[^"]+"$' -or
    $taskOwner -ne $identity.User.Value)
if ($Action -eq 'RemoveIfOwned') {
    if (!$task -or $taskConflict) { return }
    $Action = 'Remove'
}
if ($taskConflict) {
    throw 'Le relais appartient a une autre installation ou a un autre utilisateur. Gerez-le depuis son installation actuelle.'
}

if ($Action -eq 'Activate') {
    # Fuze has already asked for consent for the external tunnel.
    $Action = if ($task) { 'Enable' } else { 'Register' }
}
function Remove-DisabledMarker {
    if ([IO.File]::Exists($disabled)) { [IO.File]::Delete($disabled) }
}
function Request-Stop {
    [IO.Directory]::CreateDirectory($relayData) | Out-Null
    [IO.File]::WriteAllText($disabled, 'disabled')
    # The guardian exits itself and only stops processes whose PID, creation
    # time and executable match its ownership record.
}
if ($Action -eq 'Status') {
    [pscustomobject]@{ Registered = [bool]$task; Enabled = [bool]($task -and $task.Settings.Enabled -and -not (Test-Path -LiteralPath $disabled)); State = if($task){$task.State}else{'Absent'} }
    return
}
if ($Action -in @('Disable','Remove')) {
    Request-Stop
    if ($task) { Disable-ScheduledTask -TaskName $taskName -TaskPath '\' | Out-Null }
    if ($Action -eq 'Remove' -and $task) {
        Unregister-ScheduledTask -TaskName $taskName -TaskPath '\' -Confirm:$false
    }
    'Arrêt du relais demandé; fichiers et association conservés.'
    return
}

function Get-VerifiedCloudflared {
    # Fixed official Windows x64 release; no PATH search, automatic upgrade or
    # execution of unverified downloads. Update the URL and digest together.
    $version = '2026.12.0'
    $digest = 'D0E5EA55D46D0D28E5B55029F5A960B08751594634EB75E43652AEEB0082BCBA'
    $folder = Join-Path $relayData "cloudflared-$version"
    $destination = Join-Path $folder 'cloudflared.exe'
    [void][IO.Directory]::CreateDirectory($folder)
    if ([IO.File]::Exists($destination)) {
        if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -cne $digest) {
            throw 'Le connecteur local ne correspond pas a la version Cloudflare attendue.'
        }
        return $destination
    }
    $pending = Join-Path $folder ([Guid]::NewGuid().ToString('N') + '.download')
    try {
        $url = "https://github.com/cloudflare/cloudflared/releases/download/$version/cloudflared-windows-amd64.exe"
        Write-Host "Telechargement / Download : cloudflared $version"
        Invoke-WebRequest -Uri $url -UseBasicParsing -MaximumRedirection 5 -TimeoutSec 120 -OutFile $pending
        if ((Get-Item -LiteralPath $pending).Length -ne 55584112 -or
            (Get-FileHash -LiteralPath $pending -Algorithm SHA256).Hash -cne $digest) {
            throw 'Le connecteur telecharge ne correspond pas a la version officielle.'
        }
        try { [IO.File]::Move($pending, $destination) }
        catch [IO.IOException] {
            if (!([IO.File]::Exists($destination)) -or
                (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -cne $digest) { throw }
        }
        return $destination
    }
    finally { if ([IO.File]::Exists($pending)) { [IO.File]::Delete($pending) } }
}

if (!(Test-Path -LiteralPath $relayExecutable -PathType Leaf)) { throw 'FuzeRelay.exe est absent de cette installation.' }
if ($Action -eq 'Enable' -and !$task) { throw 'Le demarrage du relais doit etre inscrit avant activation.' }
if ($task -and $task.Actions[0].Arguments -match '^--supervise "([^"]+)"$') {
    $registeredConnector = $Matches[1]
    if ($Action -eq 'Enable' -or !$CloudflaredExecutable) { $CloudflaredExecutable = $registeredConnector }
}
$cloudExecutable = if ($CloudflaredExecutable) { [IO.Path]::GetFullPath($CloudflaredExecutable) }
    else { Get-VerifiedCloudflared }
if ([IO.Path]::GetFileName($cloudExecutable) -ine 'cloudflared.exe' -or
    !(Test-Path -LiteralPath $cloudExecutable -PathType Leaf)) { throw 'Connecteur Cloudflare introuvable.' }
if ($cloudExecutable.StartsWith($relayData + '\cloudflared-', [StringComparison]::OrdinalIgnoreCase) -and
    $cloudExecutable -ine (Get-VerifiedCloudflared)) { throw 'Connecteur Cloudflare gere non reconnu.' }
[IO.Directory]::CreateDirectory($relayData) | Out-Null
if ($Action -eq 'Register') {
    if ($relayExecutable.Contains('"') -or $cloudExecutable.Contains('"')) { throw 'Chemin invalide.' }
    # Adopt a prior trial only after verifying the exact listener owner and
    # connector arguments, without stopping or replacing another tunnel.
    if (-not (Test-Path -LiteralPath $statePath)) {
        $relayListener = Get-NetTCPConnection -LocalPort 47732 -ErrorAction SilentlyContinue |
            Where-Object { $_.LocalAddress -eq '127.0.0.1' -and $_.RemotePort -eq 0 } | Select-Object -First 1
        $gatewayListener = Get-NetTCPConnection -LocalPort 47733 -ErrorAction SilentlyContinue |
            Where-Object { $_.LocalAddress -eq '127.0.0.1' -and $_.RemotePort -eq 0 } | Select-Object -First 1
        if ($relayListener -and $gatewayListener) {
            $relayProcess = Get-Process -Id $relayListener.OwningProcess -ErrorAction Stop
            $gatewayProcess = Get-Process -Id $gatewayListener.OwningProcess -ErrorAction Stop
            $command = (Get-CimInstance Win32_Process -Filter ("ProcessId=" + $gatewayProcess.Id)).CommandLine
            if ($relayProcess.Path -ine $relayExecutable -or $gatewayProcess.Path -ine $cloudExecutable -or
                $command -notmatch '(?i)--url\s+http://127\.0\.0\.1:47732(?:\s|$)' -or
                $command -notmatch '(?i)--metrics\s+127\.0\.0\.1:47733(?:\s|$)') {
                throw 'Les ports sont occupés par des processus non gérés.'
            }
            $config = Get-Content -Raw -LiteralPath (Join-Path (Split-Path -Parent $relayData) 'mobile-relay.json') | ConvertFrom-Json
            $state = @{ Version = 1; Relay = @{Id = $relayProcess.Id; StartedUtcTicks = $relayProcess.StartTime.ToUniversalTime().Ticks};
                Gateway = @{Id = $gatewayProcess.Id; StartedUtcTicks = $gatewayProcess.StartTime.ToUniversalTime().Ticks}; Origin = $config.origin }
            [IO.File]::WriteAllText($statePath, ($state | ConvertTo-Json -Compress -Depth 4))
        } elseif ($relayListener -or $gatewayListener) { throw 'État partiel du relais; inscription automatique suspendue.' }
    }
    $actionDefinition = New-ScheduledTaskAction -Execute $relayExecutable -Argument ('--supervise "' + $cloudExecutable + '"') -WorkingDirectory $relayData
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $identity.User.Value
    $principal = New-ScheduledTaskPrincipal -UserId $identity.User.Value -LogonType Interactive -RunLevel Limited
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew -RestartCount 3 -RestartInterval ([TimeSpan]::FromMinutes(1))
    Register-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $actionDefinition -Trigger $trigger -Principal $principal -Settings $settings -Description 'Relais Fuze par utilisateur : démarrage à la connexion et récupération. Ne lance pas Fuze Windows.' -Force | Out-Null
}
elseif (-not $task) { throw 'Le démarrage du relais doit être inscrit avant activation.' }
Enable-ScheduledTask -TaskName $taskName -TaskPath '\' | Out-Null
Remove-DisabledMarker
if (-not $NoStart) { Start-ScheduledTask -TaskName $taskName -TaskPath '\' }
'Démarrage automatique du relais activé pour cet utilisateur.'
