# Synthetic data only. No game installation, saved profile or elevation needed.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\chaser-test-data.ps1"
. "$PSScriptRoot\chaser-warmup.ps1"
$originalPredictive = $env:CHASER_PREDICTIVE
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$testRoot = Join-Path $temp "Chaser-check-$([Guid]::NewGuid().ToString('N'))"
$relative = '1234ABCD\saves\0009000000000001\00000000-0000-0000-0000-000000000000'
$container = "$relative\SettingsProfileSettings~1234567890abc123"
function New-TestManifest([string]$Name) {
    foreach ($field in $Name,'','blob-a','blob-b') {
        $bytes = [Text.Encoding]::UTF8.GetBytes($field)
        [BitConverter]::GetBytes([uint32]$bytes.Length)
        $bytes
    }
}
try {
    foreach ($path in @(
        "data\$container\v1", "copy\$container\v2", "copy\$container\v3.new",
        "copy\$relative\Player~1234567890abc123\v5", "copy\$relative\SARC0015~1234567890abc123\v6"
    )) {
        New-Item -ItemType Directory -Path "$testRoot\$path" -Force | Out-Null
        foreach ($file in '0','1') { [IO.File]::WriteAllText("$testRoot\$path\$file", $path) }
        [IO.File]::WriteAllBytes("$testRoot\$path\manifest", (New-TestManifest 'SettingsProfileSettings'))
    }
    # Synthetic local-only check. Missing or corrupt optional files must never trigger repair.
    $probe = "$testRoot\verify"
    foreach ($corrupt in $false,$true) {
        if ($corrupt) {
            $null = New-Item -ItemType Directory -Path "$probe\streamline"
            [IO.File]::WriteAllText("$probe\streamline\sl.interposer.dll", "invalid")
        }
        try {
            & "$PSScriptRoot\get-runtimes.ps1" -Destination $probe -Components Streamline -VerifyOnly
            throw 'Invalid component accepted.'
        } catch {
            if ($_ -notmatch 'sl\.interposer\.dll' -or ($corrupt -and $_ -notmatch 'SHA-256')) { throw }
        }
        if (!$corrupt -and (Test-Path -LiteralPath $probe)) { throw 'VerifyOnly created an installation.' }
    }
    if ([IO.File]::ReadAllText("$probe\streamline\sl.interposer.dll") -ne 'invalid') { throw 'VerifyOnly modified an optional component.' }
    $data = "$testRoot\data"
    $copy = "$testRoot\copy"
    Save-ChaserTestSettings $data $copy
    Save-ChaserTestSettings $data $copy
    if ((Get-ChildItem $data -File -Recurse).Count -ne 6 -or
        [IO.File]::ReadAllText("$data\$container\v2\0") -ne "copy\$container\v2") {
        throw 'Only the committed settings should have advanced.'
    }
    New-Item -ItemType Directory -Path "$copy\$container\v4" | Out-Null
    Save-ChaserTestSettings $data $copy
    if (Test-Path "$data\$container\v4") { throw 'Incomplete settings accepted.' }
    foreach ($file in '0','1') { Copy-Item "$copy\$container\v2\$file" "$copy\$container\v4" }
    $valid = New-TestManifest 'SettingsProfileSettings'
    $invalidUtf8 = $valid.Clone()
    $invalidUtf8[-1] = 255
    foreach ($bad in (New-TestManifest 'Player'),$valid[0..10],($valid + 0),$invalidUtf8) {
        [IO.File]::WriteAllBytes("$copy\$container\v4\manifest", $bad)
        Save-ChaserTestSettings $data $copy
        if (Test-Path "$data\$container\v4") { throw 'Incorrect settings manifest accepted.' }
    }
    foreach ($arg in 'QuickStart','SkipIntro','IsolateProgress') {
        $options = @{ $arg = $true }
        try { & "$PSScriptRoot\chaser.ps1" Check @options; throw 'Missing test profile guard.' }
        catch { if ($_ -notmatch 'require Chaser Play') { throw } }
    }
    try { & "$PSScriptRoot\chaser.ps1" Lab -TestVariant sample; throw 'Missing variant guard.' }
    catch { if ($_ -notmatch 'TestVariant requires') { throw } }
    try { & "$PSScriptRoot\chaser.ps1" Check -TestProfile -TestVariant 062 -SunPairs; throw 'Wrong sun profile accepted.' }
    catch { if ($_ -notmatch 'SunPairs requires') { throw } }
    try { & "$PSScriptRoot\chaser.ps1" Play -TestProfile -TestVariant 063 -SunPairs; throw 'Unguarded sun experiment accepted.' }
    catch { if ($_ -notmatch 'SunPairs requires') { throw } }
    try { & "$PSScriptRoot\chaser.ps1" Lab -TestProfile -TestVariant '../data'; throw 'Invalid variant accepted.' }
    catch [System.Management.Automation.ParameterBindingException] {}
    $env:CHASER_PREDICTIVE = '1'
    try { & "$PSScriptRoot\chaser.ps1" Check -CinematicFocus -NoDepthOfField; throw 'Conflicting focus modes accepted.' }
    catch { if ($_ -notmatch 'Choose either NoDepthOfField') { throw } }
    $priorRamp = $env:CHASER_RAMP_CACHE
    $priorHeapIndex = $env:CHASER_HEAP_INDEX
    try {
        $env:CHASER_RAMP_CACHE = $null
        $env:CHASER_HEAP_INDEX = $null
        if ((Get-ChaserHeapIndexDefault M Quality 30 0) -ne '1') { throw 'Main profile lost buffer indexing.' }
        if ((Get-ChaserRampDefault M Quality 30 0) -ne '1') { throw 'Main profile lost color ramp caching.' }
        if ((Get-ChaserHeapIndexDefault M Quality 30 2) -ne '1' -or (Get-ChaserRampDefault M Quality 30 2) -ne '1') {
            throw '2x generation should preserve ramp caching and buffer indexing.'
        }
        foreach ($variant in @(@('K','Quality',30,0),@('K','Quality',30,2),@('M','Balanced',30,0),@('M','Quality',60,0),@('M','Quality',30,3))) {
            if ($null -ne (Get-ChaserRampDefault @variant)) { throw 'Unexpected color ramp default.' }
            if ($null -ne (Get-ChaserHeapIndexDefault @variant)) { throw 'Unexpected buffer indexing default.' }
        }
        foreach ($override in @('0','verify')) {
            $env:CHASER_RAMP_CACHE = $override
            $env:CHASER_HEAP_INDEX = $override
            if ($null -ne (Get-ChaserHeapIndexDefault M Quality 30 0)) { throw 'Buffer indexing override lost.' }
            if ($null -ne (Get-ChaserRampDefault M Quality 30 0)) { throw 'Color ramp override lost.' }
            if ($null -ne (Get-ChaserRampDefault M Quality 30 2) -or $null -ne (Get-ChaserHeapIndexDefault M Quality 30 2)) {
                throw '2x generation ignored the renderer overrides.'
            }
        }
    } finally {
        $env:CHASER_RAMP_CACHE = $priorRamp
        $env:CHASER_HEAP_INDEX = $priorHeapIndex
    }
    $priorReadPool = $env:LARP_MIPS_READ_POOL
    try {
        $env:LARP_MIPS_READ_POOL = ' off '
        $renderer = @{}
        Set-ChaserRendererDefaults $renderer M Quality 30 0
        if ($renderer.ContainsKey('CHASER_MIP_PAGES')) { throw 'Mip pages ignored the disabled read pool.' }
    } finally {
        $env:LARP_MIPS_READ_POOL = $priorReadPool
    }
    foreach ($key in @('CHASER_PRIME_SCRATCH', 'CHASER_PRIME_BUFFERS', 'CHASER_PRIME_ALLOCATORS', 'CHASER_MIP_PAGES')) {
        $previous = [Environment]::GetEnvironmentVariable($key)
        try {
            $env:LARP_MIPS_READ_POOL = $null
            [Environment]::SetEnvironmentVariable($key, $null)
            $renderer = @{}
            Set-ChaserRendererDefaults $renderer M Quality 30 0
            if ($renderer[$key] -ne '1') { throw "Missing renderer default for $key." }
            $renderer = @{}
            Set-ChaserRendererDefaults $renderer M Quality 30 2
            if ($renderer[$key] -ne '1') { throw "2x generation lost the renderer default for $key." }
            foreach ($variant in @(@('K','Quality',30,0),@('K','Quality',30,2),@('M','Balanced',30,0),@('M','Quality',60,0),@('M','Quality',30,4))) {
                $renderer = @{}
                Set-ChaserRendererDefaults $renderer @variant
                if ($renderer.Count) { throw 'Renderer defaults escaped the tested profile.' }
            }
            [Environment]::SetEnvironmentVariable($key, '0')
            $renderer = @{}
            Set-ChaserRendererDefaults $renderer M Quality 30 0
            if ($renderer.ContainsKey($key)) { throw "Lost renderer override for $key." }
            Set-ChaserRendererDefaults $renderer M Quality 30 2
            if ($renderer.ContainsKey($key)) { throw "Lost renderer override for $key at 2x." }
        } finally {
            $env:LARP_MIPS_READ_POOL = $priorReadPool
            [Environment]::SetEnvironmentVariable($key, $previous)
        }
    }
    $priorFocus = $env:LARP_DEPTH_OF_FIELD
    try {
        $env:LARP_DEPTH_OF_FIELD = $null
        $ini = "$testRoot\data\1234ABCD\settings.ini"
        @('; depth_of_field = on', 'depth_of_field = default') | Set-Content -LiteralPath $ini
        if ((Get-ChaserFocusDefault "$testRoot\data") -ne '0') { throw 'Clear focus default missing.' }
        $env:LARP_DEPTH_OF_FIELD = 'on'
        if ($null -ne (Get-ChaserFocusDefault "$testRoot\data")) { throw 'Environment focus override lost.' }
        $env:LARP_DEPTH_OF_FIELD = $null
        'depth_of_field = on' | Set-Content -LiteralPath $ini
        if ($null -ne (Get-ChaserFocusDefault "$testRoot\data")) { throw 'Saved focus override lost.' }
    } finally { $env:LARP_DEPTH_OF_FIELD = $priorFocus }
    try { & "$PSScriptRoot\chaser.ps1" Check -FidelityFrames 4110,4111; throw 'Missing frame list guard.' }
    catch { if ($_ -notmatch 'FidelityFrames requires') { throw } }
    foreach ($mode in 'DLAA','UltraQuality','Quality','Balanced') {
        if ((Get-Command "$PSScriptRoot\chaser.ps1").Parameters.Dlss.Attributes.ValidValues -notcontains $mode) {
            throw "Missing DLSS mode $mode."
        }
    }
    foreach ($options in @(@{}, @{TestProfile=$true;TestVariant='063';FrameGeneration=2},
                           @{TestProfile=$true;TestVariant='063';Fps=60})) {
        try { & "$PSScriptRoot\chaser.ps1" Play -FidelityCheck @options; throw 'Missing capture guard.' }
        catch { if ($_ -notmatch 'FidelityCheck requires') { throw } }
    }
    foreach ($options in @(@{}, @{TestProfile=$true;TestVariant='063';FrameGeneration=2},
                           @{TestProfile=$true;TestVariant='063';FidelityCheck=$true},
                           @{TestProfile=$true;TestVariant='063';Portwatch='Hardware'})) {
        try { & "$PSScriptRoot\chaser.ps1" Play -Screenshots @options; throw 'Missing manual capture guard.' }
        catch { if ($_ -notmatch 'Screenshots requires') { throw } }
    }
    foreach ($options in @(@{}, @{TestProfile=$true;TestVariant='063';Portwatch='Hardware'})) {
        try { & "$PSScriptRoot\chaser.ps1" Play -DlssPreset M @options; throw 'Missing DLSS preset guard.' }
        catch { if ($_ -notmatch 'DlssPreset requires') { throw } }
    }
    # Each call also lacks TestProfile so a regressed guard cannot start Play.
    foreach ($flag in 'CHASER_TRIAL_MODE','CHASER_TRIAL_WARM','CHASER_FLIGHT_PREFIX','CHASER_TILE_ORDER') {
        $prior = [Environment]::GetEnvironmentVariable($flag)
        try {
            [Environment]::SetEnvironmentVariable($flag,'1')
            try { & "$PSScriptRoot\chaser.ps1" Play -MemoryCheck; throw "Allowed $flag outside the lab." }
            catch { if ($_ -notmatch 'Isolated trial requires') { throw } }
        } finally { [Environment]::SetEnvironmentVariable($flag,$prior) }
    }
    foreach ($case in @(@{AdaptiveAssist=$true},@{AssistKey=('a'*32)},@{AdaptiveAssist=$true;AssistKey=('A'*32)})) {
        try { & "$PSScriptRoot\chaser.ps1" Play -MemoryCheck @case; throw 'Unexpected assist outside a compatible run.' }
        catch { if ($_ -notmatch 'AdaptiveAssist requires') { throw } }
    }
    $savedWindows = $env:CHASER_TRIAL_WINDOWS
try {
    foreach ($order in 'abba','baab') {
        $env:CHASER_TRIAL_WINDOWS = "$order@301"
        try { & "$PSScriptRoot\chaser.ps1" Play -MemoryCheck; throw "Allowed crossover outside the lab." }
        catch { if ($_ -notmatch 'Isolated trial requires') { throw } }
    }
} finally { $env:CHASER_TRIAL_WINDOWS = $savedWindows }
try { & "$PSScriptRoot\chaser.ps1" Check -DisplayTimings; throw 'Missing display guard.' }
    catch { if ($_ -notmatch 'DisplayTimings requires') { throw } }
    try { & "$PSScriptRoot\chaser.ps1" Check -FrameProbe; throw 'Missing probe guard.' }
    catch { if ($_ -notmatch 'FrameProbe requires') { throw } }
    foreach ($options in @(@{}, @{FrameCheck=$true})) {
        try { & "$PSScriptRoot\chaser.ps1" Check -FrameLinks @options; throw 'Missing frame link guard.' }
        catch { if ($_ -notmatch 'FrameLinks requires') { throw } }
    }
    try { & "$PSScriptRoot\chaser.ps1" Check -FrameCheck -DisplayTimings -FrameLinks -CameraTurn -FrameGeneration 2; throw 'Missing isolated Play guard.' }
    catch { if ($_ -notmatch 'FrameCheck requires') { throw } }
    try { & "$PSScriptRoot\chaser.ps1" Check -TurnPattern Mixed; throw 'Missing turn route guard.' }
    catch { if ($_ -notmatch 'TurnPattern requires') { throw } }
    try { & "$PSScriptRoot\chaser.ps1" Check -CameraTurn; throw 'Missing turn guard.' }
    catch { if ($_ -notmatch 'CameraTurn requires') { throw } }
    try { & "$PSScriptRoot\chaser.ps1" Check -FrameCheck -FrameProbe -CameraTurn -FrameGeneration 2; throw 'Turn allowed with FG.' }
    catch { if ($_ -notmatch 'CameraTurn requires') { throw } }
    foreach ($options in @(@{FrameGeneration=3}, @{Fps=60}, @{FidelityCheck=$true}, @{NoWarmup=$true},
            @{DlssPreset='K'}, @{RestartCycles=2}, @{StabilitySeconds=90}, @{Dlss='Balanced'}, @{GpuDiagnostics=$true})) {
        try { & "$PSScriptRoot\chaser.ps1" Play -TestProfile -TestVariant 063 -FrameCheck @options; throw 'Missing FrameCheck guard.' }
        catch { if ($_ -notmatch 'FrameCheck requires') { throw } }
    }
    foreach ($fg in '0','2') {
        $check = @{ LARP_FRAME_GENERATION=$fg; CHASER_RAMP_CACHE='0'; LARP_DLSS_PRESET='K' }
        Set-ChaserFrameCheck $check
        if ($check.LARP_FRAME_GENERATION -ne $fg -or $check.LARP_DLSS_PRESET -ne 'M' -or
            $check.LARP_RT -ne 'hardware' -or $check.LARP_REFLEX -ne 'on' -or $check.CHASER_ASYNC_DEPTH -ne 'both') {
            throw 'Unexpected FrameCheck render settings.'
        }
        foreach ($key in 'CHASER_FRAME_CHECK','CHASER_HEAP_INDEX','CHASER_RAMP_CACHE','CHASER_MIP_PAGES',
                'CHASER_PRIME_BUFFERS','CHASER_PRIME_SCRATCH','CHASER_PRIME_ALLOCATORS') {
            if ($check[$key] -ne '1') { throw "FrameCheck did not pin $key." }
        }
    }
    $priorPreset = $env:LARP_DLSS_PRESET
    try {
        $env:LARP_DLSS_PRESET = $null
        if ((Get-ChaserDlssPreset '' Quality 30 0) -ne 'M') { throw 'Main 30 FPS profile needs preset M.' }
        if ((Get-ChaserDlssPreset '' Quality 30 2) -ne 'M') { throw 'Quality 30 at 2x needs preset M.' }
        foreach ($argsToTest in @(@('Balanced',30,0), @('UltraQuality',30,0), @('DLAA',30,0), @('Quality',40,0), @('Quality',30,3), @('Quality',30,4))) {
            if ($null -ne (Get-ChaserDlssPreset '' @argsToTest)) { throw 'Unexpected preset outside the measured profile.' }
        }
        $env:LARP_DLSS_PRESET = 'J'
        if ($null -ne (Get-ChaserDlssPreset '' Quality 30 0)) { throw 'Environment preset overridden.' }
        if ($null -ne (Get-ChaserDlssPreset '' Quality 30 2)) { throw 'Environment preset overridden at 2x.' }
        if ((Get-ChaserDlssPreset k Quality 30 0) -cne 'K') { throw 'Explicit DLSS preset lost.' }
    } finally { $env:LARP_DLSS_PRESET = $priorPreset }
    foreach ($options in @(@{}, @{TestProfile=$true;TestVariant='063';Portwatch='Hardware'},
                           @{TestProfile=$true;TestVariant='063';FidelityCheck=$true})) {
        try { & "$PSScriptRoot\chaser.ps1" Play -CloseCheckSeconds 60 @options; throw 'Missing close check guard.' }
        catch { if ($_ -notmatch 'CloseCheckSeconds requires') { throw } }
    }
    foreach ($options in @(@{}, @{TestProfile=$true;TestVariant='063';Portwatch='Hardware'},
                           @{TestProfile=$true;TestVariant='063';CloseCheckSeconds=60},
                           @{TestProfile=$true;TestVariant='063';FrameGeneration=2})) {
        try { & "$PSScriptRoot\chaser.ps1" Play -StabilitySeconds 120 @options; throw 'Missing stability test guard.' }
        catch { if ($_ -notmatch 'StabilitySeconds requires') { throw } }
    }
    $single = Get-ChaserRestartPlan 1
    $all = Get-ChaserRestartPlan 8
    if ($single.Seconds -ne 515 -or $all.Seconds -ne 2860 -or $single.Steps.Count -ne 21 -or
        $all.Steps.Count -ne 147 -or $all.Frames.Count -ne 48 -or $all.Frames[-1] -ne 79205 -or
        $single.Steps[7] -ne 'f5495 press A 145' -or $all.Steps[-4] -ne 'f78556 press DOWN 115' -or
        $all.Steps[-1] -ne 'f82890 press A 2700') { throw 'Incorrect restart plan.' }
    foreach ($options in @(@{QuickStart=$true}, @{StabilitySeconds=90}, @{FidelityFrames=@(4000)})) {
        try { & "$PSScriptRoot\chaser.ps1" Check -RestartCycles 1 @options; throw 'Mixed restart inputs accepted.' }
        catch { if ($_ -notmatch 'RestartCycles sets') { throw } }
    }
    $priorInput = $env:LARP_INPUT_SCRIPT
    try {
        $env:LARP_INPUT_SCRIPT = $null
        try { & "$PSScriptRoot\chaser.ps1" Check -RestartCycles 1; throw 'Missing restart isolation guard.' }
        catch { if ($_ -notmatch 'StabilitySeconds requires') { throw } }
        $env:LARP_INPUT_SCRIPT = 'other-script.txt'
        try { & "$PSScriptRoot\chaser.ps1" Check -RestartCycles 1; throw 'Conflicting restart script accepted.' }
        catch { if ($_ -notmatch 'RestartCycles sets') { throw } }
    } finally { $env:LARP_INPUT_SCRIPT = $priorInput }
    try { & "$PSScriptRoot\chaser.ps1" Check -TraceSuspend; throw 'Missing suspend trace guard.' }
    catch { if ($_ -notmatch 'TraceSuspend requires') { throw } }
    foreach ($options in @(@{StageTimings=$true}, @{TraceHitchAfter=900})) {
        try { & "$PSScriptRoot\chaser.ps1" Check -TraceAllThreads @options; throw 'Missing all-thread trace guard.' }
        catch { if ($_ -notmatch 'TraceAllThreads requires') { throw } }
    }
    foreach ($options in @(@{}, @{StabilitySeconds=90;TraceUpdateMs=2000})) {
        try { & "$PSScriptRoot\chaser.ps1" Play -TestProfile -TestVariant 063 -TraceHitchAfter 900 @options; throw 'Missing hitch trace guard.' }
        catch { if ($_ -notmatch 'TraceHitchAfter requires') { throw } }
    }
    try { & "$PSScriptRoot\chaser.ps1" Check -ReplaySettingsFrom '20261213-000000-000-1234'; throw 'Missing settings replay guard.' }
    catch { if ($_ -notmatch 'ReplaySettingsFrom requires') { throw } }
    try { & "$PSScriptRoot\chaser.ps1" Play -TestProfile -DrivingHints -Prompts Xbox; throw 'Missing keyboard hint guard.' }
    catch { if ($_ -notmatch 'DrivingHints requires') { throw } }
    try { & "$PSScriptRoot\chaser.ps1" Check -MemoryCheck; throw 'Missing benchmark isolation guard.' }
    catch { if ($_ -notmatch 'MemoryCheck requires Chaser Play') { throw } }
    try { & "$PSScriptRoot\chaser.ps1" Check -StageTimings; throw 'Stage capture accepted outside Play.' }
    catch { if ($_ -notmatch 'StageTimings requires') { throw } }
    try { & "$PSScriptRoot\chaser.ps1" Check -TraceUpdateMs 125300; throw 'Missing update trace isolation.' }
    catch { if ($_ -notmatch 'TraceUpdateMs requires StageTimings') { throw } }
    $snapshot = @{ AvailableMBytes = 5100; CommitLimit = 32GB; CommittedBytes = 32GB - 9200MB }
    if (Get-ChaserMemoryStop $snapshot 234) { throw 'Stopped before a limit.' }
    if ((Get-ChaserMemoryStop $snapshot 235) -ne 'Time limit') { throw 'Missing benchmark deadline.' }
    if (Get-ChaserMemoryStop $snapshot 235 -LimitSeconds 1800) { throw 'Soak cut short.' }
    if ((Get-ChaserMemoryStop $snapshot 1800 -LimitSeconds 1800) -ne 'Time limit') { throw 'Missing soak deadline.' }
    if ((Get-ChaserMemoryStop $snapshot 0 -BeforeLaunch) -ne 'Low available RAM') { throw 'Launch RAM guard failed.' }
    $snapshot.AvailableMBytes = 5099
    if ((Get-ChaserMemoryStop $snapshot 110) -ne 'Low available RAM') { throw 'Runtime RAM guard failed.' }
    if ((Get-ChaserMemoryStop $snapshot 1800 -LimitSeconds 1800) -ne 'Low available RAM') { throw 'Soak masked low memory.' }
    $snapshot.AvailableMBytes = 20000
    $snapshot.CommittedBytes += 1
    if ((Get-ChaserMemoryStop $snapshot 110) -ne 'Low free commit') { throw 'Runtime commit guard failed.' }
    if ((Get-ChaserMemoryStop @{} 110) -ne 'Memory counters unavailable') { throw 'Missing counters ignored.' }
    $launch = @{ AvailableMBytes = 18500; CommitLimit = 48GB; CommittedBytes = 19GB }
    if (Get-ChaserMemoryStop $launch 0 -BeforeLaunch) { throw 'Rejected the exact launch limits.' }
    $launch.AvailableMBytes--
    if ((Get-ChaserMemoryStop $launch 0 -BeforeLaunch) -ne 'Low available RAM') { throw 'Missed launch RAM limit.' }
    $launch.AvailableMBytes++
    $launch.CommittedBytes++
    if ((Get-ChaserMemoryStop $launch 0 -BeforeLaunch) -ne 'Low free commit') { throw 'Missed launch commit limit.' }
    if (Get-ChaserMemoryStop $launch 0) { throw 'Applied launch limits during play.' }
    try { & "$PSScriptRoot\chaser.ps1" Check -StreamBudgetMiB 1792; throw 'Missing streaming guard.' }
    catch { if ($_ -notmatch 'StreamBudgetMiB requires Chaser Play') { throw } }
    foreach ($limit in @(0, 3978)) {
        try { & "$PSScriptRoot\chaser.ps1" Check -StreamBudgetMiB $limit; throw 'Invalid budget accepted.' }
        catch [System.Management.Automation.ParameterBindingException] {}
    }
    try { & "$PSScriptRoot\chaser.ps1" Play -Portwatch Off; throw 'Missing isolation guard.' }
    catch { if ($_ -notmatch 'Portwatch requires Chaser Play') { throw } }
    foreach ($options in @(@{FrameGeneration=2}, @{Dlss='Balanced'}, @{Dlss='UltraQuality'})) {
        try {
            & "$PSScriptRoot\chaser.ps1" Play -TestProfile -TestVariant 063 -Portwatch Hardware @options
            throw 'Invalid Portwatch graphics combination accepted.'
        } catch { if ($_ -notmatch 'Portwatch requires DLSS Quality') { throw } }
    }
    $null = New-Item -ItemType Directory -Path "$testRoot\logs"
    $play = "$testRoot\logs\sample-chaser-Play.log"
    $rows = foreach ($i in 1..220) {
        'pipeline: stall on draw/dispatch ms={0} kind="graphics_depth" frame=1 key="{1:x32}"' -f ($i+50), $i
    }
    $esc = [char]27
    $rows += ('pipeline: stall on draw/dispatch {1}[3mms{1}[0m{1}[2m={1}[0m999 kind="compute" frame=2 key="{0:x32}"{1}[0m' -f 1, $esc)
    $rows += 'pipeline: stall on draw/dispatch ms=563 kind="quad_mask" rts=6 made_here=true frame=3 key="{0:x32}"' -f 221
    $rows += 'pipeline: stall on draw/dispatch ms=367 kind="quad_mask" rts=6 made_here=false frame=3 key="{0:x32}"' -f 221
    $rows += 'pipeline: stall on draw/dispatch ms=9999 kind="compute" frame=2 key="broken"'
    $rows | Set-Content -LiteralPath $play
    $keys = (Get-ChaserWarmKeys $testRoot) -split ' '
    if ($keys.Count -ne 192 -or $keys[0] -ne (1).ToString('x32') -or
        $keys[1] -ne (221).ToString('x32') -or $keys[2] -ne (220).ToString('x32')) {
        throw 'Incorrect ranked warm-up list.'
    }
    if ((Get-Content "$testRoot\cache\pipelines\chaser-waits.txt")[1] -ne ('{0:x32} 563' -f 221)) {
        throw 'Quad mask warm-up must retain only the longest individual wait.'
    }
    Clear-Content -LiteralPath $play
    $env:CHASER_PREDICTIVE = 'off'
    if (((Get-ChaserWarmKeys $testRoot) -split ' ').Count -ne 64) { throw 'Incorrect control list.' }
    $env:CHASER_PREDICTIVE = '1'
    if ((Get-ChaserWarmKeys $testRoot) -ne ($keys -join ' ')) { throw 'Lost history during control run.' }
    $portable = "$testRoot\logs\20261212-120003-111-chaser-portable-Play.log"
    $other = "$testRoot\logs\20261212-120004-111-chaser-unknown-Play.log"
    $sample = 'pipeline: stall on draw/dispatch ms={0} kind="graphics_depth" frame=3 key="{1:x32}"'
    @($sample -f 1350,222; $sample -f 1230,222) | Set-Content -LiteralPath $portable
    ($sample -f 1900,223) | Set-Content -LiteralPath $other
    $extra = (Get-ChaserWarmKeys $testRoot) -split ' '
    if ($extra.Count -ne 192 -or $extra[0] -ne (222).ToString('x32') -or
        $extra[1] -ne $keys[0] -or $extra -contains (223).ToString('x32')) {
        throw 'Portable history was skipped or mixed with an unknown build.'
    }
    Clear-Content -LiteralPath $portable
    $hint = 'Chaser observer timeline us base={0:x32} key=abcd demand=-1 ready=false markov=50 frequency=60' -f 42
    $summary = 'Chaser observer resources frames=200 lost=0 hook_us=123 history_bytes=88 replay_us=9'
    $observer = @{}
    @($hint,$hint,$summary) | Set-Content -LiteralPath $play
    $second = "$testRoot\logs\second-chaser-Play.log"
    @($hint,$summary.Replace('lost=0','lost=1')) | Set-Content -LiteralPath $second
    $null = Get-ChaserWarmKeys $testRoot $observer
    if ($observer.CHASER_OBSERVER_UNUSED) { throw 'Duplicate or incomplete trace counted as new evidence.' }
    @($hint,$summary) | Set-Content -LiteralPath $second
    $rankedAgain = Get-ChaserWarmKeys $testRoot $observer
    if ($rankedAgain -ne ($extra -join ' ') -or $observer.CHASER_OBSERVER_UNUSED -ne (42).ToString('x32')) {
        throw 'Weak observer candidates and startup priorities must remain separate.'
    }
    $frequencyOnly = $hint.Replace('markov=50','markov=-1')
    @($frequencyOnly,$summary) | Set-Content -LiteralPath $second
    $null = Get-ChaserWarmKeys $testRoot $observer
    if ($observer.CHASER_OBSERVER_UNUSED -ne (42).ToString('x32')) {
        throw 'A deferred guess still proposed by frequency lost its unused history.'
    }
    @($frequencyOnly.Replace('frequency=60','frequency=-1'),$hint.Replace('demand=-1','demand=37'),$summary) |
        Set-Content -LiteralPath $second
    $null = Get-ChaserWarmKeys $testRoot $observer
    if ($observer.CHASER_OBSERVER_UNUSED) { throw 'Counted an unproposed or demanded key as unused.' }
    & {
        function Get-CimInstance { @{AvailableMBytes=16000;CommitLimit=24GB;CommittedBytes=8GB} }
        $fake = "$testRoot\predict.ps1"
        $manifest = "$testRoot\cache\pipelines\chaser-related.txt"
        @'
if ($env:LARP_STREAMLINE_DIR) { "Plugin signature message" }
if ($env:CHASER_OBSERVER -ceq '1') { throw 'Observer enabled during the offline pipeline scan.' }
$args[0] | Add-Content "$PSScriptRoot\calls.txt"
"a"*32
exit 0
'@ | Set-Content $fake
        $originalStreamline = $env:LARP_STREAMLINE_DIR
        $originalObserver = $env:CHASER_OBSERVER
        try {
            $env:LARP_STREAMLINE_DIR = 'test-plugins'
            $env:CHASER_OBSERVER = '1'
            Update-ChaserPredictions $testRoot $fake
            if ($env:LARP_STREAMLINE_DIR -ne 'test-plugins') { throw 'Streamline directory lost after predictions.' }
            if ($env:CHASER_OBSERVER -cne '1') { throw 'Observer setting lost after predictions.' }
            Update-ChaserPredictions $testRoot $fake
        } finally {
            $env:LARP_STREAMLINE_DIR = $originalStreamline
            $env:CHASER_OBSERVER = $originalObserver
        }
        if ((Get-Content $manifest) -ne ('a'*32) -or @(Get-Content "$testRoot\calls.txt").Count -ne 1) {
            throw 'Prediction list missing or scan repeated.'
        }
        '"bad"; exit 0' | Set-Content $fake
        (Get-Item $manifest).LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-1)
        try { Update-ChaserPredictions $testRoot $fake; throw 'Bad prediction accepted.' }
        catch { if ($_ -notmatch 'Invalid related') { throw } }
        if ((Get-Content $manifest) -ne ('a'*32)) { throw 'Previous prediction lost.' }
    }
    $check = Start-Process -FilePath "$env:SystemRoot\System32\where.exe" -ArgumentList 'where.exe' -RedirectStandardOutput "$testRoot\io.txt" -PassThru -WindowStyle Hidden
    $check.WaitForExit()
    $bytes = Get-ChaserProcessWrites $check
    if ($bytes -lt 1 -or $bytes -lt (Get-Item -LiteralPath "$testRoot\io.txt").Length) { throw 'Final process writes unavailable.' }
    'Chaser settings, warm-up, final I/O and profile guards passed.'
} finally {
    $env:CHASER_PREDICTIVE = $originalPredictive
    if ((Test-Path -LiteralPath $testRoot) -and (Resolve-Path -LiteralPath $testRoot).Path -eq $testRoot -and
        (Split-Path $testRoot -Parent) -eq $temp.TrimEnd('\') -and (Split-Path $testRoot -Leaf) -like 'Chaser-check-*') {
        Remove-Item -LiteralPath $testRoot -Force -Recurse
    }
}
