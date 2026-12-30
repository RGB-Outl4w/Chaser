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
