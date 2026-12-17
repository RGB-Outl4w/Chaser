# Packaging only. Keep the two archives separate. The binary archive never
# receives a checkout, game input, test fixture, profile or replacement blob.
function Write-ChaserNotices {
    param([string]$Root, [string]$Destination)
    $utf8 = New-Object Text.UTF8Encoding($false)
    $text = New-Object Text.StringBuilder
    $null = $text.AppendLine([IO.File]::ReadAllText("$Root\chaser-launcher\NOTICES.txt"))
    $credits = [IO.File]::ReadAllText("$Root\README.md")
    if ($credits.Contains('## License and credits')) {
        $section = [regex]::Split($credits,'(?m)^## License and credits\s*$')[1]
        $null = $text.AppendLine([regex]::Split($section,'(?m)^## ')[0].Trim())
    }
    foreach ($file in 'crates\larp-ultrawide\CREDITS.txt','crates\larp-gpu\d3d12ma\LICENSE.txt',
        'crates\larp-gpu\d3d12ma\NOTICES.txt','third-party\libdeflate-1.27\COPYING','third-party\opus-1.5.2\COPYING') {
        $null = $text.AppendLine().AppendLine($file).AppendLine([IO.File]::ReadAllText("$Root\$file"))
    }
    $metadata = & cargo metadata --manifest-path "$Root\Cargo.toml" --locked --offline --format-version 1 --filter-platform x86_64-pc-windows-msvc --features larp/chaser-portable
    if ($LASTEXITCODE) {throw 'Cannot determine locked dependency notices.'}
    $list = ($metadata | ConvertFrom-Json).packages | Where-Object source | Sort-Object name,version
    foreach ($package in $list) {
        $folder = Split-Path $package.manifest_path
        $null = $text.AppendLine().AppendLine("$($package.name) $($package.version)  $($package.license)")
        $files = @(Get-ChildItem -LiteralPath $folder -File | Where-Object Name -Match '^(LICEN[CS]E|COPYING|NOTICE|COPYRIGHT|UNLICENSE)' | Sort-Object Name)
        if ($package.name -eq 'iced-x86' -and !$files.Count) {
            # The Rust crate has SPDX and copyright headers instead of a LICENSE file.
            $notice = (Get-Content -LiteralPath "$folder\src\lib.rs" -TotalCount 2)[1]
            if ($package.license -ne 'MIT' -or $notice -notmatch 'Copyright.+iced project') { throw 'Check iced-x86 notices.' }
            $license = [IO.File]::ReadAllText("$Root\third-party\libdeflate-1.27\COPYING")
            $null = $text.AppendLine($notice.TrimStart('/',' ')).AppendLine($license.Substring($license.IndexOf('Permission is hereby')))
        } elseif (!$files.Count) { throw "Review notices for $($package.name)" }
        foreach ($file in $files) { $null = $text.AppendLine([IO.File]::ReadAllText($file.FullName)) }
    }
    [IO.File]::WriteAllText($Destination,$text.ToString(),$utf8)
}

function Write-ChaserPlayerZip {
    param([string]$Folder, [string[]]$EngineInventory)
    $files = @('Chaser.exe','README.en.md','README.ru.md','LICENSE.txt','NOTICES.txt','Languages\en.ini','Languages\ru.ini')
    foreach ($row in $EngineInventory) {
        $parts = $row.Split('|')
        $name = 'Engine\' + $parts[1]
        if ((Get-FileHash -LiteralPath (Join-Path $Folder $name)).Hash -ne $parts[2]) { throw "Engine changed before packaging $name" }
        $files += $name
    }
    $actual = @(Get-ChildItem -LiteralPath $Folder -Force -Recurse -File |
        ForEach-Object { $_.FullName.Substring($Folder.Length + 1) })
    if ($files.Count -ne 15 -or (Compare-Object $actual $files)) { throw 'Unexpected player folder contents.' }
    $prefix = Split-Path $Folder -Leaf
    $zip = [IO.Compression.ZipFile]::Open("$Folder.zip",[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $files) {
            $from = Get-Item -LiteralPath (Join-Path $Folder $name)
            if (($from.Attributes -band [IO.FileAttributes]::ReparsePoint) -or !$from.Length) { throw "Invalid release file $name" }
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$from.FullName,"$prefix/" + $name.Replace('\','/'))
        }
    } finally { $zip.Dispose() }
}

function Write-ChaserSourceZip {
    param([string]$Root, [string]$Zip, [string[]]$Inventory)
    $members = @('.larp-root','.cargo\config.toml','Cargo.toml','Cargo.lock','rust-toolchain.toml','rustfmt.toml','LICENSE',
        'scripts\build-chaser-launcher.ps1','scripts\chaser-release.ps1','scripts\get-runtimes.ps1',
        'scripts\chaser-hybrid.ini','scripts\chaser-rdr2.ini','scripts\chaser-standard.ini','scripts\chaser-pc.ini')
    $sets = [ordered]@{
        'apps\larp' = '(\.(rs|toml)$|\\chaser\.ico$)'
        'crates' = '(\.(rs|toml|cpp|h)$|\\(bcpack-tables\.bin|CREDITS\.txt|UPSTREAM-CHANGELOG\.md)|\\d3d12ma\\(LICENSE|NOTICES)\.txt|\\early_pipelines\\b99f876b74d4a77f\.txt)$'
        'third-party' = '(\.(c|h|mk)$|\\(COPYING|README|LICENSE|AUTHORS)$)'
        'chaser-launcher' = '(\.(cs|xaml|manifest)$|\\(BUILD\.md|OptiScaler\.ini|NOTICES\.txt|README\.(en|ru)\.md)|\\assets\\valley\.png|\\locales\\(ru|en)\.ini)$'
        'shaders\chaser-bindings' = '\.compute\.(cbvs|srvs|tsrvs|tuavs)$'
    }
    foreach ($pair in $sets.GetEnumerator()) {
        $members += @(Get-ChildItem -LiteralPath (Join-Path $Root $pair.Key) -Recurse -File |
            Where-Object { $_.FullName -match $pair.Value -and $_.FullName -notmatch '\\(target|obj|bin|User|Storage|cache|logs|captures)\\' } |
            ForEach-Object { $_.FullName.Substring($Root.Length + 1) })
    }
    $bundle = [IO.Compression.ZipFile]::Open($Zip,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($member in $members | Sort-Object -Unique) {
            $from = Join-Path $Root $member
            if ((Get-Item -LiteralPath $from).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link $member" }
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($bundle,$from,"Chaser-source/" + $member.Replace('\','/'))
        }
        $credits = [IO.File]::ReadAllText("$Root\README.md")
        $section = [regex]::Split($credits,'(?m)^## License and credits\s*$')[1]
        $credits = [regex]::Split($section,'(?m)^## ')[0].Trim()
        $readme = [IO.File]::ReadAllText("$Root\chaser-launcher\BUILD.md")+"`r`n`r`n## License and credits`r`n`r`n"+$credits
        $extra = @{ 'README.md'=$readme; 'chaser-launcher/external.inventory'=($Inventory -join [Environment]::NewLine) }
        foreach ($key in $extra.Keys) {
            $entry = $bundle.CreateEntry("Chaser-source/"+$key)
            $writer = New-Object IO.StreamWriter($entry.Open(),(New-Object Text.UTF8Encoding($false)))
            try { $writer.WriteLine($extra[$key]) } finally { $writer.Dispose() }
        }
    } finally { $bundle.Dispose() }
}
