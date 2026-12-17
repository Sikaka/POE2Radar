[CmdletBinding()]
param(
    [ValidateSet('Stage', 'Preflight', 'GoLive', 'Launch', 'Reload', 'Probe', 'Watch', 'Status', 'Stop')]
    [string]$Action = 'Launch',
    [ValidateSet('Root', 'Core', 'Fields', 'Map', 'Tiles', 'Entities', 'Loot', 'Inventory', 'Atlas', 'Ritual', 'Monolith', 'Runeforge', 'Vitals')]
    [string]$Feature = 'Core',
    [ValidateRange(0, 14400)][int]$WaitSeconds = 180,
    [ValidateRange(2, 14400)][int]$DurationSeconds = 900,
    [int]$GameProcessId
)

$ErrorActionPreference = 'Stop'
$candidateRoot = Join-Path $PSScriptRoot 'publish/1.0-candidate'
$buildsRoot = Join-Path $candidateRoot 'builds'
$preparedBuildPath = Join-Path $candidateRoot 'prepared-build.txt'
$overlayRecordPath = Join-Path $candidateRoot 'managed-overlay.json'
$watchRecordPath = Join-Path $candidateRoot 'managed-area-watch.json'
$runId = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff') + "-$PID"
$logDirectory = Join-Path $candidateRoot "logs/$runId"
New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null

function New-Candidate {
    $target = Join-Path $buildsRoot $runId
    & dotnet build (Join-Path $PSScriptRoot 'POE2Radar.slnx') -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }
    foreach ($project in @('Overlay', 'Research')) {
        $projectPath = Join-Path $PSScriptRoot "src/POE2Radar.$project/POE2Radar.$project.csproj"
        $destination = Join-Path $target $project.ToLowerInvariant()
        & dotnet publish $projectPath -c Release --no-build --nologo -o $destination
        if ($LASTEXITCODE -ne 0) { throw "Publishing $project failed." }
    }
    Set-Content -LiteralPath $preparedBuildPath -Value $runId
    Write-Host "Prepared $target"
}

function Get-PreparedCandidate {
    if (-not (Test-Path -LiteralPath $preparedBuildPath)) { throw 'Run -Action Stage first.' }
    $name = (Get-Content -LiteralPath $preparedBuildPath -Raw).Trim()
    if ($name -notmatch '^\d{8}-\d{6}-\d{3}-\d+$') { throw 'Invalid prepared build record.' }
    return Join-Path $buildsRoot $name
}

function Get-GameClient {
    $names = @('PathOfExileSteam', 'PathOfExile', 'PathOfExile_x64', 'PathOfExile_KG', 'PathOfExileEGS')
    if ($GameProcessId) {
        $client = Get-Process -Id $GameProcessId
        if ($client.ProcessName -notin $names) { throw 'The specified PID is not a recognised Path of Exile client.' }
        return $client
    }
    $clients = @(Get-Process -Name $names -ErrorAction SilentlyContinue)
    if ($clients.Count -ne 1) { throw 'Run with one game client open or select it with -GameProcessId.' }
    return $clients[0]
}

function Invoke-Research {
    param([string]$Build, [string]$LogName, [string[]]$ProbeArgs)
    $research = Join-Path $Build 'research/POE2Radar.Research.exe'
    $log = Join-Path $logDirectory "$LogName.log"
    & $research --pid $game.Id @ProbeArgs 2>&1 | Tee-Object -FilePath $log | Out-Host
    return $LASTEXITCODE
}

function Get-ManagedProcess {
    param([string]$RecordPath, [string]$ProcessName)
    if (-not (Test-Path -LiteralPath $RecordPath)) { return $null }
    $record = Get-Content -LiteralPath $RecordPath -Raw | ConvertFrom-Json
    $process = Get-Process -Id $record.pid -ErrorAction SilentlyContinue
    if (-not $process -or $process.StartTime.Ticks -ne $record.startedTicks -or
        $process.ProcessName -ne $ProcessName -or $process.Path -ne $record.path) { return $null }
    $path = [IO.Path]::GetFullPath($process.Path)
    $prefix = [IO.Path]::GetFullPath($buildsRoot) + [IO.Path]::DirectorySeparatorChar
    if (-not $path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { return $null }
    return $process
}

function Get-ManagedOverlay { Get-ManagedProcess $overlayRecordPath 'POE2Radar.Overlay' }
function Get-ManagedWatch { Get-ManagedProcess $watchRecordPath 'POE2Radar.Research' }

function Save-ClientIdentity {
    # Publish paths and game fingerprints make each capture traceable across Steam updates.
    $hash = $null
    try { if ($game.Path) { $hash = (Get-FileHash -LiteralPath $game.Path -Algorithm SHA256).Hash } }
    catch { Write-Warning "Could not fingerprint the client executable: $($_.Exception.Message)" }
    @{ gamePid = $game.Id; gamePath = $game.Path; sha256 = $hash; candidate = $build; action = $Action } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $logDirectory 'run.json')
}

