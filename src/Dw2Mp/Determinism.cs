using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using HarmonyLib;

namespace Dw2Mp;

/// <summary>
/// M2b: the determinism experiment.
///
/// Lockstep multiplayer requires that two machines, given the same state and the same
/// commands, compute identical results.
///
/// The first version of this experiment sampled at equal GAME TIME and was invalid:
/// DW2's clock is a wall-clock stopwatch (GameServer.Now = _StopwatchStartTime +
/// _Stopwatch.Elapsed), so two runs reach the same game time having executed DIFFERENT
/// NUMBERS of update steps. A perfectly deterministic build would have failed that test.
///
/// M2b fixes the methodology by fixing the game. FixedStep pins the clock to a fixed
/// increment per server cycle and freezes work partitioning, so the server cycle becomes
/// a real simulation tick. State is then compared at equal TICK COUNTS, which is a valid
/// comparison: identical step sequences, so any divergence is genuinely the arithmetic.
///
/// Each snapshot is taken twice back to back. The simulation runs on background threads,
/// so a single hash could differ between runs from a torn read rather than a real
/// divergence; two agreeing hashes mean the instant is stable and a cross-run difference
/// is real.
/// </summary>
public static class Determinism
{
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Dw2Mp",
        $"determinism-{Env("DW2MP_RUN_LABEL", "run")}.log");

    /// <summary>Server cycles between snapshots. The cycle IS the tick under FixedStep.</summary>
    private static readonly long SnapshotEveryCycles = EnvLong("DW2MP_SNAPSHOT_CYCLES", 2000);

    private static readonly int MaxSnapshots = EnvInt("DW2MP_MAX_SNAPSHOTS", 5);

    private static readonly bool ExitWhenDone = Env("DW2MP_EXIT_WHEN_DONE", "1") == "1";

    /// <summary>
    /// Simulated ms per server cycle for the M2 harness. In a LOBBY SESSION the default is
    /// 0 -- the host runs DW2's own clock, so its speed buttons work and it starts at 1x.
    /// The pinned clock made every cycle 100 ms regardless of speed, which the first
    /// two-PC test reported as "stuck at max speed": the UI showed the 4x the harness had
    /// requested, and no button changed what the simulation did.
    /// </summary>
    private static readonly double StepMilliseconds =
        EnvDouble("DW2MP_STEP_MS", string.IsNullOrEmpty(Env("DW2MP_ROLE", "")) ? 100 : 0);

    private static readonly bool PinBlocks = Env("DW2MP_PIN_BLOCKS", "1") == "1";

    /// <summary>
    /// The M3b self-apply MEASUREMENT: capture the galaxy, then re-apply it to this same
    /// process later to prove adoption is real.
    ///
    /// It must never run during a live session. ApplyState is installed whenever
    /// NetSession is active, because the transport needs ApplyBytes -- but the measurement
    /// was gated on ApplyState.Ready, so a networked run performed an unrequested galaxy
    /// swap at cycle 1600 on BOTH machines. That swap produced 518 pathing exceptions in
    /// the 2026-09-08 two-instance run and made its results unreadable.
    /// </summary>
    private static readonly bool MeasureApply = Env("DW2MP_MEASURE_APPLY", "0") == "1";

    /// <summary>The live GameServer, kept so the watchdog can ask why the sim stopped.</summary>
    private static volatile object _server;

    /// <summary>
    /// Resume the simulation whenever DW2 pauses it.
    ///
    /// DW2 AUTO-PAUSES on empire messages (DWGame.AutoPaused) and waits for a click. In an
    /// unattended run that is indistinguishable from a hang, and it is exactly what stopped
    /// the 2026-09-08 two-instance test dead: the host froze at 13,200 cycles and the client
    /// at 1, for three minutes, with nothing in any log saying why.
    ///
    /// In a networked session it is also WRONG rather than merely inconvenient: the host
    /// drives time, so a client that pauses itself is desynced, not paused.
    /// </summary>
    private static readonly bool KeepRunning = Env("DW2MP_KEEP_RUNNING", "1") == "1";

    private static readonly long CaptureAtCycles = EnvLong("DW2MP_CAPTURE_AT_CYCLES", 400);

    private static readonly long ApplyAfterCycles = EnvLong("DW2MP_APPLY_AFTER_CYCLES", 1600);

    /// <summary>When set, raw snapshot bytes are written here for byte-level diffing.</summary>
    private static readonly string DumpDir = Env("DW2MP_DUMP_DIR", "");

    private static readonly object Gate = new();

    private static Type _galaxyType;
    private static FieldInfo _timeField;
    private static FieldInfo _seedField;
    private static MethodInfo _writeToStream;
    private static Type _galaxyDataType;

    private static int _snapshotsTaken;
    private static long _nextSnapshotCycle;
    private static bool _finished;
    private static long _cycleCount;

    private const long HeartbeatEvery = 2000;

    private static Timer _watchdog;

    public static void Install(Harmony harmony)
    {
        var serverType = AccessTools.TypeByName("DistantWorlds.Types.GameServer");
        var target = serverType is null ? null : AccessTools.Method(serverType, "UpdateGameAsServer");
        if (target is null) { Log("SETUP FAILED: GameServer.UpdateGameAsServer not found"); return; }

        _galaxyType = AccessTools.TypeByName("DistantWorlds.Types.Galaxy");
        _galaxyDataType = AccessTools.TypeByName("DistantWorlds.Types.GameGalaxyData");
        _timeField = AccessTools.Field(_galaxyType, "Time");
        _seedField = AccessTools.Field(_galaxyType, "_RandomSeed");
        _writeToStream = AccessTools.Method(_galaxyType, "WriteToStream");

        if (_writeToStream is null || _timeField is null)
        {
            Log("SETUP FAILED: Galaxy.WriteToStream / Time not resolvable");
            return;
        }

        Log($"# every={SnapshotEveryCycles} cycles  maxSnapshots={MaxSnapshots}  exitWhenDone={ExitWhenDone}");

        // The hash must not see the renderer's hull model caches (2026-11-10: five hulls the
        // camera had loaded in one run made cycle 1 read as a divergence).
        SnapshotHash.Install(harmony, Log);

        // This runs before DWGame.Initialize creates the session lock, so a lock already on disk
        // belongs to a session that never ran DWGame.Destroy. DW2 then opens a Win32 "Send Error
        // Information" prompt before Stride starts and waits: no SessionLog, no GameServer, and
        // nothing in this log said why on 2026-11-09.
        WarnIfStaleSessionLock();

        // Install FixedStep FIRST: the clock must already be deterministic by the time
        // the first cycle runs, or snapshot 0 is taken under different rules to the rest.
        FixedStep.Install(harmony, StepMilliseconds, PinBlocks, () => Interlocked.Read(ref _cycleCount), Log);

        // A client has no clock of its own worth keeping: it reports the host's.
        if (Env("DW2MP_ROLE", "").Trim().ToLowerInvariant() == "client")
            FixedStep.InstallFollow(harmony, Log);

        if (Env("DW2MP_SEQUENTIAL", "0") == "1")
            Sequential.Install(harmony, Log);

        // The lobby's agreed session, if the launcher supplied one. Loaded BEFORE MakeSave
        // installs, because it decides what galaxy gets generated and which empire this
        // machine plays.
        MakeSave.Session = SessionConfig.Load(Env("DW2MP_SESSION", ""), Log);

        // Perspective, not state: which of the galaxy's empires THIS machine drives. Must
        // come after the session is loaded and before anything renders.
        PlayerEmpire.Install(harmony, MakeSave.Session, Log);

        // Pure-logic test of the fleet baseline key, every launch. See StateDelta.SelfTest.
        Log("# delta: " + StateDelta.SelfTest());

        // NetSession reuses the apply path, so install it for either consumer.
        NetSession.Install(harmony, Log);

        // The desync popup (the owner, in chat 2026-11-10): resolves the game's dialog API now,
        // raises the popup when NetSession confirms a divergence.
        Desync.Install(Log);

        // Which DLC this game has, read after DWGame.Initialize; NetSession compares it
        // with the peer's and refuses to exchange state on a mismatch.
        ContentPacks.Install(harmony, Log);

        // Every message dialog the game shows, written to this log: unattended runs cannot
        // see the screen, and a load failure stops at a dialog (2026-11-08, missing DLC).
        DialogLog.Install(harmony, Log);

        // Harness runs only: an autosave becomes the newest .DWGame, and the next --continue
        // run loads it instead of the pinned save (2026-11-10, two runs compared two games).
        if (AutosaveBlock.Enabled)
        {
            AutosaveBlock.Install(harmony, Log);
        }

        // A session means "generate the agreed galaxy", for BOTH roles. The client's copy
        // is a throwaway that only exists to give StartGameExisting a game context to
        // adopt the host's state into — which is what removes the need for players to
        // share a save file at all.
        if (MakeSave.Active || MakeSave.Session is not null) MakeSave.Install(harmony, Log);

        if (MeasureApply || NetSession.Active)
            ApplyState.Install(harmony, _writeToStream, _galaxyDataType, Log);

        var prefix = typeof(Determinism).GetMethod(nameof(ServerCyclePrefix), BindingFlags.NonPublic | BindingFlags.Static);
        harmony.Patch(target, new HarmonyMethod(prefix));
        Log($"# patched {serverType.Name}.{target.Name}");

        var started = DateTime.UtcNow;
        long lastSeen = -1;
        _watchdog = new Timer(_ =>
        {
            if (_finished) return;

            var now = Interlocked.Read(ref _cycleCount);
            var secs = (int)(DateTime.UtcNow - started).TotalSeconds;

            // A flat cycle count used to be the whole message, and it says nothing about
            // WHY. DW2 auto-pauses on empire messages and waits for a click, which in an
            // unattended run looks exactly like a hang.
            // Under DW2's own clock a pause does not stop the cycles -- the server is still
            // called every frame and does nothing -- so "is it paused" has to be asked, not
            // inferred from a flat count.
            if (now == lastSeen || IsPaused())
            {
                Log($"# watchdog {secs}s: {now} cycle(s) — {(now == lastSeen ? "STALLED" : "PAUSED")}. {DescribeStall()}");

                // A desync popup holds the pause on purpose; resuming here would let the
                // host run on while the players are still deciding.
                if (KeepRunning && Desync.HoldsPause)
                {
                    Log("# watchdog: not resuming -- a desync popup holds the pause");
                }
                else if (KeepRunning)
                {
                    ClearStall();
                }
            }
            else Log($"# watchdog {secs}s: {now} cycle(s)");

            lastSeen = now;
        }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

        Log("# cycle  bytes  hashA  hashB  stable");
    }

    /// <summary>
    /// The Harmony prefix. Runs our per-tick work, then decides whether DW2 simulates.
    ///
    /// A CLIENT DOES NOT SIMULATE. It has no authority over anything, and simulating is
    /// precisely what made it diverge: it built and lost different ships from the host, so
    /// its structure disagreed within a few summaries and it asked for a 4.4 MB correction
    /// every 20 seconds. With the simulation off, its world changes only when the host says
    /// so -- through deltas, in place, for a few hundred bytes.
    ///
    /// This is what a host-authoritative client is supposed to be, and it is why deltas can
    /// work at all: a client that keeps simulating would drift away from every delta it is
    /// sent, because DW2 is not deterministic.
    ///
    /// Our own work still runs first -- cycle counting, the command heartbeat, the clock --
    /// because returning false here only skips the ORIGINAL, not the prefix that decided it.
    /// Set DW2MP_CLIENT_SIMULATES=1 to restore the old behaviour for comparison.
    /// </summary>
    private static bool ServerCyclePrefix(object __instance, object[] __args)
    {
        OnServerCycle(__instance, __args);

        if (NetSession.Role != NetSession.NetRole.Client || ClientSimulates) return true;

        if (!_loggedSimulationStopped)
        {
            _loggedSimulationStopped = true;
            Log("# net[client]: local simulation STOPPED — the host's deltas move this world");
        }

        return false;
    }

    private static bool _loggedSimulationStopped;

    private static readonly bool ClientSimulates = Env("DW2MP_CLIENT_SIMULATES", "0") == "1";

    /// <summary>Harmony prefix. Must never throw: this runs inside the simulation loop.</summary>
    /// <summary>
    /// Under DW2's own clock, UpdateGameAsServer is called EVERY FRAME and runs a logic
    /// cycle only when GameLogicCycleLengthInMilliseconds (100) of wall time has passed
    /// since the last -- the same gate it applies itself, on DateTime.Now, regardless of
    /// game speed or pause. Counting every call made the tick run at frame rate: the first
    /// real-clock run sent the "hourly" safety full state after three minutes and would
    /// have sent a delta every 150 ms. So a tick is a call on which a logic cycle is due,
    /// which is ~10/s in either role and at any speed. FixedStep keeps counting every
    /// call, because there every call IS a cycle.
    /// </summary>
    private static bool LogicCycleDue(object server)
    {
        _cycleLengthField ??= AccessTools.Field(server.GetType(), "GameLogicCycleLengthInMilliseconds");
        double length = _cycleLengthField?.GetValue(server) is int ms && ms > 0 ? ms : 100;

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double elapsedMs = (now - _lastTickStamp) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (_lastTickStamp != 0 && elapsedMs < length) return false;

        _lastTickStamp = now;
        return true;
    }

    private static FieldInfo _cycleLengthField;
    private static long _lastTickStamp;

    private static void OnServerCycle(object __instance, object[] __args)
    {
        try
        {
            var galaxy = __args is { Length: > 0 } ? __args[0] : null;
            if (galaxy is null || !_galaxyType.IsInstanceOfType(galaxy)) return;

            if (!FixedStep.Enabled && !LogicCycleDue(__instance)) return;

            long n = Interlocked.Increment(ref _cycleCount);

            // A loaded save arrives PAUSED: the server cycles happily while Galaxy.Time
            // never moves, so nothing is ever simulated.
            _server = __instance;
            if (n == 1) StartTheClock(__instance);

            // Hand the galaxy to the apply measurement once the game has settled. This
            // sits ABOVE the _finished check on purpose: the two measurements are
            // independent, and coupling them meant a completed snapshot run silently
            // cancelled the apply measurement before it ever armed.
            if (MakeSave.Active || MakeSave.Session is not null) MakeSave.OnServerCycle();

            // Host: ship a full state every N ticks. No-op in client or offline roles.
            // __instance is the GameServer; the host needs it to inject relayed commands
            // into InputQueue.
            NetSession.SetServer(__instance);
            NetSession.HostTick(galaxy, n);
            NetSession.ClientHeartbeatTick(n);
            Desync.NoteTick(n);

            if (MeasureApply && ApplyState.Ready)
            {
                // Capture early, apply late, then watch. The gap between capture and
                // apply is what makes adoption falsifiable: the live clock must jump
                // BACKWARDS to the captured time, which nothing else would cause.
                if (n == CaptureAtCycles) ApplyState.Capture(galaxy);

                if (n == ApplyAfterCycles && ApplyState.HasCapture)
                {
                    Log($"# apply: arming at cycle {n}");
                    ApplyState.Arm(galaxy);
                }

                if (ApplyState.Applied) ApplyState.Observe(galaxy, n);
            }

            if (_finished) return;

            if (n == 1 || n % HeartbeatEvery == 0)
            {
                var t = (DateTime)_timeField.GetValue(galaxy);
                Log($"# cycle {n}: gameTime={t:yyyy-MM-dd HH:mm:ss.fff}");
            }

            if (n < _nextSnapshotCycle) return;

            lock (Gate)
            {
                if (_finished || n < _nextSnapshotCycle) return;
                _nextSnapshotCycle = n + SnapshotEveryCycles;
                Snapshot(galaxy, n);
            }
        }
        catch (Exception ex)
        {
            Log("ERROR in prefix: " + ex.GetType().Name + ": " + ex.Message);
            _finished = true;
        }
    }


    /// <summary>
    /// Why has the server stopped cycling? Reads the three states that can stop it, so a
    /// stall reports a cause instead of a flat number.
    /// </summary>
    private static bool IsPaused()
    {
        try
        {
            if (_server is { } server &&
                AccessTools.PropertyGetter(server.GetType(), "IsRunning")?.Invoke(server, null) is false) return true;
            var game = ApplyState.Game;
            var gameType = AccessTools.TypeByName("DistantWorlds2.DWGame");
            return game is not null && gameType is not null &&
                   AccessTools.Method(gameType, "GetGamePaused", Type.EmptyTypes)?.Invoke(game, null) is true;
        }
        catch { return false; }
    }

    private static string DescribeStall()
    {
        var parts = new List<string>();

        try
        {
            if (_server is { } server)
            {
                var running = AccessTools.PropertyGetter(server.GetType(), "IsRunning")?.Invoke(server, null);
                parts.Add($"GameServer.IsRunning={running?.ToString() ?? "?"}");
            }
            else parts.Add("no GameServer seen yet");

            var gameType = AccessTools.TypeByName("DistantWorlds2.DWGame");
            var game = ApplyState.Game;

            if (gameType is not null && game is not null)
            {
                var auto = AccessTools.Field(gameType, "AutoPaused")?.GetValue(game);
                if (auto is not null) parts.Add($"DWGame.AutoPaused={auto}");

                var paused = AccessTools.Method(gameType, "GetGamePaused", Type.EmptyTypes)?.Invoke(game, null);
                if (paused is not null) parts.Add($"GetGamePaused={paused}");
            }
        }
        catch (Exception ex) { parts.Add("probe failed: " + ex.GetType().Name); }

        return string.Join(", ", parts);
    }

    /// <summary>
    /// Resume a paused simulation.
    ///
    /// DW2 auto-pauses on empire messages and waits for a click. That is right for a
    /// single-player game at a keyboard and wrong here twice over: an unattended run has
    /// nobody to click, and in a networked session the host drives time, so a client
    /// pausing itself is a desync wearing a pause's clothes.
    ///
    /// Clearing AutoPaused as well as calling ResumeGame, because ResumeGame alone lets
    /// the next frame re-pause on the message still sitting there.
    /// </summary>
    private static void ClearStall()
    {
        try
        {
            var gameType = AccessTools.TypeByName("DistantWorlds2.DWGame");
            var game = ApplyState.Game;
            var server = _server;

            // No server means no galaxy was ever loaded (a load error or a dialog stopped it):
            // there is nothing to resume, and saying "resumed" sent a 2026-11-08 diagnosis the
            // wrong way for ten minutes.
            if (server is null)
            {
                Log("# watchdog: nothing to resume -- no GameServer has run, so no galaxy is loaded. Read data\\Logs\\SessionLog.txt for a load error or dialog.");
                return;
            }

            if (gameType is not null && game is not null)
            {
                var autoPausedField = AccessTools.Field(gameType, "AutoPaused");
                autoPausedField?.SetValue(game, false);
            }

            var resumeMethod = AccessTools.Method(server.GetType(), "ResumeGame");
            resumeMethod?.Invoke(server, null);
            Log("# watchdog: resumed the simulation (DW2 had paused it)");
        }
        catch (Exception ex)
        {
            Log("# watchdog: resume failed " + ex.GetType().Name + ": " + (ex.InnerException ?? ex).Message);
        }
    }
    /// <summary>
    /// Unpauses the simulation. GameServer.ResumeGame() is just _Stopwatch.Start();
    /// under FixedStep the stopwatch no longer drives anything, but the game still gates
    /// other work on being resumed, so it is still required.
    /// </summary>
    private static void StartTheClock(object server)
    {
        try
        {
            var type = server.GetType();
            var isRunning = AccessTools.PropertyGetter(type, "IsRunning")?.Invoke(server, null);
            Log($"# clock: IsRunning={isRunning} -> resuming (fixedStep={FixedStep.Enabled}, pinBlocks={FixedStep.PinBlockSizes})");

            AccessTools.Method(type, "ResumeGame")?.Invoke(server, null);

            // Only if asked. The harness used to force 4x here; in a lobby session the game
            // starts at DW2's own 1x and the host's speed buttons are the speed control.
            var speedEnv = Env("DW2MP_GAME_SPEED", "");
            if (!string.IsNullOrEmpty(speedEnv))
            {
                float speed = (float)EnvDouble("DW2MP_GAME_SPEED", 1);
                AccessTools.Method(type, "ChangeGameSpeed")?.Invoke(server, new object[] { speed });
                Log($"# clock: game speed forced to {speed}x by DW2MP_GAME_SPEED");
            }
        }
        catch (Exception ex)
        {
            Log("# clock: resume failed " + ex.GetType().Name + ": " + (ex.InnerException ?? ex).Message);
        }
    }

    private static void Snapshot(object galaxy, long cycle)
    {
        if (_snapshotsTaken == 0)
            Log($"# galaxy seed = {_seedField?.GetValue(galaxy)}");

        if (Env("DW2MP_MEASURE_TRANSFER", "0") == "1")
            StateTransfer.Measure(galaxy, _writeToStream, _galaxyDataType, Log);

        // Only the first serialisation is kept on disk: the second exists to prove the
        // instant was stable, and a stable pair is byte-identical anyway.
        string dumpName = $"{Env("DW2MP_RUN_LABEL", "run")}-cycle{cycle}.bin";
        bool reportNormalisation = _snapshotsTaken == 0;
        var (hashA, bytes) = HashGalaxy(galaxy, dumpName, reportNormalisation);
        var (hashB, _) = HashGalaxy(galaxy, null, false);

        bool stable = hashA == hashB && hashA is not null;

        Log(string.Format(CultureInfo.InvariantCulture,
            "{0,8}  {1,10}  {2}  {3}  {4}",
            cycle, bytes, hashA ?? "-", hashB ?? "-", stable ? "yes" : "NO"));

        if (++_snapshotsTaken < MaxSnapshots) return;

        _finished = true;
        Log("# run complete");

        if (!ExitWhenDone) return;

        Log("# exiting");
        ExitProcess(0);
    }

    /// <summary>
    /// Leave the process the way the game's own shutdown would. DWGame.Destroy is the only
    /// caller of RemoveSessionFile, and Environment.Exit skips Destroy, so every harness exit
    /// left data\SessionActive behind. On 2026-11-09 the next launch then hung on the game's
    /// "Send Error Information" prompt with nobody there to click.
    /// </summary>
    public static void ExitProcess(int exitCode)
    {
        try
        {
            var gameType = AccessTools.TypeByName("DistantWorlds2.DWGame");
            var removeSessionFile = gameType is null ? null : AccessTools.Method(gameType, "RemoveSessionFile");

            if (removeSessionFile is null)
            {
                Log("# exit: DWGame.RemoveSessionFile not found; data\\SessionActive may be left behind");
            }
            else
            {
                var target = removeSessionFile.IsStatic ? null : ApplyState.Game;
                removeSessionFile.Invoke(target, null);

                var lockGone = !File.Exists(SessionLockPath);
                Log($"# exit: DWGame.RemoveSessionFile called; data\\SessionActive removed = {lockGone}");
            }
        }
        catch (Exception ex)
        {
            var cause = ex.InnerException ?? ex;
            Log("# exit: RemoveSessionFile failed " + cause.GetType().Name + ": " + cause.Message);
        }

        Environment.Exit(exitCode);
    }

    /// <summary>The game's session lock, relative to the executable: the game's VFS roots at data\.</summary>
    private static string SessionLockPath => Path.Combine(AppContext.BaseDirectory, "data", "SessionActive");

    /// <summary>Read-only: says a stale lock is there and what it will do. It does not delete anything.</summary>
    private static void WarnIfStaleSessionLock()
    {
        try
        {
            if (!File.Exists(SessionLockPath))
            {
                return;
            }

            var marker = File.ReadAllText(SessionLockPath).Trim();
            Log($"# session: STALE LOCK data\\SessionActive ('{marker}') -- DW2 will stop at its 'Send Error Information' prompt before loading anything. An unattended run cannot continue: delete that file and relaunch.");
        }
        catch (Exception ex)
        {
            Log("# session: could not inspect data\\SessionActive " + ex.GetType().Name);
        }
    }

    /// <summary>
    /// Serialise the galaxy the way a save does, through SnapshotHash (which normalises the
    /// renderer's hull caches), and hash the result. When DW2MP_DUMP_DIR is set and a dump
    /// name is given, the hashed bytes are also written there (overwriting a file of the same
    /// name from an earlier run, so a stale dump can never pose as this run's). With
    /// reportNormalisation the log gets one line saying how many hulls were normalised, or a
    /// warning when the normalisation is missing or inconsistent.
    /// </summary>
    private static (string Hash, long Bytes) HashGalaxy(object galaxy, string dumpName, bool reportNormalisation)
    {
        try
        {
            var result = SnapshotHash.Compute(galaxy, _writeToStream, _galaxyDataType);
            byte[] raw = result.Raw;

            if (reportNormalisation)
            {
                if (!SnapshotHash.Installed)
                {
                    Log("# hash: WARNING hull model caches are NOT normalised (patch missing); a cycle-1 divergence may be the renderer, not the simulation");
                }
                else if (!result.Consistent)
                {
                    Log($"# hash: WARNING hull normalisation inconsistent ({result.Normalisation}); the hull stream layout may have changed, so the hash may still carry renderer state");
                }
                else
                {
                    Log($"# hash: normalised {result.Normalisation}");
                }
            }

            // Optionally keep the bytes. A hash tells you THAT two runs differ; only the
            // bytes tell you WHERE, which is the difference between "a timestamp field
            // in the header" and "float drift scattered through every entity". Those
            // need completely different responses.
            if (DumpDir is { Length: > 0 } && dumpName is { Length: > 0 })
            {
                try
                {
                    Directory.CreateDirectory(DumpDir);
                    var path = Path.Combine(DumpDir, dumpName);
                    File.WriteAllBytes(path, raw);
                }
                catch (Exception ex)
                {
                    Log("# dump failed: " + ex.Message);
                }
            }

            return (result.Hash, raw.LongLength);
        }
        catch (Exception ex)
        {
            var cause = ex.InnerException ?? ex;
            Log($"# serialise failed: {cause.GetType().Name}: {cause.Message}");
            return (null, 0);
        }
    }

    private static void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
            File.AppendAllText(LogPath, line + Environment.NewLine);
        }
        catch { }

        Console.WriteLine("[Dw2Mp/det] " + line);
    }

    private static string Env(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    private static int EnvInt(string name, int fallback) =>
        int.TryParse(Env(name, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static long EnvLong(string name, long fallback) =>
        long.TryParse(Env(name, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static double EnvDouble(string name, double fallback) =>
        double.TryParse(Env(name, ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
}
