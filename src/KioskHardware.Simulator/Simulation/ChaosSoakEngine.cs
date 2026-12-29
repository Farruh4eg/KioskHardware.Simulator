using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.EscPos;
using KioskHardware.Simulator.Diagnostics;
using KioskHardware.Simulator.Faults;

namespace KioskHardware.Simulator.Simulation
{
    public enum ChaosFailureKind
    {
        Deadlock,
        WireInterleaving,
        Invariant,
        Exception
    }

    public sealed class ChaosSoakOptions
    {
        public long StartSeed { get; set; } = 1;
        public long TotalRounds { get; set; } = 50; // 0 = infinite until cancelled or MaxDuration
        public int RoundDurationMs { get; set; } = 300;
        public int WatchdogTimeoutMs { get; set; } = 10000;
        public FaultProfile Profile { get; set; } = FaultProfile.Harsh;
        public TimeSpan? MaxDuration { get; set; }
        public string? OutputDirectory { get; set; }
        public bool StopOnFirstFailure { get; set; }
        public TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromMilliseconds(2500);
        public Func<long, long, SimulatedKiosk, CancellationToken, Task>? PostRoundHook { get; set; }
    }

    public sealed class ChaosFailureRecord
    {
        public long Round { get; }
        public long Seed { get; }
        public ChaosFailureKind FailureType { get; }
        public string InvariantName { get; }
        public string Message { get; }
        public DateTimeOffset TimestampUtc { get; }
        public string? DumpFilePath { get; }

        public ChaosFailureRecord(
            long round,
            long seed,
            ChaosFailureKind failureType,
            string invariantName,
            string message,
            DateTimeOffset timestampUtc,
            string? dumpFilePath)
        {
            Round = round;
            Seed = seed;
            FailureType = failureType;
            InvariantName = invariantName;
            Message = message;
            TimestampUtc = timestampUtc;
            DumpFilePath = dumpFilePath;
        }
    }

    public sealed class ChaosSoakProgress
    {
        public bool IsRunning { get; }
        public string ProfileName { get; }
        public long StartSeed { get; }
        public long CompletedRounds { get; }
        public long TargetRounds { get; } // 0 = forever
        public int RoundDurationMs { get; }
        public int WatchdogTimeoutMs { get; }
        public long TotalOps { get; }
        public long WireInterleavings { get; }
        public long Deadlocks { get; }
        public long InvariantFailures { get; }
        public long UnexpectedExceptions { get; }
        public long FailedRounds { get; }
        public double RoundsPerSec { get; }
        public double ElapsedMs { get; }
        public double WorkingSetMb { get; }
        public long LastRound { get; }
        public long LastSeed { get; }
        public string? OutputDirectory { get; }
        public string? CheckpointPath { get; }
        public IReadOnlyList<ChaosFailureRecord> RecentFailures { get; }

        public ChaosSoakProgress(
            bool isRunning,
            string profileName,
            long startSeed,
            long completedRounds,
            long targetRounds,
            int roundDurationMs,
            int watchdogTimeoutMs,
            long totalOps,
            long wireInterleavings,
            long deadlocks,
            long invariantFailures,
            long unexpectedExceptions,
            long failedRounds,
            double roundsPerSec,
            double elapsedMs,
            double workingSetMb,
            long lastRound,
            long lastSeed,
            string? outputDirectory,
            string? checkpointPath,
            IReadOnlyList<ChaosFailureRecord> recentFailures)
        {
            IsRunning = isRunning;
            ProfileName = profileName;
            StartSeed = startSeed;
            CompletedRounds = completedRounds;
            TargetRounds = targetRounds;
            RoundDurationMs = roundDurationMs;
            WatchdogTimeoutMs = watchdogTimeoutMs;
            TotalOps = totalOps;
            WireInterleavings = wireInterleavings;
            Deadlocks = deadlocks;
            InvariantFailures = invariantFailures;
            UnexpectedExceptions = unexpectedExceptions;
            FailedRounds = failedRounds;
            RoundsPerSec = roundsPerSec;
            ElapsedMs = elapsedMs;
            WorkingSetMb = workingSetMb;
            LastRound = lastRound;
            LastSeed = lastSeed;
            OutputDirectory = outputDirectory;
            CheckpointPath = checkpointPath;
            RecentFailures = recentFailures;
        }

