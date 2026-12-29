using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.Simulator.Faults;

namespace KioskHardware.Simulator.Simulation
{
    public readonly struct SoakSeedOutcome
    {
        public int Operations { get; }
        public int Faults { get; }
        public int InvariantChecks { get; }
        public FaultBreakdown Breakdown { get; }

        public SoakSeedOutcome(int operations, int faults, int invariantChecks, FaultBreakdown breakdown)
        {
            Operations = operations;
            Faults = faults;
            InvariantChecks = invariantChecks;
            Breakdown = breakdown;
        }
    }

    public sealed class SoakFuzzOptions
    {
        public long StartSeed { get; set; } = 1;
        public long TotalSeeds { get; set; } = 200; // 0 = infinite until cancelled or MaxDuration
        public int StepsPerSeed { get; set; } = 35;
        public FaultProfile Profile { get; set; } = FaultProfile.Harsh;
        public int DegreeOfParallelism { get; set; } = Environment.ProcessorCount;
        public TimeSpan? MaxDuration { get; set; }
        public bool StopOnFirstFailure { get; set; }
        public string? OutputDirectory { get; set; }
        public TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromMilliseconds(2500);
        public Func<long, int, FaultProfile, CancellationToken, Task<SoakSeedOutcome>>? CustomSeedExecutor { get; set; }
    }

    public sealed class SoakFailureRecord
    {
        public long Seed { get; }
        public int Step { get; }
        public string InvariantName { get; }
        public string Message { get; }
        public DateTimeOffset TimestampUtc { get; }
        public string? DumpFilePath { get; }

        public SoakFailureRecord(
            long seed,
            int step,
            string invariantName,
            string message,
            DateTimeOffset timestampUtc,
            string? dumpFilePath)
        {
            Seed = seed;
            Step = step;
            InvariantName = invariantName;
            Message = message;
            TimestampUtc = timestampUtc;
            DumpFilePath = dumpFilePath;
        }
    }

    public sealed class SoakFaultCounts
    {
        public long AckDropBefore { get; }
        public long AckDropAfter { get; }
        public long ResponseTimeoutAfterAck { get; }
        public long TruncatedFrame { get; }
        public long CorruptChecksum { get; }
        public long LeadingNoise { get; }
        public long ChunkedRead { get; }
        public long PortDisconnect { get; }
        public long StallAfterDispense { get; }

        public long Total =>
            AckDropBefore +
            AckDropAfter +
            ResponseTimeoutAfterAck +
            TruncatedFrame +
            CorruptChecksum +
            LeadingNoise +
            ChunkedRead +
            PortDisconnect +
            StallAfterDispense;

        public static SoakFaultCounts Empty { get; } = new SoakFaultCounts(0, 0, 0, 0, 0, 0, 0, 0, 0);

        public SoakFaultCounts(
            long ackDropBefore,
            long ackDropAfter,
            long responseTimeoutAfterAck,
            long truncatedFrame,
            long corruptChecksum,
            long leadingNoise,
            long chunkedRead,
            long portDisconnect,
            long stallAfterDispense)
        {
            AckDropBefore = ackDropBefore;
            AckDropAfter = ackDropAfter;
            ResponseTimeoutAfterAck = responseTimeoutAfterAck;
            TruncatedFrame = truncatedFrame;
            CorruptChecksum = corruptChecksum;
            LeadingNoise = leadingNoise;
            ChunkedRead = chunkedRead;
            PortDisconnect = portDisconnect;
            StallAfterDispense = stallAfterDispense;
        }

        public long GetCount(FaultKind kind) => kind switch
        {
            FaultKind.AckDropBefore => AckDropBefore,
            FaultKind.AckDropAfter => AckDropAfter,
            FaultKind.ResponseTimeoutAfterAck => ResponseTimeoutAfterAck,
            FaultKind.TruncatedFrame => TruncatedFrame,
            FaultKind.CorruptChecksum => CorruptChecksum,
            FaultKind.LeadingNoise => LeadingNoise,
            FaultKind.ChunkedRead => ChunkedRead,
            FaultKind.PortDisconnect => PortDisconnect,
            FaultKind.StallAfterDispense => StallAfterDispense,
            _ => 0
        };
    }

