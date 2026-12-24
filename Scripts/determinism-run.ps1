<#
.SYNOPSIS
    M2: run Distant Worlds 2 twice and compare simulation state hashes.

.DESCRIPTION
    Lockstep multiplayer needs the simulation to be reproducible. This launches the
    game N times with the Dw2Mp determinism harness armed, each run starting a new
    game and hashing the whole galaxy at fixed GAME-time intervals, then compares
    the hash sequences.

    Reading the result:

    * "stable" column NO  -> the MEASUREMENT is unstable at that instant (the two
      back-to-back hashes within one run disagreed, i.e. a torn read while worker
      threads mutate). Those rows say nothing about the simulation. If most rows
      are NO, fix the harness before drawing any conclusion.

    * Day 0 hashes differ between runs -> GALAXY GENERATION is not reproducible
      across runs. That must be solved (seed control) before simulation
      determinism can even be tested.

    * Day 0 matches, later days differ -> the SIMULATION is non-deterministic.
      That is the finding the whole experiment exists to establish.

    * All days match across runs -> reproducible on this machine. The next question
      is cross-machine, which is a different and harder test.

    Nothing is installed into the game directory; the mod is loaded by path.

.EXAMPLE
    .\determinism-run.ps1
    .\determinism-run.ps1 -Runs 3 -IntervalDays 2 -Snapshots 8 -TimeoutMinutes 15
#>
[CmdletBinding()]
param(
    [int]    $Runs = 2,

    # Server cycles between snapshots. Under the fixed-step patch the server cycle IS
    # the simulation tick, so comparing at equal cycle counts compares identical step
    # sequences. Comparing at equal GAME TIME would not: DW2's clock is a wall-clock
    # stopwatch, so two runs reach the same time having taken different numbers of steps.
    [long]   $EveryCycles = 2000,

    [int]    $Snapshots = 5,
    [int]    $TimeoutMinutes = 12,

    # Simulated milliseconds per server cycle. 0 leaves the wall-clock clock in place,
    # which makes the comparison invalid -- only use it to demonstrate that.
    [double] $StepMs = 100,

    # Freeze ship/location/creature block sizes. AdjustClientBlockSizes derives them from
    # MEASURED milliseconds, so leaving it on means two runs divide the same work
    # differently and the comparison is invalid for a second reason.
    [bool]   $PinBlocks = $true,

    [string] $GamePath,
    [switch] $SkipBuild,

    # 'continue' loads the most recent save; 'new' generates a fresh galaxy.
    #
    # 'continue' is the default because it is the better experiment: both runs start
    # from byte-identical state, so galaxy generation is removed as a variable and any
    # divergence is unambiguously the simulation. It is also the only one that works
    # without a game having been configured -- '--new-game' against unconfigured
    # GameStartSettings throws NullReferenceException inside
    # DWGame.InitializeSinglePlayerGame (playerEmpire is null).
    [ValidateSet('continue', 'new')]
    [string] $Mode = 'continue',

    # Keep every snapshot's raw serialised bytes here, one <run>-cycle<N>.bin per snapshot, so
    # a divergence can be located by offset instead of only asserted by hash. Empty means no
    # dump. Always written to DW2MP_DUMP_DIR, so a value left in the shell cannot turn a
    # routine run into a 65 MB-per-run dump by accident.
    [string] $DumpDir = ''
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$modProject = Join-Path $repoRoot 'src\Dw2Mp'
$modDll = Join-Path $modProject 'bin\Debug\Dw2Mp.dll'
$logDir = Join-Path $env:LOCALAPPDATA 'Dw2Mp'

function Find-GamePath {
    param([string] $Explicit)

    $candidates = @($Explicit, $env:DW2_PATH)

    foreach ($steam in @("${env:ProgramFiles(x86)}\Steam", "$env:ProgramFiles\Steam")) {
        $candidates += (Join-Path $steam 'steamapps\common\Distant Worlds 2')
        $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s*"([^"]+)"')) {
                $candidates += (Join-Path ($m.Groups[1].Value -replace '\\\\', '\') 'steamapps\common\Distant Worlds 2')
            }
        }
    }

    foreach ($c in $candidates) {
        if ($c -and (Test-Path (Join-Path $c 'DistantWorlds2.exe'))) { return (Resolve-Path $c).Path }
    }

    throw 'Could not find Distant Worlds 2. Pass -GamePath or set DW2_PATH.'
}

