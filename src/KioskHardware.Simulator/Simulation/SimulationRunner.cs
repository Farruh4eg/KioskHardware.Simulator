using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.Simulator.Faults;

namespace KioskHardware.Simulator.Simulation
{
    public static class SimulationRunner
    {
        public static async Task ExecuteRandomStepAsync(
            SimulatedKiosk kiosk,
            int step,
            CancellationToken cancellationToken = default)
        {
            if (kiosk == null)
                throw new ArgumentNullException(nameof(kiosk));

            cancellationToken.ThrowIfCancellationRequested();
            kiosk.SetStep(step);

            var action = kiosk.Faults.NextInt(0, 10);
            switch (action)
            {
                case 0:
                case 1:
                    await kiosk.DispenseUpperAsync(kiosk.Faults.NextInt(1, 5), cancellationToken).ConfigureAwait(false);
                    break;

                case 2:
                    await kiosk.DispenseLowerAsync(kiosk.Faults.NextInt(1, 5), cancellationToken).ConfigureAwait(false);
                    break;

                case 3:
                    await kiosk.DispenseDualAsync(kiosk.Faults.NextInt(1, 4), kiosk.Faults.NextInt(1, 4), cancellationToken).ConfigureAwait(false);
                    break;

                case 4:
                {
                    var billCode = (byte)kiosk.Faults.NextInt(0, 6);
                    if (kiosk.Faults.NextInt(0, 4) == 0)
                    {
                        kiosk.ConfigureNextEscrowActionReturn();
                    }
                    await kiosk.ProcessBillFlowAsync(billCode, pollCycles: 6, cancellationToken).ConfigureAwait(false);
                    break;
                }

                case 5:
                    await kiosk.ProcessBillFlowAsync((byte)kiosk.Faults.NextInt(0, 6), pollCycles: 6, cancellationToken).ConfigureAwait(false);
                    break;

                case 6:
                    if (kiosk.Faults.NextInt(0, 8) == 0)
                    {
                        kiosk.CoinDevice.SetEventCounter(255);
                    }
                    await kiosk.ProcessCoinInsertionAsync((byte)kiosk.Faults.NextInt(1, 5), cancellationToken).ConfigureAwait(false);
                    break;

                case 7:
                    await kiosk.CheckModemAsync(
                        sendUssd: kiosk.Faults.NextInt(0, 2) == 0,
                        switchSim: kiosk.Faults.NextInt(0, 4) == 0,
                        cancellationToken).ConfigureAwait(false);
                    break;

                case 8:
                    await kiosk.PrintReceiptAndCheckStatusAsync($"RECEIPT #{step}", cancellationToken).ConfigureAwait(false);
                    break;

                case 9:
                    // Periodic clean recovery check (Invariant 5: no stuck locks after faults/disconnects).
                    if (kiosk.IsCashoutLocked)
                    {
                        var blocked = await kiosk.DispenseUpperAsync(1, cancellationToken).ConfigureAwait(false);
                        if (blocked != null)
                        {
                            throw new KioskInvariantViolationException(
                                "FailClosedLock",
                                kiosk.Faults.Seed,
                                step,
                                "Locked dispenser allowed a dispense call.");
                        }

                        if (kiosk.Faults.NextInt(0, 2) == 0)
                        {
                            kiosk.ResetCashoutLockAfterInspection();
                        }
                    }

                    kiosk.Faults.FaultsEnabled = false;
                    await kiosk.Modem.DisconnectAsync(cancellationToken).ConfigureAwait(false);
                    await kiosk.Modem.ConnectAsync(SimulatedKiosk.ModemPort, cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (!await kiosk.Modem.PingAsync(cancellationToken).ConfigureAwait(false))
                    {
                        throw new KioskInvariantViolationException(
                            "NoStuckLocks",
                            kiosk.Faults.Seed,
                            step,
                            "Modem failed to respond to AT ping after clean reconnect.");
                    }
                    kiosk.Faults.FaultsEnabled = true;
                    kiosk.Trace.Add(step, "RECOVERY_PROBE_OK");
                    break;
            }

            kiosk.VerifyAllInvariants(kiosk.Faults.Seed, step, requireExactBillDrain: false);
        }

        public static async Task<SimulationRunResult> RunSeedAsync(
            int seed,
            int steps,
            FaultProfile profile,
            bool recordTrace = false,
            CancellationToken cancellationToken = default)
        {
            if (steps <= 0)
                throw new ArgumentOutOfRangeException(nameof(steps), steps, "Step count must be positive.");
            if (profile == null)
                throw new ArgumentNullException(nameof(profile));

            await using var kiosk = new SimulatedKiosk(seed, profile, initialUpperNotes: 200, initialLowerNotes: 200, initialPaperLines: 120);
            await kiosk.ConnectAllAsync(cancellationToken).ConfigureAwait(false);

            // Establish ccTalk initial baseline counter cleanly.
            kiosk.Faults.FaultsEnabled = false;
            await kiosk.CoinAcceptor.PollOnceAsync(cancellationToken).ConfigureAwait(false);
            kiosk.Faults.FaultsEnabled = true;

            for (var step = 1; step <= steps; step++)
            {
                await ExecuteRandomStepAsync(kiosk, step, cancellationToken).ConfigureAwait(false);
            }

            // Final clean drain verifies exact Cash-In accounting and clean lock/reconnect recovery across devices.
            kiosk.SetStep(steps + 1);
            await kiosk.DrainValidatorEventsAsync(cancellationToken).ConfigureAwait(false);
            kiosk.VerifyAllInvariants(seed, steps + 1, requireExactBillDrain: true);

            kiosk.Faults.FaultsEnabled = false;
            await kiosk.Modem.ConnectAsync(SimulatedKiosk.ModemPort, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!await kiosk.Modem.PingAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new KioskInvariantViolationException(
                    "NoStuckLocks",
                    seed,
                    steps + 1,
                    "Modem did not recover on final clean ping.");
            }

            var digest = kiosk.Trace.ComputeDigest();
            return new SimulationRunResult(
                seed,
                profile.Name,
                steps,
                kiosk.OperationsExecuted,
                kiosk.Faults.TotalFaultsInjected,
                kiosk.InvariantChecksPassed,
                kiosk.IsCashoutLocked,
                kiosk.AcceptedBillsCount,
                kiosk.AcceptedBillsAmount,
                kiosk.AcceptedCoinsCount,
                kiosk.PrinterDeviceSim.PrintedJobsCount,
                kiosk.DispenserDevice.DispensedToCustomerUpper,
                kiosk.DispenserDevice.DispensedToCustomerLower,
                kiosk.DispenserDevice.RejectTrayNotes,
                digest,
                recordTrace ? kiosk.Trace : null,
                kiosk.Faults.CaptureBreakdown());
        }

        public static async Task<SoakSeedOutcome> RunSeedLightAsync(
            int seed,
            int steps,
            FaultProfile profile,
            CancellationToken cancellationToken = default)
        {
            if (steps <= 0)
                throw new ArgumentOutOfRangeException(nameof(steps), steps, "Step count must be positive.");
            if (profile == null)
                throw new ArgumentNullException(nameof(profile));

            await using var kiosk = new SimulatedKiosk(seed, profile, initialUpperNotes: 200, initialLowerNotes: 200, initialPaperLines: 120);
            await kiosk.ConnectAllAsync(cancellationToken).ConfigureAwait(false);

            kiosk.Faults.FaultsEnabled = false;
            await kiosk.CoinAcceptor.PollOnceAsync(cancellationToken).ConfigureAwait(false);
            kiosk.Faults.FaultsEnabled = true;

            for (var step = 1; step <= steps; step++)
            {
                await ExecuteRandomStepAsync(kiosk, step, cancellationToken).ConfigureAwait(false);
            }

            kiosk.SetStep(steps + 1);
            await kiosk.DrainValidatorEventsAsync(cancellationToken).ConfigureAwait(false);
            kiosk.VerifyAllInvariants(seed, steps + 1, requireExactBillDrain: true);

            kiosk.Faults.FaultsEnabled = false;
            await kiosk.Modem.ConnectAsync(SimulatedKiosk.ModemPort, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!await kiosk.Modem.PingAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new KioskInvariantViolationException(
                    "NoStuckLocks",
                    seed,
                    steps + 1,
                    "Modem did not recover on final clean ping.");
            }

            return new SoakSeedOutcome(
                kiosk.OperationsExecuted,
                kiosk.Faults.TotalFaultsInjected,
                kiosk.InvariantChecksPassed,
                kiosk.Faults.CaptureBreakdown());
        }

        public static async Task<SimulationBatchResult> RunBatchAsync(
            int startSeed,
            int seedCount,
            int stepsPerSeed,
            FaultProfile profile,
            Action<int, int>? onProgress = null,
            CancellationToken cancellationToken = default)
        {
            var sw = Stopwatch.StartNew();
            var totalOps = 0;
            var totalFaults = 0;
            var totalChecks = 0;
            var breakdown = FaultBreakdown.Empty;

            for (var i = 0; i < seedCount; i++)
            {
                var result = await RunSeedAsync(startSeed + i, stepsPerSeed, profile, recordTrace: false, cancellationToken)
                    .ConfigureAwait(false);
                totalOps += result.OperationsExecuted;
                totalFaults += result.FaultsInjected;
                totalChecks += result.InvariantChecksPassed;
                breakdown = FaultBreakdown.Combine(breakdown, result.FaultBreakdown);
                onProgress?.Invoke(i + 1, seedCount);
            }

            sw.Stop();
            return new SimulationBatchResult(
                profile.Name,
                startSeed,
                seedCount,
                stepsPerSeed,
                totalOps,
                totalFaults,
                totalChecks,
                sw.Elapsed,
                breakdown);
        }

        public static async Task<SimulationSummary> RunFuzzSummaryAsync(
            int startSeed,
            int seedCount,
            int stepsPerSeed,
            FaultProfile profile,
            CancellationToken cancellationToken = default)
        {
            var sw = Stopwatch.StartNew();
            var totalOps = 0;
            var totalFaults = 0;
            var totalChecks = 0;
            var breakdown = FaultBreakdown.Empty;
            var failedSeeds = new List<FailedSeedRecord>();

            for (var i = 0; i < seedCount; i++)
            {
                var seed = startSeed + i;
                try
                {
                    var result = await RunSeedAsync(seed, stepsPerSeed, profile, recordTrace: false, cancellationToken)
                        .ConfigureAwait(false);
                    totalOps += result.OperationsExecuted;
                    totalFaults += result.FaultsInjected;
                    totalChecks += result.InvariantChecksPassed;
                    breakdown = FaultBreakdown.Combine(breakdown, result.FaultBreakdown);
                }
                catch (KioskInvariantViolationException ex)
                {
                    failedSeeds.Add(new FailedSeedRecord(ex.Seed, ex.Step, ex.InvariantName, ex.Message));
                }
            }

            sw.Stop();
            return new SimulationSummary(
                profile.Name,
                startSeed,
                seedCount,
                stepsPerSeed,
                totalOps,
                totalFaults,
                totalChecks,
                sw.Elapsed.TotalMilliseconds,
                breakdown,
                failedSeeds);
        }
    }
}
