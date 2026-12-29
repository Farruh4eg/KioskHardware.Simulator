using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.Abstractions;
using KioskHardware.EscPos;
using KioskHardware.Modem;
using KioskHardware.Puloon;
using KioskHardware.Simulator.Faults;

namespace KioskHardware.Simulator.Simulation
{
    public static class RealWorldScenarios
    {
        public static async Task<IReadOnlyList<ScenarioResult>> RunAllAsync()
        {
            return new[]
            {
                await RunScenario1DualDispenseTimeoutAndStallAsync().ConfigureAwait(false),
                await RunScenario2PickUpErrorVsCleanBillEndAsync().ConfigureAwait(false),
                await RunScenario3CashCodeShortIdentifyAndEscrowReturnAsync().ConfigureAwait(false),
                await RunScenario4ModemUsbDisconnectAndPortExclusionAsync().ConfigureAwait(false),
                await RunScenario5Vkp80PaperLifecycleAndPresenterAsync().ConfigureAwait(false),
                await RunScenario6PuloonConcurrentDispenseVsStatusAndPowerCycleAsync().ConfigureAwait(false),
                await RunScenario7CashCodeConcurrentPollControlAndPowerCycleAsync().ConfigureAwait(false),
                await RunScenario8CcTalkConcurrentPollStopAndPowerCycleAsync().ConfigureAwait(false),
                await RunScenario9ModemParallelWorkersUsbDisconnectAndPowerCycleAsync().ConfigureAwait(false),
                await RunScenario10Vkp80ConcurrentPrintAndStatusPollingAsync().ConfigureAwait(false),
                await RunScenario11MidFlightDisposeAcrossAllFiveClientsAsync().ConfigureAwait(false)
            };
        }

        public static async Task<IReadOnlyList<ScenarioDetailedResult>> RunAllDetailedAsync()
        {
            return new[]
            {
                await RunDetailedByIdAsync(1).ConfigureAwait(false),
                await RunDetailedByIdAsync(2).ConfigureAwait(false),
                await RunDetailedByIdAsync(3).ConfigureAwait(false),
                await RunDetailedByIdAsync(4).ConfigureAwait(false),
                await RunDetailedByIdAsync(5).ConfigureAwait(false),
                await RunDetailedByIdAsync(6).ConfigureAwait(false),
                await RunDetailedByIdAsync(7).ConfigureAwait(false),
                await RunDetailedByIdAsync(8).ConfigureAwait(false),
                await RunDetailedByIdAsync(9).ConfigureAwait(false),
                await RunDetailedByIdAsync(10).ConfigureAwait(false),
                await RunDetailedByIdAsync(11).ConfigureAwait(false)
            };
        }

        public static async Task<ScenarioDetailedResult> RunDetailedByIdAsync(int id)
        {
            return id switch
            {
                1 => await RunScenario1DetailedAsync().ConfigureAwait(false),
                2 => await RunScenario2DetailedAsync().ConfigureAwait(false),
                3 => await RunScenario3DetailedAsync().ConfigureAwait(false),
                4 => await RunScenario4DetailedAsync().ConfigureAwait(false),
                5 => await RunScenario5DetailedAsync().ConfigureAwait(false),
                6 => await RunScenario6DetailedAsync().ConfigureAwait(false),
                7 => await RunScenario7DetailedAsync().ConfigureAwait(false),
                8 => await RunScenario8DetailedAsync().ConfigureAwait(false),
                9 => await RunScenario9DetailedAsync().ConfigureAwait(false),
                10 => await RunScenario10DetailedAsync().ConfigureAwait(false),
                11 => await RunScenario11DetailedAsync().ConfigureAwait(false),
                _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Scenario id must be between 1 and 11.")
            };
        }

        public static async Task<ScenarioResult> RunScenario1DualDispenseTimeoutAndStallAsync()
            => ToResult(await RunScenario1DetailedAsync(captureWireTap: false).ConfigureAwait(false));