function Parse-RunLog {
    param([string] $Path)

    $rows = @()
    if (-not (Test-Path $Path)) { return $rows }

    foreach ($line in Get-Content $Path) {
        if ($line -match '^\s*#' -or -not $line.Trim()) { continue }

        # cycle  bytes  hashA  hashB  stable
        $parts = $line -split '\s+' | Where-Object { $_ }
        if ($parts.Count -lt 5) { continue }

        $rows += [pscustomobject]@{
            Cycle  = [long]   $parts[0]
            Bytes  = [long]   $parts[1]
            Hash   = $parts[2]
            HashB  = $parts[3]
            Stable = ($parts[4] -eq 'yes')
        }
    }

    return $rows
}

# ---------------------------------------------------------------------------

$game = Find-GamePath -Explicit $GamePath
Write-Host "Game: $game   (mode: $Mode)"

# A stale data\SessionActive (the last session never ran DWGame.Destroy, which is the only
# thing that removes it) makes DW2 open a Win32 "Send Error Information" prompt before Stride
# starts, and wait for a click. No SessionLog, no GameServer, nothing in the mod log. Seen
# 2026-11-09 after a run had left through Environment.Exit. With no game running the lock
# can only be stale, so say so now instead of spending 90 s per run finding out. A lock found
# BEFORE any launch is not this script's and is never removed here; see Remove-OwnSessionLock
# for the one case where it is.
$sessionLock = Join-Path $game 'data\SessionActive'
$gameProcesses = @(Get-Process -Name 'DistantWorlds2' -ErrorAction SilentlyContinue)

if ((Test-Path $sessionLock) -and $gameProcesses.Count -eq 0) {
    $lockMarker = (Get-Content $sessionLock -Raw -ErrorAction SilentlyContinue)
    if ($lockMarker) {
        $lockMarker = $lockMarker.Trim()
    }
    Write-Warning "Stale session lock: $sessionLock ('$lockMarker')."
    Write-Warning "DW2 will stop at its 'Send Error Information' prompt and never load a game."
    Write-Warning 'Delete that one file (nothing else in data\ is involved) and run again.'
    exit 1
}

if ($Mode -eq 'continue') {
    # --continue is MenuRenderer.ContinueGameClick: it lists data\SavedGames\*.DWGame through the
    # game's virtual file system and loads the one with the greatest last-write time
    # (Enumerable.MaxBy on GetLastWriteTime). Mirror that exactly, or this line names a save the
    # game will not load -- the alphabetical first was a DLC autosave on 2026-11-09 while the game
    # loaded a newer base-game save.
    $saves = @(Get-ChildItem (Join-Path $game 'data\SavedGames') -File -ErrorAction SilentlyContinue |
               Where-Object { $_.Extension -eq '.DWGame' } |
               Sort-Object LastWriteTime -Descending)

    if ($saves.Count -eq 0) {
        Write-Host ''
        Write-Host 'No saved game found, and -Mode continue needs one.' -ForegroundColor Yellow
        Write-Host 'Start DW2 normally, set up any game, save it, then quit. Both runs will'
        Write-Host 'load that save, which is what makes the comparison meaningful: identical'
        Write-Host 'starting state, so any divergence is the simulation and not galaxy generation.'
        exit 1
    }

    Write-Host "Save:  $($saves[0].Name) ($([math]::Round($saves[0].Length/1MB,1)) MB)"
}

if (-not $SkipBuild) {
    Write-Host 'Building Dw2Mp...'
    dotnet build $modProject -v q --nologo | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Mod build failed.' }
}
if (-not (Test-Path $modDll)) { throw "Mod not found at $modDll" }

