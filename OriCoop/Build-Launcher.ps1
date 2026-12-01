param([string]$OutputPath)
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$wpf = Join-Path $framework 'WPF'
$source = Join-Path $PSScriptRoot 'Launcher'
$output = if ($OutputPath) { $OutputPath } else { Join-Path $PSScriptRoot 'Ori Co-op.exe' }
$compilerArgs = @('/nologo','/target:winexe','/optimize+','/warn:4','/warnaserror+',("/out:$output"))
$compilerArgs += @('PresentationCore.dll','PresentationFramework.dll','WindowsBase.dll','UIAutomationTypes.dll','UIAutomationProvider.dll') |
    ForEach-Object { '/reference:' + (Join-Path $wpf $_) }
$compilerArgs += '/reference:' + (Join-Path $framework 'System.Xaml.dll')
$compilerArgs += '/resource:' + (Join-Path $source 'Launcher.xaml') + ',Launcher.xaml'
$compilerArgs += '/resource:' + (Join-Path $source 'Forest.png') + ',Forest.png'
$icon = Join-Path $source 'OriCoop.ico'
if (Test-Path -LiteralPath $icon) {
    $compilerArgs += "/win32icon:$icon"
    $compilerArgs += "/resource:$icon,OriCoop.ico"
}
$compilerArgs += Join-Path $PSScriptRoot 'Source/CoopControls.cs'
$compilerArgs += Get-ChildItem -LiteralPath $source -Filter '*.cs' | ForEach-Object FullName
& (Join-Path $framework 'csc.exe') @compilerArgs
if ($LASTEXITCODE -ne 0) { throw 'Ori Co-op launcher compilation failed.' }
