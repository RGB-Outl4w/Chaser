function Get-ChaserDlssPreset([string]$Requested, [string]$Quality, [int]$Cap, [int]$Generation) {
    if ($Requested) { return $Requested.ToUpperInvariant() }
    if (!$env:LARP_DLSS_PRESET -and (Test-ChaserMainPreset M $Quality $Cap $Generation)) {
        return 'M'
    }
}

function Test-ChaserMainPreset([string]$Preset, [string]$Quality, [int]$Cap, [int]$Generation) {
    return $Preset -eq 'M' -and $Quality -eq 'Quality' -and $Cap -eq 30 -and $Generation -in 0,2
}

function Get-ChaserRampDefault([string]$Preset, [string]$Quality, [int]$Cap, [int]$Generation) {
    if (!$env:CHASER_RAMP_CACHE -and (Test-ChaserMainPreset $Preset $Quality $Cap $Generation)) { return '1' }
}

function Get-ChaserHeapIndexDefault([string]$Preset, [string]$Quality, [int]$Cap, [int]$Generation) {
    if (!$env:CHASER_HEAP_INDEX -and (Test-ChaserMainPreset $Preset $Quality $Cap $Generation)) { return '1' }
}

function Set-ChaserRendererDefaults([hashtable]$Settings, [string]$Preset, [string]$Quality, [int]$Cap, [int]$Generation) {
    if (!(Test-ChaserMainPreset $Preset $Quality $Cap $Generation)) { return }
    foreach ($key in @('CHASER_PRIME_SCRATCH', 'CHASER_PRIME_BUFFERS', 'CHASER_PRIME_ALLOCATORS', 'CHASER_MIP_PAGES')) {
        if ($key -eq 'CHASER_MIP_PAGES' -and $env:LARP_MIPS_READ_POOL -match '^\s*(0|off)\s*$') { continue }
        if (![Environment]::GetEnvironmentVariable($key)) { $Settings[$key] = '1' }
    }
}

function Set-ChaserFrameCheck([hashtable]$Settings) {
    # Process-local controls for matched native and DLSS-G sessions.
    $Settings.LARP_DLSS_PRESET = 'M'
    $Settings.LARP_RT = 'hardware'
    $Settings.LARP_RR = 'off'
    $Settings.LARP_REFLEX = 'on'
    $Settings.LARP_VSYNC = '0'
    $Settings.LARP_MFG_UNLOCKER = $null
    $Settings.LARP_DLSS_INT8 = $null
    $Settings.CHASER_ASYNC_DEPTH = 'both'
    foreach ($key in 'LARP_XESS_FG','CHASER_TRANSFERS','CHASER_TRY_MIP_TRIM','CHASER_OBSERVER') {
        $Settings[$key] = '0'
    }
    foreach ($key in 'CHASER_FRAME_CHECK','CHASER_RAMP_CACHE','CHASER_HEAP_INDEX','CHASER_PRIME_SCRATCH',
        'CHASER_PRIME_BUFFERS','CHASER_PRIME_ALLOCATORS','CHASER_MIP_PAGES') {
        $Settings[$key] = '1'
    }
}

function Get-ChaserFocusDefault([string]$Data) {
    # Leave explicit environment and title preferences to the settings loader.
    if ($env:LARP_DEPTH_OF_FIELD) { return }
    foreach ($title in Get-ChildItem -LiteralPath $Data -Directory -ErrorAction SilentlyContinue) {
        if ($title.Name -notmatch '^[0-9a-f]{8}$') { continue }
        $ini = Join-Path $title.FullName 'settings.ini'
        if ((Test-Path -LiteralPath $ini -PathType Leaf) -and
            (Select-String -LiteralPath $ini -Pattern '^\s*depth_of_field\s*=\s*(on|off|1|0|true|false)\b' -Quiet)) { return }
    }
    return '0'
}

