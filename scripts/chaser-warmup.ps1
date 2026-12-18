function Get-ChaserWarmKeys([string]$ProfileRoot, [hashtable]$ObserverSettings) {
    # Keep only the longest wait per key. A stall can have many waiters.
    # Carry the bounded list forward even after the slow waits disappear.
    $history = Join-Path $ProfileRoot 'cache\pipelines\chaser-waits.txt'
    $worst = @{}
    $unused = @{}
    $old = @()
    if (Test-Path -LiteralPath $history -PathType Leaf) {
        $old = @(Get-Content -LiteralPath $history -TotalCount 192)
        foreach ($row in $old) {
            if ($row -cmatch '^([a-f0-9]{32}) (\d{2,10})$' -and [int64]$Matches[2] -ge 50) {
                $worst[$Matches[1]] = [int64]$Matches[2]
            }
        }
    }
    # Both development hosts can use this isolated cache. Collect at most
    # eight sessions across the two exact names, including -Portable runs.
    $recent = Get-ChildItem -LiteralPath "$ProfileRoot\logs" -Filter '*-Play.log' -File |
        Where-Object { $_.Name -cmatch '-chaser(?:-portable)?-Play\.log\z' } |
        Sort-Object Name -Descending | Select-Object -First 8
    foreach ($previous in $recent) {
        try {
            $misses = @{}
            $complete = $false
            foreach ($line in [IO.File]::ReadLines($previous.FullName)) {
                # Windows PowerShell can preserve ANSI styling around field names and equals signs.
                if ($line.IndexOf([char]27) -ge 0) { $line = $line -replace '\x1b\[[0-9;]*m', '' }
                if ($null -ne $ObserverSettings -and $line.Contains('Chaser observer ')) {
                    # Frequency can still propose a deferred guess. Each policy has 32 slots.
                    if ($misses.Count -lt 64 -and $line -cmatch 'Chaser observer timeline us base=([a-f0-9]{32}) .* demand=-1 .* (?:markov|frequency)=\d+(?:\s|$)') {
                        $misses[$Matches[1]] = $true
                    } elseif ($line -cmatch 'Chaser observer resources .* lost=0 .* history_bytes=[1-9]\d* ') {
                        $complete = $true
                    }
                }
                if ($line -cmatch 'pipeline: stall on draw/dispatch ms=(\d{2,10}) kind="(?:compute|graphics_depth|graphics_no_depth|quad_mask|bake)" .*?\bkey="([a-f0-9]{32})"\s*$') {
                    $ms = [int64]$Matches[1]
                    $key = $Matches[2]
                    if ($ms -ge 50 -and $ms -gt $worst[$key]) { $worst[$key] = $ms }
                }
            }
            if ($complete) {
                foreach ($base in $misses.Keys) { $unused[$base] = 1 + [int]$unused[$base] }
            }
        } catch [IO.IOException], [UnauthorizedAccessException] {
            Write-Verbose "Skipping a busy or unavailable play log $($previous.Name)."
        }
    }
    if ($null -ne $ObserverSettings) {
        # Only weak sibling guesses can be deferred. Keep this list out of the warm-up queue.
        $ObserverSettings.CHASER_OBSERVER_UNUSED = ($unused.Keys | Where-Object { $unused[$_] -ge 2 } |
            Sort-Object | Select-Object -First 32) -join ' '
    }
    $ranked = @($worst.GetEnumerator() | Sort-Object Value,Key -Descending | Select-Object -First 192)
    $rows = @($ranked | ForEach-Object { "$($_.Key) $($_.Value)" })
    if ($rows.Count -and ($rows -join ',') -ne ($old -join ',')) {
        try {
            New-Item -ItemType Directory -Force (Split-Path $history) | Out-Null
            $rows | Set-Content -LiteralPath "$history.$PID.tmp" -Encoding ASCII
            Move-Item -LiteralPath "$history.$PID.tmp" -Destination $history -Force
        } catch { Write-Warning "Could not save pipeline timings. $($_.Exception.Message)" }
    }
    if ($env:CHASER_PREDICTIVE -match "^\s*(0|off)\s*$") { $ranked = $ranked | Select-Object -First 64 }
    ($ranked | ForEach-Object { $_.Key }) -join ' '
}

# Match shader families only after play. Keep the index scan out of launch.
function Update-ChaserPredictions([string]$ProfileRoot, [string]$Executable) {
    $directory = Join-Path $ProfileRoot 'cache\pipelines'
    $history = Get-Item -LiteralPath "$directory\chaser-waits.txt" -ErrorAction SilentlyContinue
    if (!$history -or $env:CHASER_PREDICTIVE -match '^\s*(0|off)\s*$') { return }
    $path = Join-Path $directory 'chaser-related.txt'
    $prior = Get-Item -LiteralPath $path -ErrorAction SilentlyContinue
    if ($prior -and $prior.LastWriteTimeUtc -ge $history.LastWriteTimeUtc -and
        $prior.LastWriteTimeUtc -ge (Get-Item -LiteralPath $Executable).LastWriteTimeUtc) { return }
    $memory = Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory
    if ($memory.AvailableMBytes -lt 8192 -or ($memory.CommitLimit - $memory.CommittedBytes) -lt 8GB) { return }
    # The offline scan has no swap chain. Loading the optional Streamline
    # plugins here adds signature notices to the key-only stdout stream.
    # It also has no draws for the observer to learn from.
    $streamline = $env:LARP_STREAMLINE_DIR
    $observer = $env:CHASER_OBSERVER
    try {
        $env:LARP_STREAMLINE_DIR = $null
        $env:CHASER_OBSERVER = $null
        $keys = @(& $Executable related-pipelines $directory)
    } finally {
        $env:LARP_STREAMLINE_DIR = $streamline
        $env:CHASER_OBSERVER = $observer
    }
    if ($LASTEXITCODE -ne 0 -or $keys.Count -gt 64 -or @($keys -cnotmatch '^[a-f0-9]{32}$').Count) {
        throw 'Invalid related pipeline list.'
    }
    [IO.File]::WriteAllLines("$path.$PID.tmp", [string[]]$keys, [Text.Encoding]::ASCII)
    Move-Item -LiteralPath "$path.$PID.tmp" -Destination $path -Force
}
