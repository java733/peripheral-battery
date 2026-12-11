param([string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist'))
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (!(Test-Path (Join-Path $framework 'csc.exe'))) { $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
$out = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Force $out | Out-Null
$references = @('System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll','WPF\WindowsBase.dll','WPF\PresentationCore.dll','WPF\PresentationFramework.dll','System.Xaml.dll') | ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$files = Get-ChildItem (Join-Path $PSScriptRoot 'src') -Filter '*.cs' | ForEach-Object FullName
& (Join-Path $framework 'csc.exe') /nologo /target:winexe /optimize+ "/out:$out\PeripheralBattery.exe" "/resource:$PSScriptRoot\src\Bluetooth.ps1,Bluetooth.ps1" "/resource:$PSScriptRoot\src\PanelStyles.xaml,PanelStyles.xaml" $references $files
if ($LASTEXITCODE -ne 0) { throw "Compilation failed ($LASTEXITCODE)." }