New-Item -ItemType Directory -Path $logDir -Force | Out-Null

# The save --continue will load: the newest .DWGame by write time, exactly as
# MenuRenderer.ContinueGameClick picks it. Every run must load the SAME one, or the
# comparison is between two different games. On 2026-11-10 run 1 autosaved at cycle 6,000,
# run 2 loaded that autosave, and the result read as "diverged at the first snapshot".
function Get-NewestSave {
    param([string] $GameDir)

    $newest = Get-ChildItem (Join-Path $GameDir 'data\SavedGames') -File -ErrorAction SilentlyContinue |
              Where-Object { $_.Extension -eq '.DWGame' } |
              Sort-Object LastWriteTime -Descending |
              Select-Object -First 1

    if ($null -eq $newest) {
        return $null
    }

    return [pscustomobject]@{
        Name          = $newest.Name
        LastWriteTime = $newest.LastWriteTime
    }
}

# The harness may remove ITS OWN session lock after a run it had to end by force, and nothing
# else (owner decision, 2026-11-10). Own means: no DistantWorlds2 process is running, and the lock's
# "Session Started" time falls inside this run's launch window. Anything else -- a lock from
# before the launch, or from a session the owner started -- is left for a human with the fail-fast
# message. DW2 writes the marker as "Session Started dd-MM-yyyy HH-mm-ss.fff".
function Remove-OwnSessionLock {
    param(
        [string]   $LockPath,
        [datetime] $LaunchedAt,
        [string]   $Label
    )

    if (-not (Test-Path $LockPath)) {
        return $true
    }

    $liveGames = @(Get-Process -Name 'DistantWorlds2' -ErrorAction SilentlyContinue)
    if ($liveGames.Count -gt 0) {
        Write-Warning "${Label}: DistantWorlds2.exe (pid $($liveGames[0].Id)) is still running; leaving $LockPath alone."
        return $false
    }

    $marker = Get-Content $LockPath -Raw -ErrorAction SilentlyContinue
    if ($marker) {
        $marker = $marker.Trim()
    }

    $match = [regex]::Match("$marker", 'Session Started (\d{2})-(\d{2})-(\d{4}) (\d{2})-(\d{2})-(\d{2})\.(\d{3})')
    if (-not $match.Success) {
        Write-Warning "${Label}: could not read a session time from '$marker'; leaving $LockPath alone."
        return $false
    }

    $day = [int] $match.Groups[1].Value
    $month = [int] $match.Groups[2].Value
    $year = [int] $match.Groups[3].Value
    $hour = [int] $match.Groups[4].Value
    $minute = [int] $match.Groups[5].Value
    $second = [int] $match.Groups[6].Value
    $sessionStarted = New-Object DateTime $year, $month, $day, $hour, $minute, $second

    $windowStart = $LaunchedAt.AddSeconds(-5)
    $windowEnd = Get-Date
    if (($sessionStarted -lt $windowStart) -or ($sessionStarted -gt $windowEnd)) {
        Write-Warning "${Label}: $LockPath says '$marker', which is not from this run (launched $($LaunchedAt.ToString('yyyy-MM-dd HH:mm:ss'))); leaving it alone."
        return $false
    }

    Remove-Item $LockPath -Force -ErrorAction Stop
    Write-Host "${Label}: removed this run's own session lock ('$marker')."
    return $true
}

$pinnedSave = $null
$saveChanged = $false
$stoppedEarly = $false

$results = @{}