function Get-ChaserMemoryStop($Memory, [int]$Elapsed, [switch]$BeforeLaunch, [int]$LimitSeconds = 235) {
    if ($null -eq $Memory.AvailableMBytes -or !$Memory.CommitLimit -or $null -eq $Memory.CommittedBytes) {
        return 'Memory counters unavailable'
    }
    $ramLimit = if ($BeforeLaunch) { 18500 } else { 5100 }
    $commitLimit = if ($BeforeLaunch) { 29GB } else { 9200MB }
    if ($Memory.AvailableMBytes -lt $ramLimit) { return 'Low available RAM' }
    if (($Memory.CommitLimit - $Memory.CommittedBytes) -lt $commitLimit) { return 'Low free commit' }
    if ($Elapsed -ge $LimitSeconds) { return 'Time limit' }
}

function Get-ChaserProcessWrites([System.Diagnostics.Process]$Process) {
    # Query the original process handle after exit. A PID lookup can miss
    # shutdown writes or find another process that reused the ID.
    if (!('Chaser.ProcessIO' -as [type])) {
        Add-Type -Namespace Chaser -Name ProcessIO -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll")]
private static extern bool GetProcessIoCounters(System.Runtime.InteropServices.SafeHandle process,
    [System.Runtime.InteropServices.Out] ulong[] counters);

public static ulong? Written(System.Runtime.InteropServices.SafeHandle process) {
    // IO_COUNTERS contains three operation counts, then read/write/other bytes.
    var counters = new ulong[6];
    if (!GetProcessIoCounters(process, counters)) return null;
    return counters[4];
}
'@
    }
    return [Chaser.ProcessIO]::Written($Process.SafeHandle)
}

# Timed for the local opening mission at 30 FPS. Each cycle selects the
# checkpoint twice, then the mission. Captures bracket the three confirmations.
function Get-ChaserRestartPlan([ValidateRange(1,8)][int]$Cycles) {
    $steps = @(
        'f150 press A 220'
        'f900 press A 2800'
        'f4450 press A 2800'
        for ($i = 0; $i -lt $Cycles; $i++) {
            $start = $i * 10000
            "f$($start + 5115) trigger r 0.85"
            "f$($start + 5280) trigger r 0"
            "f$($start + 5350) press MENU 160"
            "f$($start + 5422) press RIGHT 120"
            "f$($start + 5495) press A 145"
            "f$($start + 6045) trigger r 0.85"
            "f$($start + 6210) trigger r 0"
            "f$($start + 6850) press MENU 160"
            "f$($start + 6922) press RIGHT 120"
            "f$($start + 6995) press A 145"
            "f$($start + 7560) trigger r 0.85"
            "f$($start + 7725) trigger r 0"
            "f$($start + 8450) press MENU 160"
            "f$($start + 8522) press RIGHT 120"
            "f$($start + 8556) press DOWN 115"
            "f$($start + 8595) press A 145"
            "f$($start + 9320) press A 2800"
            "f$($start + 12890) press A 2700"
        }
    )
    $frames = @(for ($i = 0; $i -lt $Cycles; $i++) {
        foreach ($offset in 5468,5915,6970,7530,8586,9205) { $i * 10000 + $offset }
    })
    return @{ Steps = $steps; Frames = $frames; Seconds = 180 + 335 * $Cycles }
}

# Take two snapshots per test. Whole-drive writes include all applications.
function Get-ChaserStorageSample([string]$Root) {
    $sample = @{ utc = [DateTime]::UtcNow.ToString('o') }
    foreach ($file in 'data.bin','index.bin') {
        $path = Join-Path $Root "cache\dstorage\$file"
        $sample[$file] = if (Test-Path -LiteralPath $path) { (Get-Item -LiteralPath $path).Length } else { 0 }
    }
    foreach ($drive in Get-CimInstance Win32_PerfRawData_PerfDisk_PhysicalDisk -ErrorAction SilentlyContinue) {
        if ($drive.Name -match '^\d+ ' -and $null -ne $drive.DiskWriteBytesPersec) {
            $sample["disk $($drive.Name)"] = $drive.DiskWriteBytesPersec
        }
    }
    $memory = Get-CimInstance Win32_PerfRawData_PerfOS_Memory -ErrorAction SilentlyContinue
    if ($null -ne $memory.PagesOutputPersec) { $sample.pagesOut = $memory.PagesOutputPersec }
    return $sample
}

