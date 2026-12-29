using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.Abstractions;
using KioskHardware.CashCode;
using KioskHardware.CcTalk;
using KioskHardware.EscPos;
using KioskHardware.Modem;
using KioskHardware.Puloon;
using KioskHardware.Simulator.Faults;
using KioskHardware.Simulator.Simulation;
using Xunit;

namespace KioskHardware.Simulator.Tests
{
    public sealed class ConcurrencyChaosTests
    {
        [Fact]
        public async Task Race1_Puloon_DispenseVsConcurrentStatusAndRomWorker_ZeroInterleavingAndExactCashConservation()
        {
            await using var kiosk = new SimulatedKiosk(
                seed: 2001,
                FaultProfile.Clean,
                initialUpperNotes: 120,
                initialLowerNotes: 120,
                commandTimeout: TimeSpan.FromMilliseconds(250));
            kiosk.DispenserDevice.WireDelay = TimeSpan.FromMilliseconds(4);
            await kiosk.ConnectAllAsync();

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var stopBgCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);
            var bgPolls = 0;

            var bgWorker = Task.Run(async () =>
            {
                while (!stopBgCts.Token.IsCancellationRequested)
                {
                    _ = kiosk.Dispenser.IsConnected;
                    _ = await kiosk.Dispenser.GetStatusAsync(stopBgCts.Token).ConfigureAwait(false);
                    _ = await kiosk.Dispenser.GetRomVersionAsync(stopBgCts.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref bgPolls);
                }
            }, stopBgCts.Token);

            var expectedFrames = 0;
            for (var i = 0; i < 10; i++)
            {
                kiosk.SetStep(i + 1);
                var before = kiosk.DispenserDevice.DispenseFramesReceived;
                switch (i % 3)
                {
                    case 0:
                        await kiosk.DispenseUpperAsync(2, timeoutCts.Token);
                        break;
                    case 1:
                        await kiosk.DispenseLowerAsync(2, timeoutCts.Token);
                        break;
                    default:
                        await kiosk.DispenseDualAsync(1, 1, timeoutCts.Token);
                        break;
                }
                Assert.True(kiosk.DispenserDevice.DispenseFramesReceived - before <= 1);
                expectedFrames += kiosk.DispenserDevice.DispenseFramesReceived - before;
                kiosk.VerifyAllInvariants(2001, i + 1);
            }

            stopBgCts.Cancel();
            try { await bgWorker; } catch (OperationCanceledException) { }

            Assert.True(bgPolls > 0);
            Assert.Equal(10, expectedFrames);
            Assert.Equal(0, kiosk.DispenserDevice.WireInterleavingCount);

            // PowerCycle clears stall/pickup errors while preserving physical note counts.
            kiosk.DispenserDevice.IsStalled = true;
            kiosk.DispenserDevice.PickUpErrorActive = true;
            var upperBefore = kiosk.DispenserDevice.UpperCassetteNotes;
            var lowerBefore = kiosk.DispenserDevice.LowerCassetteNotes;
            var rejectBefore = kiosk.DispenserDevice.RejectTrayNotes;

            kiosk.DispenserDevice.PowerCycle();
            Assert.False(kiosk.DispenserDevice.IsStalled);
            Assert.False(kiosk.DispenserDevice.PickUpErrorActive);
            Assert.Equal(upperBefore, kiosk.DispenserDevice.UpperCassetteNotes);
            Assert.Equal(lowerBefore, kiosk.DispenserDevice.LowerCassetteNotes);
            Assert.Equal(rejectBefore, kiosk.DispenserDevice.RejectTrayNotes);
        }

        [Fact]
        public async Task Race2_CashCode_BackgroundPollAndEventsVsConcurrentControlDisconnectAndPowerCycle_ExactAccountingNoDeadlock()
        {
            await using var kiosk = new SimulatedKiosk(
                seed: 2002,
                FaultProfile.Clean,
                commandTimeout: TimeSpan.FromMilliseconds(250));
            kiosk.ValidatorDevice.WireDelay = TimeSpan.FromMilliseconds(2);
            await kiosk.ConnectAllAsync();
            await kiosk.Validator.EnableAllBillTypesAsync(withEscrow: true);

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var stopControlCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);