    public sealed class SoakFuzzProgress
    {
        public bool IsRunning { get; }
        public string ProfileName { get; }
        public long StartSeed { get; }
        public long CompletedSeeds { get; }
        public long TargetSeeds { get; } // 0 = forever
        public int StepsPerSeed { get; }
        public int Parallelism { get; }
        public long TotalOps { get; }
        public long TotalFaults { get; }
        public long TotalInvariants { get; }
        public long FailedSeedsCount { get; }
        public SoakFaultCounts PerFaultCounts { get; }
        public double SeedsPerSec { get; }
        public double OpsPerSec { get; }
        public double ElapsedMs { get; }
        public double WorkingSetMb { get; }
        public long LastSeed { get; }
        public string? OutputDirectory { get; }
        public string? CheckpointPath { get; }
        public IReadOnlyList<SoakFailureRecord> RecentFailures { get; }

        public SoakFuzzProgress(
            bool isRunning,
            string profileName,
            long startSeed,
            long completedSeeds,
            long targetSeeds,
            int stepsPerSeed,
            int parallelism,
            long totalOps,
            long totalFaults,
            long totalInvariants,
            long failedSeedsCount,
            SoakFaultCounts perFaultCounts,
            double seedsPerSec,
            double opsPerSec,
            double elapsedMs,
            double workingSetMb,
            long lastSeed,
            string? outputDirectory,
            string? checkpointPath,
            IReadOnlyList<SoakFailureRecord> recentFailures)
        {
            IsRunning = isRunning;
            ProfileName = profileName;
            StartSeed = startSeed;
            CompletedSeeds = completedSeeds;
            TargetSeeds = targetSeeds;
            StepsPerSeed = stepsPerSeed;
            Parallelism = parallelism;
            TotalOps = totalOps;
            TotalFaults = totalFaults;
            TotalInvariants = totalInvariants;
            FailedSeedsCount = failedSeedsCount;
            PerFaultCounts = perFaultCounts;
            SeedsPerSec = seedsPerSec;
            OpsPerSec = opsPerSec;
            ElapsedMs = elapsedMs;
            WorkingSetMb = workingSetMb;
            LastSeed = lastSeed;
            OutputDirectory = outputDirectory;
            CheckpointPath = checkpointPath;
            RecentFailures = recentFailures;
        }

