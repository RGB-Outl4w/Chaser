# Windows-only presentation. The renderer owns the work and its deadline.
function New-ChaserSplash([string]$IconPath) {
    Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
    $window = [Windows.Markup.XamlReader]::Parse(@'
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        Title="Chaser" Width="740" Height="480" WindowStartupLocation="CenterScreen"
        WindowStyle="None" ResizeMode="NoResize" ShowActivated="False"
        Background="#1B2032" FontFamily="Segoe UI" UseLayoutRounding="True">
    <Grid Background="#1B2032">
        <StackPanel HorizontalAlignment="Center" VerticalAlignment="Center">
            <Viewbox Height="190" Width="190">
                <Canvas Name="Carton" Width="200" Height="200"/>
            </Viewbox>
            <TextBlock Text="Chaser" Foreground="#FFF1D6" FontSize="46" FontWeight="Bold"
                       TextAlignment="Center" Margin="0,0,0,38"/>
            <Grid Width="318" Height="6">
                <Border Background="#373F56" CornerRadius="3"/>
                <Border Name="Fill" Background="#FFAB3D" CornerRadius="3"
                        HorizontalAlignment="Left" Width="0"/>
            </Grid>
            <Grid Width="318" Margin="0,13,0,0">
                <TextBlock Name="Stage" Text="Starting Chaser" Foreground="#E0E2EC" FontSize="15"/>
                <TextBlock Name="Count" Foreground="#FFCA77" FontSize="15"
                           Typography.NumeralAlignment="Tabular" HorizontalAlignment="Right"/>
            </Grid>
        </StackPanel>
    </Grid>
</Window>
'@)
    # This SVG uses only filled paths, whose geometry WPF reads directly.
    [xml]$art = Get-Content -LiteralPath "$PSScriptRoot\chaser-juice.svg" -Raw
    $canvas = $window.FindName('Carton')
    $brush = [Windows.Media.BrushConverter]::new()
    foreach ($node in $art.svg.path) {
        $path = [Windows.Shapes.Path]::new()
        $path.Data = [Windows.Media.Geometry]::Parse($node.d)
        $path.Fill = $brush.ConvertFromString($node.fill)
        $null = $canvas.Children.Add($path)
    }
    if ($IconPath -and (Test-Path -LiteralPath $IconPath)) {
        $window.Icon = [Windows.Media.Imaging.BitmapFrame]::Create([uri]$IconPath)
    }
    return $window
}

function Set-ChaserSplash($Window, [string]$Stage, [int]$Done, [int]$Total) {
    $count = ''
    switch ($Stage) {
        'index'  { $label = 'Reading shader cache'; $fraction = 0.08 }
        'device' { $label = 'Preparing graphics device'; $fraction = 0.22 }
        { $_ -in 'priority', 'warm' } {
            $label = if ($Stage -eq 'priority') { 'Preparing shaders from slow frames' } else { 'Warming up shaders' }
            $count = "$Done / $Total"
            $fraction = 0.32 + 0.68 * ($Done / [math]::Max(1, $Total))
        }
        default { return }
    }
    $Window.FindName('Stage').Text = $label
    $Window.FindName('Count').Text = $count
    $Window.FindName('Fill').Width = 318 * $fraction
}

function Wait-ChaserSplash($Window, $Process, $Log) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $reader = [IO.StreamReader]::new([IO.File]::Open($Log, 'Open', 'Read', 'ReadWrite'))
    try {
        while ($Window.IsVisible -and !$Process.HasExited -and $timer.Elapsed.TotalSeconds -lt 15) {
            while ($null -ne ($line = $reader.ReadLine())) {
                if ($line.Contains('Chaser startup finished')) { return }
                if ($line -match 'Chaser startup stage="(\w+)" done=(\d+) total=(\d+)') {
                    Set-ChaserSplash $Window $Matches[1] $Matches[2] $Matches[3]
                }
            }
            $Window.Dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::Background)
            Start-Sleep -Milliseconds 40
        }
    } finally {
        $reader.Dispose()
    }
}