        public static ChaosSoakProgress Idle() => new ChaosSoakProgress(
            isRunning: false,
            profileName: "Harsh",
            startSeed: 1,
            completedRounds: 0,
            targetRounds: 0,
            roundDurationMs: 300,
            watchdogTimeoutMs: 10000,
            totalOps: 0,
            wireInterleavings: 0,
            deadlocks: 0,
            invariantFailures: 0,
            unexpectedExceptions: 0,
            failedRounds: 0,
            roundsPerSec: 0,
            elapsedMs: 0,
            workingSetMb: Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1),
            lastRound: 0,
            lastSeed: 0,
            outputDirectory: null,
            checkpointPath: null,
            recentFailures: Array.Empty<ChaosFailureRecord>());
    }

    public sealed class ChaosSoakEngine
    {
        private const int MaxRecentFailuresInMemory = 50;
        private const int WireTapCapacity = 200;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly ChaosSoakOptions _options;
        private readonly FaultProfile _baseProfile;
        private readonly string? _outputDir;
        private readonly string? _checkpointPath;
        private readonly object _failuresSync = new object();
        private readonly object _diskSync = new object();
        private readonly Queue<ChaosFailureRecord> _recentFailures = new Queue<ChaosFailureRecord>();
        private readonly Stopwatch _stopwatch = new Stopwatch();

        private long _completedRounds;
        private long _totalOps;
        private long _wireInterleavings;
        private long _deadlocks;
        private long _invariantFailures;
        private long _unexpectedExceptions;
        private long _failedRounds;
        private long _lastRound;
        private long _lastSeed;
        private int _isRunning;

        public ChaosSoakEngine(ChaosSoakOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            if (_options.TotalRounds < 0)
                throw new ArgumentOutOfRangeException(nameof(options), "TotalRounds must be >= 0 (0 = forever).");
            if (_options.RoundDurationMs < 20)
                throw new ArgumentOutOfRangeException(nameof(options), "RoundDurationMs must be >= 20.");
            if (_options.WatchdogTimeoutMs < 200)
                throw new ArgumentOutOfRangeException(nameof(options), "WatchdogTimeoutMs must be >= 200.");

            _baseProfile = (_options.Profile ?? FaultProfile.Harsh).Clone();

            if (!string.IsNullOrWhiteSpace(_options.OutputDirectory))
            {
                _outputDir = _options.OutputDirectory!.Trim();
                _checkpointPath = Path.Combine(_outputDir, "progress.json");
            }
        }

        public ChaosSoakProgress CaptureProgress()
        {
            var running = Volatile.Read(ref _isRunning) != 0;
            var completed = Interlocked.Read(ref _completedRounds);
            var ops = Interlocked.Read(ref _totalOps);
            var interleavings = Interlocked.Read(ref _wireInterleavings);
            var deadlocks = Interlocked.Read(ref _deadlocks);
            var invariantFails = Interlocked.Read(ref _invariantFailures);
            var exceptions = Interlocked.Read(ref _unexpectedExceptions);
            var failedRounds = Interlocked.Read(ref _failedRounds);
            var lastRound = Interlocked.Read(ref _lastRound);
            var lastSeed = Interlocked.Read(ref _lastSeed);
            var elapsedMs = _stopwatch.Elapsed.TotalMilliseconds;
            var elapsedSec = elapsedMs / 1000.0;

            ChaosFailureRecord[] recent;
            lock (_failuresSync)
            {
                recent = _recentFailures.ToArray();
            }

            return new ChaosSoakProgress(
                isRunning: running,
                profileName: _baseProfile.Name,
                startSeed: _options.StartSeed,
                completedRounds: completed,
                targetRounds: _options.TotalRounds,
                roundDurationMs: _options.RoundDurationMs,
                watchdogTimeoutMs: _options.WatchdogTimeoutMs,
                totalOps: ops,
                wireInterleavings: interleavings,
                deadlocks: deadlocks,
                invariantFailures: invariantFails,
                unexpectedExceptions: exceptions,
                failedRounds: failedRounds,
                roundsPerSec: elapsedSec > 0.001 ? Math.Round(completed / elapsedSec, 2) : 0,
                elapsedMs: Math.Round(elapsedMs, 1),
                workingSetMb: Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1),
                lastRound: lastRound,
                lastSeed: lastSeed,
                outputDirectory: _outputDir,
                checkpointPath: _checkpointPath,
                recentFailures: recent);
        }

        public async Task<ChaosSoakProgress> RunAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _isRunning, 1) != 0)
                throw new InvalidOperationException("ChaosSoakEngine is already running.");

            EnsureOutputDirectorySafe();

            using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_options.MaxDuration.HasValue && _options.MaxDuration.Value > TimeSpan.Zero)
            {
                stopCts.CancelAfter(_options.MaxDuration.Value);
            }

            using var checkpointStopCts = CancellationTokenSource.CreateLinkedTokenSource(stopCts.Token);
            _stopwatch.Restart();

            Task? checkpointTask = null;
            if (_checkpointPath != null && _options.CheckpointInterval > TimeSpan.Zero)
            {
                checkpointTask = Task.Run(() => RunCheckpointLoopAsync(checkpointStopCts.Token));
            }

            try
            {
                long index = 0;
                while (!stopCts.IsCancellationRequested)
                {
                    if (_options.TotalRounds > 0 && index >= _options.TotalRounds)
                    {
                        break;
                    }

                    var roundNumber = index + 1;
                    var seed = _options.StartSeed + index;
                    index++;

                    var failed = await RunSingleRoundAsync(roundNumber, seed, stopCts.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref _completedRounds);
                    Interlocked.Exchange(ref _lastRound, roundNumber);
                    Interlocked.Exchange(ref _lastSeed, seed);

                    if (failed && _options.StopOnFirstFailure)
                    {
                        try { stopCts.Cancel(); } catch (ObjectDisposedException) { }
                        break;
                    }
                }
            }
            finally
            {
                checkpointStopCts.Cancel();
                if (checkpointTask != null)
                {
                    try { await checkpointTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
                }

                _stopwatch.Stop();
                Volatile.Write(ref _isRunning, 0);
                WriteCheckpointSafe();
            }

            return CaptureProgress();
        }

        private async Task<bool> RunSingleRoundAsync(long roundNumber, long seed, CancellationToken stopCt)
        {
            var intSeed = unchecked((int)(seed ^ (seed >> 32)));
            var roundRng = new Random(intSeed);
            var commandTimeout = TimeSpan.FromMilliseconds(150);

            var kiosk = new SimulatedKiosk(
                intSeed,
                _baseProfile.Clone(),
                initialUpperNotes: 200,
                initialLowerNotes: 200,
                initialPaperLines: 200,
                commandTimeout: commandTimeout);

            kiosk.Faults.ThreadSafe = true;
            kiosk.Trace.ThreadSafe = true;

            var puloonDelayMs = roundRng.Next(1, 5);
            var validatorDelayMs = roundRng.Next(1, 5);
            var coinDelayMs = roundRng.Next(1, 5);
            var modemDelayMs = roundRng.Next(1, 5);
            var printerDelayMs = roundRng.Next(1, 5);

            kiosk.DispenserDevice.WireDelay = TimeSpan.FromMilliseconds(puloonDelayMs);
            kiosk.ValidatorDevice.WireDelay = TimeSpan.FromMilliseconds(validatorDelayMs);
            kiosk.CoinDevice.WireDelay = TimeSpan.FromMilliseconds(coinDelayMs);
            kiosk.ModemDevice.WireDelay = TimeSpan.FromMilliseconds(modemDelayMs);
            kiosk.PrinterDeviceSim.WireDelay = TimeSpan.FromMilliseconds(printerDelayMs);

            var wireTap = kiosk.EnableWireTap(WireTapCapacity);
            var cashCodeLog = new CashCodeWireLog(WireTapCapacity);
            wireTap.OnFrame = frame =>
            {
                if (string.Equals(frame.Device, "CashCode", StringComparison.Ordinal))
                {
                    cashCodeLog.RecordFrame(frame);
                }
            };
            long roundOps = 0;
            var roundFailed = false;
            var roundCancelledEarly = false;
            var disposeBounded = false;
            var fatalErrors = new ConcurrentQueue<Exception>();

            using var workersCts = new CancellationTokenSource();
            using var setupCts = CancellationTokenSource.CreateLinkedTokenSource(stopCt);
            setupCts.CancelAfter(_options.WatchdogTimeoutMs);

            try
            {
                // Clean initial handshake before concurrent chaos starts.
                kiosk.Faults.FaultsEnabled = false;
                await kiosk.ConnectAllAsync(setupCts.Token).ConfigureAwait(false);
                await kiosk.Validator.EnableAllBillTypesAsync(withEscrow: true, setupCts.Token).ConfigureAwait(false);
                await kiosk.CoinAcceptor.PollOnceAsync(setupCts.Token).ConfigureAwait(false);
                kiosk.Faults.FaultsEnabled = true;

                kiosk.Validator.StartPolling();
                await kiosk.CoinAcceptor.StartPollingAsync(TimeSpan.FromMilliseconds(5), workersCts.Token).ConfigureAwait(false);

                var workerNames = new[]
                {
                    "PuloonTransactional",
                    "PuloonBackground",
                    "CashCodeChaos",
                    "CcTalkWorker",
                    "ModemWorker",
                    "PrinterVkp80Worker"
                };

                var workers = new Task[6];
                workers[0] = Task.Run(() => RunPuloonTransactionalWorkerAsync(
                    kiosk, intSeed, roundNumber, NewWorkerRng(intSeed, 1), workersCts, fatalErrors, () => Interlocked.Increment(ref roundOps)));
                workers[1] = Task.Run(() => RunPuloonBackgroundWorkerAsync(
                    kiosk, NewWorkerRng(intSeed, 2), workersCts, fatalErrors, () => Interlocked.Increment(ref roundOps)));
                workers[2] = Task.Run(() => RunCashCodeChaosWorkerAsync(
                    kiosk, validatorDelayMs, cashCodeLog, NewWorkerRng(intSeed, 3), workersCts, fatalErrors, () => Interlocked.Increment(ref roundOps)));
                workers[3] = Task.Run(() => RunCcTalkWorkerAsync(
                    kiosk, intSeed, roundNumber, NewWorkerRng(intSeed, 4), workersCts, fatalErrors, () => Interlocked.Increment(ref roundOps)));
                workers[4] = Task.Run(() => RunModemWorkerAsync(
                    kiosk, NewWorkerRng(intSeed, 5), workersCts, fatalErrors, () => Interlocked.Increment(ref roundOps)));
                workers[5] = Task.Run(() => RunPrinterWorkerAsync(
                    kiosk, NewWorkerRng(intSeed, 6), workersCts, fatalErrors, () => Interlocked.Increment(ref roundOps)));

                var allWorkersTask = Task.WhenAll(workers);
                try
                {
                    await Task.WhenAny(allWorkersTask, Task.Delay(_options.RoundDurationMs, stopCt)).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopCt.IsCancellationRequested)
                {
                    roundCancelledEarly = true;
                }

                try { workersCts.Cancel(); } catch (ObjectDisposedException) { }

                try
                {
                    await allWorkersTask.WaitAsync(TimeSpan.FromMilliseconds(_options.WatchdogTimeoutMs)).ConfigureAwait(false);
                }
                catch (TimeoutException ex)
                {
                    disposeBounded = true;
                    roundFailed = true;
                    var hung = new List<string>();
                    for (var i = 0; i < workers.Length; i++)
                    {
                        if (!workers[i].IsCompleted)
                        {
                            hung.Add(workerNames[i]);
                        }
                    }

                    var hungList = hung.Count > 0 ? string.Join(", ", hung) : "unknown";
                    RecordFailure(
                        roundNumber,
                        seed,
                        ChaosFailureKind.Deadlock,
                        "DeadlockWatchdog",
                        $"Workers did not stop within {_options.WatchdogTimeoutMs}ms after cancellation. Hung: {hungList}.",
                        ex,
                        kiosk,
                        wireTap,
                        cashCodeLog,
                        hungList);
                    return true;
                }

                // Quiet drain phase and invariant verification (also bounded by watchdog).
                using var drainCts = new CancellationTokenSource(_options.WatchdogTimeoutMs);
                kiosk.Faults.FaultsEnabled = false;
                kiosk.DispenserDevice.ClearPendingDisconnect();
                kiosk.ValidatorDevice.ClearPendingDisconnect();
                kiosk.CoinDevice.ClearPendingDisconnect();
                kiosk.ModemDevice.ClearPendingDisconnect();

                try
                {
                    await kiosk.Validator.StopPollingAsync().WaitAsync(drainCts.Token).ConfigureAwait(false);
                    await kiosk.CoinAcceptor.StopPollingAsync().WaitAsync(drainCts.Token).ConfigureAwait(false);

                    // Record interleavings even if a worker also threw a fatal error.
                    var interleavings = kiosk.TotalWireInterleavingCount;
                    if (interleavings > 0)
                    {
                        roundFailed = true;
                        Interlocked.Add(ref _wireInterleavings, interleavings);
                        var interEx = new KioskInvariantViolationException(
                            "NoWireInterleaving",
                            intSeed,
                            (int)roundNumber,
                            $"Detected {interleavings} unsynchronized concurrent wire access(es) " +
                            $"(Puloon={kiosk.DispenserDevice.WireInterleavingCount}, CashCode={kiosk.ValidatorDevice.WireInterleavingCount}, " +
                            $"CcTalk={kiosk.CoinDevice.WireInterleavingCount}, Modem={kiosk.ModemDevice.WireInterleavingCount}, " +
                            $"Printer={kiosk.PrinterDeviceSim.WireInterleavingCount}).");
                        RecordFailure(
                            roundNumber,
                            seed,
                            ChaosFailureKind.WireInterleaving,
                            interEx.InvariantName,
                            interEx.Message,
                            interEx,
                            kiosk,
                            wireTap,
                            cashCodeLog,
                            hungWorkers: null);
                    }

                    if (fatalErrors.TryDequeue(out var workerEx))
                    {
                        roundFailed = true;
                        var kind = workerEx is KioskInvariantViolationException
                            ? ChaosFailureKind.Invariant
                            : ChaosFailureKind.Exception;
                        var invName = (workerEx as KioskInvariantViolationException)?.InvariantName ?? workerEx.GetType().Name;
                        RecordFailure(
                            roundNumber,
                            seed,
                            kind,
                            invName,
                            workerEx.Message,
                            workerEx,
                            kiosk,
                            wireTap,
                            cashCodeLog,
                            hungWorkers: null);
                    }
                    else if (!roundFailed)
                    {
                        await DrainAndVerifyAllInvariantsAsync(kiosk, intSeed, roundNumber, seed, drainCts.Token)
                            .ConfigureAwait(false);

                        if (_options.PostRoundHook != null)
                        {
                            await _options.PostRoundHook(roundNumber, seed, kiosk, drainCts.Token).ConfigureAwait(false);
                        }
                    }
                }
                catch (TimeoutException ex)
                {
                    disposeBounded = true;
                    roundFailed = true;
                    RecordFailure(
                        roundNumber,
                        seed,
                        ChaosFailureKind.Deadlock,
                        "DrainWatchdog",
                        $"Quiet drain or recovery check timed out after {_options.WatchdogTimeoutMs}ms.",
                        ex,
                        kiosk,
                        wireTap,
                        cashCodeLog,
                        hungWorkers: "Drain/Recovery");
                }
                catch (OperationCanceledException ex) when (drainCts.IsCancellationRequested)
                {
                    disposeBounded = true;
                    roundFailed = true;
                    RecordFailure(
                        roundNumber,
                        seed,
                        ChaosFailureKind.Deadlock,
                        "DrainWatchdog",
                        $"Quiet drain or recovery check cancelled by watchdog after {_options.WatchdogTimeoutMs}ms.",
                        ex,
                        kiosk,
                        wireTap,
                        cashCodeLog,
                        hungWorkers: "Drain/Recovery");
                }
                catch (KioskInvariantViolationException ex)
                {
                    roundFailed = true;
                    var kind = string.Equals(ex.InvariantName, "NoWireInterleaving", StringComparison.Ordinal)
                        ? ChaosFailureKind.WireInterleaving
                        : ChaosFailureKind.Invariant;
                    if (kind == ChaosFailureKind.WireInterleaving)
                    {
                        Interlocked.Add(ref _wireInterleavings, Math.Max(1, kiosk.TotalWireInterleavingCount));
                    }

                    RecordFailure(
                        roundNumber,
                        seed,
                        kind,
                        ex.InvariantName,
                        ex.Message,
                        ex,
                        kiosk,
                        wireTap,
                        cashCodeLog,
                        hungWorkers: null);
                }
                catch (Exception ex)
                {
                    roundFailed = true;
                    RecordFailure(
                        roundNumber,
                        seed,
                        ChaosFailureKind.Exception,
                        ex.GetType().Name,
                        ex.Message,
                        ex,
                        kiosk,
                        wireTap,
                        cashCodeLog,
                        hungWorkers: null);
                }
            }
            catch (OperationCanceledException) when (stopCt.IsCancellationRequested && !setupCts.IsCancellationRequested)
            {
                // Graceful stop during setup.
                return false;
            }
            catch (OperationCanceledException ex) when (setupCts.IsCancellationRequested && !stopCt.IsCancellationRequested)
            {
                disposeBounded = true;
                roundFailed = true;
                RecordFailure(
                    roundNumber,
                    seed,
                    ChaosFailureKind.Deadlock,
                    "SetupWatchdog",
                    $"Initial kiosk connect/setup timed out after {_options.WatchdogTimeoutMs}ms.",
                    ex,
                    kiosk,
                    wireTap,
                    cashCodeLog,
                    hungWorkers: "Setup");
            }
            catch (Exception ex)
            {
                roundFailed = true;
                RecordFailure(
                    roundNumber,
                    seed,
                    ChaosFailureKind.Exception,
                    ex.GetType().Name,
                    ex.Message,
                    ex,
                    kiosk,
                    wireTap,
                    cashCodeLog,
                    hungWorkers: null);
            }
            finally
            {
                wireTap.OnFrame = null;
                Interlocked.Add(ref _totalOps, Interlocked.Read(ref roundOps));
                try
                {
                    workersCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                await DisposeKioskBoundedAsync(kiosk, disposeBounded ? 1000 : 2000).ConfigureAwait(false);
            }

            if (roundCancelledEarly && !roundFailed)
            {
                return false;
            }

            return roundFailed;
        }

        private static async Task DrainAndVerifyAllInvariantsAsync(
            SimulatedKiosk kiosk,
            int intSeed,
            long roundNumber,
            long seed,
            CancellationToken drainCt)
        {
            // Quiet drain for CashCode (without DiscardBuffers so any real RX-buffer shift bug surfaces).
            if (!kiosk.Validator.IsConnected || !kiosk.ValidatorDevice.IsOpen)
            {
                await SafeReconnectValidatorAsync(kiosk, drainCt).ConfigureAwait(false);
            }

            await kiosk.DrainValidatorEventsAsync(drainCt).ConfigureAwait(false);

            // Check core invariants (NoDoubleDispense is enforced on every dispense call).
            kiosk.VerifyAllInvariants(intSeed, (int)roundNumber, requireExactBillDrain: true);

            // Coin accounting sanity check.
            if (kiosk.AcceptedCoinsCount > kiosk.CoinDevice.TotalCoinsInserted)
            {
                throw new KioskInvariantViolationException(
                    "CashInAccounting",
                    intSeed,
                    (int)roundNumber,
                    $"Accepted coins ({kiosk.AcceptedCoinsCount}) exceeded physical coins inserted ({kiosk.CoinDevice.TotalCoinsInserted}).");
            }

            // Recovery / NoStuckLocks across all 5 devices with faults disabled.
            kiosk.DispenserDevice.ResetHardwareJamAndUnstall();
            if (!kiosk.Dispenser.IsConnected || !kiosk.DispenserDevice.IsOpen)
            {
                await kiosk.Dispenser.DisconnectAsync(drainCt).ConfigureAwait(false);
                await kiosk.Dispenser.ConnectAsync(SimulatedKiosk.DispenserPort, cancellationToken: drainCt).ConfigureAwait(false);
            }

            var puloonStatus = await kiosk.Dispenser.GetStatusAsync(drainCt).ConfigureAwait(false);
            if (!puloonStatus.Success)
            {
                throw new KioskInvariantViolationException(
                    "NoStuckLocks",
                    intSeed,
                    (int)roundNumber,
                    $"Puloon GetStatusAsync failed during clean recovery (status={puloonStatus.Status}).");
            }

            // CashCode responsiveness check.
            await kiosk.Validator.PollAsync(drainCt).ConfigureAwait(false);

            // ccTalk responsiveness check.
            if (!kiosk.CoinAcceptor.IsConnected || !kiosk.CoinDevice.IsOpen)
            {
                await kiosk.CoinAcceptor.DisconnectAsync(drainCt).ConfigureAwait(false);
                await kiosk.CoinAcceptor.ConnectAsync(SimulatedKiosk.CoinPort, cancellationToken: drainCt).ConfigureAwait(false);
            }

            if (!await kiosk.CoinAcceptor.SimplePollAsync(drainCt).ConfigureAwait(false))
            {
                throw new KioskInvariantViolationException(
                    "NoStuckLocks",
                    intSeed,
                    (int)roundNumber,
                    "ccTalk SimplePollAsync returned false during clean recovery.");
            }

            // Modem reconnect + AT ping check.
            kiosk.ModemDevice.ThrowOnNextClose = false;
            await kiosk.Modem.DisconnectAsync(drainCt).ConfigureAwait(false);
            await kiosk.Modem.ConnectAsync(SimulatedKiosk.ModemPort, cancellationToken: drainCt).ConfigureAwait(false);
            if (!await kiosk.Modem.PingAsync(drainCt).ConfigureAwait(false))
            {
                throw new KioskInvariantViolationException(
                    "NoStuckLocks",
                    intSeed,
                    (int)roundNumber,
                    "Modem PingAsync failed during clean recovery.");
            }

            // Printer status check.
            kiosk.PrinterDeviceSim.IsCoverOpen = false;
            kiosk.PrinterDeviceSim.IsPaperJammed = false;
            kiosk.PrinterDeviceSim.HasCutterError = false;
            if (!kiosk.Printer.IsOpen || !kiosk.PrinterDeviceSim.IsOpen)
            {
                await kiosk.Printer.CloseAsync(drainCt).ConfigureAwait(false);
                await kiosk.Printer.OpenAsync(drainCt).ConfigureAwait(false);
            }

            var printerStatus = await kiosk.Printer.GetStatusAsync(drainCt).ConfigureAwait(false);
            if (printerStatus.RawVkp80FullStatus == null)
            {
                throw new KioskInvariantViolationException(
                    "NoStuckLocks",
                    intSeed,
                    (int)roundNumber,
                    "VKP80II printer returned null RawVkp80FullStatus during clean recovery.");
            }

            _ = seed;
        }

        private static async Task SafeReconnectValidatorAsync(SimulatedKiosk kiosk, CancellationToken ct)
        {
            try
            {
                await kiosk.Validator.DisconnectAsync(ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
            }

            await kiosk.Validator.ConnectAsync(SimulatedKiosk.ValidatorPort, cancellationToken: ct).ConfigureAwait(false);
        }

        private static async Task RunPuloonTransactionalWorkerAsync(
            SimulatedKiosk kiosk,
            int intSeed,
            long roundNumber,
            Random rng,
            CancellationTokenSource workersCts,
            ConcurrentQueue<Exception> fatalErrors,
            Action onOp)
        {
            var ct = workersCts.Token;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (kiosk.IsCashoutLocked)
                    {
                        var probe = await kiosk.DispenseUpperAsync(1, ct).ConfigureAwait(false);
                        onOp();
                        if (probe != null)
                        {
                            throw new KioskInvariantViolationException(
                                "FailClosedLock",
                                intSeed,
                                (int)roundNumber,
                                "Locked Puloon dispenser allowed a dispense operation.");
                        }

                        kiosk.ResetCashoutLockAfterInspection();
                        if (!kiosk.Dispenser.IsConnected || !kiosk.DispenserDevice.IsOpen)
                        {
                            await kiosk.Dispenser.DisconnectAsync(ct).ConfigureAwait(false);
                            await kiosk.Dispenser.ConnectAsync(SimulatedKiosk.DispenserPort, cancellationToken: ct).ConfigureAwait(false);
                        }

                        continue;
                    }

                    if (!kiosk.Dispenser.IsConnected || !kiosk.DispenserDevice.IsOpen)
                    {
                        await kiosk.Dispenser.DisconnectAsync(ct).ConfigureAwait(false);
                        await kiosk.Dispenser.ConnectAsync(SimulatedKiosk.DispenserPort, cancellationToken: ct).ConfigureAwait(false);
                    }

                    var mode = rng.Next(3);
                    if (mode == 0)
                    {
                        await kiosk.DispenseUpperAsync(rng.Next(1, 3), ct).ConfigureAwait(false);
                    }
                    else if (mode == 1)
                    {
                        await kiosk.DispenseLowerAsync(rng.Next(1, 3), ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await kiosk.DispenseDualAsync(1, 1, ct).ConfigureAwait(false);
                    }

                    onOp();
                    await Task.Delay(rng.Next(1, 4), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (IsExpectedTransientException(ex))
                {
                    onOp();
                }
                catch (Exception ex)
                {
                    RecordFatalAndCancel(ex, fatalErrors, workersCts);
                    break;
                }
            }
        }

        private static async Task RunPuloonBackgroundWorkerAsync(
            SimulatedKiosk kiosk,
            Random rng,
            CancellationTokenSource workersCts,
            ConcurrentQueue<Exception> fatalErrors,
            Action onOp)
        {
            var ct = workersCts.Token;
            var iteration = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    iteration++;
                    if (!kiosk.Dispenser.IsConnected || !kiosk.DispenserDevice.IsOpen)
                    {
                        await kiosk.Dispenser.DisconnectAsync(ct).ConfigureAwait(false);
                        await kiosk.Dispenser.ConnectAsync(SimulatedKiosk.DispenserPort, cancellationToken: ct).ConfigureAwait(false);
                    }

                    if (iteration % 2 == 0)
                    {
                        await kiosk.Dispenser.GetRomVersionAsync(ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await kiosk.Dispenser.GetStatusAsync(ct).ConfigureAwait(false);
                    }

                    onOp();

                    if (rng.Next(20) == 0)
                    {
                        kiosk.DispenserDevice.PowerCycle();
                        onOp();
                    }

                    await Task.Delay(rng.Next(1, 4), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (IsExpectedTransientException(ex))
                {
                    onOp();
                }
                catch (Exception ex)
                {
                    RecordFatalAndCancel(ex, fatalErrors, workersCts);
                    break;
                }
            }
        }

        private static async Task RunCashCodeChaosWorkerAsync(
            SimulatedKiosk kiosk,
            int wireDelayMs,
            CashCodeWireLog cashCodeLog,
            Random rng,
            CancellationTokenSource workersCts,
            ConcurrentQueue<Exception> fatalErrors,
            Action onOp)
        {
            var ct = workersCts.Token;
            var opIndex = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    opIndex++;
                    if (!kiosk.Validator.IsConnected || !kiosk.ValidatorDevice.IsOpen)
                    {
                        await SafeReconnectValidatorAsync(kiosk, ct).ConfigureAwait(false);
                        await kiosk.Validator.EnableAllBillTypesAsync(withEscrow: true, ct).ConfigureAwait(false);
                        onOp();
                    }

                    if (!kiosk.ValidatorDevice.HasPendingBillEvent && rng.Next(3) == 0)
                    {
                        var returnBill = rng.Next(10) < 3;
                        if (returnBill)
                        {
                            kiosk.ConfigureNextEscrowActionReturn();
                        }

                        var billCode = (byte)rng.Next(0, 6);
                        cashCodeLog.RecordMarker($"INSERT_BILL code=0x{billCode:X2} action={(returnBill ? "Return" : "Stack")}");
                        kiosk.ValidatorDevice.InsertBill(billCode);
                        onOp();
                    }

                    // Periodically cancel a command mid-read via a short CancellationToken
                    // to stress RX-buffer alignment and prevent double-crediting bugs.
                    var shouldCancelMidRead = rng.Next(10) < 3;
                    if (shouldCancelMidRead)
                    {
                        var cancelMs = wireDelayMs + rng.Next(1, wireDelayMs + 2);
                        using var shortCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        shortCts.CancelAfter(cancelMs);
                        try
                        {
                            switch (opIndex % 3)
                            {
                                case 0:
                                    await kiosk.Validator.DisableBillTypesAsync(shortCts.Token).ConfigureAwait(false);
                                    break;
                                case 1:
                                    await kiosk.Validator.EnableAllBillTypesAsync(withEscrow: true, shortCts.Token).ConfigureAwait(false);
                                    break;
                                default:
                                    await kiosk.Validator.IdentifyAsync(shortCts.Token).ConfigureAwait(false);
                                    break;
                            }
                            onOp();
                        }
                        catch (OperationCanceledException) when (shortCts.IsCancellationRequested && !ct.IsCancellationRequested)
                        {
                            onOp();
                        }
                    }
                    else
                    {
                        switch (opIndex % 5)
                        {
                            case 0:
                                await kiosk.Validator.DisableBillTypesAsync(ct).ConfigureAwait(false);
                                break;
                            case 1:
                                await kiosk.Validator.EnableAllBillTypesAsync(withEscrow: true, ct).ConfigureAwait(false);
                                break;
                            case 2:
                                await kiosk.Validator.IdentifyAsync(ct).ConfigureAwait(false);
                                break;
                            case 3:
                                await kiosk.Validator.ReturnAsync(ct).ConfigureAwait(false);
                                break;
                            default:
                                await kiosk.Validator.StackAsync(ct).ConfigureAwait(false);
                                break;
                        }
                        onOp();
                    }

                    await Task.Delay(rng.Next(1, 5), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (IsExpectedTransientException(ex))
                {
                    onOp();
                }
                catch (Exception ex)
                {
                    RecordFatalAndCancel(ex, fatalErrors, workersCts);
                    break;
                }
            }
        }

        private static async Task RunCcTalkWorkerAsync(
            SimulatedKiosk kiosk,
            int intSeed,
            long roundNumber,
            Random rng,
            CancellationTokenSource workersCts,
            ConcurrentQueue<Exception> fatalErrors,
            Action onOp)
        {
            var ct = workersCts.Token;
            var iteration = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    iteration++;
                    if (!kiosk.CoinAcceptor.IsConnected || !kiosk.CoinDevice.IsOpen)
                    {
                        await kiosk.CoinAcceptor.DisconnectAsync(ct).ConfigureAwait(false);
                        await kiosk.CoinAcceptor.ConnectAsync(SimulatedKiosk.CoinPort, cancellationToken: ct).ConfigureAwait(false);
                        onOp();
                    }

                    // Keep pending coins below the 5-slot ccTalk ring buffer depth.
                    if (kiosk.CoinDevice.TotalCoinsInserted - kiosk.AcceptedCoinsCount < 3)
                    {
                        kiosk.CoinDevice.InsertCoin((byte)rng.Next(1, 5));
                        onOp();
                    }

                    var action = iteration % 4;
                    if (action == 0)
                    {
                        await kiosk.CoinAcceptor.DisableAcceptanceAsync(ct).ConfigureAwait(false);
                        onOp();
                    }
                    else if (action == 1)
                    {
                        await kiosk.CoinAcceptor.EnableAcceptanceAsync(0xFFFF, ct).ConfigureAwait(false);
                        onOp();
                    }
                    else if (action == 2)
                    {
                        await Task.WhenAll(
                            kiosk.CoinAcceptor.DisableAcceptanceAsync(ct),
                            kiosk.CoinAcceptor.StopPollingAsync()).ConfigureAwait(false);
                        onOp();
                        await kiosk.CoinAcceptor.StartPollingAsync(TimeSpan.FromMilliseconds(5), ct).ConfigureAwait(false);
                    }

                    if (kiosk.CoinDevice.EventCounter >= 3 && rng.Next(15) == 0)
                    {
                        await kiosk.CoinAcceptor.StopPollingAsync().ConfigureAwait(false);
                        kiosk.CoinDevice.PowerCycle();
                        var coinsAfterReset = rng.Next(1, 3);
                        for (var c = 0; c < coinsAfterReset; c++)
                        {
                            kiosk.CoinDevice.InsertCoin((byte)rng.Next(1, 5));
                        }

                        var poll = await kiosk.CoinAcceptor.PollOnceAsync(ct).ConfigureAwait(false);
                        onOp();
                        if (poll.LostEventsCount > 0)
                        {
                            throw new KioskInvariantViolationException(
                                "CcTalkFalseWraparound",
                                intSeed,
                                (int)roundNumber,
                                $"False wraparound after PowerCycle: coinsAfterReset={coinsAfterReset}, counter={poll.EventCounter}, new={poll.NewEventsCount}, lost={poll.LostEventsCount}, resetDetected={poll.CounterResetDetected}.");
                        }

                        await kiosk.CoinAcceptor.StartPollingAsync(TimeSpan.FromMilliseconds(5), ct).ConfigureAwait(false);
                    }

                    await Task.Delay(rng.Next(2, 6), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (IsExpectedTransientException(ex))
                {
                    onOp();
                }
                catch (Exception ex)
                {
                    RecordFatalAndCancel(ex, fatalErrors, workersCts);
                    break;
                }
            }
        }

        private static async Task RunModemWorkerAsync(
            SimulatedKiosk kiosk,
            Random rng,
            CancellationTokenSource workersCts,
            ConcurrentQueue<Exception> fatalErrors,
            Action onOp)
        {
            var ct = workersCts.Token;
            var innerRngA = new Random(rng.Next());
            var innerRngB = new Random(rng.Next());

            var taskA = Task.Run(async () =>
            {
                var i = 0;
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        i++;
                        if (!kiosk.Modem.IsConnected || !kiosk.ModemDevice.IsOpen)
                        {
                            await kiosk.Modem.ConnectAsync(SimulatedKiosk.ModemPort, cancellationToken: ct).ConfigureAwait(false);
                        }

                        switch (i % 4)
                        {
                            case 0:
                                await kiosk.Modem.PingAsync(ct).ConfigureAwait(false);
                                break;
                            case 1:
                                await kiosk.Modem.GetSignalQualityAsync(ct).ConfigureAwait(false);
                                break;
                            case 2:
                                await kiosk.Modem.ExecuteUssdAsync("*100#", cancellationToken: ct).ConfigureAwait(false);
                                break;
                            default:
                                var nextSlot = kiosk.ModemDevice.ActiveSimSlot == 0 ? 1 : 0;
                                await kiosk.Modem.SwitchSimSlotAsync(nextSlot, ct).ConfigureAwait(false);
                                break;
                        }

                        onOp();
                        await Task.Delay(innerRngA.Next(1, 5), ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex) when (IsExpectedTransientException(ex))
                    {
                        onOp();
                    }
                    catch (Exception ex)
                    {
                        RecordFatalAndCancel(ex, fatalErrors, workersCts);
                        break;
                    }
                }
            });

            var taskB = Task.Run(async () =>
            {
                var i = 0;
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        i++;
                        if (i % 4 == 0)
                        {
                            kiosk.ModemDevice.ThrowOnNextClose = true;
                            kiosk.ModemDevice.SimulatePhysicalUsbDisconnect();
                            try
                            {
                                await kiosk.Modem.DisconnectAsync(ct).ConfigureAwait(false);
                            }
                            catch (IOException)
                            {
                            }

                            onOp();
                            await kiosk.Modem.ConnectAsync(SimulatedKiosk.ModemPort, cancellationToken: ct).ConfigureAwait(false);
                            onOp();
                        }
                        else
                        {
                            await kiosk.Modem.GetSignalQualityAsync(ct).ConfigureAwait(false);
                            onOp();
                        }

                        await Task.Delay(innerRngB.Next(2, 8), ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex) when (IsExpectedTransientException(ex))
                    {
                        onOp();
                    }
                    catch (Exception ex)
                    {
                        RecordFatalAndCancel(ex, fatalErrors, workersCts);
                        break;
                    }
                }
            });

            await Task.WhenAll(taskA, taskB).ConfigureAwait(false);
        }

        private static async Task RunPrinterWorkerAsync(
            SimulatedKiosk kiosk,
            Random rng,
            CancellationTokenSource workersCts,
            ConcurrentQueue<Exception> fatalErrors,
            Action onOp)
        {
            var ct = workersCts.Token;
            var innerRngA = new Random(rng.Next());
            var innerRngB = new Random(rng.Next());

            var printTask = Task.Run(async () =>
            {
                var job = 0;
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        job++;
                        if (!kiosk.Printer.IsOpen || !kiosk.PrinterDeviceSim.IsOpen)
                        {
                            await kiosk.Printer.CloseAsync(ct).ConfigureAwait(false);
                            await kiosk.Printer.OpenAsync(ct).ConfigureAwait(false);
                        }

                        if (kiosk.PrinterDeviceSim.PaperLinesRemaining < 40 || innerRngA.Next(25) == 0)
                        {
                            kiosk.PrinterDeviceSim.ReplacePaperRoll(200);
                            onOp();
                        }
                        else if (innerRngA.Next(15) == 0)
                        {
                            kiosk.PrinterDeviceSim.IsCoverOpen = !kiosk.PrinterDeviceSim.IsCoverOpen;
                            onOp();
                        }

                        var receipt = new EscPosReceiptBuilder()
                            .Initialize()
                            .SelectCodePage(EscPosCodePage.Pc866)
                            .Line($"ЧЕК ОПЛАТЫ №{job}")
                            .QrCode($"https://example.invalid/receipt/{job}")
                            .Feed(1)
                            .Cut(EscPosCutMode.Partial)
                            .Vkp80PresenterEject()
                            .Build();

                        await kiosk.Printer.PrintAsync(receipt, ct).ConfigureAwait(false);
                        onOp();
                        await Task.Delay(innerRngA.Next(1, 5), ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex) when (IsExpectedTransientException(ex))
                    {
                        onOp();
                    }
                    catch (Exception ex)
                    {
                        RecordFatalAndCancel(ex, fatalErrors, workersCts);
                        break;
                    }
                }
            });

            var statusTask = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        if (!kiosk.Printer.IsOpen || !kiosk.PrinterDeviceSim.IsOpen)
                        {
                            await kiosk.Printer.CloseAsync(ct).ConfigureAwait(false);
                            await kiosk.Printer.OpenAsync(ct).ConfigureAwait(false);
                        }

                        await kiosk.Printer.GetStatusAsync(ct).ConfigureAwait(false);
                        onOp();
                        await Task.Delay(innerRngB.Next(1, 4), ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex) when (IsExpectedTransientException(ex))
                    {
                        onOp();
                    }
                    catch (Exception ex)
                    {
                        RecordFatalAndCancel(ex, fatalErrors, workersCts);
                        break;
                    }
                }
            });

            await Task.WhenAll(printTask, statusTask).ConfigureAwait(false);
        }

        private static Random NewWorkerRng(int intSeed, int workerId)
            => new Random(unchecked((intSeed * 397) ^ workerId));

        private static bool IsExpectedTransientException(Exception ex)
        {
            if (ex is IOException || ex is TimeoutException || ex is InvalidDataException)
                return true;

            if (ex is InvalidOperationException ioe)
            {
                var msg = ioe.Message ?? string.Empty;
                return msg.IndexOf("closed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       msg.IndexOf("not open", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       msg.IndexOf("not connected", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       msg.IndexOf("disconnect", StringComparison.OrdinalIgnoreCase) >= 0;
            }

            return false;
        }

        private static void RecordFatalAndCancel(
            Exception ex,
            ConcurrentQueue<Exception> fatalErrors,
            CancellationTokenSource workersCts)
        {
            fatalErrors.Enqueue(ex);
            try { workersCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        private static async Task DisposeKioskBoundedAsync(SimulatedKiosk kiosk, int timeoutMs)
        {
            try
            {
                await kiosk.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup when a round deadlocked.
            }
        }

        private void RecordFailure(
            long round,
            long seed,
            ChaosFailureKind failureType,
            string invariantName,
            string message,
            Exception ex,
            SimulatedKiosk kiosk,
            WireTap wireTap,
            CashCodeWireLog cashCodeLog,
            string? hungWorkers)
        {
            Interlocked.Increment(ref _failedRounds);
            switch (failureType)
            {
                case ChaosFailureKind.Deadlock:
                    Interlocked.Increment(ref _deadlocks);
                    break;
                case ChaosFailureKind.Invariant:
                    Interlocked.Increment(ref _invariantFailures);
                    break;
                case ChaosFailureKind.Exception:
                    Interlocked.Increment(ref _unexpectedExceptions);
                    break;
            }

            var now = DateTimeOffset.UtcNow;
            var dumpPath = WriteFailureDumpSafe(round, seed, failureType, invariantName, message, ex, kiosk, wireTap, cashCodeLog, hungWorkers, now);

            var record = new ChaosFailureRecord(round, seed, failureType, invariantName, message, now, dumpPath);
            lock (_failuresSync)
            {
                if (_recentFailures.Count >= MaxRecentFailuresInMemory)
                {
                    _recentFailures.Dequeue();
                }

                _recentFailures.Enqueue(record);
            }
        }

        private string? WriteFailureDumpSafe(
            long round,
            long seed,
            ChaosFailureKind failureType,
            string invariantName,
            string message,
            Exception ex,
            SimulatedKiosk kiosk,
            WireTap wireTap,
            CashCodeWireLog cashCodeLog,
            string? hungWorkers,
            DateTimeOffset timestamp)
        {
            if (_outputDir == null)
                return null;

            try
            {
                var fileName = $"fail_chaos_round_{round}_seed_{seed}.txt";
                var fullPath = Path.Combine(_outputDir, fileName);

                var sb = new StringBuilder();
                sb.AppendLine($"Timestamp: {timestamp:O}");
                sb.AppendLine($"Round: {round}");
                sb.AppendLine($"Seed: {seed}");
                sb.AppendLine($"Profile: {_baseProfile.Name}");
                sb.AppendLine($"RoundDurationMs: {_options.RoundDurationMs}");
                sb.AppendLine($"WatchdogTimeoutMs: {_options.WatchdogTimeoutMs}");
                sb.AppendLine($"FailureType: {failureType}");
                sb.AppendLine($"Invariant: {invariantName}");
                sb.AppendLine($"Message: {message}");
                if (!string.IsNullOrWhiteSpace(hungWorkers))
                {
                    sb.AppendLine($"HungWorkers: {hungWorkers}");
                }

                sb.AppendLine();
                sb.AppendLine("Exception:");
                sb.AppendLine(ex.ToString());

                sb.AppendLine();
                sb.AppendLine("Final KioskSnapshot:");
                try
                {
                    var snapshot = kiosk.CaptureSnapshot(maxWireFrames: 0, maxTraceEntries: 40);
                    sb.AppendLine(JsonSerializer.Serialize(snapshot, JsonOptions));
                }
                catch (Exception snapEx)
                {
                    sb.AppendLine($"Failed to capture snapshot: {snapEx.Message}");
                }

                sb.AppendLine();
                sb.AppendLine("Wire Frames (last 200, idle polls collapsed):");
                try
                {
                    var frames = wireTap.GetRecent(WireTapCapacity);
                    AppendCollapsedWireFrames(sb, frames);
                }
                catch (Exception wireEx)
                {
                    sb.AppendLine($"Failed to read wire frames: {wireEx.Message}");
                }

                sb.AppendLine();
                sb.AppendLine("CashCode Detailed History (un-evicted, last 200 non-idle events):");
                try
                {
                    foreach (var line in cashCodeLog.SnapshotLines())
                    {
                        sb.AppendLine(line);
                    }
                }
                catch (Exception ccEx)
                {
                    sb.AppendLine($"Failed to read CashCode history: {ccEx.Message}");
                }

                var logLine = $"{timestamp:O} | round={round} | seed={seed} | type={failureType} | invariant={invariantName} | {message}{Environment.NewLine}";

                lock (_diskSync)
                {
                    Directory.CreateDirectory(_outputDir);
                    File.WriteAllText(fullPath, sb.ToString(), Encoding.UTF8);
                    File.AppendAllText(Path.Combine(_outputDir, "chaos-failures.log"), logLine, Encoding.UTF8);
                }

                return fullPath;
            }
            catch
            {
                return null;
            }
        }

        private async Task RunCheckpointLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_options.CheckpointInterval, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                WriteCheckpointSafe();
            }
        }

        private void EnsureOutputDirectorySafe()
        {
            if (_outputDir == null)
                return;

            try
            {
                lock (_diskSync)
                {
                    Directory.CreateDirectory(_outputDir);
                }
            }
            catch
            {
                // Disk errors must never crash the chaos runner.
            }
        }

        private void WriteCheckpointSafe()
        {
            if (_checkpointPath == null || _outputDir == null)
                return;

            try
            {
                var snapshot = CaptureProgress();
                var json = JsonSerializer.Serialize(snapshot, JsonOptions);
                var tmpPath = _checkpointPath + ".tmp";

                lock (_diskSync)
                {
                    Directory.CreateDirectory(_outputDir);
                    File.WriteAllText(tmpPath, json, Encoding.UTF8);
                    File.Move(tmpPath, _checkpointPath, overwrite: true);
                }
            }
            catch
            {
                // Disk errors must never crash the chaos runner.
            }
        }

        private static string? GetIdlePollStateLabel(WireFrame frame)
        {
            if (!string.Equals(frame.Device, "CashCode", StringComparison.Ordinal) ||
                frame.Direction != WireDirection.Rx)
            {
                return null;
            }

            if (string.Equals(frame.Note, "STATE 0x14 (Idling)", StringComparison.Ordinal))
                return "Idling";
            if (string.Equals(frame.Note, "STATE 0x19 (UnitDisabled)", StringComparison.Ordinal))
                return "UnitDisabled";

            return null;
        }

        private static bool IsCashCodePollTx(WireFrame frame) =>
            string.Equals(frame.Device, "CashCode", StringComparison.Ordinal) &&
            frame.Direction == WireDirection.Tx &&
            string.Equals(frame.Note, "CCNet Poll", StringComparison.Ordinal);

        private static void AppendCollapsedWireFrames(StringBuilder sb, IReadOnlyList<WireFrame> frames)
        {
            string? pendingIdleLabel = null;
            var pendingIdleCount = 0;

            void FlushIdle()
            {
                if (pendingIdleCount > 0 && pendingIdleLabel != null)
                {
                    sb.AppendLine($"(collapsed {pendingIdleCount} x Poll->{pendingIdleLabel})");
                    pendingIdleCount = 0;
                    pendingIdleLabel = null;
                }
            }

            for (var i = 0; i < frames.Count; i++)
            {
                var f = frames[i];
                if (i + 1 < frames.Count && IsCashCodePollTx(f))
                {
                    var idleLabel = GetIdlePollStateLabel(frames[i + 1]);
                    if (idleLabel != null)
                    {
                        if (pendingIdleLabel == idleLabel)
                        {
                            pendingIdleCount++;
                        }
                        else
                        {
                            FlushIdle();
                            pendingIdleLabel = idleLabel;
                            pendingIdleCount = 1;
                        }

                        i++;
                        continue;
                    }
                }

                FlushIdle();
                sb.AppendLine($"#{f.Sequence} [{f.Timestamp:HH:mm:ss.fff}] [{f.Device}] [{f.Direction}] {f.HexBytes} | {f.Note}");
            }

            FlushIdle();
        }

        private sealed class CashCodeWireLog
        {
            private readonly object _sync = new object();
            private readonly int _capacity;
            private readonly Queue<string> _entries = new Queue<string>();
            private WireFrame? _pendingPollTx;
            private string? _collapsedIdleLabel;
            private int _collapsedIdleCount;

            public CashCodeWireLog(int capacity)
            {
                _capacity = Math.Max(16, capacity);
            }

            public void RecordMarker(string marker)
            {
                var line = $"[{DateTimeOffset.UtcNow:HH:mm:ss.fff}] [Marker] {marker}";
                lock (_sync)
                {
                    FlushPendingPollLocked();
                    FlushCollapsedIdleLocked();
                    EnqueueLocked(line);
                }
            }

            public void RecordFrame(WireFrame frame)
            {
                lock (_sync)
                {
                    if (_pendingPollTx != null)
                    {
                        var idleLabel = GetIdlePollStateLabel(frame);
                        if (idleLabel != null)
                        {
                            _pendingPollTx = null;
                            if (_collapsedIdleLabel == idleLabel)
                            {
                                _collapsedIdleCount++;
                            }
                            else
                            {
                                FlushCollapsedIdleLocked();
                                _collapsedIdleLabel = idleLabel;
                                _collapsedIdleCount = 1;
                            }
                            return;
                        }

                        FlushPendingPollLocked();
                    }

                    if (IsCashCodePollTx(frame))
                    {
                        _pendingPollTx = frame;
                        return;
                    }

                    FlushCollapsedIdleLocked();
                    EnqueueLocked(FormatFrame(frame));
                }
            }

            public IReadOnlyList<string> SnapshotLines()
            {
                lock (_sync)
                {
                    FlushPendingPollLocked();
                    FlushCollapsedIdleLocked();
                    return _entries.ToArray();
                }
            }

            private void FlushPendingPollLocked()
            {
                if (_pendingPollTx == null)
                    return;

                var poll = _pendingPollTx;
                _pendingPollTx = null;
                FlushCollapsedIdleLocked();
                EnqueueLocked(FormatFrame(poll));
            }

            private void FlushCollapsedIdleLocked()
            {
                if (_collapsedIdleCount <= 0 || _collapsedIdleLabel == null)
                    return;

                EnqueueLocked($"(collapsed {_collapsedIdleCount} x Poll->{_collapsedIdleLabel})");
                _collapsedIdleCount = 0;
                _collapsedIdleLabel = null;
            }

            private void EnqueueLocked(string line)
            {
                if (_entries.Count >= _capacity)
                {
                    _entries.Dequeue();
                }

                _entries.Enqueue(line);
            }

            private static string FormatFrame(WireFrame f)
                => $"#{f.Sequence} [{f.Timestamp:HH:mm:ss.fff}] [{f.Direction}] {f.HexBytes} | {f.Note}";
        }
    }
}