        private static async Task<ScenarioDetailedResult> RunScenario1DetailedAsync(bool captureWireTap = true)
        {
            await using var kiosk = new SimulatedKiosk(seed: 1001, FaultProfile.Clean, initialUpperNotes: 50, initialLowerNotes: 50);
            if (captureWireTap) kiosk.EnableWireTap(256);
            await kiosk.ConnectAllAsync().ConfigureAwait(false);

            kiosk.SetStep(1);
            var r1 = await kiosk.DispenseLowerAsync(3).ConfigureAwait(false);
            kiosk.SetStep(2);
            var r2 = await kiosk.DispenseUpperAsync(1).ConfigureAwait(false);
            if (r1 == null || !r1.CountersParsed || r1.DispenserStatus != PuloonStatus.Good ||
                r2 == null || !r2.CountersParsed || r2.DispenserStatus != PuloonStatus.Good)
            {
                var fail = new ScenarioResult("1. Dual timeout + dispenser stall", false, "Initial warm-up dispenses failed.");
                return new ScenarioDetailedResult(1, fail, kiosk.CaptureSnapshot(256, 80));
            }

            kiosk.SetStep(3);
            var framesBeforeDual = kiosk.DispenserDevice.DispenseFramesReceived;
            kiosk.DispenserDevice.StallOnNextDispenseAfterMovingNotes = true;

            var dual = await kiosk.DispenseDualAsync(9, 8).ConfigureAwait(false);
            var dualFramesSent = kiosk.DispenserDevice.DispenseFramesReceived - framesBeforeDual;

            kiosk.SetStep(4);
            var statusWhileStalled = await kiosk.Dispenser.GetStatusAsync().ConfigureAwait(false);
            kiosk.Trace.Add(4, $"STATUS_WHILE_STALLED status={statusWhileStalled.Status}");
            kiosk.SetStep(5);
            var blockedRetry = await kiosk.DispenseUpperAsync(1).ConfigureAwait(false);

            // Cash-In must continue working even while Cashout is locked.
            for (var i = 0; i < 4; i++)
            {
                kiosk.SetStep(6 + i);
                await kiosk.ProcessBillFlowAsync(0x04).ConfigureAwait(false); // 50 units each
            }

            kiosk.VerifyAllInvariants(1001, 10, requireExactBillDrain: true);

            var passed =
                dual != null &&
                !dual.CountersParsed &&
                dual.DispenserStatus == PuloonStatus.NotAcceptableResponse &&
                dualFramesSent == 1 &&
                kiosk.IsCashoutLocked &&
                blockedRetry == null &&
                !statusWhileStalled.Success &&
                statusWhileStalled.Status == PuloonStatus.NotAcceptableResponse &&
                kiosk.AcceptedBillsCount == 4 &&
                kiosk.ValidatorDevice.StackBoxNotes.Count == 4;

            var res = new ScenarioResult(
                "1. Dual timeout + dispenser stall",
                passed,
                $"dualFrames={dualFramesSent}, locked={kiosk.IsCashoutLocked}, status={statusWhileStalled.Status}, cashInBills={kiosk.AcceptedBillsCount}/4");
            return new ScenarioDetailedResult(1, res, kiosk.CaptureSnapshot(256, 80));
        }

        public static async Task<ScenarioResult> RunScenario2PickUpErrorVsCleanBillEndAsync()
            => ToResult(await RunScenario2DetailedAsync(captureWireTap: false).ConfigureAwait(false));

        private static async Task<ScenarioDetailedResult> RunScenario2DetailedAsync(bool captureWireTap = true)
        {
            await using var kiosk = new SimulatedKiosk(seed: 1002, FaultProfile.Clean, initialUpperNotes: 2, initialLowerNotes: 10);
            if (captureWireTap) kiosk.EnableWireTap(256);
            await kiosk.ConnectAllAsync().ConfigureAwait(false);

            kiosk.SetStep(1);
            // First: clean UpperBillEnd (requested 5, only 2 present, valid consistent counters).
            var billEnd = await kiosk.DispenseUpperAsync(5).ConfigureAwait(false);
            var lockedAfterBillEnd = kiosk.IsCashoutLocked;

            kiosk.SetStep(2);
            // Second: PickUpError (0x32) must lock cashout fail-closed.
            kiosk.DispenserDevice.PickUpErrorActive = true;
            var pickup = await kiosk.DispenseLowerAsync(2).ConfigureAwait(false);
            var lockedAfterPickUpError = kiosk.IsCashoutLocked;

            kiosk.VerifyAllInvariants(1002, 2, requireExactBillDrain: true);

            var passed =
                billEnd != null &&
                billEnd.CountersParsed &&
                billEnd.DispenserStatus == PuloonStatus.UpperBillEnd &&
                billEnd.DispensedBills == 2 &&
                !lockedAfterBillEnd &&
                pickup != null &&
                pickup.DispenserStatus == PuloonStatus.PickUpError &&
                lockedAfterPickUpError;

            var res = new ScenarioResult(
                "2. PickUpError vs clean UpperBillEnd",
                passed,
                $"billEndStatus={billEnd?.DispenserStatus}, lockedAfterBillEnd={lockedAfterBillEnd}, lockedAfterPickUpError={lockedAfterPickUpError}");
            return new ScenarioDetailedResult(2, res, kiosk.CaptureSnapshot(256, 80));
        }

        public static async Task<ScenarioResult> RunScenario3CashCodeShortIdentifyAndEscrowReturnAsync()
            => ToResult(await RunScenario3DetailedAsync(captureWireTap: false).ConfigureAwait(false));