        public static SoakFuzzProgress Idle() => new SoakFuzzProgress(
            isRunning: false,
            profileName: "Harsh",
            startSeed: 1,
            completedSeeds: 0,
            targetSeeds: 0,
            stepsPerSeed: 35,
            parallelism: Environment.ProcessorCount,
            totalOps: 0,
            totalFaults: 0,
            totalInvariants: 0,
            failedSeedsCount: 0,
            perFaultCounts: SoakFaultCounts.Empty,
            seedsPerSec: 0,
            opsPerSec: 0,
            elapsedMs: 0,
            workingSetMb: Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1),
            lastSeed: 0,
            outputDirectory: null,
            checkpointPath: null,
            recentFailures: Array.Empty<SoakFailureRecord>());
    }

    public static class SoakDurationParser
    {
        public static TimeSpan Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                throw new ArgumentException("Duration must not be empty.", nameof(text));

            var s = text.Trim().ToLowerInvariant();
            if (s.EndsWith("ms", StringComparison.Ordinal))
            {
                return TimeSpan.FromMilliseconds(ParsePositiveNumber(s.Substring(0, s.Length - 2), text));
            }
            if (s.EndsWith("s", StringComparison.Ordinal))
            {
                return TimeSpan.FromSeconds(ParsePositiveNumber(s.Substring(0, s.Length - 1), text));
            }
            if (s.EndsWith("m", StringComparison.Ordinal))
            {
                return TimeSpan.FromMinutes(ParsePositiveNumber(s.Substring(0, s.Length - 1), text));
            }
            if (s.EndsWith("h", StringComparison.Ordinal))
            {
                return TimeSpan.FromHours(ParsePositiveNumber(s.Substring(0, s.Length - 1), text));
            }
            if (s.EndsWith("d", StringComparison.Ordinal))
            {
                return TimeSpan.FromDays(ParsePositiveNumber(s.Substring(0, s.Length - 1), text));
            }

            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var parsed) && parsed > TimeSpan.Zero)
            {
                return parsed;
            }

            throw new ArgumentException($"Invalid duration '{text}'. Expected e.g. 30s, 10m, 8h, or 1d.", nameof(text));
        }

        private static double ParsePositiveNumber(string numeric, string original)
        {
            if (!double.TryParse(numeric, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) || val <= 0)
            {
                throw new ArgumentException($"Invalid duration '{original}'.", nameof(original));
            }

            return val;
        }
    }

    public sealed class SoakFuzzEngine
    {
        private const int MaxRecentFailuresInMemory = 50;

        private static readonly JsonSerializerOptions ProgressJsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };

        private readonly SoakFuzzOptions _options;
        private readonly FaultProfile _baseProfile;
        private readonly int _parallelism;
        private readonly string? _outputDir;
        private readonly string? _checkpointPath;
        private readonly object _failuresSync = new object();
        private readonly object _diskSync = new object();
        private readonly Queue<SoakFailureRecord> _recentFailures = new Queue<SoakFailureRecord>();
        private readonly long[] _perFaultCounts = new long[9];
        private readonly Stopwatch _stopwatch = new Stopwatch();

        private long _claimedCount;
        private long _completedSeeds;
        private long _totalOps;
        private long _totalFaults;
        private long _totalInvariants;
        private long _failedSeedsCount;
        private long _lastSeed;
        private int _isRunning;

        public SoakFuzzEngine(SoakFuzzOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            if (_options.TotalSeeds < 0)
                throw new ArgumentOutOfRangeException(nameof(options), "TotalSeeds must be >= 0 (0 = forever).");
            if (_options.StepsPerSeed < 1 || _options.StepsPerSeed > 1000)
                throw new ArgumentOutOfRangeException(nameof(options), "StepsPerSeed must be between 1 and 1000.");

            _baseProfile = (_options.Profile ?? FaultProfile.Harsh).Clone();
            _parallelism = Math.Max(1, _options.DegreeOfParallelism);

            if (!string.IsNullOrWhiteSpace(_options.OutputDirectory))
            {
                _outputDir = _options.OutputDirectory!.Trim();
                _checkpointPath = Path.Combine(_outputDir, "progress.json");
            }
        }

        public SoakFuzzProgress CaptureProgress()
        {
            var running = Volatile.Read(ref _isRunning) != 0;
            var completed = Volatile.Read(ref _completedSeeds);
            var ops = Volatile.Read(ref _totalOps);
            var faults = Volatile.Read(ref _totalFaults);
            var invariants = Volatile.Read(ref _totalInvariants);
            var failed = Volatile.Read(ref _failedSeedsCount);
            var lastSeed = Volatile.Read(ref _lastSeed);
            var elapsedMs = _stopwatch.Elapsed.TotalMilliseconds;
            var elapsedSec = elapsedMs / 1000.0;

            var counts = new SoakFaultCounts(
                Interlocked.Read(ref _perFaultCounts[(int)FaultKind.AckDropBefore]),
                Interlocked.Read(ref _perFaultCounts[(int)FaultKind.AckDropAfter]),
                Interlocked.Read(ref _perFaultCounts[(int)FaultKind.ResponseTimeoutAfterAck]),
                Interlocked.Read(ref _perFaultCounts[(int)FaultKind.TruncatedFrame]),
                Interlocked.Read(ref _perFaultCounts[(int)FaultKind.CorruptChecksum]),
                Interlocked.Read(ref _perFaultCounts[(int)FaultKind.LeadingNoise]),
                Interlocked.Read(ref _perFaultCounts[(int)FaultKind.ChunkedRead]),
                Interlocked.Read(ref _perFaultCounts[(int)FaultKind.PortDisconnect]),
                Interlocked.Read(ref _perFaultCounts[(int)FaultKind.StallAfterDispense]));

            SoakFailureRecord[] recent;
            lock (_failuresSync)
            {
                recent = _recentFailures.ToArray();
            }

            return new SoakFuzzProgress(
                isRunning: running,
                profileName: _baseProfile.Name,
                startSeed: _options.StartSeed,
                completedSeeds: completed,
                targetSeeds: _options.TotalSeeds,
                stepsPerSeed: _options.StepsPerSeed,
                parallelism: _parallelism,
                totalOps: ops,
                totalFaults: faults,
                totalInvariants: invariants,
                failedSeedsCount: failed,
                perFaultCounts: counts,
                seedsPerSec: elapsedSec > 0.001 ? Math.Round(completed / elapsedSec, 1) : 0,
                opsPerSec: elapsedSec > 0.001 ? Math.Round(ops / elapsedSec, 1) : 0,
                elapsedMs: Math.Round(elapsedMs, 1),
                workingSetMb: Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1),
                lastSeed: lastSeed,
                outputDirectory: _outputDir,
                checkpointPath: _checkpointPath,
                recentFailures: recent);
        }

        public async Task<SoakFuzzProgress> RunAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _isRunning, 1) != 0)
                throw new InvalidOperationException("SoakFuzzEngine is already running.");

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
                var workers = new Task[_parallelism];
                for (var w = 0; w < _parallelism; w++)
                {
                    workers[w] = Task.Run(() => WorkerLoopAsync(stopCts));
                }

                await Task.WhenAll(workers).ConfigureAwait(false);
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

        private async Task WorkerLoopAsync(CancellationTokenSource stopCts)
        {
            var ct = stopCts.Token;
            var workerProfile = _baseProfile.Clone();

            while (!ct.IsCancellationRequested)
            {
                var index = Interlocked.Increment(ref _claimedCount) - 1;
                if (_options.TotalSeeds > 0 && index >= _options.TotalSeeds)
                {
                    break;
                }

                var seed = _options.StartSeed + index;
                try
                {
                    SoakSeedOutcome outcome;
                    if (_options.CustomSeedExecutor != null)
                    {
                        outcome = await _options.CustomSeedExecutor(seed, _options.StepsPerSeed, workerProfile, ct)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        // Fold long seed cleanly into int32 range for Random(int).
                        var intSeed = unchecked((int)(seed ^ (seed >> 32)));
                        outcome = await SimulationRunner.RunSeedLightAsync(intSeed, _options.StepsPerSeed, workerProfile, ct)
                            .ConfigureAwait(false);
                    }

                    Interlocked.Add(ref _totalOps, outcome.Operations);
                    Interlocked.Add(ref _totalFaults, outcome.Faults);
                    Interlocked.Add(ref _totalInvariants, outcome.InvariantChecks);
                    AddBreakdown(outcome.Breakdown);
                    Interlocked.Increment(ref _completedSeeds);
                    Interlocked.Exchange(ref _lastSeed, seed);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _completedSeeds);
                    Interlocked.Increment(ref _failedSeedsCount);
                    Interlocked.Exchange(ref _lastSeed, seed);

                    await RecordFailureAsync(seed, ex).ConfigureAwait(false);

                    if (_options.StopOnFirstFailure)
                    {
                        try { stopCts.Cancel(); } catch (ObjectDisposedException) { }
                        break;
                    }
                }
            }
        }

        private void AddBreakdown(FaultBreakdown b)
        {
            if (b.AckDropBefore > 0) Interlocked.Add(ref _perFaultCounts[(int)FaultKind.AckDropBefore], b.AckDropBefore);
            if (b.AckDropAfter > 0) Interlocked.Add(ref _perFaultCounts[(int)FaultKind.AckDropAfter], b.AckDropAfter);
            if (b.ResponseTimeoutAfterAck > 0) Interlocked.Add(ref _perFaultCounts[(int)FaultKind.ResponseTimeoutAfterAck], b.ResponseTimeoutAfterAck);
            if (b.TruncatedFrame > 0) Interlocked.Add(ref _perFaultCounts[(int)FaultKind.TruncatedFrame], b.TruncatedFrame);
            if (b.CorruptChecksum > 0) Interlocked.Add(ref _perFaultCounts[(int)FaultKind.CorruptChecksum], b.CorruptChecksum);
            if (b.LeadingNoise > 0) Interlocked.Add(ref _perFaultCounts[(int)FaultKind.LeadingNoise], b.LeadingNoise);
            if (b.ChunkedRead > 0) Interlocked.Add(ref _perFaultCounts[(int)FaultKind.ChunkedRead], b.ChunkedRead);
            if (b.PortDisconnect > 0) Interlocked.Add(ref _perFaultCounts[(int)FaultKind.PortDisconnect], b.PortDisconnect);
            if (b.StallAfterDispense > 0) Interlocked.Add(ref _perFaultCounts[(int)FaultKind.StallAfterDispense], b.StallAfterDispense);
        }

        private async Task RecordFailureAsync(long seed, Exception ex)
        {
            var invEx = ex as KioskInvariantViolationException;
            var step = invEx?.Step ?? 0;
            var invName = invEx?.InvariantName ?? ex.GetType().Name;
            var now = DateTimeOffset.UtcNow;

            string? dumpPath = null;
            if (_outputDir != null)
            {
                string? replayTrace = null;
                if (_options.CustomSeedExecutor == null)
                {
                    replayTrace = await TryCaptureReplayTraceSafeAsync(seed).ConfigureAwait(false);
                }

                dumpPath = WriteFailureDumpSafe(seed, step, invName, ex.Message, ex.ToString(), now, replayTrace);
            }

            var record = new SoakFailureRecord(seed, step, invName, ex.Message, now, dumpPath);
            lock (_failuresSync)
            {
                if (_recentFailures.Count >= MaxRecentFailuresInMemory)
                {
                    _recentFailures.Dequeue();
                }

                _recentFailures.Enqueue(record);
            }
        }

        private async Task<string?> TryCaptureReplayTraceSafeAsync(long seed)
        {
            try
            {
                var intSeed = unchecked((int)(seed ^ (seed >> 32)));
                var res = await SimulationRunner.RunSeedAsync(intSeed, _options.StepsPerSeed, _baseProfile.Clone(), recordTrace: true)
                    .ConfigureAwait(false);
                return res.Trace?.Format();
            }
            catch (Exception replayEx)
            {
                return $"Replay capture stopped with: {replayEx.Message}";
            }
        }

        private string? WriteFailureDumpSafe(
            long seed,
            int step,
            string invariantName,
            string message,
            string fullException,
            DateTimeOffset timestamp,
            string? replayTrace)
        {
            if (_outputDir == null)
                return null;

            try
            {
                var fileName = $"fail_seed_{seed}.txt";
                var fullPath = Path.Combine(_outputDir, fileName);
                var replayCmd = $"dotnet run --project src/KioskHardware.Simulator.Cli -- replay --seed {seed} --steps {_options.StepsPerSeed} --profile {_baseProfile.Name.ToLowerInvariant()}";

                var sb = new StringBuilder();
                sb.AppendLine($"Timestamp: {timestamp:O}");
                sb.AppendLine($"Seed: {seed}");
                sb.AppendLine($"Profile: {_baseProfile.Name}");
                sb.AppendLine($"Steps: {_options.StepsPerSeed}");
                sb.AppendLine($"Step: {step}");
                sb.AppendLine($"Invariant: {invariantName}");
                sb.AppendLine($"Message: {message}");
                sb.AppendLine($"Replay: {replayCmd}");
                sb.AppendLine();
                sb.AppendLine("Exception:");
                sb.AppendLine(fullException);

                if (!string.IsNullOrWhiteSpace(replayTrace))
                {
                    sb.AppendLine();
                    sb.AppendLine("Trace:");
                    sb.AppendLine(replayTrace);
                }

                var logLine = $"{timestamp:O} | seed={seed} | step={step} | invariant={invariantName} | {message}{Environment.NewLine}";

                lock (_diskSync)
                {
                    Directory.CreateDirectory(_outputDir);
                    File.WriteAllText(fullPath, sb.ToString(), Encoding.UTF8);
                    File.AppendAllText(Path.Combine(_outputDir, "failures.log"), logLine, Encoding.UTF8);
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
                // Disk errors must never crash the soak runner.
            }
        }

        private void WriteCheckpointSafe()
        {
            if (_checkpointPath == null || _outputDir == null)
                return;

            try
            {
                var snapshot = CaptureProgress();
                var json = JsonSerializer.Serialize(snapshot, ProgressJsonOptions);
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
                // Disk errors must never crash the soak runner.
            }
        }
    }
}
