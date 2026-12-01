$ErrorActionPreference = 'Stop'
$game = Split-Path -Parent $PSScriptRoot
$managed = Join-Path $game 'oriDE_Data/Managed'
$loader = Join-Path $PSScriptRoot 'deps/BepInEx/BepInEx/core'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319/csc.exe'
$output = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Path $output -Force | Out-Null

$refs = @('mscorlib.dll', 'System.dll', 'System.Core.dll', 'UnityEngine.dll', 'Assembly-CSharp.dll', 'Assembly-CSharp-firstpass.dll') |
    ForEach-Object { Join-Path $managed $_ }
$refs += @('BepInEx.dll', '0Harmony.dll') | ForEach-Object { Join-Path $loader $_ }
$compilerArgs = @('/nologo', '/noconfig', '/nostdlib+', '/optimize+', '/target:library', '/warn:4', '/warnaserror+',
    ('/out:' + (Join-Path $output 'OriCoop.dll')))
$compilerArgs += $refs | ForEach-Object { '/reference:' + $_ }
$compilerArgs += Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'Source') -Filter '*.cs' | ForEach-Object FullName
& $compiler @compilerArgs
if ($LASTEXITCODE -ne 0) { throw 'Ori Co-op compilation failed.' }