        private static async Task<ScenarioDetailedResult> RunScenario3DetailedAsync(bool captureWireTap = true)
        {
            await using var kiosk = new SimulatedKiosk(seed: 1003, FaultProfile.Clean);
            if (captureWireTap) kiosk.EnableWireTap(256);
            await kiosk.ConnectAllAsync().ConfigureAwait(false);

            kiosk.SetStep(1);
            kiosk.ValidatorDevice.ForceShortIdentifyOnce = true;
            var shortId = await kiosk.Validator.IdentifyAsync().ConfigureAwait(false);
            kiosk.Trace.Add(1, $"IDENTIFY_SHORT valid={shortId.IsValid}");
            kiosk.SetStep(2);
            var recoveredId = await kiosk.Validator.IdentifyAsync().ConfigureAwait(false);
            kiosk.Trace.Add(2, $"IDENTIFY_RECOVERED valid={recoveredId.IsValid}");

            kiosk.SetStep(3);
            // Accept 1 bill (code 0x03 = 20 units) and disable inside BillReceived handler without deadlocking.
            kiosk.ConfigureDisableAfterNextBill();
            await kiosk.ProcessBillFlowAsync(0x03).ConfigureAwait(false);

            kiosk.SetStep(4);
            // Insert 1 bill and call ReturnAsync() directly inside BillInEscrow handler.
            kiosk.ConfigureNextEscrowDirectReturn();
            await kiosk.ProcessBillFlowAsync(0x05).ConfigureAwait(false);

            kiosk.SetStep(5);
            // Accept 1 more bill (code 0x04 = 50 units).
            await kiosk.ProcessBillFlowAsync(0x04).ConfigureAwait(false);

            kiosk.VerifyAllInvariants(1003, 5, requireExactBillDrain: true);

            var passed =
                !shortId.IsValid &&
                recoveredId.IsValid &&
                kiosk.LastDisableAfterBillCompleted &&
                kiosk.LastDirectReturnCompleted &&
                kiosk.AcceptedBillsCount == 2 &&
                kiosk.AcceptedBillsAmount == 70 &&
                kiosk.ValidatorDevice.StackBoxNotes.Count == 2 &&
                kiosk.ValidatorDevice.StackBoxTotalAmount == 70 &&
                kiosk.ReturnedEscrowBillsCount == 1;

            var res = new ScenarioResult(
                "3. CashCode short Identify + escrow return",
                passed,
                $"shortValid={shortId.IsValid}, recValid={recoveredId.IsValid}, stack={kiosk.ValidatorDevice.StackBoxNotes.Count} (amt={kiosk.ValidatorDevice.StackBoxTotalAmount}), returned={kiosk.ReturnedEscrowBillsCount}");
            return new ScenarioDetailedResult(3, res, kiosk.CaptureSnapshot(256, 80));
        }

        public static async Task<ScenarioResult> RunScenario4ModemUsbDisconnectAndPortExclusionAsync()
            => ToResult(await RunScenario4DetailedAsync(captureWireTap: false).ConfigureAwait(false));

        private static async Task<ScenarioDetailedResult> RunScenario4DetailedAsync(bool captureWireTap = true)
        {
            await using var kiosk = new SimulatedKiosk(seed: 1004, FaultProfile.Clean);
            if (captureWireTap) kiosk.EnableWireTap(256);
            await kiosk.ConnectAllAsync().ConfigureAwait(false);

            kiosk.SetStep(1);
            kiosk.ModemDevice.FailNextUssdWithUsbDisconnect = true;
            kiosk.ModemDevice.ThrowOnNextClose = true;

            var threwIo = false;
            try
            {
                await kiosk.Modem.ExecuteUssdAsync("*100#").ConfigureAwait(false);
            }
            catch (System.IO.IOException)
            {
                threwIo = true;
                kiosk.Trace.Add(1, "USSD_USB_DISCONNECT IOException caught");
            }

            kiosk.SetStep(2);
            // Disconnect throws IOException inside CloseAsync -> must still release _modemLock.
            await kiosk.Modem.DisconnectAsync().ConfigureAwait(false);
            kiosk.Trace.Add(2, "DISCONNECT_COMPLETED lock released");

            var enumerator = new StaticPortEnumerator(new[]
            {
                SimulatedKiosk.DispenserPort,
                SimulatedKiosk.ValidatorPort,
                SimulatedKiosk.CoinPort,
                SimulatedKiosk.ModemPort
            });

            kiosk.SetStep(3);
            var foundPort = await AtModemClient.FindModemPortAsync(
                enumerator,
                kiosk.ModemDevice.TransportFactory,
                excludedPorts: new[]
                {
                    SimulatedKiosk.DispenserPort,
                    SimulatedKiosk.ValidatorPort,
                    SimulatedKiosk.CoinPort
                },
                options: new AtModemOptions
                {
                    ProbeTimeout = TimeSpan.FromMilliseconds(20)
                }).ConfigureAwait(false);

            await kiosk.Modem.ConnectAsync(foundPort!).ConfigureAwait(false);
            var pingAfterReconnect = await kiosk.Modem.PingAsync().ConfigureAwait(false);
            kiosk.Trace.Add(3, $"RECOVERED port={foundPort} ping={pingAfterReconnect}");

            var passed =
                threwIo &&
                foundPort == SimulatedKiosk.ModemPort &&
                pingAfterReconnect;

            var res = new ScenarioResult(
                "4. Modem USB disconnect + port exclusion",
                passed,
                $"threwIo={threwIo}, foundPort={foundPort}, recovered={pingAfterReconnect}");
            return new ScenarioDetailedResult(4, res, kiosk.CaptureSnapshot(256, 80));
        }

        public static async Task<ScenarioResult> RunScenario5Vkp80PaperLifecycleAndPresenterAsync()
            => ToResult(await RunScenario5DetailedAsync(captureWireTap: false).ConfigureAwait(false));