            kiosk.Validator.StartPolling();

            var controlOps = 0;
            var controlWorker = Task.Run(async () =>
            {
                var i = 0;
                while (!stopControlCts.Token.IsCancellationRequested)
                {
                    try
                    {
                        _ = kiosk.Validator.IsConnected;
                        if (i % 4 == 0)
                            await kiosk.Validator.DisableBillTypesAsync(stopControlCts.Token).ConfigureAwait(false);
                        else if (i % 4 == 1)
                            await kiosk.Validator.EnableAllBillTypesAsync(true, stopControlCts.Token).ConfigureAwait(false);
                        else if (i % 4 == 2)
                            await kiosk.Validator.IdentifyAsync(stopControlCts.Token).ConfigureAwait(false);
                        else
                            await kiosk.Validator.ReturnAsync(stopControlCts.Token).ConfigureAwait(false);
                        Interlocked.Increment(ref controlOps);
                    }
                    catch (OperationCanceledException) when (stopControlCts.Token.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception)
                    {
                    }
                    i++;
                    await Task.Delay(2, stopControlCts.Token).ConfigureAwait(false);
                }
            }, stopControlCts.Token);

            var billCodes = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x02 };
            for (var i = 0; i < billCodes.Length; i++)
            {
                kiosk.SetStep(i + 1);
                if (i == 2)
                {
                    kiosk.ConfigureNextEscrowDirectReturn();
                }
                kiosk.ValidatorDevice.InsertBill(billCodes[i]);
                await Task.Delay(25, timeoutCts.Token);
            }

            stopControlCts.Cancel();
            try { await controlWorker; } catch (OperationCanceledException) { }
            await kiosk.Validator.StopPollingAsync();
            await kiosk.DrainValidatorEventsAsync(timeoutCts.Token);

            var stackCount = kiosk.ValidatorDevice.StackBoxNotes.Count;
            var stackAmount = kiosk.ValidatorDevice.StackBoxTotalAmount;

            await kiosk.Validator.DisconnectAsync(timeoutCts.Token);
            kiosk.ValidatorDevice.PowerCycle();
            Assert.False(kiosk.ValidatorDevice.IsEnabled);
            Assert.Equal(stackCount, kiosk.ValidatorDevice.StackBoxNotes.Count);

            await kiosk.Validator.ConnectAsync(SimulatedKiosk.ValidatorPort, cancellationToken: timeoutCts.Token);
            Assert.True(await kiosk.Validator.ResetAsync(timeoutCts.Token));

            kiosk.VerifyAllInvariants(2002, 10, requireExactBillDrain: true);
            Assert.True(controlOps > 0);
            Assert.Equal(0, kiosk.ValidatorDevice.WireInterleavingCount);
            Assert.Equal(stackCount, kiosk.AcceptedBillsCount);
            Assert.Equal(stackAmount, kiosk.AcceptedBillsAmount);
        }

        [Fact]
        public async Task Race2b_CashCode_CancelledMidReadCommandWhileBillStackedLatched_NeverDoubleCredits()
        {
            await using var kiosk = new SimulatedKiosk(
                seed: 2022,
                FaultProfile.Clean,
                commandTimeout: TimeSpan.FromMilliseconds(250));
            kiosk.ValidatorDevice.WireDelay = TimeSpan.FromMilliseconds(5);
            await kiosk.ConnectAllAsync();
            await kiosk.Validator.EnableAllBillTypesAsync(withEscrow: true);

            // Insert one 20-unit bill (code 0x03) and advance until it is physically stacked (BillStacked latched).
            kiosk.ValidatorDevice.InsertBill(0x03);
            await kiosk.Validator.PollOnceAndProcessAsync(); // Accepting
            await kiosk.Validator.PollOnceAndProcessAsync(); // EscrowPosition -> Stack (latches BillStacked)
            Assert.Single(kiosk.ValidatorDevice.StackBoxNotes);
            Assert.Equal(0, kiosk.AcceptedBillsCount);

            // Cancel DisableBillTypesAsync after WriteAsync (5ms) enqueues ACK, while ReadAsync (5ms) is still in flight.
            using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(8));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => kiosk.Validator.DisableBillTypesAsync(cancelCts.Token));

            // Subsequent polls must discard the stale ACK and credit the single physical note EXACTLY ONCE.
            for (var i = 0; i < 6; i++)
            {
                await kiosk.Validator.PollOnceAndProcessAsync();
            }

            kiosk.VerifyAllInvariants(2022, 1, requireExactBillDrain: true);
            Assert.Single(kiosk.ValidatorDevice.StackBoxNotes);
            Assert.Equal(1, kiosk.AcceptedBillsCount);
            Assert.Equal(20, kiosk.AcceptedBillsAmount);
            Assert.Equal(0, kiosk.ValidatorDevice.WireInterleavingCount);
        }

        [Fact]
        public async Task Race3_CcTalk_BackgroundPollingVsDisableStopAndHardwarePowerCycle_ZeroInterleavingAndExactCoinCount()
        {
            await using var kiosk = new SimulatedKiosk(
                seed: 2003,
                FaultProfile.Clean,
                commandTimeout: TimeSpan.FromMilliseconds(250));
            kiosk.CoinDevice.WireDelay = TimeSpan.FromMilliseconds(2);
            await kiosk.ConnectAllAsync();
            await kiosk.CoinAcceptor.PollOnceAsync(); // baseline

            var errors = new List<CcTalkErrorEventArgs>();
            kiosk.CoinAcceptor.ErrorOccurred += (_, e) =>
            {
                lock (errors) { errors.Add(e); }
            };

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await kiosk.CoinAcceptor.StartPollingAsync(TimeSpan.FromMilliseconds(5), timeoutCts.Token);

            kiosk.CoinDevice.InsertCoin(1);
            kiosk.CoinDevice.InsertCoin(2);
            kiosk.CoinDevice.InsertCoin(3);
            await Task.Delay(35, timeoutCts.Token);

            // Race DisableAcceptanceAsync against StopPollingAsync while polling loop is active.
            await Task.WhenAll(
                kiosk.CoinAcceptor.DisableAcceptanceAsync(timeoutCts.Token),
                kiosk.CoinAcceptor.StopPollingAsync());
            await kiosk.CoinAcceptor.PollOnceAsync(timeoutCts.Token);
            Assert.Equal(3, kiosk.AcceptedCoinsCount);

            // Hardware power-cycle resets EventCounter to 0, then 2 coins arrive before the next host poll.
            kiosk.CoinDevice.PowerCycle();
            Assert.Equal(0, kiosk.CoinDevice.EventCounter);
            Assert.Equal(3, kiosk.CoinDevice.TotalCoinsInserted);

            kiosk.CoinDevice.InsertCoin(4);
            kiosk.CoinDevice.InsertCoin(2);

            var afterPowerCycle = await kiosk.CoinAcceptor.PollOnceAsync(timeoutCts.Token);
            Assert.True(afterPowerCycle.CounterResetDetected);
            Assert.Equal(2, afterPowerCycle.NewEventsCount);
            Assert.Equal(0, afterPowerCycle.LostEventsCount);
            Assert.Empty(errors);
            Assert.Equal(5, kiosk.AcceptedCoinsCount);

            // Full disconnect + reconnect after power-cycle must also keep counting cleanly.
            await kiosk.CoinAcceptor.DisconnectAsync(timeoutCts.Token);
            await kiosk.CoinAcceptor.ConnectAsync(SimulatedKiosk.CoinPort, cancellationToken: timeoutCts.Token);
            await kiosk.CoinAcceptor.PollOnceAsync(timeoutCts.Token);
            kiosk.CoinDevice.InsertCoin(1);
            await kiosk.CoinAcceptor.PollOnceAsync(timeoutCts.Token);

            kiosk.VerifyAllInvariants(2003, 5);
            Assert.Equal(0, kiosk.CoinDevice.WireInterleavingCount);
            Assert.Equal(6, kiosk.AcceptedCoinsCount);
            Assert.Equal(6, kiosk.CoinDevice.TotalCoinsInserted);
        }

        [Fact]
        public async Task Race4_Modem_ParallelAtWorkersWithMidCommandUsbDisconnectAndPowerCycle_ReleasesLockAndRecovers()
        {
            await using var kiosk = new SimulatedKiosk(
                seed: 2004,
                FaultProfile.Clean,
                commandTimeout: TimeSpan.FromMilliseconds(250));
            kiosk.ModemDevice.WireDelay = TimeSpan.FromMilliseconds(3);
            await kiosk.ConnectAllAsync();
            Assert.True(await kiosk.Modem.ConnectDataAsync("internet"));

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var workerA = Task.Run(async () =>
            {
                for (var i = 0; i < 6; i++)
                {
                    try
                    {
                        await kiosk.Modem.PingAsync(timeoutCts.Token).ConfigureAwait(false);
                        await kiosk.Modem.GetSignalQualityAsync(timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception) { }
                }
            }, timeoutCts.Token);

            var workerB = Task.Run(async () =>
            {
                for (var i = 0; i < 4; i++)
                {
                    try
                    {
                        await kiosk.Modem.ExecuteUssdAsync("*100#", cancellationToken: timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception) { }
                }
            }, timeoutCts.Token);

            var disconnectWorker = Task.Run(async () =>
            {
                await Task.Delay(12, timeoutCts.Token).ConfigureAwait(false);
                kiosk.ModemDevice.ThrowOnNextClose = true;
                kiosk.ModemDevice.SimulatePhysicalUsbDisconnect();
                await kiosk.Modem.DisconnectAsync(timeoutCts.Token).ConfigureAwait(false);
            }, timeoutCts.Token);

            await Task.WhenAll(workerA, workerB, disconnectWorker).WaitAsync(TimeSpan.FromSeconds(5));

            kiosk.ModemDevice.PowerCycle();
            Assert.False(kiosk.ModemDevice.IsDataConnected);

            await kiosk.Modem.ConnectAsync(SimulatedKiosk.ModemPort, cancellationToken: timeoutCts.Token);
            Assert.True(await kiosk.Modem.PingAsync(timeoutCts.Token));
            Assert.True((await kiosk.Modem.ExecuteUssdAsync("*100#", cancellationToken: timeoutCts.Token)).Success);

            kiosk.VerifyAllInvariants(2004, 1);
            Assert.Equal(0, kiosk.ModemDevice.WireInterleavingCount);
        }

        [Fact]
        public async Task Race5_Vkp80Printer_ConcurrentCp866QrReceiptPrintVsDleEotStatusWorker_ZeroInterleaving()
        {
            await using var kiosk = new SimulatedKiosk(
                seed: 2005,
                FaultProfile.Clean,
                initialPaperLines: 250,
                commandTimeout: TimeSpan.FromMilliseconds(250));
            kiosk.PrinterDeviceSim.WireDelay = TimeSpan.FromMilliseconds(3);
            await kiosk.ConnectAllAsync();

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var stopStatusCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);
            var statusChecks = 0;

            var statusWorker = Task.Run(async () =>
            {
                while (!stopStatusCts.Token.IsCancellationRequested)
                {
                    var status = await kiosk.Printer.GetStatusAsync(stopStatusCts.Token).ConfigureAwait(false);
                    Assert.NotNull(status.RawVkp80FullStatus);
                    Assert.Equal(6, status.RawVkp80FullStatus!.Length);
                    Interlocked.Increment(ref statusChecks);
                }
            }, stopStatusCts.Token);

            const int totalJobs = 8;
            for (var i = 1; i <= totalJobs; i++)
            {
                var receipt = new EscPosReceiptBuilder()
                    .Initialize()
                    .SelectCodePage(EscPosCodePage.Pc866)
                    .Line($"ЧЕК ОПЛАТЫ №{i}")
                    .QrCode($"https://example.invalid/receipt/{i}")
                    .Feed(1)
                    .Cut(EscPosCutMode.Partial)
                    .Vkp80PresenterEject()
                    .Build();

                await kiosk.Printer.PrintAsync(receipt, timeoutCts.Token);
            }

            stopStatusCts.Cancel();
            try { await statusWorker; } catch (OperationCanceledException) { }

            kiosk.VerifyAllInvariants(2005, totalJobs);
            Assert.Equal(0, kiosk.PrinterDeviceSim.WireInterleavingCount);
            Assert.Equal(totalJobs, kiosk.PrinterDeviceSim.PrintedJobsCount);
            Assert.True(statusChecks > 0);
            Assert.Contains($"ЧЕК ОПЛАТЫ №{totalJobs}", kiosk.PrinterDeviceSim.LastReceiptText);
            Assert.Contains($"[QR: https://example.invalid/receipt/{totalJobs}]", kiosk.PrinterDeviceSim.LastReceiptText);
        }

        [Fact]
        public async Task Race6_MidFlightDisposeAsync_AllFiveClients_CompletesUnderThreeSecondsWithoutNreOrDeadlock()
        {
            var scenario = await RealWorldScenarios.RunScenario11MidFlightDisposeAcrossAllFiveClientsAsync();
            Assert.True(scenario.Passed, scenario.Summary);
        }

        [Fact]
        public async Task NegativeTest_UnsynchronizedParallelTransportWrite_DetectsWireInterleavingAndThrowsInvariant6()
        {
            await using var kiosk = new SimulatedKiosk(seed: 2006, FaultProfile.Clean);
            kiosk.PrinterDeviceSim.WireDelay = TimeSpan.FromMilliseconds(20);
            await kiosk.ConnectAllAsync();

            // Bypass EscPosPrinterClient serialization to prove the detector catches raw concurrent access.
            var t1 = kiosk.PrinterDeviceSim.WriteAsync(new byte[] { 0x1B, 0x40 });
            var t2 = kiosk.PrinterDeviceSim.WriteAsync(new byte[] { 0x10, 0x04, 0x01 });
            await Task.WhenAll(t1, t2);

            Assert.True(kiosk.PrinterDeviceSim.WireInterleavingDetected);
            Assert.True(kiosk.PrinterDeviceSim.WireInterleavingCount > 0);

            var ex = Assert.Throws<KioskInvariantViolationException>(() => kiosk.VerifyAllInvariants(2006, 1));
            Assert.Equal("NoWireInterleaving", ex.InvariantName);
            Assert.Equal(2006, ex.Seed);
            Assert.Equal(1, ex.Step);
        }

        [Fact]
        public async Task CashCode_IdentifyAckAfterFailedBillStackedPoll_DoesNotLoseLatchedBill()
        {
            await using var kiosk = new SimulatedKiosk(
                seed: 2023,
                FaultProfile.Clean,
                commandTimeout: TimeSpan.FromMilliseconds(250));
            await kiosk.ConnectAllAsync();
            await kiosk.Validator.EnableAllBillTypesAsync(withEscrow: true);

            // Insert a 20-unit bill (code 0x03) and stack it so BillStacked is latched.
            kiosk.ValidatorDevice.InsertBill(0x03);
            await kiosk.Validator.PollOnceAndProcessAsync(); // Accepting
            await kiosk.Validator.PollOnceAndProcessAsync(); // EscrowPosition -> Stack
            Assert.Single(kiosk.ValidatorDevice.StackBoxNotes);
            Assert.Equal(0, kiosk.AcceptedBillsCount);

            // Force CorruptCrc on the Poll that emits BillStacked so the host does not credit or ACK it.
            kiosk.Faults.SetFaultRate("cashcode", FaultKind.CorruptChecksum, 1.0);
            await kiosk.Validator.PollOnceAndProcessAsync();
            Assert.Equal(0, kiosk.AcceptedBillsCount);

            // Clear faults and run IdentifyAsync (which sends ACK for Identification).
            kiosk.Faults.ClearAllFaultRates();
            var id = await kiosk.Validator.IdentifyAsync();
            Assert.True(id.IsValid);

            // Clean drain must still receive the latched BillStacked and credit it exactly once.
            await kiosk.DrainValidatorEventsAsync();
            kiosk.VerifyAllInvariants(2023, 1, requireExactBillDrain: true);
            Assert.Equal(1, kiosk.AcceptedBillsCount);
            Assert.Equal(20, kiosk.AcceptedBillsAmount);
        }

        [Fact]
        public async Task CashCode_MultiplePendingStackedBills_FifoPreservesAllLatches()
        {
            await using var kiosk = new SimulatedKiosk(
                seed: 2024,
                FaultProfile.Clean,
                commandTimeout: TimeSpan.FromMilliseconds(250));
            await kiosk.ConnectAllAsync();
            await kiosk.Validator.EnableAllBillTypesAsync(withEscrow: true);

            // Stack two bills back-to-back before polling BillStacked.
            kiosk.ValidatorDevice.InsertBill(0x03); // 20
            await kiosk.Validator.PollOnceAndProcessAsync(); // Accepting
            await kiosk.Validator.PollOnceAndProcessAsync(); // EscrowPosition -> Stack (queues 0x03)

            kiosk.ValidatorDevice.InsertBill(0x01); // 5
            await kiosk.Validator.PollOnceAndProcessAsync(); // BillStacked(0x03) -> credited & dequeued
            Assert.Equal(1, kiosk.AcceptedBillsCount);
            Assert.Equal(20, kiosk.AcceptedBillsAmount);

            // Queue second bill directly via Stack without letting Poll clear the first if both stacked:
            await kiosk.Validator.PollOnceAndProcessAsync(); // Accepting
            await kiosk.Validator.PollOnceAndProcessAsync(); // EscrowPosition -> Stack (queues 0x01)
            Assert.Equal(2, kiosk.ValidatorDevice.StackBoxNotes.Count);

            await kiosk.DrainValidatorEventsAsync();
            kiosk.VerifyAllInvariants(2024, 2, requireExactBillDrain: true);
            Assert.Equal(2, kiosk.AcceptedBillsCount);
            Assert.Equal(25, kiosk.AcceptedBillsAmount);

            // Also verify direct FIFO when two bills are stacked before ANY BillStacked poll.
            kiosk.ValidatorDevice.InsertBill(0x02); // 10
            kiosk.ValidatorDevice.InsertBill(0x04); // 50 (overwrites EscrowNoteCode if not stacked)
            // Stack 0x04 explicitly first, then insert + stack 0x00 (1) before draining.
            await kiosk.Validator.StackAsync();
            kiosk.ValidatorDevice.InsertBill(0x00); // 1
            await kiosk.Validator.StackAsync();
            Assert.Equal(4, kiosk.ValidatorDevice.StackBoxNotes.Count);
            Assert.Equal(76, kiosk.ValidatorDevice.StackBoxTotalAmount);

            await kiosk.DrainValidatorEventsAsync();
            kiosk.VerifyAllInvariants(2024, 3, requireExactBillDrain: true);
            Assert.Equal(4, kiosk.AcceptedBillsCount);
            Assert.Equal(76, kiosk.AcceptedBillsAmount);
        }
    }
}