function Start-AreaWatch {
    $exe = Join-Path $build 'research/POE2Radar.Research.exe'
    $existing = Get-ManagedWatch
    if ($existing) {
        $record = Get-Content -LiteralPath $watchRecordPath -Raw | ConvertFrom-Json
        if ($record.gamePid -eq $game.Id -and $record.gameStartedTicks -eq $game.StartTime.Ticks -and $record.path -eq $exe) {
            Write-Host "Area watch already running (PID $($existing.Id)). Log: $($record.log)"
            return
        }
        Stop-Process -InputObject $existing -Force
    }

    $log = Join-Path $logDirectory 'area-watch.log'
    $watch = Start-Process -FilePath $exe -ArgumentList "--pid $($game.Id) --monitor-areas --secs $DurationSeconds" `
        -PassThru -WindowStyle Hidden -WorkingDirectory (Split-Path $exe -Parent) `
        -RedirectStandardOutput $log -RedirectStandardError (Join-Path $logDirectory 'area-watch-error.log')
    @{
        pid = $watch.Id; startedTicks = $watch.StartTime.Ticks; path = $exe
        gamePid = $game.Id; gameStartedTicks = $game.StartTime.Ticks; log = $log
    } | ConvertTo-Json | Set-Content -LiteralPath $watchRecordPath
    Write-Host "Area watch started (PID $($watch.Id), $DurationSeconds seconds)."
}

function Read-OverlayEndpoint {
    param([ValidateSet('health', 'state')][string]$Endpoint)
    try { return Invoke-RestMethod "http://localhost:7777/$Endpoint" -TimeoutSec 1 }
    catch { return $null }
}

function Read-OverlayHealth { Read-OverlayEndpoint 'health' }

function Save-OverlayBaseline {
    $overlay = Get-ManagedOverlay
    if (-not $overlay) { throw 'The managed overlay exited before its baseline was captured.' }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        $health = Read-OverlayHealth
        if ($health.pid -eq $overlay.Id) {
            $state = Read-OverlayEndpoint 'state'
            if ($state.inGame -and $state.areaHash -gt 0) {
                @{ health = $health; state = $state } | ConvertTo-Json -Depth 10 |
                    Set-Content -LiteralPath (Join-Path $logDirectory 'overlay-baseline.json')
                Write-Host "World published: area=$($state.areaCode), instance=$($state.areaHash), entities=$($state.entityCount), POIs=$($state.poiCount), mapVisible=$($state.mapVisible)."
                return
            }
        }
        Start-Sleep -Milliseconds 300
    } while ($watch.Elapsed.TotalSeconds -lt 8 -and -not $overlay.HasExited)
    throw 'The overlay did not publish a world snapshot. Check the overlay and area-watch logs.'
}

