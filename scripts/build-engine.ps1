# Windows x64, official Chaser portable host. No game or shader inputs.
[CmdletBinding()]
param([string]$Target)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot
if(!$Target){$Target=Join-Path $root 'target\portable'}
$Target=[IO.Path]::GetFullPath($Target)
$values=@{
 CARGO_TARGET_DIR=$Target
 CARGO_ENCODED_RUSTFLAGS=(@('-C','target-cpu=x86-64',"--remap-path-prefix=$root=.","--remap-path-prefix=$env:USERPROFILE=~","--remap-path-prefix=$Target=build") -join [char]31)
 CARGO_PROFILE_RELEASE_LTO='fat'
 CARGO_PROFILE_RELEASE_CODEGEN_UNITS='1'
 LARP_OPUS_SRC='..\..\third-party\opus-1.5.2'
 VODKA_BUILD_ID='chaser-portable-1.0.6.1'
 CARGO_BUILD_JOBS='2'
 CARGO_INCREMENTAL='0'
}
$backup=@{}
Push-Location $root
try {
 foreach($key in $values.Keys){$backup[$key]=[Environment]::GetEnvironmentVariable($key);[Environment]::SetEnvironmentVariable($key,$values[$key])}
 & cargo rustc --bin vodka --offline --release --locked -p larp --target x86_64-pc-windows-msvc --features chaser-portable -- -C link-arg=/PDBALTPATH:ChaserHost.pdb
 if($LASTEXITCODE){throw 'Portable build failed.'}
 Get-FileHash "$Target\x86_64-pc-windows-msvc\release\vodka.exe"
} finally {
 foreach($key in $backup.Keys){if($null -eq $backup[$key]){Remove-Item -LiteralPath "Env:$key" -ErrorAction SilentlyContinue}else{[Environment]::SetEnvironmentVariable($key,$backup[$key])}}
 Pop-Location
}