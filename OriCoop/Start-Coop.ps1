param(
    [Parameter(Mandatory = $true)][ValidateSet('Host', 'Join')][string]$Mode,
    [Parameter(Mandatory = $true)][string]$Address,
    [Parameter(Mandatory = $true)][ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_-]{0,47}$')][string]$Profile,
    [ValidateRange(1, 65535)][int]$Port = 38729,
    [Security.SecureString]$SessionKey,
    [switch]$Windowed,
    [switch]$OpenGL,
    [switch]$FromLauncher
)

$ErrorActionPreference = 'Stop'
$game = Split-Path -Parent $PSScriptRoot
if (-not (Test-Path -LiteralPath (Join-Path $game 'BepInEx/plugins/OriCoop/OriCoop.dll'))) {
    throw 'Install the co-op plugin first.'
}
$parsedAddress = $null
if (-not [Net.IPAddress]::TryParse($Address, [ref]$parsedAddress) -or
    $parsedAddress.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or
    $parsedAddress.Equals([Net.IPAddress]::Any)) {
    throw 'Use a specific IPv4 address for the host interface or the host you are joining.'
}
if ($FromLauncher) {
    $launcherKey = [Environment]::GetEnvironmentVariable('ORICOOP_LAUNCHER_KEY')
    [Environment]::SetEnvironmentVariable('ORICOOP_LAUNCHER_KEY', $null)
    if ([string]::IsNullOrEmpty($launcherKey)) { throw 'Enter the shared session key in Ori Co-op.' }
    $SessionKey = ConvertTo-SecureString $launcherKey -AsPlainText -Force
    $launcherKey = $null
}
if (-not $SessionKey) { $SessionKey = Read-Host 'Shared co-op session key (at least 16 characters)' -AsSecureString }
if ($SessionKey.Length -lt 16) { throw 'Enter at least 16 characters.' }

$profileRoot = Join-Path $PSScriptRoot ('profiles/' + $Mode.ToLowerInvariant() + '/' + $Profile)
if (Test-Path -LiteralPath (Join-Path $profileRoot 'in-use.lock')) {
    try {
        $profileCheck = [IO.File]::Open((Join-Path $profileRoot 'in-use.lock'), 'Open', 'ReadWrite', 'None')
        $profileCheck.Dispose()
    } catch [IO.IOException] {
        throw 'This profile is already open. Close its game window first.'
    }
}
$localData = Join-Path $profileRoot 'local-data'
New-Item -ItemType Directory -Path $localData -Force | Out-Null
$profileLoader = Join-Path $profileRoot 'BepInEx'
# BepInEx writes its configuration during startup. Give each profile its own loader root.
New-Item -ItemType Directory -Path (Join-Path $profileLoader 'core'),(Join-Path $profileLoader 'config'),(Join-Path $profileLoader 'plugins') -Force | Out-Null
$loaderTemplate = Join-Path $game 'BepInEx'
Get-ChildItem -LiteralPath (Join-Path $loaderTemplate 'core') -File | Copy-Item -Destination (Join-Path $profileLoader 'core')
Copy-Item -LiteralPath (Join-Path $loaderTemplate 'config/BepInEx.cfg') -Destination (Join-Path $profileLoader 'config/BepInEx.cfg')
Copy-Item -LiteralPath (Join-Path $loaderTemplate 'plugins/OriCoop/OriCoop.dll') -Destination (Join-Path $profileLoader 'plugins/OriCoop.dll')
$preloader = Join-Path $profileLoader 'core/BepInEx.Preloader.dll'
$logPath = Join-Path $profileRoot 'game.log'
$startup = New-Object Diagnostics.ProcessStartInfo
$startup.FileName = Join-Path $game 'oriDE.exe'
$startup.WorkingDirectory = $game
$startup.UseShellExecute = $false
$startup.Arguments = '--doorstop-enabled true --doorstop-target-assembly "' + $preloader + '" -logFile "' + $logPath + '"'
if ($Windowed) { $startup.Arguments += ' -screen-fullscreen 0 -screen-width 960 -screen-height 540' }
if ($OpenGL) { $startup.Arguments += ' -force-opengl' }
$startup.EnvironmentVariables['LocalAppData'] = $localData
$startup.EnvironmentVariables['ORICOOP_MODE'] = $Mode
$startup.EnvironmentVariables['ORICOOP_PROFILE'] = $profileRoot
$startup.EnvironmentVariables['ORICOOP_ADDRESS'] = $parsedAddress.ToString()
$startup.EnvironmentVariables['ORICOOP_PORT'] = [string]$Port
$keyPointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($SessionKey)
try {
    $startup.EnvironmentVariables['ORICOOP_KEY'] = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($keyPointer)
    $process = [Diagnostics.Process]::Start($startup)
    if ($FromLauncher) { Write-Output "ORICOOP_PID=$($process.Id)" }
    else { [pscustomobject]@{ Id = $process.Id; Mode = $Mode; Profile = $Profile; Log = $logPath } }
} finally {
    $startup.EnvironmentVariables.Remove('ORICOOP_KEY')
    [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($keyPointer)
}