function Start-CandidateOverlay {
    param([string]$Exe, [string]$LogName)
    $stdout = Join-Path $logDirectory "$LogName.log"
    $stderr = Join-Path $logDirectory "$LogName-error.log"
    $process = Start-Process -FilePath $Exe -ArgumentList "--pid $($game.Id) --no-input" -PassThru -WindowStyle Hidden `
        -WorkingDirectory (Split-Path $Exe -Parent) -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    try {
        $watch = [Diagnostics.Stopwatch]::StartNew()
        do {
            if ($process.HasExited) { throw "Overlay exited with code $($process.ExitCode). See $stderr." }
            $health = Read-OverlayHealth
            if ($health.pid -eq $process.Id -and $health.inGame) {
                @{ pid = $process.Id; startedTicks = $process.StartTime.Ticks; path = $Exe } |
                    ConvertTo-Json | Set-Content -LiteralPath $overlayRecordPath
                Write-Host "Overlay running (PID $($process.Id))."
                return
            }
            Start-Sleep -Milliseconds 250
        } while ($watch.Elapsed.TotalSeconds -lt 15)
        throw "Overlay did not report a loaded area during startup. See $stdout and $stderr."
    }
    catch {
        if (-not $process.HasExited) { Stop-Process -InputObject $process -Force }
        throw
    }
}

Write-Host "Logs: $logDirectory"
$deploymentLock = $null
try {
    if ($Action -in @('Stage', 'GoLive', 'Launch', 'Reload', 'Stop')) {
        $deploymentLock = [IO.File]::Open((Join-Path $candidateRoot 'deploy.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    }
    if ($Action -eq 'Status') {
        Get-ManagedOverlay | Select-Object Id, Path
        Get-ManagedWatch | Select-Object Id, Path
        Read-OverlayHealth
        return
    }
    if ($Action -eq 'Stop') {
        $managed = Get-ManagedOverlay
        if ($managed) { Stop-Process -InputObject $managed -Force }
        $watch = Get-ManagedWatch
        if ($watch) { Stop-Process -InputObject $watch -Force }
        return
    }
    if ($Action -in @('Stage', 'Reload')) { New-Candidate }
    if ($Action -eq 'Stage') { return }

    $build = Get-PreparedCandidate
    $game = Get-GameClient
    Write-Host "Game PID $($game.Id). Build $build."
    if ($Action -in @('Preflight', 'GoLive')) {
        foreach ($relativePath in @('overlay/POE2Radar.Overlay.exe', 'research/POE2Radar.Research.exe')) {
            if (-not (Test-Path -PathType Leaf -LiteralPath (Join-Path $build $relativePath))) {
                throw "Candidate file missing: $relativePath. Run -Action Stage."
            }
        }
        Save-ClientIdentity
    }
    if ($Action -eq 'Preflight') {
        exit (Invoke-Research $build 'root' @('--recover', '--root-only'))
    }
    if ($Action -eq 'Watch') {
        exit (Invoke-Research $build 'area-watch' @('--monitor-areas', '--secs', "$DurationSeconds"))
    }
    if ($Action -eq 'Probe') {
        $probes = switch ($Feature) {
            Root      { '--recover --root-only' }
            Core      { '--smoke' }
            Fields    { '--recover'; '--verify-fields' }
            Map       { '--map-probe'; '--map-watch --secs 15' }
            Tiles     { '--tiles' }
            Entities  { '--validate --n 5' }
            Loot      { '--league'; '--groundlabels' }
            Inventory { '--inventory --itemmods' }
            Atlas     { '--atlas-probe'; '--atlas-graph' }
            Ritual    { '--ritual-shop' }
            Monolith  { '--monolith' }
            Runeforge { '--runeforge' }
            Vitals    { '--vitals' }
        }
        $failed = $false
        $index = 0
        foreach ($probe in $probes) {
            if ((Invoke-Research $build "$Feature-$index" ($probe -split ' ')) -ne 0) { $failed = $true }
            $index++
        }
        exit ([int]$failed)
    }

    $waitResult = Invoke-Research $build 'wait-area' @('--wait-area', '--secs', "$WaitSeconds")
    if ($waitResult -ne 0) {
        $null = Invoke-Research $build 'root' @('--recover', '--root-only')
        if ($Action -eq 'GoLive' -and -not $game.HasExited) {
            $null = Invoke-Research $build 'chain' @('--recover')
        }
        throw 'A loaded area was not detected. See the wait and root logs.'
    }
    if ($Action -eq 'GoLive') { Start-AreaWatch }
    $healthy = $false
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        if ((Invoke-Research $build "core-$attempt" @('--smoke', '--core-only')) -eq 0) { $healthy = $true; break }
        if ($attempt -lt 3) { Start-Sleep -Seconds 1 }
    }
    if (-not $healthy) {
        $null = Invoke-Research $build 'fields' @('--verify-fields')
        if ($Action -eq 'GoLive') {
            $null = Invoke-Research $build 'map' @('--map-probe')
            $null = Invoke-Research $build 'entities' @('--validate', '--n', '5')
        }
        throw 'The candidate did not pass core radar checks. See core and field logs.'
    }

    $exe = Join-Path $build 'overlay/POE2Radar.Overlay.exe'
    $managed = Get-ManagedOverlay
    $previousExe = $null
    $health = Read-OverlayHealth
    if ($health -and (-not $managed -or $health.pid -ne $managed.Id)) {
        throw 'The radar port belongs to another overlay or service. Close it before starting this candidate.'
    }
    if ($managed -and $managed.Path -eq $exe -and $health.inGame) {
        Write-Host "This candidate is already running (PID $($managed.Id))."
        if ($Action -eq 'GoLive') { Save-OverlayBaseline }
        return
    }
    if ($managed) {
        $previousExe = $managed.Path
        Stop-Process -InputObject $managed -Force
        if (-not $managed.WaitForExit(5000)) { throw 'The prior candidate has not exited.' }
    }

    $priorConfig = $env:POE2RADAR_CONFIG_DIR
    $env:POE2RADAR_CONFIG_DIR = Join-Path $candidateRoot 'overlay/config'
    try {
        Start-CandidateOverlay $exe 'overlay'
    }
    catch {
        if ($previousExe -and $previousExe -ne $exe) {
            Write-Warning 'The new build failed its startup check. Restoring the previous candidate.'
            Start-CandidateOverlay $previousExe 'rollback'
        }
        throw
    }
    finally {
        $env:POE2RADAR_CONFIG_DIR = $priorConfig
    }
    if ($Action -eq 'GoLive') {
        Save-OverlayBaseline
        $null = Invoke-Research $build 'map' @('--map-probe')
        Write-Host 'Live reads and world snapshot captured. Open Tab to check map alignment.'
    }
    if ($Action -eq 'Reload' -and (Get-ManagedWatch)) { Start-AreaWatch }
}
finally {
    if ($deploymentLock) { $deploymentLock.Dispose() }
}
