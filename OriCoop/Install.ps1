param([switch]$Update)

$ErrorActionPreference = 'Stop'
$game = Split-Path -Parent $PSScriptRoot
$loader = Join-Path $PSScriptRoot 'deps/BepInEx'
$plugin = Join-Path $PSScriptRoot 'bin/OriCoop.dll'
$managed = Join-Path $game 'oriDE_Data/Managed/Assembly-CSharp.dll'
$expectedAssembly = '18E70A4C96F093B6DC0ECE83AD2842FD45A130196F17A13008D202E7B69C1D88'
if ((Get-FileHash -LiteralPath $managed).Hash -ne $expectedAssembly) { throw 'This installation differs from the supported Steam build.' }
if (-not (Test-Path -LiteralPath $plugin)) { throw 'Build OriCoop.dll first.' }
$installedPlugin = Join-Path $game 'BepInEx/plugins/OriCoop/OriCoop.dll'
if ($Update) {
    if (-not (Test-Path -LiteralPath $installedPlugin)) { throw 'No existing Ori Co-op plugin was found.' }
    if (Get-Process -Name oriDE -ErrorAction SilentlyContinue) { throw 'Close Ori before updating the mod.' }
    Copy-Item -LiteralPath $plugin -Destination $installedPlugin
    return
}

$rootFiles = @('winhttp.dll', 'doorstop_config.ini', '.doorstop_version')
$coreDestination = Join-Path $game 'BepInEx/core'
$configDestination = Join-Path $game 'BepInEx/config/BepInEx.cfg'
foreach ($name in $rootFiles) {
    if (Test-Path -LiteralPath (Join-Path $game $name)) { throw "An existing mod loader file ($name) was found." }
}
if (Test-Path -LiteralPath (Join-Path $game 'BepInEx')) { throw 'An existing BepInEx directory was found.' }

if (-not (Test-Path -LiteralPath (Join-Path $loader 'winhttp.dll'))) {
    $archive = Join-Path $PSScriptRoot 'deps/BepInEx_win_x86_5.4.23.2.zip'
    if (-not (Test-Path -LiteralPath $archive)) { throw 'The BepInEx loader archive is missing from the OriCoop deps folder.' }
    if ((Get-FileHash -LiteralPath $archive).Hash -ne '7DD51193587A86C11A58530AEEB4789B15763CC6CF2C55E71785CEF4EF214253') {
        throw 'The included BepInEx archive did not match its expected SHA-256.'
    }
    Expand-Archive -LiteralPath $archive -DestinationPath $loader -Force
}
foreach ($source in @('winhttp.dll', 'doorstop_config.ini', '.doorstop_version', 'BepInEx/core/BepInEx.Preloader.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $loader $source))) { throw "Missing BepInEx file: $source" }
}
New-Item -ItemType Directory -Path $coreDestination,(Split-Path $configDestination),(Join-Path $game 'BepInEx/plugins/OriCoop') -Force | Out-Null
((Get-Content -LiteralPath (Join-Path $loader 'doorstop_config.ini') -Raw) -replace '(?m)^enabled = true\r?$', 'enabled = false') |
    Set-Content -LiteralPath (Join-Path $game 'doorstop_config.ini') -Encoding ASCII
foreach ($name in @('.doorstop_version','winhttp.dll')) { Copy-Item -LiteralPath (Join-Path $loader $name) -Destination (Join-Path $game $name) }
Get-ChildItem -LiteralPath (Join-Path $loader 'BepInEx/core') -File |
    Copy-Item -Destination $coreDestination
@'
[Preloader.Entrypoint]
Assembly = Assembly-CSharp.dll
Type = GameController
Method = Awake

[Logging.Disk]
Enabled = false
'@ | Set-Content -LiteralPath $configDestination -Encoding ASCII
Copy-Item -LiteralPath $plugin -Destination (Join-Path $game 'BepInEx/plugins/OriCoop/OriCoop.dll')