        private static async Task<ScenarioDetailedResult> RunScenario5DetailedAsync(bool captureWireTap = true)
        {
            await using var kiosk = new SimulatedKiosk(seed: 1005, FaultProfile.Clean, initialPaperLines: 16);
            if (captureWireTap) kiosk.EnableWireTap(256);
            kiosk.PrinterDeviceSim.NearEndLinesThreshold = 10;
            await kiosk.ConnectAllAsync().ConfigureAwait(false);

            var receipt = new EscPosReceiptBuilder()
                .Initialize()
                .SelectCodePage(EscPosCodePage.Pc866)
                .Line("ЧЕК ОПЛАТЫ №1")
                .QrCode("https://example.invalid/receipt/1")
                .Feed(3)
                .Cut(EscPosCutMode.Partial)
                .Vkp80PresenterEject()
                .Build();

            kiosk.SetStep(1);
            var s0 = await kiosk.Printer.GetStatusAsync().ConfigureAwait(false);
            await kiosk.Printer.PrintAsync(receipt).ConfigureAwait(false);
            var s1 = await kiosk.Printer.GetStatusAsync().ConfigureAwait(false);
            kiosk.Trace.Add(1, $"PRINT_1 nearEnd={s1.IsPaperNearEnd} presented={s1.IsTicketInPresenter}");

            kiosk.SetStep(2);
            // Retract uncollected ticket via VKP80II presenter command.
            await kiosk.Printer.PrintAsync(new EscPosReceiptBuilder().Vkp80PresenterRetract().Build()).ConfigureAwait(false);
            var afterRetract = await kiosk.Printer.GetStatusAsync().ConfigureAwait(false);
            kiosk.Trace.Add(2, $"RETRACT presented={afterRetract.IsTicketInPresenter}");

            kiosk.SetStep(3);
            // Print second receipt to exhaust remaining roll.
            await kiosk.Printer.PrintAsync(receipt).ConfigureAwait(false);
            var sOut = await kiosk.Printer.GetStatusAsync().ConfigureAwait(false);
            kiosk.Trace.Add(3, $"PRINT_2 paperOut={sOut.IsPaperOut}");

            kiosk.SetStep(4);
            // Replace roll and verify printer returns to Ready.
            kiosk.PrinterDeviceSim.ReplacePaperRoll(100);
            var sRecovered = await kiosk.Printer.GetStatusAsync().ConfigureAwait(false);
            kiosk.Trace.Add(4, $"REPLACE_ROLL ready={sRecovered.IsReady}");

            var passed =
                s0.IsReady && !s0.IsPaperNearEnd && !s0.IsPaperOut && s0.IsTicketInPresenter == false &&
                s1.IsReady && s1.IsPaperNearEnd && s1.IsTicketInPresenter == true &&
                afterRetract.IsTicketInPresenter == false &&
                !sOut.IsReady && sOut.IsPaperOut &&
                sRecovered.IsReady && !sRecovered.IsPaperNearEnd && !sRecovered.IsPaperOut &&
                kiosk.PrinterDeviceSim.RetractedTicketsCount == 1;

            var res = new ScenarioResult(
                "5. VKP80II paper lifecycle + presenter",
                passed,
                $"normal={s0.IsReady}, nearEnd={s1.IsPaperNearEnd}, presented={s1.IsTicketInPresenter}, retracted={afterRetract.IsTicketInPresenter == false}, paperOut={sOut.IsPaperOut}, recovered={sRecovered.IsReady}");
            return new ScenarioDetailedResult(5, res, kiosk.CaptureSnapshot(256, 80));
        }

        public static async Task<ScenarioResult> RunScenario6PuloonConcurrentDispenseVsStatusAndPowerCycleAsync()
            => ToResult(await RunScenario6DetailedAsync(captureWireTap: false).ConfigureAwait(false));

        private static async Task<ScenarioDetailedResult> RunScenario6DetailedAsync(bool captureWireTap = true)
        {
            await using var kiosk = new SimulatedKiosk(
                seed: 1006,
                FaultProfile.Clean,
                initialUpperNotes: 100,
                initialLowerNotes: 100,
                commandTimeout: TimeSpan.FromMilliseconds(250));
            if (captureWireTap) kiosk.EnableWireTap(256);
            kiosk.DispenserDevice.WireDelay = TimeSpan.FromMilliseconds(4);
            await kiosk.ConnectAllAsync().ConfigureAwait(false);

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var stopPollCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);
            var pollsCompleted = 0;

            var bgTask = Task.Run(async () =>
            {
                while (!stopPollCts.Token.IsCancellationRequested)
                {
                    _ = kiosk.Dispenser.IsConnected;
                    _ = await kiosk.Dispenser.GetStatusAsync(stopPollCts.Token).ConfigureAwait(false);
                    _ = await kiosk.Dispenser.GetRomVersionAsync(stopPollCts.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref pollsCompleted);
                }
            }, stopPollCts.Token);

            var dispenseCompleted = 0;
            for (var i = 0; i < 6; i++)
            {
                kiosk.SetStep(i + 1);
                var r = (i % 3) switch
                {
                    0 => (object?)await kiosk.DispenseUpperAsync(2, timeoutCts.Token).ConfigureAwait(false),
                    1 => await kiosk.DispenseLowerAsync(2, timeoutCts.Token).ConfigureAwait(false),
                    _ => await kiosk.DispenseDualAsync(1, 1, timeoutCts.Token).ConfigureAwait(false)
                };
                if (r != null) dispenseCompleted++;
            }

            stopPollCts.Cancel();
            try { await bgTask.ConfigureAwait(false); } catch (OperationCanceledException) { }

