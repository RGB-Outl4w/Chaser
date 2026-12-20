# Windows x64. No network restore, no game input and no local profiles.
[CmdletBinding()]
param(
    [string]$Output = (Join-Path $env:LOCALAPPDATA 'Chaser\LauncherBuild'),
    [string]$ComponentDirectory,
    [switch]$Tests,
    [switch]$Package,
    [switch]$BuildEngine
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$src = Join-Path $root 'chaser-launcher'
$bin = Join-Path $root 'target\chaser'
$out = [IO.Path]::GetFullPath($Output)
if ($out.TrimEnd([char[]]'\/') -eq [IO.Path]::GetPathRoot($out).TrimEnd([char[]]'\/')) { throw 'Choose a subfolder for the launcher.' }
$out = $out.TrimEnd([char[]]'\/')
if (($out + '\').StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Choose a destination outside the source checkout.' }
if ($Package -and $Tests) { throw 'Build tests separately from the distributable.' }
if ($Package -and ((Test-Path -LiteralPath $out) -or (Test-Path -LiteralPath "$out.zip") -or (Test-Path -LiteralPath "$out-source.zip"))) {
    throw 'Use a new release path and archive names.'
}
if ($BuildEngine) {
    if (Test-Path -LiteralPath "$PSScriptRoot\chaser.ps1") { & "$PSScriptRoot\chaser.ps1" Build -Portable }
    else {
        # A corresponding-source kit intentionally has no local launch profile.
        $target = Join-Path $root 'target\portable'
        $before = @{}
        $build = @{
            CARGO_TARGET_DIR = $target
            CARGO_ENCODED_RUSTFLAGS = @('-C','target-cpu=x86-64',"--remap-path-prefix=$root=.","--remap-path-prefix=$env:USERPROFILE=~") -join [char]31
            CARGO_PROFILE_RELEASE_LTO = 'fat'
            CARGO_PROFILE_RELEASE_CODEGEN_UNITS = '1'
            LARP_OPUS_SRC = '..\..\third-party\opus-1.5.2'
            VODKA_BUILD_ID = 'chaser-portable-1.0.4.1'
        }
        Push-Location $root
        try {
            foreach ($k in $build.Keys) {
                $before[$k] = [Environment]::GetEnvironmentVariable($k)
                [Environment]::SetEnvironmentVariable($k,$build[$k])
            }
            & cargo build --release --locked -p larp --target x86_64-pc-windows-msvc --features chaser-portable
            if ($LASTEXITCODE) {throw 'Portable build failed.'}
            $null = New-Item -ItemType Directory -Force $bin
            Copy-Item -LiteralPath "$target\x86_64-pc-windows-msvc\release\vodka.exe" -Destination "$bin\chaser-portable.exe"
        } finally {
            # PowerShell can coerce a null argument to an empty string. Cargo
            # treats an empty target directory as a configuration error.
            foreach ($k in $before.Keys) {
                if ($null -eq $before[$k]) { Remove-Item -LiteralPath "Env:$k" -ErrorAction SilentlyContinue }
                else { [Environment]::SetEnvironmentVariable($k,$before[$k]) }
            }
            Pop-Location
        }
    }
}
if (!(Test-Path -LiteralPath "$bin\chaser-portable.exe")) { throw 'Run scripts\chaser.ps1 Build -Portable first.' }
$framework = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$dotnet = (Get-Command dotnet.exe -ErrorAction Stop).Source
$compiler = Join-Path (Split-Path $dotnet) "sdk\$(& $dotnet --version)\Roslyn\bincore\csc.dll"
if (!(Test-Path -LiteralPath $compiler)) { throw 'A .NET SDK with Roslyn is required to build the launcher.' }
$temp = Join-Path ([IO.Path]::GetTempPath()) "ChaserBuild-$([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $temp
try {
$null = New-Item -ItemType Directory -Path $out,"$out\Engine","$out\Engine\D3D12","$out\Engine\dlss","$out\Languages" -Force
$utf = New-Object Text.UTF8Encoding($false)
$rows = @()
$upstream = [IO.File]::ReadAllText("$root\scripts\get-runtimes.ps1")
foreach ($name in 'ChaserHost.exe','D3D12\D3D12Core.dll','D3D12\LICENSE.txt','D3D12\LICENSE-CODE.txt','SDL3.dll','sdl3-license.txt','dlss\nvngx_dlss.dll','dlss\LICENSE.txt') {
    $from = if ($name -eq 'ChaserHost.exe') { "$bin\chaser-portable.exe" } else { "$bin\$name" }
    $hash = (Get-FileHash -LiteralPath $from -Algorithm SHA256).Hash
    if ($name -ne 'ChaserHost.exe' -and !$upstream.Contains($hash)) { throw "Unpinned component $name" }
    $to = Join-Path "$out\Engine" $name
    if (!(Test-Path -LiteralPath $to) -or (Get-FileHash -LiteralPath $to).Hash -ne $hash) { Copy-Item -LiteralPath $from -Destination $to }
    $rows += "engine|$name|$hash"
}
# Read only the reviewed filenames and digests. Source and player builds share this list.
foreach ($line in [IO.File]::ReadAllLines("$src\external.inventory")) {
    if ($line -cnotmatch '^(source|pack)\|[a-z0-9._-]+\.(dxil|hlsl|hlsli|interface|views)\|[A-F0-9]{64}$') { throw 'Invalid inventory.' }
    $rows += $line
}
if (@($rows -like 'pack|*').Count -ne 177 -or @($rows -like 'source|*').Count -ne 183) {throw 'Review the new shader inventory before release.'}
[IO.File]::WriteAllLines("$temp\files.txt",[string[]]$rows,$utf)
$mnk = [IO.File]::ReadAllText("$root\crates\larp-hle\src\modules\gameinput\mnk.rs")
$stock = [regex]::Match($mnk,'(?s)const DEFAULT_BINDINGS_INI: &str = "\\\r?\n(.*?)\r?\n";')
if (!$stock.Success) { throw 'Cannot load stock bindings.' }
[IO.File]::WriteAllText("$temp\Stock.ini",$stock.Groups[1].Value,$utf)
foreach ($layout in 'Hybrid','Rdr2','Standard') {
    $ini = if ($layout -eq 'Standard') { '' } else { [IO.File]::ReadAllText("$root\scripts\chaser-pc.ini")+[Environment]::NewLine }
    $ini += [IO.File]::ReadAllText("$root\scripts\chaser-$layout.ini")
    [IO.File]::WriteAllText("$temp\$layout.ini",$ini,$utf)
}
foreach ($language in 'en','ru') { Copy-Item -LiteralPath "$src\locales\$language.ini" -Destination "$out\Languages\$language.ini" }
$refs = @('mscorlib','System','System.Core','System.Xml','System.Management','System.Drawing','System.Windows.Forms','System.Xaml','Microsoft.CSharp','WPF\WindowsBase','WPF\PresentationFramework','WPF\PresentationCore','WPF\UIAutomationTypes','WPF\UIAutomationProvider','WPF\UIAutomationClient')
$refs += @('System.IO.Compression','System.IO.Compression.FileSystem')
$flags = @('/nologo','/nostdlib+','/noconfig','/target:winexe','/platform:x64','/optimize+','/deterministic+','/langversion:latest','/utf8output','/warnaserror+',
    "/win32icon:$root\apps\larp\chaser.ico","/win32manifest:$src\Chaser.manifest","/pathmap:$root=.",
    "/resource:$temp\files.txt,Manifest","/resource:$src\assets\valley.png,Valley","/resource:$root\apps\larp\chaser.ico,Juice",
    "/resource:$src\locales\en.ini,English","/resource:$src\locales\ru.ini,Russian","/resource:$src\Theme.xaml,Theme",
    "/resource:$src\OptiScaler.ini,OptiConfig")
foreach ($library in $refs) { $flags += "/reference:$framework\$library.dll" }
foreach ($layout in 'Hybrid','Rdr2','Standard','Stock') { $flags += "/resource:$temp\$layout.ini,$layout" }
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
if ($Package) {
    foreach ($readme in 'README.en.md','README.ru.md') { Copy-Item -LiteralPath "$src\$readme" -Destination $out }
    . "$PSScriptRoot\chaser-release.ps1"
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    Write-ChaserNotices -Root $root -Destination "$out\NOTICES.txt"
    Write-ChaserSourceZip -Root $root -Zip "$out-source.zip" -Inventory @($rows -notlike 'engine|*')
    Write-ChaserPlayerZip -Folder $out -ComponentDirectory $ComponentDirectory -EngineInventory @($rows -like 'engine|*')
    Get-FileHash -LiteralPath "$out.zip","$out-source.zip"
}
Write-Host "Chaser launcher ready in $out"
