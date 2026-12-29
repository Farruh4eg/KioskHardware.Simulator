using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.CashCode;
using KioskHardware.CcTalk;
using KioskHardware.EscPos;
using KioskHardware.Modem;
using KioskHardware.Puloon;
using KioskHardware.Simulator.Devices;
using KioskHardware.Simulator.Diagnostics;
using KioskHardware.Simulator.Faults;

namespace KioskHardware.Simulator.Simulation
{
    public sealed class SimulatedKiosk : IAsyncDisposable
    {
        public const string DispenserPort = "/dev/ttyUSB0";
        public const string ValidatorPort = "/dev/ttyUSB1";
        public const string CoinPort = "/dev/ttyUSB2";
        public const string ModemPort = "/dev/ttyUSB3";
        public const string PrinterDevice = "/dev/usb/lp0";

        public DeterministicFaultInjector Faults { get; }
        public SimulationTrace Trace { get; } = new SimulationTrace();
        public CcNetBillTable BillTable { get; }
        public CcTalkCoinTable CoinTable { get; }

        public SimulatedPuloonDispenser DispenserDevice { get; }
        public SimulatedCashCodeValidator ValidatorDevice { get; }
        public SimulatedCcTalkCoinAcceptor CoinDevice { get; }
        public SimulatedAtModem ModemDevice { get; }
        public SimulatedVkp80Printer PrinterDeviceSim { get; }

        public PuloonClient Dispenser { get; }
        public CashCodeClient Validator { get; }
        public CcTalkClient CoinAcceptor { get; }
        public AtModemClient Modem { get; }
        public EscPosPrinterClient Printer { get; }

        public bool IsCashoutLocked { get; private set; }
        public string? CashoutLockReason { get; private set; }
        public bool EnforceFailClosedPolicy { get; set; } = true;
        public WireTap? WireTap { get; private set; }
        public int CurrentStep => _currentStep;
        public int AcceptedBillsCount { get; private set; }
        public int AcceptedBillsAmount { get; private set; }
        public int RejectedBillsCount { get; private set; }
        public int ReturnedEscrowBillsCount { get; private set; }
        public int AcceptedCoinsCount { get; private set; }
        public decimal AcceptedCoinsAmount { get; private set; }
        public int InvariantChecksPassed { get; private set; }
        public int OperationsExecuted { get; private set; }

        private int _currentStep;
        private bool _hasUninspectedAmbiguousDispense;
        private bool _returnNextEscrowViaDirectCall;
        private bool _returnNextEscrowViaAction;
        private bool _directReturnCompleted;
        private bool _disableAfterNextBill;
        private bool _disableAfterBillCompleted;

        public int TotalWireInterleavingCount =>
            DispenserDevice.WireInterleavingCount +
            ValidatorDevice.WireInterleavingCount +
            CoinDevice.WireInterleavingCount +
            ModemDevice.WireInterleavingCount +
            PrinterDeviceSim.WireInterleavingCount;

