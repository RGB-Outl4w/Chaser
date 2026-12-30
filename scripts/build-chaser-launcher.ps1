# Package a matching Chaser launcher and host. No network or local game inputs.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Output,[switch]$Tests,[string]$Engine)
$ErrorActionPreference='Stop'
$root = Split-Path $PSScriptRoot
$src = Join-Path $root 'chaser-launcher'
$out = [IO.Path]::GetFullPath($Output)
if(Test-Path -LiteralPath $out){throw 'Use a new output directory.'}
$framework = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$dotnet = (Get-Command dotnet.exe -ErrorAction Stop).Source
$compiler = Join-Path (Split-Path $dotnet) "sdk\$(& $dotnet --version)\Roslyn\bincore\csc.dll"
if (!(Test-Path -LiteralPath $compiler)) { throw 'A .NET SDK with Roslyn is required to build the launcher.' }
$temp = Join-Path ([IO.Path]::GetTempPath()) "ChaserBuild-$([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $temp
try {
$null = New-Item -ItemType Directory -Path $out,"$out\Languages" -Force
$utf = New-Object Text.UTF8Encoding($false)

if(!$Engine){$Engine="$root\target\portable\x86_64-pc-windows-msvc\release\vodka.exe"}
if(!(Test-Path -LiteralPath $Engine -PathType Leaf)){throw 'Build the portable engine first.'}
$null=New-Item -ItemType Directory -Path "$out\Engine"
Copy-Item -LiteralPath $Engine -Destination "$out\Engine\ChaserHost.exe"
$hostHash=(Get-FileHash -LiteralPath "$out\Engine\ChaserHost.exe").Hash
$rows=@(Get-Content -LiteralPath "$src\engine.inventory")
if ($rows.Count -ne 7) { throw 'Invalid engine inventory.' }
$rows+=@("engine|ChaserHost.exe|$hostHash")
# Read only the reviewed filenames and digests. Source and player builds share this list.
foreach ($line in [IO.File]::ReadAllLines("$src\external.inventory")) {
    if ($line -cnotmatch '^(source|pack)\|[a-z0-9._-]+\.(dxil|hlsl|hlsli|interface|views)\|[A-F0-9]{64}$') { throw 'Invalid inventory.' }
    $rows += $line
}
if (@($rows -like 'pack|*').Count -ne 177 -or @($rows -like 'source|*').Count -ne 183) {throw 'Review the new shader inventory before release.'}
[IO.File]::WriteAllLines("$temp\files.txt",[string[]]$rows,$utf)
Copy-Item -LiteralPath "$src\Stock.ini" -Destination "$temp\Stock.ini"
foreach ($layout in 'Hybrid','Frontier','Standard') {
    $ini = if ($layout -eq 'Standard') { '' } else { [IO.File]::ReadAllText("$root\scripts\chaser-pc.ini")+[Environment]::NewLine }
    $ini += [IO.File]::ReadAllText("$root\scripts\chaser-$layout.ini")
    [IO.File]::WriteAllText("$temp\$layout.ini",$ini,$utf)
}
foreach ($language in 'en','ru') { Copy-Item -LiteralPath "$src\locales\$language.ini" -Destination "$out\Languages\$language.ini" }
$refs = @('mscorlib','System','System.Core','System.Xml','System.Web.Extensions','System.Management','System.Drawing','System.Windows.Forms','System.Xaml','Microsoft.CSharp','WPF\WindowsBase','WPF\PresentationFramework','WPF\PresentationCore','WPF\UIAutomationTypes','WPF\UIAutomationProvider','WPF\UIAutomationClient')
$refs += @('System.IO.Compression','System.IO.Compression.FileSystem')
$flags = @('/nologo','/nostdlib+','/noconfig','/target:winexe','/platform:x64','/optimize+','/deterministic+','/langversion:latest','/utf8output','/warnaserror+',
    "/win32icon:$root\apps\larp\chaser.ico","/win32manifest:$src\Chaser.manifest","/pathmap:$root=.",
    "/resource:$temp\files.txt,Manifest","/resource:$src\assets\valley.png,Valley","/resource:$root\apps\larp\chaser.ico,Juice",
    "/resource:$src\locales\en.ini,English","/resource:$src\locales\ru.ini,Russian","/resource:$src\Theme.xaml,Theme",
    "/resource:$src\OptiScaler.ini,OptiConfig")
$flags += "/resource:$src\ProviderKey.xml,ProviderKey"
foreach ($library in $refs) { $flags += "/reference:$framework\$library.dll" }
foreach ($layout in 'Hybrid','Frontier','Standard','Stock') { $flags += "/resource:$temp\$layout.ini,$layout" }

$sources = @(Get-ChildItem -LiteralPath $src -Filter *.cs -File | Sort-Object Name | ForEach-Object FullName)
& $dotnet $compiler @flags "/out:$out\Chaser.exe" @sources
if ($LASTEXITCODE) { throw 'Launcher compilation failed.' }
if ($Tests) {
    $sources += @(Get-ChildItem -LiteralPath "$src\tests" -Filter *.cs -File | ForEach-Object FullName)
    & $dotnet $compiler @flags /target:exe /define:TESTS /main:Chaser.Checks "/out:$out\Checks.exe" @sources
    if ($LASTEXITCODE) { throw 'Check harness compilation failed.' }
}
} finally {
    foreach ($file in (Get-ChildItem -LiteralPath $temp -File)) { Remove-Item -LiteralPath $file.FullName }
    Remove-Item -LiteralPath $temp
}
Copy-Item -LiteralPath "$root\LICENSE" -Destination "$out\LICENSE.txt"
. "$PSScriptRoot\chaser-notices.ps1"
Write-ChaserNotices -Root $root -Destination "$out\Launcher-NOTICES.txt"

foreach ($guide in "README.en.md","README.ru.md") { Copy-Item -LiteralPath "$src\$guide" -Destination $out }
