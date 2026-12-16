# Local 063 temporal GI trial only. Never write into the normal replacement directory.
[CmdletBinding()]
param([string]$Compiler = $env:DXC)

$ErrorActionPreference = 'Stop'
if (!$Compiler) {
    $Compiler = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin\10.0.26100.0\x64\dxc.exe'
}
if (!(Test-Path -LiteralPath $Compiler -PathType Leaf)) { throw 'Set DXC to the installed Windows SDK x64 compiler.' }
$source = Join-Path $PSScriptRoot '..\shaders\chaser-bindings\34fb51b8a0312e82.compute'
if (!$env:CHASER_SHADER_ROOT) { throw 'Set CHASER_SHADER_ROOT to your external shader source folder.' }
$program = Join-Path $env:CHASER_SHADER_ROOT 'chaser-bindings\34fb51b8a0312e82.compute.hlsl'
if (!(Test-Path -LiteralPath $program -PathType Leaf)) { throw "Missing $program" }
$dir = Join-Path $env:LOCALAPPDATA ("Chaser\validation-063\10c4-temporal\pack-" + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $dir
$stem = Join-Path $dir '34fb51b8a0312e82.compute'
foreach ($ext in 'cbvs','srvs','tsrvs','tuavs') {
    Copy-Item -LiteralPath "$source.$ext" -Destination "$stem.$ext"
}
& $Compiler -nologo -T cs_6_6 -E main -HV 2021 -O3 -Qstrip_reflect $program -Fo "$stem.dxil" | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Failed to compile temporal GI.' }
$dir
