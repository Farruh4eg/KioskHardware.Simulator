using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using KioskHardware.Simulator.Diagnostics;
using KioskHardware.Simulator.Faults;

namespace KioskHardware.Simulator.Simulation
{
    public sealed class SimulationTrace
    {
        private readonly object _sync = new object();
        private readonly List<string> _entries = new List<string>();
        public IReadOnlyList<string> Entries => _entries;
        public bool ThreadSafe { get; set; }

        public void Add(int step, string message)
        {
            var line = $"[{step:D3}] {message}";
            if (ThreadSafe)
            {
                lock (_sync)
                {
                    _entries.Add(line);
                }
                return;
            }

            _entries.Add(line);
        }

        public string[] CaptureRecent(int maxCount)
        {
            if (maxCount <= 0)
                return Array.Empty<string>();

            if (ThreadSafe)
            {
                lock (_sync)
                {
                    return CaptureRecentCore(maxCount);
                }
            }

            return CaptureRecentCore(maxCount);
        }

        private string[] CaptureRecentCore(int maxCount)
        {
            var traceCount = _entries.Count;
            var takeTrace = Math.Min(maxCount, traceCount);
            if (takeTrace <= 0)
                return Array.Empty<string>();

            var recent = new string[takeTrace];
            var start = traceCount - takeTrace;
            for (var i = 0; i < takeTrace; i++)
            {
                recent[i] = _entries[start + i];
            }

            return recent;
        }

        public string ComputeDigest()
        {
            if (ThreadSafe)
            {
                lock (_sync)
                {
                    return ComputeDigestCore();
                }
            }

            return ComputeDigestCore();
        }

        private string ComputeDigestCore()
        {
            var sb = new StringBuilder();
            foreach (var entry in _entries)
            {
                sb.AppendLine(entry);
            }

            var bytes = Encoding.UTF8.GetBytes(sb.ToString());
            var hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash);
        }

        public string Format()
        {
            if (ThreadSafe)
            {
                lock (_sync)
                {
                    return FormatCore();
                }
            }

            return FormatCore();
        }