# Keep the checkpoint in test\data intact. Only the title's settings
# container can advance, using the same version layout as xgamesave.rs.
function New-ChaserTestData([string]$Root) {
    $data = Join-Path $Root 'data'
    if (Get-Process chaser -ErrorAction SilentlyContinue) { throw 'Close Chaser before copying test data.' }
    if (!(Test-Path -LiteralPath $data -PathType Container)) { throw 'Set up the test profile first.' }
    if (((Get-Item -LiteralPath $data).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $data -Force -Recurse -Attributes ReparsePoint)) { throw 'Unexpected link in test data.' }
    $session = Join-Path $Root "runs\$(Get-Date -Format yyyyMMdd-HHmmss-fff)-$PID"
    New-Item -ItemType Directory -Path $session | Out-Null
    Copy-Item -LiteralPath $data -Destination "$session\data" -Recurse -Force
    Write-Host "Isolated progress in $session\data"
    return "$session\data"
}

function Test-ChaserSettingsVersion([string]$Directory) {
    # xgamesave.rs writes four length-prefixed UTF-8 strings for this
    # container (name, display name, two blob names). Reject torn versions.
    foreach ($file in 'manifest','0','1') {
        if (!(Test-Path -LiteralPath "$Directory\$file" -PathType Leaf)) { return $false }
    }
    $bytes = [IO.File]::ReadAllBytes("$Directory\manifest")
    $utf8 = [Text.UTF8Encoding]::new($false, $true)
    $offset = 0
    $names = @()
    for ($i = 0; $i -lt 4; $i++) {
        if ($bytes.Length - $offset -lt 4) { return $false }
        $size = [BitConverter]::ToUInt32($bytes, $offset)
        $offset += 4
        if ($size -gt ($bytes.Length - $offset)) { return $false }
        try { $names += $utf8.GetString($bytes, $offset, $size) }
        catch [Text.DecoderFallbackException] { return $false }
        $offset += $size
    }
    return ($offset -eq $bytes.Length -and $names[0] -ceq 'SettingsProfileSettings' -and
        $names[2] -and $names[3] -and $names[2] -cne $names[3])
}

function Save-ChaserTestSettings([string]$Data, [string]$SessionData) {
    if ((Get-ChildItem -LiteralPath $SessionData,$Data -Force -Recurse -Attributes ReparsePoint)) {
        throw 'Unexpected link in test data. Leaving settings in the session.'
    }
    foreach ($folder in Get-ChildItem -LiteralPath $SessionData -Directory -Recurse -Filter 'SettingsProfileSettings~*') {
        $relative = $folder.FullName.Substring($SessionData.Length + 1)
        if ($relative -notmatch '^[a-f0-9]{8}\\saves\\[a-f0-9]{16}\\[a-f0-9-]{36}\\SettingsProfileSettings~[a-f0-9]{16}$') { continue }
        $latest = Get-ChildItem -LiteralPath $folder.FullName -Directory |
            Where-Object Name -Match '^v[1-9][0-9]*$' | Sort-Object { [uint64]$_.Name.Substring(1) } -Descending | Select-Object -First 1
        if (!$latest) { continue }
        $dest = Join-Path $Data $relative
        if (Test-Path -LiteralPath $dest) {
            $number = [uint64]$latest.Name.Substring(1)
            if (Get-ChildItem -LiteralPath $dest -Directory |
                Where-Object { $_.Name -match '^v[1-9][0-9]*$' -and [uint64]$_.Name.Substring(1) -ge $number }) { continue }
        }
        # A committed version has a manifest and both settings blobs. Never
        # copy Player, mission saves, telemetry or partial .new versions.
        if (!(Test-ChaserSettingsVersion $latest.FullName)) { continue }
        New-Item -ItemType Directory -Path $dest -Force | Out-Null
        $stage = Join-Path $dest ".$PID-$($latest.Name).tmp"
        if (Test-Path -LiteralPath $stage) { throw 'Test settings staging directory is busy.' }
        Copy-Item -LiteralPath $latest.FullName -Destination $stage -Recurse
        [IO.Directory]::Move($stage, "$dest\$($latest.Name)")
        Write-Host "Saved test settings $($latest.Name)"
    }
}