            // Trigger stall -> lock -> hardware PowerCycle -> unlock -> recovery dispense.
            kiosk.SetStep(8);
            kiosk.DispenserDevice.StallOnNextDispenseAfterMovingNotes = true;
            await kiosk.DispenseUpperAsync(1, timeoutCts.Token).ConfigureAwait(false);
            var lockedAfterStall = kiosk.IsCashoutLocked;

            kiosk.DispenserDevice.PowerCycle();
            kiosk.ResetCashoutLockAfterInspection();
            var recovered = await kiosk.DispenseUpperAsync(1, timeoutCts.Token).ConfigureAwait(false);

            kiosk.VerifyAllInvariants(1006, 9, requireExactBillDrain: false);

            var passed =
                kiosk.TotalWireInterleavingCount == 0 &&
                dispenseCompleted == 6 &&
                pollsCompleted > 0 &&
                lockedAfterStall &&
                recovered != null &&
                recovered.CountersParsed &&
                recovered.DispenserStatus == PuloonStatus.Good &&
                !kiosk.IsCashoutLocked;

            var res = new ScenarioResult(
                "6. Puloon race: dispense vs status + power-cycle",
                passed,
                $"disp={dispenseCompleted}/6, bgPolls={pollsCompleted}, interleaving={kiosk.TotalWireInterleavingCount}, recovered={recovered?.DispenserStatus}");
            return new ScenarioDetailedResult(6, res, kiosk.CaptureSnapshot(256, 80));
        }

        public static async Task<ScenarioResult> RunScenario7CashCodeConcurrentPollControlAndPowerCycleAsync()
            => ToResult(await RunScenario7DetailedAsync(captureWireTap: false).ConfigureAwait(false));

        private static async Task<ScenarioDetailedResult> RunScenario7DetailedAsync(bool captureWireTap = true)
        {
            await using var kiosk = new SimulatedKiosk(
                seed: 1007,
                FaultProfile.Clean,
                commandTimeout: TimeSpan.FromMilliseconds(250));
            if (captureWireTap) kiosk.EnableWireTap(256);
            kiosk.ValidatorDevice.WireDelay = TimeSpan.FromMilliseconds(2);
            await kiosk.ConnectAllAsync().ConfigureAwait(false);
            await kiosk.Validator.EnableAllBillTypesAsync(withEscrow: true).ConfigureAwait(false);

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var stopControlCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);

            kiosk.Validator.StartPolling();

