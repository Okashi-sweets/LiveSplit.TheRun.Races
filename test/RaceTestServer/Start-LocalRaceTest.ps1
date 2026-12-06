[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$PrepareOnly,
    [switch]$NoServer,
    [switch]$NoLiveSplit,
    [switch]$NoBrowser
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$testRoot = Join-Path $repo '.test'
$sandbox = Join-Path $testRoot 'Phase65'
$hostDir = Join-Path $sandbox 'LiveSplit'
$null = New-Item -ItemType Directory -Path $sandbox -Force
$zip = Join-Path $testRoot 'LiveSplit_1.8.37.zip'
$serverProject = Join-Path $PSScriptRoot 'RaceTestServer.csproj'
$pluginProject = Join-Path $repo 'src/LiveSplit.TheRun.Races/LiveSplit.TheRun.Races.csproj'
$server = Join-Path $PSScriptRoot 'bin/Release/net8.0/RaceTestServer.dll'
$pluginOut = Join-Path $repo 'src/LiveSplit.TheRun.Races/bin/LocalRaceTest/net481'
$address = 'http://127.0.0.1:48650'
$healthMarker = 'LiveSplit.TheRun.Races Phase 6.5'

function Assert-BuildResult {
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE." }
}

function Get-LabHealth {
    try { (Invoke-WebRequest -UseBasicParsing -Uri "$address/health" -TimeoutSec 2).Content.Trim() }
    catch { $null }
}

if (!$SkipBuild -and !$NoServer) {
    $offline = Join-Path $sandbox 'server-nuget.config'
    Set-Content -LiteralPath $offline -Value '<configuration><packageSources><clear /></packageSources></configuration>'
    dotnet build $serverProject -c Release --configfile $offline
    Assert-BuildResult
}
if (!$SkipBuild -and !$NoLiveSplit) {
    $buildOptions = @()
    if (Test-Path -LiteralPath (Join-Path (Split-Path $pluginProject) 'obj/project.assets.json')) {
        $buildOptions += '--no-restore'
    }
    $sdk = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
    if (Test-Path -LiteralPath $sdk) {
        $buildOptions += "-p:TargetPlatformSdkPath=$sdk/", '-p:TargetPlatformDisplayName=Windows'
    }
    dotnet build $pluginProject -c LocalRaceTest @buildOptions
    Assert-BuildResult
}

if (!$NoServer) {
    $health = Get-LabHealth
    if ($health -and $health -ne $healthMarker) { throw "Port 48650 is already serving another application." }
    if ($health -ne $healthMarker) {
        if (!(Test-Path -LiteralPath $server)) { throw "Build the test server first." }
        $serverLog = Join-Path $sandbox 'server.out'
        $serverErrors = Join-Path $sandbox 'server.err'
        $peer = Start-Process -FilePath 'dotnet' -ArgumentList ('"' + $server + '"') -WorkingDirectory $sandbox -WindowStyle Hidden -PassThru -RedirectStandardOutput $serverLog -RedirectStandardError $serverErrors
        for ($attempt = 0; $attempt -lt 30 -and !$peer.HasExited; $attempt++) {
            if ((Get-LabHealth) -eq $healthMarker) { break }
            Start-Sleep -Milliseconds 200
        }
        if ((Get-LabHealth) -ne $healthMarker) { throw "Server failed to start on port 48650. See $serverErrors." }
        Set-Content -LiteralPath (Join-Path $sandbox 'server.pid') -Value $peer.Id
    }
}

if (!$NoLiveSplit) {
    $executable = Join-Path $hostDir 'LiveSplit.exe'
    if (!(Test-Path -LiteralPath $executable)) {
        if (!(Test-Path -LiteralPath $zip)) { throw "Place the official LiveSplit 1.8.37 ZIP at $zip." }
        Expand-Archive -LiteralPath $zip -DestinationPath $hostDir
    }
    $componentDir = Join-Path $hostDir 'Components'
    $dll = Join-Path $pluginOut 'LiveSplit.TheRun.Races.dll'
    if (!(Test-Path -LiteralPath $dll)) { throw "Build the LocalRaceTest configuration first." }
    $deployed = Join-Path $componentDir 'LiveSplit.TheRun.Races.dll'
    $running = Get-Process -Name LiveSplit -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $executable }
    if ($running) {
        if (!(Test-Path -LiteralPath $deployed) -or (Get-FileHash $dll).Hash -ne (Get-FileHash $deployed).Hash) {
            throw "Close the dedicated test LiveSplit before updating its DLL."
        }
    } else {
        $excluded = Join-Path $sandbox 'Excluded'
        $null = New-Item -ItemType Directory -Path $excluded -Force
        foreach ($file in @((Join-Path $componentDir 'LiveSplit.TheRun.dll'), (Join-Path $componentDir 'LiveSplit.Racetime.dll'),
                (Join-Path $hostDir 'LiveSplit.Register.exe'))) {
            if (Test-Path -LiteralPath $file) { Move-Item -LiteralPath $file -Destination $excluded -Force }
        }
        Copy-Item -LiteralPath $dll -Destination $componentDir -Force
        Copy-Item -LiteralPath (Join-Path $pluginOut 'licenses') -Destination $hostDir -Recurse -Force
        $settings = Join-Path $hostDir 'settings.cfg'
        if (!(Test-Path -LiteralPath $settings)) {
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'settings.fixture.xml') -Destination $settings
        }
        if (!$PrepareOnly) {
            $priorProfile = $env:WEBVIEW2_USER_DATA_FOLDER
            try {
                $env:WEBVIEW2_USER_DATA_FOLDER = Join-Path $hostDir 'LocalRaceTest-WebView2'
                Start-Process -FilePath $executable -WorkingDirectory $hostDir
            } finally { $env:WEBVIEW2_USER_DATA_FOLDER = $priorProfile }
        }
    }
}

Write-Output "Admin: $address/"
Write-Output "Dedicated LiveSplit: $hostDir"
if (!$NoBrowser) { Start-Process "$address/" }
