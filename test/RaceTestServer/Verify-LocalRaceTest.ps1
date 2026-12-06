[CmdletBinding()]
param([switch]$SkipBuild, [switch]$RestoreOnly)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$base = Join-Path $repo '.test/Phase65'
$deployed = Join-Path $base 'LiveSplit'
& (Join-Path $PSScriptRoot 'Start-LocalRaceTest.ps1') -SkipBuild:$SkipBuild -PrepareOnly -NoBrowser
$project = Join-Path $repo 'test/Phase2Verification/Phase2Verification.csproj'
$runner = Join-Path (Split-Path $project) 'bin/LocalRaceTest/net481/Phase2Verification.exe'
if (!$SkipBuild) {
    $sdk = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
    $arguments = @()
    if (Test-Path -LiteralPath $sdk) {
        $arguments += "-p:TargetPlatformSdkPath=$sdk/", '-p:TargetPlatformDisplayName=Windows'
    }
    dotnet build $project -c LocalRaceTest @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Verification build failed.' }
}

$workspace = Join-Path $base ('Verification-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $workspace
$address = 'http://127.0.0.1:48650'
$settingsTemplate = Join-Path $PSScriptRoot 'settings.fixture.xml'
function Send-LabCommand($data) {
    Invoke-RestMethod -Uri "$address/control" -Method Post -ContentType 'application/json' -Body ($data | ConvertTo-Json -Compress)
}
function New-LabHost($name) {
    $folder = Join-Path $workspace $name
    $null = New-Item -ItemType Directory -Path $folder
    Get-ChildItem -LiteralPath $deployed -File | Where-Object { $_.Extension -in '.dll', '.exe', '.config', '.xml', '.txt' } |
        Copy-Item -Destination $folder
    foreach ($directory in 'Components','Resources','runtimes','licenses','x86','x64','arm64') {
        $source = Join-Path $deployed $directory
        if (Test-Path -LiteralPath $source) { Copy-Item -LiteralPath $source -Destination $folder -Recurse }
    }
    Copy-Item -LiteralPath $runner -Destination $folder
    Copy-Item -LiteralPath (Join-Path $folder 'LiveSplit.exe.config') -Destination (Join-Path $folder 'Phase2Verification.exe.config')
    return $folder
}
function Invoke-LabVerification($hostPath, $stage, $resultName = $stage, $timeout = 150) {
    $prior = $env:WEBVIEW2_USER_DATA_FOLDER
    $stdout = Join-Path $workspace "$resultName.out"
    $stderr = Join-Path $workspace "$resultName.err"
    try {
        $env:WEBVIEW2_USER_DATA_FOLDER = Join-Path $hostPath 'LocalRaceTest-WebView2'
        $p = Start-Process -FilePath (Join-Path $hostPath 'Phase2Verification.exe') -WorkingDirectory $hostPath -ArgumentList $stage -WindowStyle Hidden -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    } finally { $env:WEBVIEW2_USER_DATA_FOLDER = $prior }
    $null = $p.Handle
    if (!$p.WaitForExit($timeout * 1000)) {
        Stop-Process -Id $p.Id
        throw "Timed out during $stage. See $stdout and $stderr."
    }
    Get-Content -LiteralPath $stdout,$stderr
    if ($p.ExitCode -ne 0) { throw "Failed $stage. See $stderr." }
}
function Set-SeededProfile($hostPath, $room) {
    [xml]$config = Get-Content -LiteralPath $settingsTemplate -Raw
    $plugin = $config.SelectSingleNode('//Plugin[@name="LiveSplit.TheRun.Races.dll"]')
    $plugin.SelectSingleNode('SynchronizeTimerWithRaceStart').InnerText = 'true'
    $username = $config.CreateElement('Username')
    $username.InnerText = 'TestRunner'
    $null = $plugin.AppendChild($username)
    $config.Save((Join-Path $hostPath 'settings.cfg'))
    @{raceId = $room; username = 'TestRunner'} | ConvertTo-Json -Compress |
        Set-Content -LiteralPath (Join-Path $hostPath 'TheRunRaceTracking.json') -Encoding ASCII
}

Write-Output "Verification logs: $workspace"
if (!$RestoreOnly) {
    if ((Invoke-RestMethod "$address/state").sockets -ne 0) {
        throw 'Close other local race windows and clients before the integration suite, which exercises a server-wide disconnect.'
    }
    $stock = New-LabHost 'Stock'
    $stockPlugin = Join-Path $stock 'Components/LiveSplit.TheRun.Races.dll'
    Move-Item -LiteralPath $stockPlugin -Destination (Join-Path $stock 'LiveSplit.TheRun.Races.excluded.dll')
    [xml]$stockSettings = Get-Content -LiteralPath $settingsTemplate -Raw
    $stockPluginSettings = $stockSettings.SelectSingleNode('//Plugin[@name="LiveSplit.TheRun.Races.dll"]')
    $null = $stockPluginSettings.ParentNode.RemoveChild($stockPluginSettings)
    $stockSettings.Save((Join-Path $stock 'settings.cfg'))
    $baseline = Start-Process -FilePath (Join-Path $stock 'LiveSplit.exe') -WorkingDirectory $stock -PassThru
    try {
        if (!$baseline.WaitForInputIdle(10000)) { throw 'Stock LiveSplit did not start.' }
        for ($wait = 0; $wait -lt 30; $wait++) {
            $baseline.Refresh()
            if ($baseline.HasExited -or $baseline.MainWindowTitle -like 'LiveSplit*') { break }
            Start-Sleep -Milliseconds 250
        }
        if ($baseline.HasExited -or $baseline.MainWindowTitle -notlike 'LiveSplit*') {
            throw "Stock LiveSplit has no timer window. Window title: '$($baseline.MainWindowTitle)'."
        }
        Start-Sleep -Seconds 2
        $before = $baseline.TotalProcessorTime
        $time = [Diagnostics.Stopwatch]::StartNew()
        Start-Sleep -Seconds 3
        $baseline.Refresh()
        $profile = @{
            label = 'stock'
            seconds = $time.Elapsed.TotalSeconds
            cpuPercent = ($baseline.TotalProcessorTime - $before).TotalSeconds / $time.Elapsed.TotalSeconds / [Environment]::ProcessorCount * 100
            workingSetMiB = $baseline.WorkingSet64 / 1MB
        } | ConvertTo-Json -Compress
        Write-Output "PROFILE $profile"
        Set-Content -LiteralPath (Join-Path $workspace 'stock.json') -Value $profile
    } finally {
        if (!$baseline.HasExited) {
            $null = $baseline.CloseMainWindow()
            if (!$baseline.WaitForExit(3000)) { Stop-Process -Id $baseline.Id }
        }
    }
    $hostPath = New-LabHost 'Flow'
    Copy-Item -LiteralPath $settingsTemplate -Destination (Join-Path $hostPath 'settings.cfg')
    Invoke-LabVerification $hostPath 'local-protocol'
    $null = Send-LabCommand @{action = 'reconnect'}
    $null = Send-LabCommand @{action = 'empty-list'; flag = $false}
    $started = (Send-LabCommand @{action = 'create'; name = 'Filtered started room'}).id
    $null = Send-LabCommand @{action = 'progress'; room = $started}
    Invoke-LabVerification $hostPath 'local-flow'
}

$priorValue = $env:THERUN_LOCAL_RESTORE_VALUE
$priorPhase = $env:THERUN_LOCAL_RESTORE_PHASE
$restoreHost = New-LabHost 'Restart'
try {
    foreach ($scenario in 'joined','ready','countdown','progress','finished','abandoned','ended','missing') {
        $room = (Send-LabCommand @{action = 'create'; name = "Restart $scenario"; flag = $false}).id
        $status = switch ($scenario) {
            'countdown' { 'ready' }
            'progress' { 'ready' }
            'ended' { 'ready' }
            'missing' { 'ready' }
            default { $scenario }
        }
        $null = Send-LabCommand @{action = 'participant'; room = $room; user = 'TestRunner'; status = $status}
        Set-SeededProfile $restoreHost $room
        $env:THERUN_LOCAL_RESTORE_PHASE = if ($scenario -eq 'countdown') { 'running' } else { 'stopped' }
        $env:THERUN_LOCAL_RESTORE_VALUE = switch ($scenario) {
            'joined' { 'Not Ready' }
            'ready' { 'Ready' }
            'countdown' { 'countdown' }
            'progress' { '3rd / 3 (3)' }
            'finished' { 'Unconfirmed' }
            'abandoned' { 'DNF' }
            'ended' { 'ended' }
            'missing' { 'ended' }
        }
        switch ($scenario) {
            'countdown' { $null = Send-LabCommand @{action = 'start'; room = $room} }
            'progress' {
                $null = Send-LabCommand @{action = 'progress'; room = $room}
                foreach ($runner in 'TestRunner','Aster','Birch') {
                    $estimate = if ($runner -eq 'TestRunner') { 90000 } else { 80000 }
                    $null = Send-LabCommand @{action = 'participant'; room = $room; user = $runner; status = 'started'; split = 1; total = 8; estimate = $estimate}
                }
            }
            'ended' { $null = Send-LabCommand @{action = 'finish'; room = $room} }
            'missing' { $null = Send-LabCommand @{action = 'remove'; room = $room} }
        }
        Invoke-LabVerification $restoreHost 'local-restore' "restore-$scenario" 30
        if ($scenario -eq 'joined') {
            Invoke-LabVerification $restoreHost 'local-restore' 'restore-joined-again' 30
        }
        if ($scenario -ne 'missing') { $null = Send-LabCommand @{action = 'remove'; room = $room} }
    }
} finally {
    $env:THERUN_LOCAL_RESTORE_VALUE = $priorValue
    $env:THERUN_LOCAL_RESTORE_PHASE = $priorPhase
}