        private string FormatCore()
        {
            var sb = new StringBuilder();
            foreach (var entry in _entries)
            {
                sb.AppendLine(entry);
            }

            return sb.ToString();
        }
    }

    public sealed class SimulationRunResult
    {
        public int Seed { get; }
        public string ProfileName { get; }
        public int StepsExecuted { get; }
        public int OperationsExecuted { get; }
        public int FaultsInjected { get; }
        public int InvariantChecksPassed { get; }
        public bool IsCashoutLockedAtEnd { get; }
        public int AcceptedBills { get; }
        public int AcceptedBillsAmount { get; }
        public int AcceptedCoins { get; }
        public int PrintedJobs { get; }
        public int DispensedUpper { get; }
        public int DispensedLower { get; }
        public int RejectTrayNotes { get; }
        public string TraceDigest { get; }
        public FaultBreakdown FaultBreakdown { get; }
        public SimulationTrace? Trace { get; }

        public SimulationRunResult(
            int seed,
            string profileName,
            int stepsExecuted,
            int operationsExecuted,
            int faultsInjected,
            int invariantChecksPassed,
            bool isCashoutLockedAtEnd,
            int acceptedBills,
            int acceptedBillsAmount,
            int acceptedCoins,
            int printedJobs,
            int dispensedUpper,
            int dispensedLower,
            int rejectTrayNotes,
            string traceDigest,
            SimulationTrace? trace,
            FaultBreakdown? faultBreakdown = null)
        {
            Seed = seed;
            ProfileName = profileName;
            StepsExecuted = stepsExecuted;
            OperationsExecuted = operationsExecuted;
            FaultsInjected = faultsInjected;
            InvariantChecksPassed = invariantChecksPassed;
            IsCashoutLockedAtEnd = isCashoutLockedAtEnd;
            AcceptedBills = acceptedBills;
            AcceptedBillsAmount = acceptedBillsAmount;
            AcceptedCoins = acceptedCoins;
            PrintedJobs = printedJobs;
            DispensedUpper = dispensedUpper;
            DispensedLower = dispensedLower;
            RejectTrayNotes = rejectTrayNotes;
            TraceDigest = traceDigest;
            Trace = trace;
            FaultBreakdown = faultBreakdown ?? FaultBreakdown.Empty;
        }
    }

    public sealed class SimulationBatchResult
    {
        public string ProfileName { get; }
        public int StartSeed { get; }
        public int SeedCount { get; }
        public int StepsPerSeed { get; }
        public int TotalOperations { get; }
        public int TotalFaultsInjected { get; }
        public int TotalInvariantChecks { get; }
        public TimeSpan Elapsed { get; }
        public FaultBreakdown FaultBreakdown { get; }

        public SimulationBatchResult(
            string profileName,
            int startSeed,
            int seedCount,
            int stepsPerSeed,
            int totalOperations,
            int totalFaultsInjected,
            int totalInvariantChecks,
            TimeSpan elapsed,
            FaultBreakdown? faultBreakdown = null)
        {
            ProfileName = profileName;
            StartSeed = startSeed;
            SeedCount = seedCount;
            StepsPerSeed = stepsPerSeed;
            TotalOperations = totalOperations;
            TotalFaultsInjected = totalFaultsInjected;
            TotalInvariantChecks = totalInvariantChecks;
            Elapsed = elapsed;
            FaultBreakdown = faultBreakdown ?? FaultBreakdown.Empty;
        }
    }

    public sealed class FailedSeedRecord
    {
        public int Seed { get; }
        public int Step { get; }
        public string InvariantName { get; }
        public string Message { get; }

        public FailedSeedRecord(int seed, int step, string invariantName, string message)
        {
            Seed = seed;
            Step = step;
            InvariantName = invariantName;
            Message = message;
        }
    }

    public sealed class SimulationSummary
    {
        public string ProfileName { get; }
        public int StartSeed { get; }
        public int SeedCount { get; }
        public int StepsPerSeed { get; }
        public int TotalOperations { get; }
        public int TotalFaultsInjected { get; }
        public int TotalInvariantChecks { get; }
        public double ElapsedMs { get; }
        public bool Passed => FailedSeeds.Count == 0;
        public FaultBreakdown FaultBreakdown { get; }
        public IReadOnlyList<FailedSeedRecord> FailedSeeds { get; }

        public SimulationSummary(
            string profileName,
            int startSeed,
            int seedCount,
            int stepsPerSeed,
            int totalOperations,
            int totalFaultsInjected,
            int totalInvariantChecks,
            double elapsedMs,
            FaultBreakdown faultBreakdown,
            IReadOnlyList<FailedSeedRecord> failedSeeds)
        {
            ProfileName = profileName;
            StartSeed = startSeed;
            SeedCount = seedCount;
            StepsPerSeed = stepsPerSeed;
            TotalOperations = totalOperations;
            TotalFaultsInjected = totalFaultsInjected;
            TotalInvariantChecks = totalInvariantChecks;
            ElapsedMs = elapsedMs;
            FaultBreakdown = faultBreakdown;
            FailedSeeds = failedSeeds;
        }
    }

    public sealed class ScenarioResult
    {
        public string Name { get; }
        public bool Passed { get; }
        public string Summary { get; }

        public ScenarioResult(string name, bool passed, string summary)
        {
            Name = name;
            Passed = passed;
            Summary = summary;
        }
    }

    public sealed class ScenarioDetailedResult
    {
        public int Id { get; }
        public string Name { get; }
        public bool Passed { get; }
        public string Summary { get; }
        public KioskSnapshot Snapshot { get; }

        public ScenarioDetailedResult(int id, ScenarioResult result, KioskSnapshot snapshot)
        {
            Id = id;
            Name = result.Name;
            Passed = result.Passed;
            Summary = result.Summary;
            Snapshot = snapshot;
        }
    }
}