            var controlOps = 0;
            var controlTask = Task.Run(async () =>
            {
                var i = 0;
                while (!stopControlCts.Token.IsCancellationRequested)
                {
                    try
                    {
                        _ = kiosk.Validator.IsConnected;
                        if (i % 3 == 0)
                            await kiosk.Validator.DisableBillTypesAsync(stopControlCts.Token).ConfigureAwait(false);
                        else if (i % 3 == 1)
                            await kiosk.Validator.EnableAllBillTypesAsync(true, stopControlCts.Token).ConfigureAwait(false);
                        else
                            await kiosk.Validator.IdentifyAsync(stopControlCts.Token).ConfigureAwait(false);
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

            // Insert 4 bills with alternating escrow return and accept while control worker runs.
            var billCodes = new byte[] { 0x02, 0x03, 0x04, 0x03 };
            for (var i = 0; i < billCodes.Length; i++)
            {
                kiosk.SetStep(i + 1);
                if (i == 1)
                {
                    kiosk.ConfigureNextEscrowActionReturn();
                }
                kiosk.ValidatorDevice.InsertBill(billCodes[i]);
                await Task.Delay(25, timeoutCts.Token).ConfigureAwait(false);
            }

            stopControlCts.Cancel();
            try { await controlTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            await kiosk.Validator.StopPollingAsync().ConfigureAwait(false);
            await kiosk.DrainValidatorEventsAsync(timeoutCts.Token).ConfigureAwait(false);

            var stackBeforePowerCycle = kiosk.ValidatorDevice.StackBoxNotes.Count;

            // Disconnect -> PowerCycle -> Reconnect -> Reset (stack box preserved).
            kiosk.SetStep(6);
            await kiosk.Validator.DisconnectAsync(timeoutCts.Token).ConfigureAwait(false);
            kiosk.ValidatorDevice.PowerCycle();
            var enabledAfterPowerCycle = kiosk.ValidatorDevice.IsEnabled;
            await kiosk.Validator.ConnectAsync(SimulatedKiosk.ValidatorPort, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
            var resetOk = await kiosk.Validator.ResetAsync(timeoutCts.Token).ConfigureAwait(false);

            kiosk.VerifyAllInvariants(1007, 6, requireExactBillDrain: true);

            var passed =
                kiosk.TotalWireInterleavingCount == 0 &&
                controlOps > 0 &&
                !enabledAfterPowerCycle &&
                resetOk &&
                kiosk.AcceptedBillsCount == kiosk.ValidatorDevice.StackBoxNotes.Count &&
                kiosk.AcceptedBillsAmount == kiosk.ValidatorDevice.StackBoxTotalAmount &&
                kiosk.ValidatorDevice.StackBoxNotes.Count == stackBeforePowerCycle &&
                stackBeforePowerCycle >= 1;

            var res = new ScenarioResult(
                "7. CashCode race: poll/events vs control + power-cycle",
                passed,
                $"controlOps={controlOps}, stack={kiosk.ValidatorDevice.StackBoxNotes.Count}, amt={kiosk.AcceptedBillsAmount}, interleaving={kiosk.TotalWireInterleavingCount}, reset={resetOk}");
            return new ScenarioDetailedResult(7, res, kiosk.CaptureSnapshot(256, 80));
        }

        public static async Task<ScenarioResult> RunScenario8CcTalkConcurrentPollStopAndPowerCycleAsync()
            => ToResult(await RunScenario8DetailedAsync(captureWireTap: false).ConfigureAwait(false));

        private static async Task<ScenarioDetailedResult> RunScenario8DetailedAsync(bool captureWireTap = true)
        {
            await using var kiosk = new SimulatedKiosk(
                seed: 1008,
                FaultProfile.Clean,
                commandTimeout: TimeSpan.FromMilliseconds(250));
            if (captureWireTap) kiosk.EnableWireTap(256);
            kiosk.CoinDevice.WireDelay = TimeSpan.FromMilliseconds(2);
            await kiosk.ConnectAllAsync().ConfigureAwait(false);

            // Establish clean baseline counter.
            await kiosk.CoinAcceptor.PollOnceAsync().ConfigureAwait(false);

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await kiosk.CoinAcceptor.StartPollingAsync(TimeSpan.FromMilliseconds(5), timeoutCts.Token).ConfigureAwait(false);

            kiosk.SetStep(1);
            kiosk.CoinDevice.InsertCoin(1);
            kiosk.CoinDevice.InsertCoin(2);
            kiosk.CoinDevice.InsertCoin(3);
            await Task.Delay(35, timeoutCts.Token).ConfigureAwait(false);

            // Concurrent disable/stop race during active polling.
            var disableTask = kiosk.CoinAcceptor.DisableAcceptanceAsync(timeoutCts.Token);
            var stopTask = kiosk.CoinAcceptor.StopPollingAsync();
            await Task.WhenAll(disableTask, stopTask).ConfigureAwait(false);
            await kiosk.CoinAcceptor.PollOnceAsync(timeoutCts.Token).ConfigureAwait(false);
            var preResetAccepted = kiosk.AcceptedCoinsCount;

            // Hardware PowerCycle (EventCounter -> 0) + 2 coins inserted before next poll (3 -> 2 regression).
            kiosk.SetStep(2);
            kiosk.CoinDevice.PowerCycle();
            kiosk.CoinDevice.InsertCoin(3);
            kiosk.CoinDevice.InsertCoin(4);
            var resetPoll = await kiosk.CoinAcceptor.PollOnceAsync(timeoutCts.Token).ConfigureAwait(false);

            // Reconnect and accept 1 more coin after clean power-cycle recovery.
            kiosk.SetStep(3);
            await kiosk.CoinAcceptor.DisconnectAsync(timeoutCts.Token).ConfigureAwait(false);
            await kiosk.CoinAcceptor.ConnectAsync(SimulatedKiosk.CoinPort, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
            await kiosk.CoinAcceptor.PollOnceAsync(timeoutCts.Token).ConfigureAwait(false);
            kiosk.CoinDevice.InsertCoin(2);
            await kiosk.CoinAcceptor.PollOnceAsync(timeoutCts.Token).ConfigureAwait(false);

            kiosk.VerifyAllInvariants(1008, 3, requireExactBillDrain: false);

            var passed =
                kiosk.TotalWireInterleavingCount == 0 &&
                preResetAccepted == 3 &&
                resetPoll.CounterResetDetected &&
                resetPoll.NewEventsCount == 2 &&
                resetPoll.LostEventsCount == 0 &&
                kiosk.AcceptedCoinsCount == 6 &&
                kiosk.CoinDevice.TotalCoinsInserted == 6;

            var res = new ScenarioResult(
                "8. ccTalk race: poll vs stop + power-cycle",
                passed,
                $"preReset={preResetAccepted}, resetDetected={resetPoll.CounterResetDetected}, lost={resetPoll.LostEventsCount}, coins={kiosk.AcceptedCoinsCount}/{kiosk.CoinDevice.TotalCoinsInserted}, interleaving={kiosk.TotalWireInterleavingCount}");
            return new ScenarioDetailedResult(8, res, kiosk.CaptureSnapshot(256, 80));
        }

        public static async Task<ScenarioResult> RunScenario9ModemParallelWorkersUsbDisconnectAndPowerCycleAsync()
            => ToResult(await RunScenario9DetailedAsync(captureWireTap: false).ConfigureAwait(false));

        private static async Task<ScenarioDetailedResult> RunScenario9DetailedAsync(bool captureWireTap = true)
        {
            await using var kiosk = new SimulatedKiosk(
                seed: 1009,
                FaultProfile.Clean,
                commandTimeout: TimeSpan.FromMilliseconds(250));
            if (captureWireTap) kiosk.EnableWireTap(256);
            kiosk.ModemDevice.WireDelay = TimeSpan.FromMilliseconds(3);
            await kiosk.ConnectAllAsync().ConfigureAwait(false);
            await kiosk.Modem.ConnectDataAsync("internet").ConfigureAwait(false);

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            kiosk.SetStep(1);

            var w1 = Task.Run(async () =>
            {
                for (var i = 0; i < 4; i++)
                {
                    try
                    {
                        await kiosk.Modem.PingAsync(timeoutCts.Token).ConfigureAwait(false);
                        await kiosk.Modem.GetSignalQualityAsync(timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception) { }
                }
            }, timeoutCts.Token);

            var w2 = Task.Run(async () =>
            {
                for (var i = 0; i < 3; i++)
                {
                    try
                    {
                        await kiosk.Modem.ExecuteUssdAsync("*100#", cancellationToken: timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception) { }
                }
            }, timeoutCts.Token);

            var w3 = Task.Run(async () =>
            {
                await Task.Delay(12, timeoutCts.Token).ConfigureAwait(false);
                kiosk.ModemDevice.ThrowOnNextClose = true;
                kiosk.ModemDevice.SimulatePhysicalUsbDisconnect();
                await kiosk.Modem.DisconnectAsync(timeoutCts.Token).ConfigureAwait(false);
            }, timeoutCts.Token);

            await Task.WhenAll(w1, w2, w3).ConfigureAwait(false);

            // PowerCycle resets data connection state; reconnect must succeed without stuck lock.
            kiosk.SetStep(2);
            kiosk.ModemDevice.PowerCycle();
            var dataAfterPowerCycle = kiosk.ModemDevice.IsDataConnected;
            await kiosk.Modem.ConnectAsync(SimulatedKiosk.ModemPort, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
            var pingOk = await kiosk.Modem.PingAsync(timeoutCts.Token).ConfigureAwait(false);
            var ussdOk = (await kiosk.Modem.ExecuteUssdAsync("*100#", cancellationToken: timeoutCts.Token).ConfigureAwait(false)).Success;

            kiosk.VerifyAllInvariants(1009, 2, requireExactBillDrain: false);

            var passed =
                kiosk.TotalWireInterleavingCount == 0 &&
                !dataAfterPowerCycle &&
                pingOk &&
                ussdOk;

            var res = new ScenarioResult(
                "9. Modem race: parallel AT + USB disconnect + power-cycle",
                passed,
                $"dataAfterCycle={dataAfterPowerCycle}, pingOk={pingOk}, ussdOk={ussdOk}, interleaving={kiosk.TotalWireInterleavingCount}");
            return new ScenarioDetailedResult(9, res, kiosk.CaptureSnapshot(256, 80));
        }

        public static async Task<ScenarioResult> RunScenario10Vkp80ConcurrentPrintAndStatusPollingAsync()
            => ToResult(await RunScenario10DetailedAsync(captureWireTap: false).ConfigureAwait(false));

        private static async Task<ScenarioDetailedResult> RunScenario10DetailedAsync(bool captureWireTap = true)
        {
            await using var kiosk = new SimulatedKiosk(
                seed: 1010,
                FaultProfile.Clean,
                initialPaperLines: 200,
                commandTimeout: TimeSpan.FromMilliseconds(250));
            if (captureWireTap) kiosk.EnableWireTap(256);
            kiosk.PrinterDeviceSim.WireDelay = TimeSpan.FromMilliseconds(3);
            await kiosk.ConnectAllAsync().ConfigureAwait(false);

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var stopStatusCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);
            var statusPolls = 0;

            var statusTask = Task.Run(async () =>
            {
                while (!stopStatusCts.Token.IsCancellationRequested)
                {
                    var st = await kiosk.Printer.GetStatusAsync(stopStatusCts.Token).ConfigureAwait(false);
                    if (st.RawVkp80FullStatus != null && st.RawVkp80FullStatus.Length == 6)
                    {
                        Interlocked.Increment(ref statusPolls);
                    }
                }
            }, stopStatusCts.Token);

            const int jobs = 6;
            for (var i = 1; i <= jobs; i++)
            {
                kiosk.SetStep(i);
                var receipt = new EscPosReceiptBuilder()
                    .Initialize()
                    .SelectCodePage(EscPosCodePage.Pc866)
                    .Line($"ЧЕК №{i}")
                    .QrCode($"https://example.invalid/r/{i}")
                    .Cut(EscPosCutMode.Partial)
                    .Vkp80PresenterEject()
                    .Build();

                await kiosk.Printer.PrintAsync(receipt, timeoutCts.Token).ConfigureAwait(false);
            }

            stopStatusCts.Cancel();
            try { await statusTask.ConfigureAwait(false); } catch (OperationCanceledException) { }

            kiosk.VerifyAllInvariants(1010, jobs, requireExactBillDrain: false);

            var passed =
                kiosk.TotalWireInterleavingCount == 0 &&
                kiosk.PrinterDeviceSim.PrintedJobsCount == jobs &&
                statusPolls > 0 &&
                kiosk.PrinterDeviceSim.LastReceiptText.Contains($"ЧЕК №{jobs}", StringComparison.Ordinal) &&
                kiosk.PrinterDeviceSim.LastReceiptText.Contains($"[QR: https://example.invalid/r/{jobs}]", StringComparison.Ordinal);

            var res = new ScenarioResult(
                "10. VKP80II race: CP866 print vs DLE EOT status",
                passed,
                $"jobs={kiosk.PrinterDeviceSim.PrintedJobsCount}/{jobs}, statusPolls={statusPolls}, interleaving={kiosk.TotalWireInterleavingCount}");
            return new ScenarioDetailedResult(10, res, kiosk.CaptureSnapshot(256, 80));
        }

        public static async Task<ScenarioResult> RunScenario11MidFlightDisposeAcrossAllFiveClientsAsync()
            => ToResult(await RunScenario11DetailedAsync(captureWireTap: false).ConfigureAwait(false));

        private static async Task<ScenarioDetailedResult> RunScenario11DetailedAsync(bool captureWireTap = true)
        {
            await using var kiosk = new SimulatedKiosk(
                seed: 1011,
                FaultProfile.Clean,
                commandTimeout: TimeSpan.FromMilliseconds(250));
            if (captureWireTap) kiosk.EnableWireTap(256);

            kiosk.DispenserDevice.WireDelay = TimeSpan.FromMilliseconds(10);
            kiosk.ValidatorDevice.WireDelay = TimeSpan.FromMilliseconds(10);
            kiosk.CoinDevice.WireDelay = TimeSpan.FromMilliseconds(10);
            kiosk.ModemDevice.WireDelay = TimeSpan.FromMilliseconds(10);
            kiosk.PrinterDeviceSim.WireDelay = TimeSpan.FromMilliseconds(10);

            await kiosk.ConnectAllAsync().ConfigureAwait(false);

            var nreDetected = false;
            var allCompleted = true;

            var tasks = new List<Task>
            {
                RunSingleMidFlightDisposeAsync(
                    () => kiosk.Dispenser.GetStatusAsync(),
                    () => { _ = kiosk.Dispenser.IsConnected; _ = kiosk.Dispenser.PortName; },
                    async () => { await kiosk.Dispenser.DisposeAsync().ConfigureAwait(false); await kiosk.Dispenser.DisposeAsync().ConfigureAwait(false); }),
                RunSingleMidFlightDisposeAsync(
                    () => kiosk.Validator.PollAsync(),
                    () => { _ = kiosk.Validator.IsConnected; _ = kiosk.Validator.PortName; },
                    async () => { await kiosk.Validator.DisposeAsync().ConfigureAwait(false); await kiosk.Validator.DisposeAsync().ConfigureAwait(false); }),
                RunSingleMidFlightDisposeAsync(
                    () => kiosk.CoinAcceptor.SimplePollAsync(),
                    () => { _ = kiosk.CoinAcceptor.IsConnected; _ = kiosk.CoinAcceptor.PortName; },
                    async () => { await kiosk.CoinAcceptor.DisposeAsync().ConfigureAwait(false); await kiosk.CoinAcceptor.DisposeAsync().ConfigureAwait(false); }),
                RunSingleMidFlightDisposeAsync(
                    () => kiosk.Modem.GetSignalQualityAsync(),
                    () => { _ = kiosk.Modem.IsConnected; _ = kiosk.Modem.PortName; },
                    async () => { await kiosk.Modem.DisposeAsync().ConfigureAwait(false); await kiosk.Modem.DisposeAsync().ConfigureAwait(false); }),
                RunSingleMidFlightDisposeAsync(
                    () => kiosk.Printer.GetStatusAsync(),
                    () => { _ = kiosk.Printer.IsOpen; _ = kiosk.Printer.DeviceName; },
                    async () => { await kiosk.Printer.DisposeAsync().ConfigureAwait(false); await kiosk.Printer.DisposeAsync().ConfigureAwait(false); })
            };

            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (NullReferenceException)
            {
                nreDetected = true;
            }
            catch (TimeoutException)
            {
                allCompleted = false;
            }

            var passed = allCompleted && !nreDetected && kiosk.TotalWireInterleavingCount == 0;
            var res = new ScenarioResult(
                "11. Mid-flight DisposeAsync across all 5 clients",
                passed,
                $"completed={allCompleted}, nre={nreDetected}, interleaving={kiosk.TotalWireInterleavingCount}");
            return new ScenarioDetailedResult(11, res, kiosk.CaptureSnapshot(256, 80));
        }

        private static async Task RunSingleMidFlightDisposeAsync(
            Func<Task> startCommand,
            Action readProperties,
            Func<Task> disposeTwice)
        {
            using var readerCts = new CancellationTokenSource();
            var reader = Task.Run(() =>
            {
                while (!readerCts.Token.IsCancellationRequested)
                {
                    readProperties();
                }
            });

            var opTask = Task.Run(async () =>
            {
                try
                {
                    await startCommand().ConfigureAwait(false);
                }
                catch (NullReferenceException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // IO/ObjectDisposed/Timeout are expected when Dispose interrupts an active command.
                }
            });

            await Task.Delay(4).ConfigureAwait(false);
            var disposeTask = disposeTwice();

            await Task.WhenAll(opTask, disposeTask).ConfigureAwait(false);
            readerCts.Cancel();
            await reader.ConfigureAwait(false);
        }

        private static ScenarioResult ToResult(ScenarioDetailedResult detail)
            => new ScenarioResult(detail.Name, detail.Passed, detail.Summary);

        private sealed class StaticPortEnumerator : ISerialPortEnumerator
        {
            private readonly IReadOnlyList<string> _ports;

            public StaticPortEnumerator(IReadOnlyList<string> ports) => _ports = ports;

            public IReadOnlyList<string> GetAvailablePorts() => _ports;
        }
    }
}