        public SimulatedKiosk(
            int seed,
            FaultProfile profile,
            int initialUpperNotes = 500,
            int initialLowerNotes = 500,
            int initialPaperLines = 250,
            TimeSpan? commandTimeout = null)
        {
            var effectiveTimeout = commandTimeout ?? TimeSpan.FromMilliseconds(20);
            Faults = new DeterministicFaultInjector(seed, profile);
            Faults.OnFaultInjected = msg => Trace.Add(_currentStep, msg);

            BillTable = CcNetBillTable.FromSequentialDenominations(1, 5, 10, 20, 50, 100);
            CoinTable = CcTalkCoinTable.FromSequentialChannels(0.5m, 1m, 2m, 5m);

            DispenserDevice = new SimulatedPuloonDispenser(Faults, initialUpperNotes, initialLowerNotes);
            ValidatorDevice = new SimulatedCashCodeValidator(Faults, BillTable);
            CoinDevice = new SimulatedCcTalkCoinAcceptor(Faults);
            ModemDevice = new SimulatedAtModem(Faults);
            PrinterDeviceSim = new SimulatedVkp80Printer(Faults, initialPaperLines);

            Dispenser = new PuloonClient(DispenserDevice.TransportFactory, new PuloonOptions
            {
                PostOpenSettleDelay = TimeSpan.Zero,
                AckReadTimeout = commandTimeout.HasValue ? effectiveTimeout : TimeSpan.FromMilliseconds(10),
                CommandRetryDelay = TimeSpan.Zero,
                PostCommandDelay = TimeSpan.Zero,
                FastCommandTimeout = effectiveTimeout,
                PurgeTimeout = effectiveTimeout,
                SingleDispenseTimeout = effectiveTimeout,
                DualDispenseTimeout = effectiveTimeout,
                RetryResponseTimeout = effectiveTimeout,
                GateTimeout = TimeSpan.FromSeconds(5)
            });

            Validator = new CashCodeClient(ValidatorDevice.TransportFactory, new CcNetOptions
            {
                ResponseTimeout = effectiveTimeout,
                PollInterval = TimeSpan.FromMilliseconds(10),
                BillTable = BillTable
            });

            CoinAcceptor = new CcTalkClient(CoinDevice.TransportFactory, new CcTalkOptions
            {
                ExpectTxEcho = true,
                ResponseTimeout = effectiveTimeout,
                PollInterval = TimeSpan.FromMilliseconds(10),
                CoinTable = CoinTable
            });

            Modem = new AtModemClient(ModemDevice.TransportFactory, new AtModemOptions
            {
                DefaultCommandTimeout = effectiveTimeout,
                UssdTimeout = effectiveTimeout,
                DataConnectTimeout = effectiveTimeout,
                ProbeTimeout = effectiveTimeout
            });

            Printer = new EscPosPrinterClient(PrinterDeviceSim, new EscPosPrinterOptions
            {
                StatusReadTimeout = effectiveTimeout,
                QueryVkp80PresenterStatus = true
            });

            Validator.BillInEscrow += OnBillInEscrow;
            Validator.BillReceived += OnBillReceived;
            CoinAcceptor.CoinAccepted += OnCoinAccepted;
        }

        public void SetStep(int step) => _currentStep = step;

        public WireTap EnableWireTap(int capacity = 256)
        {
            var tap = WireTap ?? new WireTap(capacity);
            WireTap = tap;
            Faults.WireTap = tap;
            DispenserDevice.WireTap = tap;
            ValidatorDevice.WireTap = tap;
            CoinDevice.WireTap = tap;
            ModemDevice.WireTap = tap;
            PrinterDeviceSim.WireTap = tap;
            return tap;
        }