for ($i = 1; $i -le $Runs; $i++) {
    $label = "run$i"
    $log = Join-Path $logDir "determinism-$label.log"
    Remove-Item $log -ErrorAction SilentlyContinue

    Write-Host ''
    Write-Host "--- Run $i of $Runs ---"

    $env:DW2MP_DETERMINISM      = '1'
    $env:DW2MP_RUN_LABEL        = $label
    $env:DW2MP_SNAPSHOT_CYCLES  = $EveryCycles
    $env:DW2MP_MAX_SNAPSHOTS    = $Snapshots
    $env:DW2MP_EXIT_WHEN_DONE   = '1'
    $env:DW2MP_STEP_MS          = $StepMs.ToString([System.Globalization.CultureInfo]::InvariantCulture)
    $env:DW2MP_PIN_BLOCKS       = if ($PinBlocks) { '1' } else { '0' }

    # No autosaves during a harness run: one would become the newest save and the next run
    # would load it. It also rotates through the player's own Autosave slots.
    $env:DW2MP_BLOCK_AUTOSAVE   = '1'

    # Disarm the other launch modes explicitly. The mod reads its switches from the
    # environment, and a variable left in this shell by make-save.ps1 (DW2MP_MAKE_SAVE=1)
    # turned both runs of 2026-11-10 into "generate a new galaxy and save over the pinned
    # save" -- with --continue on the command line and nothing in this script saying so.
    $env:DW2MP_MAKE_SAVE        = '0'
    $env:DW2MP_SESSION          = ''
    $env:DW2MP_ROLE             = ''

    # Raw snapshot bytes, if asked for. Old dumps under this run's label go first, so a file
    # from an earlier run can never be mistaken for this one's.
    $env:DW2MP_DUMP_DIR         = $DumpDir
    if ($DumpDir) {
        New-Item -ItemType Directory -Path $DumpDir -Force | Out-Null
        Remove-Item (Join-Path $DumpDir "$label-cycle*.bin") -ErrorAction SilentlyContinue
    }

    if ($Mode -eq 'continue') {
        $newestSave = Get-NewestSave -GameDir $game
        if ($null -eq $pinnedSave) {
            $pinnedSave = $newestSave
        }
        elseif ($null -ne $newestSave -and (($newestSave.Name -ne $pinnedSave.Name) -or ($newestSave.LastWriteTime -ne $pinnedSave.LastWriteTime))) {
            Write-Warning "run ${i}: the newest save is now $($newestSave.Name) ($($newestSave.LastWriteTime)), not $($pinnedSave.Name) ($($pinnedSave.LastWriteTime))."
            Write-Warning "run ${i}: --continue will load a DIFFERENT game than run 1 did. A previous run wrote a save; the comparison is void."
            $saveChanged = $true
        }
    }

    $startFlag = if ($Mode -eq 'continue') { '--continue' } else { '--new-game' }
    $args = @('--skip-splash', $startFlag, '--low-level-inject', $modDll)
    $launchedAt = Get-Date
    $proc = Start-Process -FilePath (Join-Path $game 'DistantWorlds2.exe') `
                          -ArgumentList $args -WorkingDirectory $game -PassThru

    # STARTUP GUARD. A run that produces no snapshots has two very different causes, and
    # they look identical from our own log: the harness measured nothing, or DW2 never
    # started. Both happened on 2026-09-08 -- a 17k-file crash-dump pile made the game
    # hang for 400s without ever opening its own SessionLog, and separately a launcher
    # missing -WorkingDirectory made it die with 0xE0434352 before our ModuleInitializer
    # ran. An hour went into blaming the feature under test. Prove the engine is alive.
    $gameLog = Join-Path $game 'data\Logs\SessionLog.txt'
    $logMark = (Get-Item $gameLog -ErrorAction SilentlyContinue).LastWriteTime
    $started = $false

    for ($w = 0; $w -lt 90; $w++) {
        Start-Sleep -Seconds 1
        if ($proc.HasExited) {
            Write-Warning "run ${i}: DW2 exited after ${w}s with code $($proc.ExitCode) before starting."
            if ($proc.ExitCode -eq -532462766) {
                Write-Warning '  0xE0434352 is an unhandled managed exception during startup.'
                Write-Warning '  Usual causes: crash-dump pile in data\Logs, or a stale data\SessionActive.'
            }
            break
        }
        $now = (Get-Item $gameLog -ErrorAction SilentlyContinue).LastWriteTime
        if ($now -and (-not $logMark -or $now -gt $logMark)) { $started = $true; break }
    }

    if (-not $started -and -not $proc.HasExited) {
        Write-Warning "run ${i}: STARTUP STALL -- DW2 wrote no SessionLog in 90s. This is not a measurement failure."
        $dumps = @(Get-ChildItem (Join-Path $game 'data\Logs') -Filter '*CrashDump*' -File -ErrorAction SilentlyContinue).Count
        if ($dumps -gt 500) { Write-Warning "  $dumps crash dumps in data\Logs -- clear them; the pile alone stops the game launching." }
        try { $proc.Kill() } catch { }
    }

    # Wait for the run, but stop early if DW2's own log shows the save failed to load: the
    # game then sits at a "Return to Main Menu" dialog until the timeout (2026-11-08: the
    # save needed DLC that Steam had switched off).
    $failurePatterns = @('There were problems loading Ship Hulls', 'Could not Load Savegame')
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    $failureLine = $null

    while (-not $proc.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 10
        $sessionText = Get-Content $gameLog -ErrorAction SilentlyContinue
        $failureLine = $sessionText | Select-String -Pattern $failurePatterns -SimpleMatch | Select-Object -First 1
        if ($failureLine) {
            break
        }
    }

    $missingPacks = Get-Content $gameLog -ErrorAction SilentlyContinue | Select-String -Pattern 'Content Pack NOT installed' -SimpleMatch
    foreach ($missingPack in $missingPacks) {
        Write-Warning "run ${i}: $($missingPack.Line)"
    }

    if ($failureLine) {
        Write-Warning "run ${i}: DW2 could not load the save -- $($failureLine.Line). Check Steam DLC (Properties > DLC)."
    }
    elseif (-not $proc.HasExited) {
        Write-Warning "run $i hit the ${TimeoutMinutes}-minute timeout; killing it and using whatever it logged."
    }

    # Kill() with NO argument. Under Windows PowerShell 5.1 (.NET Framework) Process has no
    # Kill(Boolean) overload; that call throws, the empty catch swallowed it, and every timed-out
    # DW2 of 2026-11-10 stayed alive holding Dw2Mp.dll and the session lock.
    $endedByForce = $false
    if (-not $proc.HasExited) {
        $endedByForce = $true
        try {
            $proc.Kill()
        }
        catch {
            Write-Warning "run ${i}: could not end DW2 (pid $($proc.Id)): $($_.Exception.Message)"
        }
    }

    # @() because a run with ONE snapshot comes back as a single object, whose Count is empty
    # and which cannot be indexed in the comparison below.
    $rows = @(Parse-RunLog $log)
    $results[$label] = $rows
    Write-Host "  $($rows.Count) snapshot(s) recorded"

    # A run this script had to end by force never ran DWGame.Destroy, so data\SessionActive
    # is now stale and every later run would sit at "Send Error Information" for its whole
    # timeout (run 2 of 2026-11-10 did exactly that). Remove the lock if it is provably this
    # run's own (see Remove-OwnSessionLock); otherwise stop here and say so.
    if ($endedByForce -and (Test-Path $sessionLock)) {
        $lockRemoved = Remove-OwnSessionLock -LockPath $sessionLock -LaunchedAt $launchedAt -Label "run $i"
        if (-not $lockRemoved -and $i -lt $Runs) {
            Write-Warning "run ${i} was ended by force and $sessionLock could not be removed. Later runs would stall at 'Send Error Information'; stopping."
            Write-Warning 'Remove that one file and run again.'
            $stoppedEarly = $true
            break
        }
    }
}

# ---------------------------------------------------------------------------
# Compare

Write-Host ''
Write-Host '=== Result ==='

if ($saveChanged) {
    Write-Host 'NO VERDICT: the runs did not all load the same save (see the warnings above).' -ForegroundColor Yellow
    Write-Host 'Hashes from different games say nothing about determinism. Remove or rename the'
    Write-Host 'newer save so the pinned one is the newest .DWGame again, then run again.'
    Write-Host ''
    Write-Host "Logs: $logDir"
    exit 1
}

if ($stoppedEarly) {
    Write-Host 'NO VERDICT: a run had to be ended by force and the rest were not attempted (see above).' -ForegroundColor Yellow
    Write-Host 'A comparison with one side missing is not a divergence.'
    Write-Host ''
    Write-Host "Logs: $logDir"
    exit 1
}

$baseline = $results['run1']
if (-not $baseline -or $baseline.Count -eq 0) {
    Write-Host 'run1 produced no snapshots. Check the log and the game window:'
    Write-Host "  $logDir\determinism-run1.log"
    exit 1
}

$unstable = @($baseline | Where-Object { -not $_.Stable }).Count
if ($unstable -gt 0) {
    Write-Warning "$unstable of $($baseline.Count) snapshots in run1 were MEASUREMENT-unstable (torn reads)."
    Write-Warning 'Rows marked unstable are not evidence about the simulation.'
}

$header = "{0,8}  {1,10}" -f 'cycle', 'bytes'
for ($i = 1; $i -le $Runs; $i++) { $header += "  {0,-18}" -f "run$i" }
Write-Host $header

$allMatch = $true
$firstDivergence = $null

for ($r = 0; $r -lt $baseline.Count; $r++) {
    $row = $baseline[$r]
    $line = "{0,8}  {1,10}" -f $row.Cycle, $row.Bytes
    $match = $true

    for ($i = 1; $i -le $Runs; $i++) {
        $other = $results["run$i"]
        $h = if ($r -lt $other.Count) { $other[$r].Hash } else { '(missing)' }
        $line += "  {0,-18}" -f $h
        if ($h -ne $row.Hash) { $match = $false }
    }

    if (-not $match) {
        $allMatch = $false
        if ($null -eq $firstDivergence) { $firstDivergence = $row.Cycle }
        $line += '  <-- DIVERGED'
    }

    Write-Host $line
}

Write-Host ''
if ($Runs -lt 2) {
    # With one run the comparison is against itself and always "matches". Saying
    # anything else here would be a vacuous green light.
    Write-Host 'NO VERDICT: a single run compares against itself. Use -Runs 2 or more.' -ForegroundColor Yellow
} elseif ($allMatch) {
    Write-Host 'VERDICT: identical at every tick, across all runs on this machine.' -ForegroundColor Green
    Write-Host 'With a fixed timestep and pinned block sizes, DW2 simulates deterministically.'
    Write-Host 'Lockstep is viable in principle. Next question is cross-machine, which is'
    Write-Host 'the harder half -- float results can differ across CPU models and JIT versions.'
} elseif ($firstDivergence -eq $baseline[0].Cycle) {
    Write-Host 'VERDICT: diverged at the FIRST snapshot.' -ForegroundColor Yellow
    Write-Host 'Even loading the same save does not reproduce. Suspect the harness or load'
    Write-Host 'order before blaming the simulation -- check the "stable" column first.'
} else {
    Write-Host "VERDICT: identical at first, diverged at cycle $firstDivergence." -ForegroundColor Yellow
    Write-Host 'The simulation is non-deterministic EVEN WITH an identical step sequence and'
    Write-Host 'frozen work partitioning. That leaves thread completion order or float'
    Write-Host 'arithmetic. Next step: force the parallel block processing to run'
    Write-Host 'sequentially and re-run. If it then matches, it is ordering, not arithmetic.'
}

Write-Host ''
Write-Host "Logs: $logDir"

if ($DumpDir) {
    Write-Host "Dumps: $DumpDir"
    Get-ChildItem $DumpDir -Filter '*.bin' -File -ErrorAction SilentlyContinue |
        Sort-Object Name |
        Select-Object Name, Length, LastWriteTime |
        Format-Table -AutoSize
}
