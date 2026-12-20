# Local Windows x64 build and launch profile. Keep the upstream release portable.
[CmdletBinding()]
param(
    [ValidateSet('Build', 'Check', 'Prepare', 'Play', 'Lab')]
    [string]$Mode = 'Check',
    [string]$Title = $env:CHASER_TITLE,
    [switch]$Baseline,
    [switch]$Portable,
    [switch]$InstallRuntimes,
    [switch]$TestProfile,
    [ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_-]{0,31}$')]
    [string]$TestVariant,
    [switch]$QuickStart,
    [switch]$SkipIntro,
    [switch]$IsolateProgress,
    [switch]$MemoryCheck,
    [switch]$AdaptiveObserver,
    [switch]$AdaptiveAssist,
    [string]$AssistKey,
    [switch]$FrameCheck,
    [switch]$DisplayTimings,
    [switch]$FrameProbe,
    [switch]$FrameLinks,
    [switch]$CameraTurn,
    [ValidateSet('Original', 'Mixed', 'Short', 'Ramp')]
    [string]$TurnPattern = 'Original',
    [switch]$SunPairs,
    [ValidateRange(45, 234)]
    [int]$CloseCheckSeconds,
    [ValidateRange(45, 5400)]
    [int]$StabilitySeconds,
    [ValidateRange(1, 8)]
    [int]$RestartCycles,
    [ValidatePattern('^[0-9]{8}-[0-9]{6}-[0-9]{3}-[0-9]+$')]
    [string]$ReplaySettingsFrom,
    [switch]$TraceSuspend,
    [switch]$FidelityCheck,
    [ValidateCount(1, 48)]
    [ValidateRange(1, 1000000)]
    [int[]]$FidelityFrames,
    [switch]$Screenshots,
    [switch]$NoDepthOfField,
    [switch]$CinematicFocus,
    [switch]$GpuDiagnostics,
    [switch]$GpuTimings,
    [switch]$StageTimings,
    [ValidateRange(1, 600000)]
    [int]$TraceUpdateMs,
    [ValidateRange(1, 1000000)]
    [int]$TraceHitchAfter,
    [switch]$TraceAllThreads,
    [switch]$NoSplash,
    [switch]$NoWarmup,
    [ValidateCount(1, 64)]
    [ValidatePattern('^[0-9a-f]{32}$')]
    [string[]]$WarmupKeys,
    [ValidateSet('DLAA', 'UltraQuality', 'Quality', 'Balanced')]
    [string]$Dlss = 'Quality',
    [ValidateSet('K', 'M')]
    [string]$DlssPreset,
    [ValidateSet('Off', 'Hardware')]
    [string]$Portwatch,
    [ValidateRange(1,3977)]
    [int]$StreamBudgetMiB,
    [ValidateSet('Hybrid', 'Rdr2', 'Standard', 'Stock')]
    [string]$Controls = 'Hybrid',
    [ValidateSet('Keys', 'Auto', 'Xbox', 'PlayStation')]
    [string]$Prompts,
    [switch]$DrivingHints,
    [ValidateSet(0, 2, 3, 4)]
    [int]$FrameGeneration = 0,
    [ValidateSet(30, 40, 60)]
    [int]$Fps = 30
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
$bin = Join-Path $repo 'target\chaser'
if ($Baseline -and $Portable) { throw 'Portable selects Chaser only.' }
$name = if ($Baseline) { 'vodka' } elseif ($Portable) { 'chaser-portable' } else { 'chaser' }
$exe = Join-Path $bin "$name.exe"
$pending = Join-Path $bin "$name.pending.exe"
$root = Join-Path $env:LOCALAPPDATA 'Chaser'
$limitSeconds = 235
if ($DrivingHints -and ($Mode -ne 'Play' -or !$TestProfile -or $Baseline -or
    $Controls -eq 'Stock' -or ($Prompts -and $Prompts -ne 'Keys'))) {
    throw 'DrivingHints requires windowed Chaser Play -TestProfile with keyboard prompts and a keyboard layout.'
}
if ($DisplayTimings -and !$FrameCheck) {
    throw 'DisplayTimings requires -FrameCheck.'
}
if ($FrameProbe -and !$FrameCheck) {
    throw 'FrameProbe requires -FrameCheck.'
}
if ($PSBoundParameters.ContainsKey('TurnPattern') -and !$CameraTurn) {
    throw 'TurnPattern requires -CameraTurn.'
}
if ($FrameLinks -and (!$FrameCheck -or !$DisplayTimings -or $env:LARP_INPUT_SCRIPT -or $env:CHASER_WARP_COVERAGE -eq '1')) {
    throw 'FrameLinks requires an isolated FrameCheck with DisplayTimings and no other route or warp probe.'
}
if ($CameraTurn -and ((!$FrameLinks -and ((!$FrameProbe -and !$FidelityCheck) -or $FrameGeneration)) -or $SunPairs -or
    $RestartCycles -or $env:LARP_INPUT_SCRIPT)) {
    throw 'CameraTurn requires FrameLinks, native FrameProbe or an isolated FidelityCheck without a competing route.'
}
if ($Mode -eq 'Play' -and $env:CHASER_WARP_COVERAGE -eq '1' -and
    (!$FrameProbe -or $FrameGeneration -or $SunPairs -or $env:CHASER_RT_LIFETIME -eq '1' -or
     $env:CHASER_TEMPORAL_GI -cin 'probe','on')) {
    throw 'Warp coverage requires a native FrameCheck with FrameProbe and ordinary rendering.'
}
if ($Mode -eq 'Play' -and $env:CHASER_RT_LIFETIME -eq '1' -and
    (!$TestProfile -or $TestVariant -ne '063' -or $Baseline -or $FrameGeneration -or
     $env:CHASER_TEMPORAL_GI -cin 'probe','on' -or
     (!$FrameCheck -and !$FidelityCheck -and !$MemoryCheck -and !$StabilitySeconds))) {
    throw 'The RT lifetime trial requires a guarded native test-063 run with ordinary shaders.'
}
if ($Mode -eq 'Play' -and $env:CHASER_TEMPORAL_GI -cin 'probe','on' -and
    (!$TestProfile -or $TestVariant -ne '063' -or $Baseline -or $FrameGeneration -or
     (!$FrameCheck -and !$FidelityCheck -and !$MemoryCheck -and !$StabilitySeconds))) {
    throw 'The temporal GI trial requires a guarded native test-063 run.'
}
if ($FrameCheck) {
    if ($Mode -ne 'Play' -or !$TestProfile -or $TestVariant -ne '063' -or $Baseline -or
        $Fps -ne 30 -or $Dlss -ne 'Quality' -or ($DlssPreset -and $DlssPreset -ne 'M') -or
        $FrameGeneration -notin 0,2 -or $RestartCycles -or $StabilitySeconds -or $CloseCheckSeconds -or
        $Portwatch -or $WarmupKeys -or $NoWarmup -or $NoSplash -or $ReplaySettingsFrom -or $StreamBudgetMiB -or
        $env:CHASER_PRIME_BINDS -match '^\s*(0|off)\s*$' -or
        $FidelityCheck -or $Screenshots -or $NoDepthOfField -or $CinematicFocus -or ($GpuDiagnostics -and !$FrameLinks) -or
        $env:LARP_CAPTURE -or $env:LARP_CAPTURE_WORLD -or $env:CHASER_SCREENSHOTS -or
        $env:CHASER_OBSERVER -eq '1' -or $env:LARP_MIPS_READ_POOL -match '^\s*(0|off)\s*$') {
        throw 'FrameCheck requires Chaser Play -TestProfile -TestVariant 063 with Quality M, 30 FPS, FG off or 2x and standard warmup, route and capture settings.'
    }
    $MemoryCheck = $true
}
$restartPlan = $null
if ($RestartCycles) {
    if ($QuickStart -or $StabilitySeconds -or $FidelityFrames -or $env:LARP_INPUT_SCRIPT) {
        throw 'RestartCycles sets the duration, input script and optional capture frames. Remove conflicting options.'
    }
    . "$PSScriptRoot\chaser-test-data.ps1"
    $restartPlan = Get-ChaserRestartPlan $RestartCycles
    $StabilitySeconds = $restartPlan.Seconds
    if ($FidelityCheck) { $FidelityFrames = $restartPlan.Frames }
}
if ($ReplaySettingsFrom -and !$StabilitySeconds) {
    throw 'ReplaySettingsFrom requires an isolated stability test.'
}
if ($StabilitySeconds) {
    if ($Mode -ne 'Play' -or !$TestProfile -or $TestVariant -ne '063' -or $Baseline -or
        $Portwatch -or $CloseCheckSeconds -or $FrameGeneration -or $Fps -ne 30 -or $Screenshots) {
        throw 'StabilitySeconds requires Chaser Play -TestProfile -TestVariant 063 at 30 FPS without frame generation, Portwatch, manual screenshots or a separate close check.'
    }
    if ($env:LARP_INPUT_SCRIPT -and !(Test-Path -LiteralPath $env:LARP_INPUT_SCRIPT -PathType Leaf)) {
        throw 'Stability input script not found.'
    }
    $limitSeconds = $StabilitySeconds
    $MemoryCheck = $true
}
if ($TraceSuspend -and !$CloseCheckSeconds) {
    throw 'TraceSuspend requires -CloseCheckSeconds. The diagnostic deadline allows 12 seconds for callbacks.'
}
if ($CloseCheckSeconds) {
    if ($Mode -ne 'Play' -or !$TestProfile -or $TestVariant -ne '063' -or $Baseline -or
        $Portwatch -or $FidelityCheck -or $Screenshots -or $StageTimings) {
        throw 'CloseCheckSeconds requires Chaser Play -TestProfile -TestVariant 063 without captures or Portwatch.'
    }
    $MemoryCheck = $true
}
if ($TraceAllThreads -and (!$TraceHitchAfter -or !$StageTimings)) {
    throw 'TraceAllThreads requires TraceHitchAfter and StageTimings for one isolated diagnostic snapshot.'
}
if ($TraceHitchAfter -and (!$StabilitySeconds -or $TraceUpdateMs -or $env:CHASER_TRACE_UPDATE_MS -or $env:CHASER_TRACE_AFTER)) {
    throw 'TraceHitchAfter requires an isolated stability replay without another stack trace.'
}
if ($TraceUpdateMs -and !$StageTimings) {
    throw 'TraceUpdateMs requires StageTimings. Stack collection can extend the measured stall.'
}
if ($StageTimings -and ($Mode -ne 'Play' -or !$TestProfile -or $TestVariant -ne '063' -or $Baseline -or $Portwatch)) {
    throw 'StageTimings requires the main Chaser Play -TestProfile -TestVariant 063.'
}
if ($DlssPreset -and ($Mode -ne 'Play' -or !$TestProfile -or $TestVariant -ne '063' -or $Baseline -or $Portwatch)) {
    throw 'DlssPreset requires the main Chaser Play -TestProfile -TestVariant 063.'
}
if ($NoDepthOfField -and $CinematicFocus) {
    throw 'Choose either NoDepthOfField or CinematicFocus.'
}
if ($Screenshots -and ($FidelityCheck -or $Mode -ne 'Play' -or !$TestProfile -or $TestVariant -ne '063' -or
    $Baseline -or $Portwatch -or $FrameGeneration -or $env:LARP_CAPTURE -or $env:LARP_CAPTURE_WORLD -or
    $env:LARP_CAPTURE_SCENE -or $env:CHASER_SCREENSHOTS)) {
    throw 'Screenshots requires Chaser Play -TestProfile -TestVariant 063 with frame generation off and no other capture active.'
}
if ($FidelityFrames -and !$FidelityCheck) {
    throw 'FidelityFrames requires -FidelityCheck.'
}
if ($FidelityCheck) {
    if ($Mode -ne 'Play' -or !$TestProfile -or $TestVariant -ne '063' -or $Baseline -or
        $Portwatch -or $FrameGeneration -or $Fps -ne 30 -or $env:LARP_CAPTURE -or $env:LARP_CAPTURE_WORLD) {
        throw 'FidelityCheck requires the main Chaser Play -TestProfile -TestVariant 063 at 30 FPS with frame generation off and no other capture active.'
    }
    $MemoryCheck = $true
}
# Lab actions are independent. Diagnostics can observe an action but may not enable a second one.
$compileTrial = $env:CHASER_TRIAL_MODE -or $env:CHASER_TRIAL_WARM
$flightTrial = $env:CHASER_FLIGHT_PREFIX -ceq '1'
if ($Mode -eq 'Play' -and $env:CHASER_TRIAL_WINDOWS) {
    $giTrial = $env:CHASER_TEMPORAL_GI -ceq 'on'
    [uint64]$windowFirst = 0
    if ($env:CHASER_TRIAL_WINDOWS -cnotmatch '^(abba|baab)@([0-9]+)$' -or
        ![uint64]::TryParse($Matches[2], [ref]$windowFirst) -or $windowFirst % 60 -ne 1 -or
        $windowFirst -gt ([uint64]::MaxValue - 2880) -or $flightTrial -eq $giTrial -or
        !$StabilitySeconds -or $Portable -or $compileTrial -or
        $env:CHASER_QUEUE_TOTALS -cne '1' -or $env:CHASER_ROUTE_POSES -cne '1' -or
        $env:CHASER_FRAME_CHECK -cne '1' -or $env:CHASER_QUERY_POOL -ceq '1' -or
        $env:CHASER_INDIRECT_POOL -ceq '1' -or $env:LARP_HEAP_DIRECT -ceq '1') {
        throw 'Isolated trial requires delivery, camera and queue records for one native scheduling or temporal GI crossover.'
    }
}
# The validated mapping and barrier behavior is built in. Only the old
# one-way ordering comparison still needs an isolated debug run.
$mappingTrial = $env:CHASER_TILE_ORDER -ceq '1'
if ($Mode -eq 'Play' -and ($compileTrial -or $flightTrial -or $mappingTrial)) {
    if (!$MemoryCheck -or !$TestProfile -or $TestVariant -ne '063' -or $Baseline -or $Portable -or
        $Fps -ne 30 -or $FrameGeneration -or $Portwatch -or $env:CHASER_RT_LIFETIME -eq '1' -or
        $env:CHASER_TEMPORAL_GI -cin 'probe','on' -or $env:CHASER_WARP_COVERAGE -eq '1' -or
        ($mappingTrial -and ($compileTrial -or $flightTrial -or $env:CHASER_TILE_TRACE -cne '1' -or $env:LARP_D3D12_DEBUG -cne '1')) -or
        ($compileTrial -and ($flightTrial -or !$AdaptiveObserver -or !$env:CHASER_PAIR_TRACE -or
            $env:CHASER_OBSERVER -cne '1' -or ($env:CHASER_TRIAL_MODE -and $env:CHASER_TRIAL_WARM)))) {
        throw 'Isolated trial requires one guarded native 30 FPS test-063 action. Compilation trials also require AdaptiveObserver and a pair trace.'
    }
}
if ($AdaptiveObserver -and (!$MemoryCheck -or $FrameCheck -or $Fps -ne 30 -or $FrameGeneration -ne 0)) {
    throw 'AdaptiveObserver requires guarded native 30 FPS test-063 play without FrameCheck.'
}
if ($AdaptiveAssist -or $AssistKey) {
    if (!$AdaptiveAssist -or $AdaptiveObserver -or $Mode -ne 'Play' -or !$TestProfile -or $TestVariant -ne '063' -or
        !$MemoryCheck -or $Fps -ne 30 -or $FrameGeneration -or $Baseline -or $Portwatch -or $compileTrial -or
        $flightTrial -or $mappingTrial -or $env:CHASER_TRIAL_WINDOWS -or $env:CHASER_TEMPORAL_GI -cin 'probe','on' -or
        $env:CHASER_INDIRECT_POOL -ceq '1' -or $env:CHASER_COMPACT_HEAPS -ceq '1' -or $env:CHASER_RT_LIFETIME -ceq '1' -or
        $env:CHASER_EARLY_DXCACHE -ceq '1' -or
        ($AssistKey -and $AssistKey -cnotmatch '\A[0-9a-f]{32}\z')) {
        throw 'AdaptiveAssist requires isolated native 30 FPS test-063 play and at most one lowercase base key.'
    }
}
if ($MemoryCheck) {
    if ($Mode -ne 'Play' -or !$TestProfile -or $TestVariant -ne '063' -or $Baseline) {
        throw 'MemoryCheck requires Chaser Play -TestProfile -TestVariant 063.'
    }
    . "$PSScriptRoot\chaser-test-data.ps1"
    $initialMemory = Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory
    $reason = Get-ChaserMemoryStop $initialMemory 0 -BeforeLaunch
    if ($reason -eq 'Memory counters unavailable') { throw "Memory check skipped. $reason." }
    $minRamMiB = [long]$initialMemory.AvailableMBytes
    $minCommitBytes = [long]($initialMemory.CommitLimit - $initialMemory.CommittedBytes)
    if ($reason) {
        $freeMiB = [math]::Floor($minCommitBytes / 1MB)
        throw "Memory check skipped. $reason. Available RAM $minRamMiB MiB, free commit $freeMiB MiB. Automated tests require 18,500 MiB RAM and 29 GiB free commit at launch."
    }
    if ($StabilitySeconds -and ($restartPlan -or $env:LARP_INPUT_SCRIPT)) { $SkipIntro = $true }
    else { $QuickStart = $true }
    $IsolateProgress = $true
}
if ($StreamBudgetMiB -and ($Mode -ne 'Play' -or !$TestProfile -or $Baseline)) {
    throw 'StreamBudgetMiB requires Chaser Play -TestProfile.'
}
if ($Portwatch) {
    if ($Mode -ne 'Play' -or !$TestProfile -or $TestVariant -ne '063' -or $Baseline) {
        throw 'Portwatch requires Chaser Play -TestProfile -TestVariant 063.'
    }
    if ($FrameGeneration -ne 0 -or $Dlss -ne 'Quality') {
        throw 'Portwatch requires DLSS Quality and frame generation off.'
    }
    $Portwatch = if ($Portwatch -eq 'Hardware') { 'Hardware' } else { 'Off' }
    $IsolateProgress = $true
}
if ($TestVariant -and (!$TestProfile -or $Baseline -or $Mode -eq 'Build')) {
    throw 'TestVariant requires a Chaser test profile for Check, Prepare, Play or Lab.'
}
if ($TestProfile) {
    $folder = if ($TestVariant) { "test-$TestVariant" } else { 'test' }
    $root = Join-Path $root $folder
}
if (($QuickStart -or $SkipIntro -or $IsolateProgress) -and (!$TestProfile -or $Baseline -or $Mode -ne 'Play')) {
    throw 'QuickStart, SkipIntro and IsolateProgress require Chaser Play -TestProfile.'
}
if ($QuickStart -and $env:LARP_INPUT_SCRIPT) {
    throw 'QuickStart cannot run alongside another input script.'
}
if ($WarmupKeys -and (!$TestProfile -or $Baseline -or $Mode -ne 'Play')) {
    throw 'Use -WarmupKeys only with Play -TestProfile on Chaser.'
}

$cacheRoot = $root
if ($SunPairs) {
    # A scripted stability run retains the time and memory guards without
    # introducing FidelityCheck readbacks in the measured route.
    $scriptedSun = $StabilitySeconds -and $MemoryCheck -and $IsolateProgress -and
        $env:LARP_INPUT_SCRIPT -and !$RestartCycles -and !$ReplaySettingsFrom -and
        !$WarmupKeys -and !$NoWarmup -and $Dlss -eq 'Quality' -and $DlssPreset -eq 'M'
    if (!$TestProfile -or $TestVariant -ne '063' -or $Baseline -or
        ($Mode -ne 'Check' -and !($Mode -eq 'Play' -and ($FrameCheck -or $FidelityCheck -or $scriptedSun)))) {
        throw 'SunPairs requires Check, FrameCheck, FidelityCheck or a guarded Quality M stability script on test 063.'
    }
    $cacheRoot = Join-Path $root 'sun-probe-1214'
    if (!(Test-Path "$cacheRoot\cache\pipelines\chaser-startup.txt" -PathType Leaf)) {
        throw 'The separate warm cache for the paired sun test is missing.'
    }
    $expected = @{
        '922e1d0ee1e19a85' = '865F252190CA47948FF8AB57556E285A2BF2308E2D4FEE2A3F09C5BD05E1C135'
        'be6ce5d849d51127' = '8B9CDF813107F7B321B280C52312571208A0244DB05584168259C50347FC1AE4'
    }
    foreach ($hash in $expected.Keys) {
        $file = "$cacheRoot\shader-replace\$hash.compute.dxil"
        if ((Test-Path -LiteralPath "$bin\shader-replace\$hash.compute.dxil") -or
            (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $expected[$hash]) {
            throw 'Unexpected shader in the paired sun test.'
        }
    }
    # Refuse stale copies after a normal shader update, including view and interface files.
    $control = @(Get-ChildItem -LiteralPath "$bin\shader-replace" -File)
    if (@(Get-ChildItem -LiteralPath "$cacheRoot\shader-replace" -File).Count -ne ($control.Count + $expected.Count)) {
        throw 'Unexpected file count in the paired sun test.'
    }
    foreach ($entry in $control) {
        $copy = Join-Path "$cacheRoot\shader-replace" $entry.Name
        if ((Get-FileHash -LiteralPath $entry.FullName).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) {
            throw "Paired sun test no longer matches the control for $($entry.Name)."
        }
    }
}

function Update-ChaserLab {
    $builder = Join-Path $repo 'scripts\chaser-lab\build.py'
    if ($TestVariant) { & py -3 $builder --root $root }
    else { & py -3 $builder }
    if ($LASTEXITCODE) { throw 'Could not refresh Chaser Lab.' }
}

if ($Mode -eq 'Lab') {
    Update-ChaserLab
    return
}

. "$PSScriptRoot\chaser-warmup.ps1"

function Install-ChaserBuild {
    if (Get-Process -Name $name -ErrorAction SilentlyContinue | Where-Object Path -eq $exe) {
        if ($Mode -eq 'Build') {
            Write-Host "Staged $pending. The next launch after the current session exits will install it."
            return
        }
        throw "The previous $name session is still open. Exit it before starting the new build."
    }
    Move-Item -LiteralPath $pending -Destination $exe -Force
}

Push-Location $repo
$saved = @{}
try {
    if ($InstallRuntimes) {
        & "$PSScriptRoot\get-runtimes.ps1" -Destination $bin -Components D3D12,DLSS,SDL3
        # Keep the proxy outside the auto-discovery path on native 30 FPS runs.
        & "$PSScriptRoot\get-runtimes.ps1" -Destination "$bin\optional" -Components Streamline
    }

    if ($Mode -eq 'Build') {
        $cpu = if ($Baseline) { 'x86-64-v3' } elseif ($Portable) { 'x86-64' } else { 'znver4' }
        $target = if ($Baseline) { "$repo\target" } elseif ($Portable) { "$repo\target\portable" } else { "$repo\target\native" }
        $revision = git rev-parse --short HEAD
        if ($LASTEXITCODE) { throw 'Cannot identify the current revision.' }
        $settings = @{
            CARGO_TARGET_DIR = $target
            CARGO_ENCODED_RUSTFLAGS = $null
            RUSTFLAGS = "-C target-cpu=$cpu"
            CARGO_PROFILE_RELEASE_LTO = 'fat'
            CARGO_PROFILE_RELEASE_CODEGEN_UNITS = '1'
            VODKA_BUILD_ID = "$name-$revision"
        }
        if ($Portable) {
            # Keep source, registry and user directory names out of portable diagnostics.
            $settings.VODKA_BUILD_ID = "chaser-portable-1.0.4.1"
            $settings.LARP_OPUS_SRC = '..\..\third-party\opus-1.5.2'
            $settings.RUSTFLAGS = $null
            $settings.CARGO_ENCODED_RUSTFLAGS = @('-C', 'target-cpu=x86-64',
                "--remap-path-prefix=$repo=.", "--remap-path-prefix=$env:USERPROFILE=~") -join [char]31
        }
    } else {
        if (Test-Path -LiteralPath $pending -PathType Leaf) { Install-ChaserBuild }
        if (!$Title) { throw 'Pass -Title with your external game directory or set CHASER_TITLE.' }
        $game = Join-Path $Title 'game_scarlett_master.exe'
        foreach ($file in @($game, $exe, "$bin\D3D12\D3D12Core.dll", "$bin\dlss\nvngx_dlss.dll", "$bin\SDL3.dll",
                "$bin\shader-replace\191ecaed66eea3b1.compute.dxil")) {
            if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing $file. Check the title path or run Build -InstallRuntimes." }
        }
        $game = (Resolve-Path -LiteralPath $game).Path
        $settings = @{
            LARP_GAME_DIR = Split-Path $game
            LARP_LOG = 'info'
            NO_COLOR = '1'
            LARP_DATA_DIR = "$root\data"
            LARP_CACHE_DIR = "$cacheRoot\cache"
            # Stop adding decoded assets at 8 GiB. Keep hits and avoid eviction churn.
            LARP_DSTORAGE_CACHE_GB = '8'
            LARP_SHADER_REPLACE = if ($SunPairs) { "$cacheRoot\shader-replace" } else { "$bin\shader-replace" }
            LARP_DLSS_PATH = "$bin\dlss"
            LARP_RESOLUTION = '1920x1080'
            LARP_FRAME_RATE = "$Fps"
            LARP_UPSCALER = 'dlss'
            LARP_UPSCALER_SCALE = switch ($Dlss) {
                DLAA { '1.0' }
                UltraQuality { '0.77' }
                Balanced { '0.58' }
                default { '0.6666666666666666' }
            }
            LARP_FRAME_GENERATION = "$FrameGeneration"
            LARP_TEXTURE_DETAIL = '0'
            # Prefer bound pipelines over background work. All three workers
            # can serve requests under the 7800X3D's in-world request cap.
            LARP_PIPELINE_WORKERS = '3'
            LARP_LAZY_PIPELINES = '1'
            LARP_WAIT_PIPELINES = '1'
            LARP_QUAD_VARIANT_WAIT = '1'
        }
        if ($Portwatch) {
            # Local workload only. Do not change the desktop mode or driver profile.
            $settings.LARP_RESOLUTION = '3840x2160'
            $settings.LARP_RT = $Portwatch.ToLowerInvariant()
            $settings.LARP_RR = 'off'
            $settings.LARP_XESS_FG = '0'
            $settings.LARP_MFG_UNLOCKER = $null
            Write-Host "Portwatch local test, DLSS Quality to 4K, RT $Portwatch, frame generation off."
        }
        if ($FrameGeneration) {
            $sl = "$bin\optional\streamline"
            foreach ($dll in 'sl.interposer','sl.common','sl.dlss_g','sl.reflex','sl.pcl','nvngx_dlssg') {
                if (!(Test-Path -LiteralPath "$sl\$dll.dll" -PathType Leaf)) {
                    throw "Missing $dll.dll. Run Check -InstallRuntimes before using frame generation."
                }
            }
            if ($FrameLinks -or ($TestProfile -and $TestVariant -eq '063' -and !$Baseline)) {
            try {
                & "$PSScriptRoot\get-runtimes.ps1" -Destination "$bin\optional" -Components Streamline -VerifyOnly
            } catch {
                throw "Frame generation stayed off. $($_.Exception.Message) Restart with -FrameGeneration 0 or repair the optional files before retrying."
            }
        }
        $settings.LARP_STREAMLINE_DIR = $sl
            $settings.LARP_FRAME_GENERATOR = 'dlss'
            $settings.LARP_REFLEX = 'on'
            $settings.LARP_MFG_UNLOCKER = $null
            $settings.LARP_DLSS_INT8 = $null
        }
        if ($Controls -ne 'Stock' -and $Mode -in 'Play','Check') {
            $preset = "chaser-$($Controls.ToLowerInvariant()).ini"
            $layout = "$bin\$preset"
            if (!(Test-Path -LiteralPath $layout)) {
                # The parser combines duplicate bindings. Standard replaces the Classic base.
                $sources = @("$PSScriptRoot\$preset")
                if ($Controls -ne 'Standard') { $sources = @("$PSScriptRoot\chaser-pc.ini") + $sources }
                Get-Content -LiteralPath $sources |
                    Out-File -LiteralPath $layout -NoClobber -Encoding ascii
            }
            $settings.LARP_MNK_BINDINGS = $layout
            if (!$Baseline -and !$Prompts) { $Prompts = 'Keys' }
        }
        if ($Prompts) { $settings.LARP_PROMPTS = $Prompts.ToLowerInvariant() }
        $settings.CHASER_DRIVING_HINTS = if ($DrivingHints) { '1' } else { $null }
        if ($NoDepthOfField) { $settings.LARP_DEPTH_OF_FIELD = '0' }
        if ($CinematicFocus) { $settings.LARP_DEPTH_OF_FIELD = '1' }
        if ($QuickStart) { $settings.LARP_INPUT_SCRIPT = "$PSScriptRoot\chaser-start.txt" }
        if ($CameraTurn) {
            $route = switch ($TurnPattern) {
                'Original' { 'chaser-camera.txt' }
                'Mixed' { 'chaser-camera-mixed.txt' }
                'Short' { 'chaser-camera-short.txt' }
                'Ramp' { 'chaser-camera-ramp.txt' }
            }
            $settings.LARP_INPUT_SCRIPT = Join-Path $PSScriptRoot $route
        }
        if ($IsolateProgress) {
            . "$PSScriptRoot\chaser-test-data.ps1"
            $sessionData = New-ChaserTestData $root
            if ($restartPlan) {
                $settings.LARP_INPUT_SCRIPT = Join-Path (Split-Path -Parent $sessionData) 'restart.txt'
                $restartPlan.Steps | Out-File -LiteralPath $settings.LARP_INPUT_SCRIPT -NoClobber -Encoding ascii
                Write-Host "Replaying $RestartCycles restart cycles in the isolated opening mission."
            }
            if ($ReplaySettingsFrom) {
                $from = Join-Path $root "runs\$ReplaySettingsFrom\data"
                if (!(Test-Path -LiteralPath $from -PathType Container)) { throw 'Settings replay session missing.' }
                Save-ChaserTestSettings $sessionData $from
            }
            $settings.LARP_DATA_DIR = $sessionData
        }
        if ($Mode -eq 'Play' -and !$Baseline) {
            # Only the isolated v0.6.3 profile has been measured with this driver.
            if ($TestProfile -and $TestVariant -eq '063' -and !$env:CHASER_ASYNC_DEPTH) {
                $settings.CHASER_ASYNC_DEPTH = 'both'
            }
            if ($TestProfile -and $TestVariant -eq '063') {
                if (!$env:LARP_HITCH_MS) { $settings.LARP_HITCH_MS = '45' }
                if (!$env:CHASER_DSTORAGE_WRITE_MIB) { $settings.CHASER_DSTORAGE_WRITE_MIB = '512' }
                if (!$env:CHASER_DSTORAGE_QUEUE_MIB) { $settings.CHASER_DSTORAGE_QUEUE_MIB = '32' }
                if (!$Portwatch) {
                    . "$PSScriptRoot\chaser-test-data.ps1"
                    $model = Get-ChaserDlssPreset $DlssPreset $Dlss $Fps $FrameGeneration
                    if ($model) { $settings.LARP_DLSS_PRESET = $model }
                    $effectivePreset = if ($model) { $model } else { $env:LARP_DLSS_PRESET }
                    $ramp = Get-ChaserRampDefault $effectivePreset $Dlss $Fps $FrameGeneration
                    if ($ramp) { $settings.CHASER_RAMP_CACHE = $ramp }
                    $heapIndex = Get-ChaserHeapIndexDefault $effectivePreset $Dlss $Fps $FrameGeneration
                    if ($heapIndex) { $settings.CHASER_HEAP_INDEX = $heapIndex }
                    if (!$NoWarmup -and !$WarmupKeys) {
                        Set-ChaserRendererDefaults $settings $effectivePreset $Dlss $Fps $FrameGeneration
                    }
                    if (!$NoDepthOfField -and !$CinematicFocus) {
                        $focus = Get-ChaserFocusDefault $settings.LARP_DATA_DIR
                        if ($null -ne $focus) { $settings.LARP_DEPTH_OF_FIELD = $focus }
                    }
                    # Trim only unused texture levels and returned streaming pages.
                    # Preserve the title's active streaming target and zlib cache.
                    if (!$env:LARP_KEPT_MIPS_MB) { $settings.LARP_KEPT_MIPS_MB = '64' }
                    if (!$env:LARP_ARENA_KEEP) { $settings.LARP_ARENA_KEEP = '64' }
                    if ($MemoryCheck -and !$env:LARP_INFLATE_STATS) { $settings.LARP_INFLATE_STATS = '1' }
                    if ($FrameCheck) {
                        Set-ChaserFrameCheck $settings
                        $settings.CHASER_DISPLAY_TIMINGS = [string][int][bool]$DisplayTimings
                        $settings.CHASER_FRAME_PROBE = [string][int][bool]$FrameProbe
                        $settings.CHASER_FRAME_LINKS = [string][int][bool]$FrameLinks
                    }
                }
            }
            New-Item -ItemType Directory -Force "$root\logs" | Out-Null
            if ($WarmupKeys) {
                # Bound offline experiments to one worker. Keep the learned list intact.
                $settings.LARP_PIPELINE_WORKERS = '1'
                $settings.CHASER_SLOW_KEYS = ($WarmupKeys -join ' ').ToLowerInvariant()
            } else {
                $observerSettings = if ($env:CHASER_OBSERVER -ceq '1') { $settings }
                $settings.CHASER_SLOW_KEYS = Get-ChaserWarmKeys $root $observerSettings
                $settings.CHASER_STARTUP = if ($NoWarmup) { '0' } else { '1' }
                # Prime the driver's first bind on an unsubmitted direct list.
                $settings.CHASER_PRIME_BINDS = if ($NoWarmup -or $env:CHASER_PRIME_BINDS -match '^\s*(0|off)\s*$') { '0' } else { '1' }
            }
        }
        if ($TestProfile) { $settings.LARP_DISPLAY_MODE = 'windowed' }
        if ($GpuDiagnostics) { $settings.LARP_D3D12_DRED = '1' }
        if ($MemoryCheck) { $settings.CHASER_INTERVALS = '1' }
        $settings.CHASER_ADAPTIVE = if ($AdaptiveObserver) { 'observe' } elseif ($AdaptiveAssist) { 'assist' } else { 'off' }
        $settings.CHASER_ASSIST_KEY = if ($AdaptiveAssist -and $AssistKey) { $AssistKey } else { $null }
        if ($AdaptiveAssist) { $settings.LARP_XESS_FG = '0' }
        if ($GpuTimings) { $settings.LARP_CARD_TIMES = '1' }
        $settings.CHASER_TRACE_SUSPEND = if ($TraceSuspend) { '1' } else { $null }
        if ($StageTimings) { $settings.CHASER_STAGE_TIMING = '1' }
        if ($TraceUpdateMs) { $settings.CHASER_TRACE_UPDATE_MS = "$TraceUpdateMs" }
        if ($TraceHitchAfter) { $settings.CHASER_TRACE_HITCH_AFTER = "$TraceHitchAfter" }
        if ($TraceAllThreads) { $settings.CHASER_TRACE_ALL_THREADS = '1' }
    }
    if ($Screenshots) {
        $captureId = Get-Date -Format yyyyMMdd-HHmmss-fff
        $settings.CHASER_SCREENSHOTS = Join-Path $root "captures\$captureId"
        $null = New-Item -ItemType Directory -Path $settings.CHASER_SCREENSHOTS -ErrorAction Stop
        $settings.LARP_CAPTURE_FULLRES = '1'
        Write-Host "Press F12 in gameplay to save a single image in $($settings.CHASER_SCREENSHOTS)"
    } elseif ($FidelityCheck) {
        $captureId = Get-Date -Format yyyyMMdd-HHmmss-fff
        $settings.LARP_CAPTURE = Join-Path $root "captures\$captureId"
        $null = New-Item -ItemType Directory -Path $settings.LARP_CAPTURE -ErrorAction Stop
        $settings.LARP_CAPTURE_FULLRES = '1'
        $settings.LARP_CAPTURE_FRAMES = if ($FidelityFrames) { $FidelityFrames -join ',' }
            else { '1020,1350,3450,3890,4110,4330,4450,4640,4800,4960,5130,5340,5500,5710,5850,6100,6300,6440' }
        Write-Host "Capturing 1080p reference frames in $($settings.LARP_CAPTURE)"
    }
    foreach ($key in $settings.Keys) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
        # A present but empty CARGO_ENCODED_RUSTFLAGS masks RUSTFLAGS.
        Set-Item -LiteralPath "Env:$key" -Value $settings[$key]
    }

    if ($Mode -eq 'Build') {
        $triple = 'x86_64-pc-windows-msvc'
        $feature = if ($Baseline) { 'chaser-shaders' } elseif ($Portable) { 'chaser-portable' } else { 'chaser' }
        cargo build --release --locked -p larp --target $triple --features $feature
        if ($LASTEXITCODE) { throw 'Cargo build failed.' }
        New-Item -ItemType Directory -Force $bin | Out-Null
        $built = "$target\$triple\release\vodka.exe"
        & $built --version
        if ($LASTEXITCODE) { throw 'CLI smoke test failed.' }
        Copy-Item -LiteralPath $built -Destination "$pending.tmp"
        Move-Item -LiteralPath "$pending.tmp" -Destination $pending -Force
        Install-ChaserBuild
        return
    }

    New-Item -ItemType Directory -Force "$root\logs" | Out-Null
    $runId = if ($FidelityCheck -or $Screenshots) { $captureId } else { Get-Date -Format yyyyMMdd-HHmmss-fff }
    $log = "$root\logs\$runId-$name-$Mode"
    $arguments = if ($Mode -eq 'Prepare') {
        'prepare-shaders "{0}" --pipelines --jobs 2' -f (Split-Path $game)
    } else {
        'run "{0}" --console series-s' -f $game
    }
    if ($Mode -eq 'Play') { $arguments += ' --execute' }
    if ($StreamBudgetMiB) { $arguments += " --stream-budget $StreamBudgetMiB" }
    if ($SkipIntro -or $QuickStart) {
        # kernel::set_title_args passes argv[1] to the title, as in the desktop launcher.
        $arguments += ' -- -skipToIIS'
        Write-Host 'Skipping title intro (-skipToIIS).'
    }
    Write-Host "Running $name ($Mode). Log files at $log.*"
    if ($TestProfile -and !$Baseline -and $Mode -eq 'Play') {
        # Local variants share a Git revision. Identify the actual binary and
        # experiment switches without recording paths or the full environment.
        try {
            [ordered]@{
                binary = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.Substring(0, 12)
                closeCheckSeconds = $CloseCheckSeconds
                stabilitySeconds = $StabilitySeconds
                restartFrames = if ($restartPlan) { $restartPlan.Frames }
                fpsCap = $Fps
                frameCheck = [bool]$FrameCheck
                displayTimings = [bool]$DisplayTimings
                frameProbe = [bool]$FrameProbe
                frameLinks = [bool]$FrameLinks
                warpCoverage = $env:CHASER_WARP_COVERAGE -eq '1'
                heapProbe = $env:CHASER_HEAP_PROBE -ceq '1'
                bindingProbe = $env:CHASER_BIND_PROBE -ceq '1'
                temporalGI = $env:CHASER_TEMPORAL_GI
                rtLifetime = $env:CHASER_RT_LIFETIME -eq '1'
                streamProbe = $env:CHASER_STREAM_PROBE -ceq '1'
                detileReuse = $env:CHASER_DETILE_REUSE -ceq '1'
                scratchTiers = $env:CHASER_SCRATCH_TIERS -ceq '1'
                indirectPool = $env:CHASER_INDIRECT_POOL -ceq '1'
                compactHeaps = $env:CHASER_COMPACT_HEAPS -ceq '1'
                earlyDxCache = $env:CHASER_EARLY_DXCACHE -ceq '1'
        flightPrefix = $env:CHASER_FLIGHT_PREFIX
        trialWindows = $env:CHASER_TRIAL_WINDOWS
                trimCardSpares = $env:CHASER_TRIM_CARD_SPARES -ceq '1'
                slabUnlock = $env:CHASER_SLAB_UNLOCK -ceq '1'
                cameraTurn = [bool]$CameraTurn
                turnPattern = if ($CameraTurn) { $TurnPattern.ToLowerInvariant() }
                replayProtocol = if ($MemoryCheck -and !$FrameCheck -and !$StabilitySeconds -and !$CloseCheckSeconds -and !$NoWarmup -and !$WarmupKeys -and !$GpuDiagnostics -and !$Portwatch) { 1 }
                traceSuspend = $env:CHASER_TRACE_SUSPEND -eq '1'
                bindTiming = $env:CHASER_BIND_TIMING -eq '1'
                observer = $env:CHASER_OBSERVER -ceq '1'
                adaptiveObserver = [bool]$AdaptiveObserver
                adaptiveAssist = [bool]$AdaptiveAssist
                assistArmed = [bool]$AssistKey
                frameCapture = [bool]($env:LARP_CAPTURE -or $env:CHASER_SCREENSHOTS)
                stageTiming = $env:CHASER_STAGE_TIMING -eq '1'
                traceUpdateMs = if ($env:CHASER_TRACE_UPDATE_MS -match '^\d{1,6}$') { [int]$env:CHASER_TRACE_UPDATE_MS }
                zlibRecycle = $env:CHASER_ZLIB_RECYCLE -ceq '1'
                heapIndex = $env:CHASER_HEAP_INDEX -ceq '1'
                rampCache = if ($env:CHASER_RAMP_CACHE -cin '1','verify') { $env:CHASER_RAMP_CACHE } else { '0' }
                storageWorkers = if ($env:LARP_DSTORAGE_WORKERS -match '^\d{1,2}$') { [int]$env:LARP_DSTORAGE_WORKERS }
                reflexRequested = if ($env:LARP_REFLEX -in 'on','off','boost') { $env:LARP_REFLEX.ToLowerInvariant() }
                screenshots = [bool]$env:CHASER_SCREENSHOTS
                portwatch = $Portwatch
                streamBudgetMiB = $StreamBudgetMiB
                frameGeneration = $FrameGeneration
                primeBinds = $settings.CHASER_STARTUP -eq '1' -and $env:CHASER_PRIME_BINDS -eq '1'
                primeScratch = $settings.CHASER_STARTUP -eq '1' -and $env:CHASER_PRIME_SCRATCH -ceq '1'
                primeBuffers = $settings.CHASER_STARTUP -eq '1' -and $env:CHASER_PRIME_BUFFERS -ceq '1'
                primeAllocators = $settings.CHASER_STARTUP -eq '1' -and $env:CHASER_PRIME_ALLOCATORS -ceq '1'
                parallelTextures = $env:CHASER_PARALLEL_TEXTURES -ceq '1'
                transfers = $env:CHASER_TRANSFERS -ceq '1'
                compactBudget = $env:CHASER_TRANSFERS -ceq '1' -or $env:CHASER_COMPACT_BUDGET -ceq '1'
                fedGrid = $env:CHASER_FED_GRID -ceq '1'
                relayReuse = $env:CHASER_RELAY_REUSE -ceq '1'
                sunPairs = [bool]$SunPairs
                tryMipTrim = $env:CHASER_TRANSFERS -ceq '1' -or $env:CHASER_TRY_MIP_TRIM -ceq '1'
                mipPages = $env:CHASER_MIP_PAGES -ceq '1' -and $env:LARP_MIPS_READ_POOL -notmatch '^\s*(0|off)\s*$'
                earlyTrim = $env:CHASER_TRANSFERS -ceq '1' -and $env:CHASER_EARLY_TRIM -ceq '1'
                pieceSkip = $env:CHASER_PIECE_SKIP -notmatch '^\s*(0|off)\s*$'
                depthPaging = if ($env:CHASER_ASYNC_DEPTH -cin 'twins', 'both') { $env:CHASER_ASYNC_DEPTH } else { 'off' }
                keptMipsMiB = if ($env:LARP_KEPT_MIPS_MB -match '^\d{1,5}$') { [int]$env:LARP_KEPT_MIPS_MB }
                hitchMs = if ($env:LARP_HITCH_MS -match '^\d{1,5}$') { [int]$env:LARP_HITCH_MS } else { 65 }
                listThreads = if ($env:LARP_THIN_THREADS -match '^\d{1,2}$') { [int]$env:LARP_THIN_THREADS }
                earlyPriority = $env:LARP_THIN_EARLY_PRIORITY -cmatch '^\s*(1|on|true)\s*$'
                largestFirst = $env:LARP_THIN_LARGEST_FIRST -cmatch '^\s*(1|on|true)\s*$'
                thinTrace = $env:LARP_THIN_TRACE_MS -match '^\s*\+?0*[1-9][0-9]*\s*$'
                gpuTimings = $settings.LARP_CARD_TIMES -eq '1' -or $env:LARP_CARD_TIMES -eq '1'
            } | ConvertTo-Json -Compress | Set-Content -LiteralPath "$log.json" -Encoding ASCII
        } catch { Write-Warning "Could not record experiment settings. $_" }
    }
    $storageStart = $null
    if ($TestProfile -and !$Baseline -and $Mode -eq 'Play') {
        . "$PSScriptRoot\chaser-test-data.ps1"
        try { $storageStart = Get-ChaserStorageSample $cacheRoot }
        catch { Write-Verbose "Storage counters unavailable. $_" }
    }
    $splash = $null
    try {
        if ($settings.CHASER_STARTUP -eq '1' -and !$NoSplash) {
            try {
                . "$PSScriptRoot\chaser-splash.ps1"
                $splash = New-ChaserSplash "$repo\apps\larp\chaser.ico"
                $splash.Show()
                $splash.Dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::Background)
            } catch { Write-Warning "Splash unavailable. $_" }
        }
        $process = Start-Process -FilePath $exe -ArgumentList $arguments -WorkingDirectory $root `
            -NoNewWindow -PassThru -RedirectStandardOutput "$log.out" -RedirectStandardError "$log.log"
        if ($splash) {
            try { Wait-ChaserSplash $splash $process "$log.log" }
            catch { Write-Warning "Splash progress unavailable. $_" }
        }
    } finally {
        if ($splash) { $splash.Close() }
    }
    if ($TestProfile -and $Mode -eq 'Play') {
        # Sample outside the rendering process. Windows GPU counters may be unavailable.
        try {
            'seconds,privateMiB,workingMiB,dedicatedGpuMiB,freeCommitMiB,processWrittenMiB,availableMiB,processWrittenBytes,allDriveWrittenBytes,pagesOut' | Set-Content "$log.csv"
            $pollMs = if ($MemoryCheck) { 500 } else { 5000 }
            $nextSample = 5
            while (!$process.WaitForExit($pollMs)) {
                $memory = Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory
                if ($MemoryCheck) {
                    $elapsed = [math]::Floor(((Get-Date) - $process.StartTime).TotalSeconds)
                    $reason = Get-ChaserMemoryStop $memory $elapsed -LimitSeconds $limitSeconds
                    if (!$reason -and $CloseCheckSeconds -and $elapsed -ge $CloseCheckSeconds) {
                        $reason = 'Close check'
                    }
                    # Preserve short dips and the trigger sample even between CSV rows.
                    if ($reason -ne 'Memory counters unavailable') {
                        $minRamMiB = [math]::Min($minRamMiB, [long]$memory.AvailableMBytes)
                        $minCommitBytes = [math]::Min($minCommitBytes, [long]($memory.CommitLimit - $memory.CommittedBytes))
                    }
                    if ($reason) {
                        Write-Host "Chaser memory check ending. $reason."
                        $process.Refresh()
                        if (!$process.HasExited -and !$process.CloseMainWindow()) {
                            Write-Warning 'The window did not accept a close request.'
                        }
                        break
                    }
                    if ($elapsed -lt $nextSample) { continue }
                    $nextSample = $elapsed + 5
                }
                $gpu = Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory `
                    -Filter "Name LIKE 'pid[_]$($process.Id)[_]%'" -ErrorAction SilentlyContinue
                # The raw counter is cumulative, including buffered and non-disk I/O.
                $io = Get-CimInstance Win32_PerfRawData_PerfProc_Process `
                    -Filter "IDProcess = $($process.Id)" -ErrorAction SilentlyContinue
                $disk = $page = $null
                if ($MemoryCheck) {
                    $disk = Get-CimInstance Win32_PerfRawData_PerfDisk_PhysicalDisk -Filter "Name='_Total'" -ErrorAction SilentlyContinue
                    $page = Get-CimInstance Win32_PerfRawData_PerfOS_Memory -ErrorAction SilentlyContinue
                }
                $written = if ($io) { [int64]($io.IOWriteBytesPersec / 1MB) }
                $dedicated = if ($gpu) { [int](($gpu | Measure-Object DedicatedUsage -Sum).Sum / 1MB) }
                $free = [int](($memory.CommitLimit - $memory.CommittedBytes) / 1MB)
                $process.Refresh()
                if ($process.HasExited) { break }
                $seconds = [int]((Get-Date) - $process.StartTime).TotalSeconds
                $privateMiB = [int]($process.PrivateMemorySize64 / 1MB)
                $workingMiB = [int]($process.WorkingSet64 / 1MB)
                "$seconds,$privateMiB,$workingMiB,$dedicated,$free,$written,$($memory.AvailableMBytes),$($io.IOWriteBytesPersec),$($disk.DiskWriteBytesPersec),$($page.PagesOutputPersec)" | Add-Content "$log.csv"
            }
        } catch {
            Write-Warning "Memory sampling stopped. $($_.Exception.Message)"
            if ($MemoryCheck -and !$process.HasExited) {
                $reason = 'Memory sampler stopped'
                $process.Refresh()
                $null = $process.CloseMainWindow()
            }
        }
    }
    $process.WaitForExit()
    if ($TestProfile -and !$Baseline -and $Mode -eq 'Play') {
        if ($storageStart) {
            try {
                $storageEnd = Get-ChaserStorageSample $cacheRoot
                if ($MemoryCheck) {
                    $storageEnd.memoryStop = if ($reason) { $reason } else { 'Early exit' }
                    $storageEnd.launchRamMiB = [long]$initialMemory.AvailableMBytes
                    $storageEnd.minRamMiB = $minRamMiB
                    $storageEnd.minCommitMiB = [long][math]::Floor($minCommitBytes / 1MB)
                }
                try { $storageEnd.processWrittenBytes = Get-ChaserProcessWrites $process }
                catch { Write-Verbose "Final process counter unavailable. $_" }
                @{ start = $storageStart; end = $storageEnd } | ConvertTo-Json -Compress |
                    Set-Content -LiteralPath "$log-storage.json" -Encoding ASCII
            } catch { Write-Verbose "Storage counters unavailable. $_" }
        }
        try { Update-ChaserLab }
        catch { Write-Warning "Dashboard refresh skipped. $_" }
    }
    if ($process.ExitCode -ne 0) {
        if ($process.ExitCode -eq -2005270523) {
            throw "Direct3D device removed (0x887A0005). See $log.log for GPU details. Check the NVIDIA app profile with '$exe nvprofile'. Use -GpuDiagnostics when reproducing the crash."
        }
        Get-Content -LiteralPath "$log.log" -Tail 8
        throw "$name exited with code $($process.ExitCode)."
    }
    if ($IsolateProgress -and !$Portwatch -and !$MemoryCheck) { Save-ChaserTestSettings "$root\data" $sessionData }
    if ($Mode -eq 'Play' -and !$Baseline -and !$WarmupKeys -and !$NoWarmup) {
        try {
            $null = Get-ChaserWarmKeys $root
            Update-ChaserPredictions $root $exe
        } catch { Write-Warning "Skipping pipeline predictions. $_" }
    }
    if ($Mode -eq 'Check') {
        $build = Select-String -LiteralPath "$log.out" -Pattern '^build\s+'
        if (!$build -or $build.Line -match '^build\s+unknown') { throw "Unrecognized title build. See $log.out" }
        $build.Line
        $bindings = Select-String -LiteralPath "$log.out" -Pattern '^bound\s+'
        $bindings.Line
        if (!($bindings.Line -match 'game_scarlett_master\.exe:') -or ($bindings.Line -match '\b[1-9]\d* missing')) {
            throw "Check missing imports in $log.out"
        }
    }
} finally {
    foreach ($key in $saved.Keys) { Set-Item -LiteralPath "Env:$key" -Value $saved[$key] }
    Pop-Location
}
