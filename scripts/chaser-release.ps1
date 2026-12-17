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

# Only the fixed production DLLs and accompanying notices enter the ZIP.
# Archives, developer tools, user settings and installer plugins stay out.
function Copy-ChaserComponents {
    param([string]$Directory, [string]$Folder)
    $pins = [ordered]@{
        'Streamline\3rd-party-licenses.md' = 'CB251639994465F31D2178C16ACEDF1FF4F9CEF1C370A09782ED36D4C86C1DCA'
        'Streamline\license.txt' = '7B6F23E7D6F3AD6292F9308D2B42CDC3D82AE4E9B2ABB55F230279D83BEDD43D'
        'Streamline\nvngx_dlss.license.txt' = '3027F23CA5A46DD9CB8183FBD522983A86F64D7DAAC5982912BF9F214671F294'
        'Streamline\nvngx_dlssg.dll' = '8D59D49B36410DD6B62FEF2503A5871D347415BD85D943FA0848563A95DD50C7'
        'Streamline\reflex.license.txt' = 'EBF83C07FB3B2939908C3795D887AFDE3161C89A28BA391724EFC784CE1BDABE'
        'Streamline\sl.common.dll' = '38EEA3B4209AFC455636EA372B5933D65FCC13BECEC6C84D101DCFC4D8648F75'
        'Streamline\sl.dlss_g.dll' = '3ED9538DF724993BEA8A050195A6A78B9C8C8A566D5B05ADE477AAB3C390E90F'
        'Streamline\sl.interposer.dll' = 'B1D7395AEBD7B9722841D64DCF7433680020B6A8E421F851C16D5BA0C2182EDF'
        'Streamline\sl.pcl.dll' = '5698C38E722318681F215C9FE68E45B9BEDD51378ACC699D8EEE26E961E57770'
        'Streamline\sl.reflex.dll' = '443577E869352436FF7EC8F4D9C90418D3E95368436CE219261E0F4F07A38122'
        'FSR\amd_fidelityfx_framegeneration_dx12.dll' = 'E6843252F58B0341A0D80F6A20BC0D840643EE95BC48C22CAC08745344577BB6'
        'FSR\amd_fidelityfx_loader_dx12.dll' = 'E2191D3C0828BE45EB8AFFD4E3EC0378F2293ADC345B772A7170EDCF3B021ECB'
        'FSR\amd_fidelityfx_upscaler_dx12.dll' = 'AAD4FCCCCB29084A655F9A4F9F613BD22C8C03FB4A0F8840148CC6543B4CCACE'
        'FSR\LICENSE.md' = '32357259B965D6A8001E9E508BA60EDA6034027C5923A7D226FFBAFF813C2BFB'
        'XeSS\libxell.dll' = 'D2030DCD694FDA8F2EC7E044B13E6DB8F0B56D4BA9113A5EFAD334E3F3DED8C7'
        'XeSS\libxess_fg.dll' = 'EC5E0C65E075570C6EDE72618BB666D0BE0C2E10B2EA9762C0FE8CB8E375AB27'
        'XeSS\LICENSE.txt' = '784BE42C39A4A4D03CF85D88E15E59D75828FCA773CE45B8DBFFFBD7EAF208DF'
        'OptiScaler\FTL.TXT' = '08C135755DD589039470F1FDBB400DAAABAAA50D0B366D19CEBFF4D22986BAA1'
        'OptiScaler\LICENSE' = '3972DC9744F6499F0F9B2DBF76696F2AE7AD8AF9B23DDE66D6AF86C9DFB36986'
        'OptiScaler\OptiScaler.dll' = 'E2300905B2B7E6E14C8C4B02C0C555C4582FAFC92A2E36E117CE027B7E259D59'
    }
    foreach ($item in $pins.GetEnumerator()) {
        $from = Join-Path $Directory $item.Key
        $name = 'Components\' + $item.Key
        $to = Join-Path $Folder $name
        if ((Get-Item -LiteralPath $from).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link $name" }
        $null = New-Item -ItemType Directory -Force -Path (Split-Path $to)
        Copy-Item -LiteralPath $from -Destination $to
        if ((Get-FileHash -LiteralPath $to -Algorithm SHA256).Hash -ne $item.Value) { throw "Component mismatch $name" }
        $name
    }
    $notice = 'Components\OptiScaler\SOURCE.txt'
    Copy-Item -LiteralPath "$Folder\NOTICES.txt" -Destination (Join-Path $Folder $notice)
    $notice
}

function Write-ChaserPlayerZip {
    param([string]$Folder, [string[]]$EngineInventory, [string]$ComponentDirectory)
    $files = @('Chaser.exe','README.en.md','README.ru.md','LICENSE.txt','NOTICES.txt','Languages\en.ini','Languages\ru.ini')
    foreach ($row in $EngineInventory) {
        $parts = $row.Split('|')
        $name = 'Engine\' + $parts[1]
        if ((Get-FileHash -LiteralPath (Join-Path $Folder $name)).Hash -ne $parts[2]) { throw "Engine changed before packaging $name" }
        $files += $name
    }
    if ($ComponentDirectory) {
        $files += @(Copy-ChaserComponents -Directory $ComponentDirectory -Folder $Folder)
    }
    $actual = @(Get-ChildItem -LiteralPath $Folder -Force -Recurse -File |
        ForEach-Object { $_.FullName.Substring($Folder.Length + 1) })
    if ((Compare-Object $actual $files)) { throw 'Unexpected player folder contents.' }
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