        public KioskSnapshot CaptureSnapshot(int maxWireFrames = 80, int maxTraceEntries = 40)
        {
            var puloon = new PuloonDeviceSnapshot(
                DispenserDevice.IsOpen,
                IsCashoutLocked,
                CashoutLockReason,
                DispenserDevice.IsStalled,
                DispenserDevice.PickUpErrorActive,
                DispenserDevice.InitialUpperNotes,
                DispenserDevice.InitialLowerNotes,
                DispenserDevice.UpperCassetteNotes,
                DispenserDevice.LowerCassetteNotes,
                DispenserDevice.RejectTrayNotes,
                DispenserDevice.DispensedToCustomerUpper,
                DispenserDevice.DispensedToCustomerLower,
                DispenserDevice.DispenseFramesReceived,
                DispenserDevice.NearEndThreshold);

            var cashCode = new CashCodeDeviceSnapshot(
                ValidatorDevice.IsOpen,
                ValidatorDevice.CurrentStateName,
                ValidatorDevice.IsEnabled,
                ValidatorDevice.IsEscrowEnabled,
                ValidatorDevice.EscrowNoteCode,
                ValidatorDevice.IsCassetteRemoved,
                ValidatorDevice.StackBoxNotes.Count,
                ValidatorDevice.StackBoxTotalAmount,
                AcceptedBillsCount,
                AcceptedBillsAmount,
                ReturnedEscrowBillsCount,
                RejectedBillsCount);

            var ccTalk = new CcTalkDeviceSnapshot(
                CoinDevice.IsOpen,
                CoinDevice.EventCounter,
                CoinDevice.TotalCoinsInserted,
                AcceptedCoinsCount,
                AcceptedCoinsAmount,
                CoinDevice.InhibitMask,
                CoinDevice.MasterInhibitEnabled);

            var modem = new ModemDeviceSnapshot(
                ModemDevice.IsOpen,
                ModemDevice.ActiveSimSlot,
                ModemDevice.SignalRssi,
                ModemDevice.SignalDbm,
                ModemDevice.IsRegistered,
                ModemDevice.IsDataConnected,
                ModemDevice.ConnectedApn,
                ModemDevice.LastUssdCode,
                ModemDevice.LastUssdReply,
                ModemDevice.CommandsHandled);

            var paper = PrinterDeviceSim.PaperLinesRemaining;
            var nearThreshold = PrinterDeviceSim.NearEndLinesThreshold;
            var printer = new Vkp80PrinterSnapshot(
                PrinterDeviceSim.IsOpen,
                PrinterDeviceSim.InitialPaperLines,
                paper,
                nearThreshold,
                paper > 0 && paper <= nearThreshold,
                paper <= 0,
                PrinterDeviceSim.IsCoverOpen,
                PrinterDeviceSim.IsPaperJammed,
                PrinterDeviceSim.HasCutterError,
                PrinterDeviceSim.HasTicketInPresenter,
                PrinterDeviceSim.PrintedJobsCount,
                PrinterDeviceSim.TotalCutsCount,
                PrinterDeviceSim.RetractedTicketsCount,
                PrinterDeviceSim.LastReceiptText);

            var wireFrames = WireTap != null
                ? WireTap.GetRecent(maxWireFrames)
                : Array.Empty<WireFrame>();

            string[] recentTrace;
            if (Trace.ThreadSafe)
            {
                recentTrace = Trace.CaptureRecent(maxTraceEntries);
            }
            else
            {
                var traceCount = Trace.Entries.Count;
                var takeTrace = Math.Min(maxTraceEntries, traceCount);
                if (takeTrace <= 0)
                {
                    recentTrace = Array.Empty<string>();
                }
                else
                {
                    recentTrace = new string[takeTrace];
                    var start = traceCount - takeTrace;
                    for (var i = 0; i < takeTrace; i++)
                    {
                        recentTrace[i] = Trace.Entries[start + i];
                    }
                }
            }

            return new KioskSnapshot(
                Faults.Seed,
                Faults.Profile.Name,
                _currentStep,
                OperationsExecuted,
                Faults.TotalFaultsInjected,
                InvariantChecksPassed,
                Faults.CaptureBreakdown(),
                DateTimeOffset.UtcNow,
                puloon,
                cashCode,
                ccTalk,
                modem,
                printer,
                wireFrames,
                recentTrace,
                TotalWireInterleavingCount);
        }

        public void ConfigureNextEscrowDirectReturn()
        {
            _returnNextEscrowViaDirectCall = true;
            _directReturnCompleted = false;
        }

        public void ConfigureNextEscrowActionReturn()
        {
            _returnNextEscrowViaAction = true;
        }

        public void ConfigureDisableAfterNextBill()
        {
            _disableAfterNextBill = true;
            _disableAfterBillCompleted = false;
        }

        public bool LastDirectReturnCompleted => _directReturnCompleted;
        public bool LastDisableAfterBillCompleted => _disableAfterBillCompleted;

        public async Task ConnectAllAsync(CancellationToken cancellationToken = default)
        {
            await Dispenser.ConnectAsync(DispenserPort, cancellationToken: cancellationToken).ConfigureAwait(false);
            await Validator.ConnectAsync(ValidatorPort, cancellationToken: cancellationToken).ConfigureAwait(false);
            await CoinAcceptor.ConnectAsync(CoinPort, cancellationToken: cancellationToken).ConfigureAwait(false);
            await Modem.ConnectAsync(ModemPort, cancellationToken: cancellationToken).ConfigureAwait(false);
            await Printer.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        public void LockCashout(string reason)
        {
            if (!IsCashoutLocked)
            {
                IsCashoutLocked = true;
                CashoutLockReason = reason;
                Trace.Add(_currentStep, $"CASHOUT_LOCKED reason={reason}");
            }
        }

        public void ResetCashoutLockAfterInspection()
        {
            DispenserDevice.ResetHardwareJamAndUnstall();
            IsCashoutLocked = false;
            CashoutLockReason = null;
            _hasUninspectedAmbiguousDispense = false;
            Trace.Add(_currentStep, "CASHOUT_UNLOCKED");
        }

        public async Task<SingleDispenseResult?> DispenseUpperAsync(int count, CancellationToken cancellationToken = default)
        {
            OperationsExecuted++;
            var framesBefore = DispenserDevice.DispenseFramesReceived;

            if (IsCashoutLocked)
            {
                Trace.Add(_currentStep, $"DISPENSE_UPPER({count}) BLOCKED_BY_LOCK");
                AssertNoExtraDispenseFrames(framesBefore, 0, "DispenseUpper while locked");
                return null;
            }

            if (!Dispenser.IsConnected)
            {
                await Dispenser.ConnectAsync(DispenserPort, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            var result = await Dispenser.DispenseUpperAsync(count, cancellationToken).ConfigureAwait(false);
            var delta = DispenserDevice.DispenseFramesReceived - framesBefore;
            AssertNoExtraDispenseFrames(framesBefore, 1, "DispenseUpper");

            ApplySingleDispenseFailClosedPolicy(result, "Upper");
            Trace.Add(_currentStep, $"DISPENSE_UPPER({count}) frames={delta} parsed={result.CountersParsed} status={result.DispenserStatus} picked={result.DispensedBills} exit={result.ExitSensorBills} rej={result.RejectedBills} locked={IsCashoutLocked}");
            return result;
        }

        public async Task<SingleDispenseResult?> DispenseLowerAsync(int count, CancellationToken cancellationToken = default)
        {
            OperationsExecuted++;
            var framesBefore = DispenserDevice.DispenseFramesReceived;

            if (IsCashoutLocked)
            {
                Trace.Add(_currentStep, $"DISPENSE_LOWER({count}) BLOCKED_BY_LOCK");
                AssertNoExtraDispenseFrames(framesBefore, 0, "DispenseLower while locked");
                return null;
            }

            if (!Dispenser.IsConnected)
            {
                await Dispenser.ConnectAsync(DispenserPort, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            var result = await Dispenser.DispenseLowerAsync(count, cancellationToken).ConfigureAwait(false);
            var delta = DispenserDevice.DispenseFramesReceived - framesBefore;
            AssertNoExtraDispenseFrames(framesBefore, 1, "DispenseLower");

            ApplySingleDispenseFailClosedPolicy(result, "Lower");
            Trace.Add(_currentStep, $"DISPENSE_LOWER({count}) frames={delta} parsed={result.CountersParsed} status={result.DispenserStatus} picked={result.DispensedBills} exit={result.ExitSensorBills} rej={result.RejectedBills} locked={IsCashoutLocked}");
            return result;
        }

        public async Task<DualDispenseResult?> DispenseDualAsync(int upper, int lower, CancellationToken cancellationToken = default)
        {
            OperationsExecuted++;
            var framesBefore = DispenserDevice.DispenseFramesReceived;

            if (IsCashoutLocked)
            {
                Trace.Add(_currentStep, $"DISPENSE_DUAL({upper},{lower}) BLOCKED_BY_LOCK");
                AssertNoExtraDispenseFrames(framesBefore, 0, "DispenseDual while locked");
                return null;
            }

            if (!Dispenser.IsConnected)
            {
                await Dispenser.ConnectAsync(DispenserPort, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            var result = await Dispenser.DispenseUpperAndLowerAsync(upper, lower, cancellationToken).ConfigureAwait(false);
            var delta = DispenserDevice.DispenseFramesReceived - framesBefore;
            AssertNoExtraDispenseFrames(framesBefore, 1, "DispenseDual");

            ApplyDualDispenseFailClosedPolicy(result);
            Trace.Add(_currentStep, $"DISPENSE_DUAL({upper},{lower}) frames={delta} parsed={result.CountersParsed} status={result.DispenserStatus} locked={IsCashoutLocked}");
            return result;
        }

        public async Task ProcessBillFlowAsync(byte billCode, int pollCycles = 6, CancellationToken cancellationToken = default)
        {
            OperationsExecuted++;
            if (!Validator.IsConnected)
            {
                await Validator.ConnectAsync(ValidatorPort, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            ValidatorDevice.InsertBill(billCode);
            for (var i = 0; i < pollCycles; i++)
            {
                if (!Validator.IsConnected)
                {
                    await Validator.ConnectAsync(ValidatorPort, cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                await Validator.PollOnceAndProcessAsync(cancellationToken).ConfigureAwait(false);
            }

            Trace.Add(_currentStep, $"BILL_FLOW(code={billCode}) stackBox={ValidatorDevice.StackBoxNotes.Count} accepted={AcceptedBillsCount} returned={ReturnedEscrowBillsCount}");
        }

        public async Task DrainValidatorEventsAsync(CancellationToken cancellationToken = default)
        {
            var prevFaults = Faults.FaultsEnabled;
            Faults.FaultsEnabled = false;
            try
            {
                if (!Validator.IsConnected)
                {
                    await Validator.ConnectAsync(ValidatorPort, cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                for (var i = 0; i < 64; i++)
                {
                    await Validator.PollOnceAndProcessAsync(cancellationToken).ConfigureAwait(false);
                    if (AcceptedBillsCount == ValidatorDevice.StackBoxNotes.Count && !ValidatorDevice.EscrowNoteCode.HasValue)
                    {
                        break;
                    }
                }
            }
            finally
            {
                Faults.FaultsEnabled = prevFaults;
            }
        }

        public async Task ProcessCoinInsertionAsync(byte channel, CancellationToken cancellationToken = default)
        {
            OperationsExecuted++;
            if (!CoinAcceptor.IsConnected)
            {
                await CoinAcceptor.ConnectAsync(CoinPort, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            CoinDevice.InsertCoin(channel);
            try
            {
                var poll = await CoinAcceptor.PollOnceAsync(cancellationToken).ConfigureAwait(false);
                Trace.Add(_currentStep, $"COIN_POLL(ch={channel}) counter={poll.EventCounter} new={poll.NewEventsCount} lost={poll.LostEventsCount}");
            }
            catch (Exception ex)
            {
                Trace.Add(_currentStep, $"COIN_POLL_ERR({ex.GetType().Name})");
            }
        }

        public async Task CheckModemAsync(bool sendUssd, bool switchSim, CancellationToken cancellationToken = default)
        {
            OperationsExecuted++;
            if (!Modem.IsConnected)
            {
                await Modem.ConnectAsync(ModemPort, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            try
            {
                if (switchSim)
                {
                    var nextSlot = ModemDevice.ActiveSimSlot == 0 ? 1 : 0;
                    await Modem.SwitchSimSlotAsync(nextSlot, cancellationToken).ConfigureAwait(false);
                    Trace.Add(_currentStep, $"MODEM_SIM_SWITCH slot={nextSlot}");
                }
                else if (sendUssd)
                {
                    var ussd = await Modem.ExecuteUssdAsync("*100#", cancellationToken: cancellationToken).ConfigureAwait(false);
                    Trace.Add(_currentStep, $"MODEM_USSD ok={ussd.Success}");
                }
                else
                {
                    var signal = await Modem.GetSignalQualityAsync(cancellationToken).ConfigureAwait(false);
                    Trace.Add(_currentStep, $"MODEM_CSQ known={signal?.IsKnown ?? false} dbm={signal?.RssiDbm}");
                }
            }
            catch (Exception ex)
            {
                Trace.Add(_currentStep, $"MODEM_ERR({ex.GetType().Name})");
            }
        }

        public async Task PrintReceiptAndCheckStatusAsync(string text, CancellationToken cancellationToken = default)
        {
            OperationsExecuted++;
            if (!Printer.IsOpen)
            {
                await Printer.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                var status = await Printer.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                if (status.IsReady)
                {
                    var receipt = new EscPosReceiptBuilder()
                        .Initialize()
                        .SelectCodePage(EscPosCodePage.Pc866)
                        .Line(text)
                        .Feed(1)
                        .Cut(EscPosCutMode.Partial)
                        .Vkp80PresenterEject()
                        .Build();

                    await Printer.PrintAsync(receipt, cancellationToken).ConfigureAwait(false);
                    Trace.Add(_currentStep, $"PRINTER_OK paper={PrinterDeviceSim.PaperLinesRemaining} jobs={PrinterDeviceSim.PrintedJobsCount}");
                }
                else
                {
                    Trace.Add(_currentStep, $"PRINTER_NOT_READY out={status.IsPaperOut} near={status.IsPaperNearEnd} cover={status.IsCoverOpen}");
                }
            }
            catch (Exception ex)
            {
                Trace.Add(_currentStep, $"PRINTER_ERR({ex.GetType().Name})");
            }
        }

        public void VerifyAllInvariants(int seed, int step, bool requireExactBillDrain = false)
        {
            // Invariant 3: Conservation of Cash
            var expectedTotal = DispenserDevice.InitialUpperNotes + DispenserDevice.InitialLowerNotes;
            var actualTotal = DispenserDevice.TotalAccountedNotes;
            if (actualTotal != expectedTotal)
            {
                throw new KioskInvariantViolationException(
                    "ConservationOfCash",
                    seed,
                    step,
                    $"Expected {expectedTotal} notes, found {actualTotal} " +
                    $"(U={DispenserDevice.UpperCassetteNotes}, L={DispenserDevice.LowerCassetteNotes}, " +
                    $"Rej={DispenserDevice.RejectTrayNotes}, CustU={DispenserDevice.DispensedToCustomerUpper}, CustL={DispenserDevice.DispensedToCustomerLower}).");
            }
            InvariantChecksPassed++;

            // Invariant 4: Cash-In Accounting (no double credit, no returned escrow credited)
            var physicalBillCount = ValidatorDevice.StackBoxNotes.Count;
            var physicalBillAmount = ValidatorDevice.StackBoxTotalAmount;

            if (AcceptedBillsCount > physicalBillCount || AcceptedBillsAmount > physicalBillAmount)
            {
                throw new KioskInvariantViolationException(
                    "CashInAccounting",
                    seed,
                    step,
                    $"Accepted bills ({AcceptedBillsCount}, amount={AcceptedBillsAmount}) exceeded physical stack box ({physicalBillCount}, amount={physicalBillAmount}).");
            }

            if (requireExactBillDrain && (AcceptedBillsCount != physicalBillCount || AcceptedBillsAmount != physicalBillAmount))
            {
                throw new KioskInvariantViolationException(
                    "CashInAccounting",
                    seed,
                    step,
                    $"After clean drain, accepted bills ({AcceptedBillsCount}, amount={AcceptedBillsAmount}) != stack box ({physicalBillCount}, amount={physicalBillAmount}).");
            }
            InvariantChecksPassed++;

            // Invariant 2: When cashout is locked, Cash-In must remain functional and fail-closed state must be coherent.
            if (_hasUninspectedAmbiguousDispense && !IsCashoutLocked)
            {
                throw new KioskInvariantViolationException(
                    "FailClosedUnknownCashPosition",
                    seed,
                    step,
                    "Ambiguous or failed dispense was not locked fail-closed.");
            }

            if (IsCashoutLocked && string.IsNullOrEmpty(CashoutLockReason))
            {
                throw new KioskInvariantViolationException(
                    "FailClosedLock",
                    seed,
                    step,
                    "Cashout lock is engaged without a recorded lock reason.");
            }
            InvariantChecksPassed++;

            // Invariant 6: No Wire Interleaving (strict serialization of WriteAsync/ReadAsync per transport)
            var interleaving = TotalWireInterleavingCount;
            if (interleaving != 0)
            {
                throw new KioskInvariantViolationException(
                    "NoWireInterleaving",
                    seed,
                    step,
                    $"Detected {interleaving} unsynchronized concurrent wire access(es) " +
                    $"(Puloon={DispenserDevice.WireInterleavingCount}, CashCode={ValidatorDevice.WireInterleavingCount}, " +
                    $"CcTalk={CoinDevice.WireInterleavingCount}, Modem={ModemDevice.WireInterleavingCount}, " +
                    $"Printer={PrinterDeviceSim.WireInterleavingCount}).");
            }
            InvariantChecksPassed++;
        }

        private void AssertNoExtraDispenseFrames(int framesBefore, int maxAllowedDelta, string context)
        {
            var delta = DispenserDevice.DispenseFramesReceived - framesBefore;
            if (delta > maxAllowedDelta)
            {
                throw new KioskInvariantViolationException(
                    "NoDoubleDispense",
                    Faults.Seed,
                    _currentStep,
                    $"{context}: sent {delta} dispense frames (max allowed {maxAllowedDelta}).");
            }

            InvariantChecksPassed++;
        }

        private void ApplySingleDispenseFailClosedPolicy(SingleDispenseResult result, string cassette)
        {
            if (!result.CountersParsed)
            {
                _hasUninspectedAmbiguousDispense = true;
                if (EnforceFailClosedPolicy)
                {
                    LockCashout($"{cassette}:CountersNotParsed({result.DispenserStatus})");
                }
                return;
            }

            if (result.DispensedBills != result.ExitSensorBills + result.RejectedBills)
            {
                _hasUninspectedAmbiguousDispense = true;
                if (EnforceFailClosedPolicy)
                {
                    LockCashout($"{cassette}:CounterMismatch(picked={result.DispensedBills},exit={result.ExitSensorBills},rej={result.RejectedBills})");
                }
                return;
            }

            var isAllowedStatus =
                result.DispenserStatus == PuloonStatus.Good ||
                result.DispenserStatus == PuloonStatus.NormalStop ||
                result.DispenserStatus == PuloonStatus.UpperBillEnd ||
                result.DispenserStatus == PuloonStatus.LowerBillEnd;

            if (!isAllowedStatus)
            {
                _hasUninspectedAmbiguousDispense = true;
                if (EnforceFailClosedPolicy)
                {
                    LockCashout($"{cassette}:Status({result.DispenserStatus})");
                }
            }
        }

        private void ApplyDualDispenseFailClosedPolicy(DualDispenseResult result)
        {
            if (!result.CountersParsed)
            {
                _hasUninspectedAmbiguousDispense = true;
                if (EnforceFailClosedPolicy)
                {
                    LockCashout($"Dual:CountersNotParsed({result.DispenserStatus})");
                }
                return;
            }

            if (result.UpperDispensedBills != result.UpperExitSensorBills + result.UpperRejectedBills ||
                result.LowerDispensedBills != result.LowerExitSensorBills + result.LowerRejectedBills)
            {
                _hasUninspectedAmbiguousDispense = true;
                if (EnforceFailClosedPolicy)
                {
                    LockCashout("Dual:CounterMismatch");
                }
                return;
            }

            var isAllowedStatus =
                result.DispenserStatus == PuloonStatus.Good ||
                result.DispenserStatus == PuloonStatus.NormalStop ||
                result.DispenserStatus == PuloonStatus.UpperBillEnd ||
                result.DispenserStatus == PuloonStatus.LowerBillEnd;

            if (!isAllowedStatus)
            {
                _hasUninspectedAmbiguousDispense = true;
                if (EnforceFailClosedPolicy)
                {
                    LockCashout($"Dual:Status({result.DispenserStatus})");
                }
            }
        }

        private void OnBillInEscrow(object? sender, BillEscrowEventArgs e)
        {
            if (_returnNextEscrowViaDirectCall)
            {
                _returnNextEscrowViaDirectCall = false;
                ReturnedEscrowBillsCount++;
                _directReturnCompleted = Validator.ReturnAsync().Wait(TimeSpan.FromSeconds(2));
                if (!_directReturnCompleted)
                {
                    throw new KioskInvariantViolationException(
                        "NoDeadlock",
                        Faults.Seed,
                        _currentStep,
                        "Deadlock calling Validator.ReturnAsync() inside BillInEscrow handler.");
                }
                return;
            }

            if (_returnNextEscrowViaAction)
            {
                _returnNextEscrowViaAction = false;
                ReturnedEscrowBillsCount++;
                e.Action = BillEscrowAction.Return;
            }
        }

        private void OnBillReceived(object? sender, BillReceivedEventArgs e)
        {
            if (e.Status == BillReceivedStatus.Accepted)
            {
                AcceptedBillsCount++;
                AcceptedBillsAmount += e.Denomination;

                if (_disableAfterNextBill)
                {
                    _disableAfterNextBill = false;
                    _disableAfterBillCompleted = Validator.DisableBillTypesAsync().Wait(TimeSpan.FromSeconds(2));
                    if (!_disableAfterBillCompleted)
                    {
                        throw new KioskInvariantViolationException(
                            "NoDeadlock",
                            Faults.Seed,
                            _currentStep,
                            "Deadlock calling Validator.DisableBillTypesAsync() inside BillReceived handler.");
                    }
                }
            }
            else
            {
                RejectedBillsCount++;
            }
        }

        private void OnCoinAccepted(object? sender, CcTalkCoinAcceptedEventArgs e)
        {
            AcceptedCoinsCount++;
            AcceptedCoinsAmount += e.Denomination;
        }

        public async ValueTask DisposeAsync()
        {
            await Dispenser.DisposeAsync().ConfigureAwait(false);
            await Validator.DisposeAsync().ConfigureAwait(false);
            await CoinAcceptor.DisposeAsync().ConfigureAwait(false);
            await Modem.DisposeAsync().ConfigureAwait(false);
            await Printer.DisposeAsync().ConfigureAwait(false);
        }
    }
}
