using System;
using System.Collections.Generic;
using KioskHardware.Simulator.Faults;

namespace KioskHardware.Simulator.Diagnostics
{
    public sealed class KioskSnapshot
    {
        public int Seed { get; }
        public string ProfileName { get; }
        public int CurrentStep { get; }
        public int OperationsExecuted { get; }
        public int TotalFaultsInjected { get; }
        public int InvariantChecksPassed { get; }
        public int WireInterleavingCount { get; }
        public FaultBreakdown FaultBreakdown { get; }
        public DateTimeOffset CapturedAtUtc { get; }
        public PuloonDeviceSnapshot Puloon { get; }
        public CashCodeDeviceSnapshot CashCode { get; }
        public CcTalkDeviceSnapshot CcTalk { get; }
        public ModemDeviceSnapshot Modem { get; }
        public Vkp80PrinterSnapshot Printer { get; }
        public IReadOnlyList<WireFrame> RecentWireFrames { get; }
        public IReadOnlyList<string> RecentTrace { get; }

        public KioskSnapshot(
            int seed,
            string profileName,
            int currentStep,
            int operationsExecuted,
            int totalFaultsInjected,
            int invariantChecksPassed,
            FaultBreakdown faultBreakdown,
            DateTimeOffset capturedAtUtc,
            PuloonDeviceSnapshot puloon,
            CashCodeDeviceSnapshot cashCode,
            CcTalkDeviceSnapshot ccTalk,
            ModemDeviceSnapshot modem,
            Vkp80PrinterSnapshot printer,
            IReadOnlyList<WireFrame> recentWireFrames,
            IReadOnlyList<string> recentTrace,
            int wireInterleavingCount = 0)
        {
            Seed = seed;
            ProfileName = profileName;
            CurrentStep = currentStep;
            OperationsExecuted = operationsExecuted;
            TotalFaultsInjected = totalFaultsInjected;
            InvariantChecksPassed = invariantChecksPassed;
            WireInterleavingCount = wireInterleavingCount;
            FaultBreakdown = faultBreakdown;
            CapturedAtUtc = capturedAtUtc;
            Puloon = puloon;
            CashCode = cashCode;
            CcTalk = ccTalk;
            Modem = modem;
            Printer = printer;
            RecentWireFrames = recentWireFrames;
            RecentTrace = recentTrace;
        }
    }

    public sealed class PuloonDeviceSnapshot
    {
        public bool IsOpen { get; }
        public bool IsCashoutLocked { get; }
        public string? CashoutLockReason { get; }
        public bool IsStalled { get; }
        public bool PickUpErrorActive { get; }
        public int InitialUpperNotes { get; }
        public int InitialLowerNotes { get; }
        public int UpperCassetteNotes { get; }
        public int LowerCassetteNotes { get; }
        public int RejectTrayNotes { get; }
        public int DispensedUpper { get; }
        public int DispensedLower { get; }
        public int DispenseFramesReceived { get; }
        public int NearEndThreshold { get; }

        public PuloonDeviceSnapshot(
            bool isOpen,
            bool isCashoutLocked,
            string? cashoutLockReason,
            bool isStalled,
            bool pickUpErrorActive,
            int initialUpperNotes,
            int initialLowerNotes,
            int upperCassetteNotes,
            int lowerCassetteNotes,
            int rejectTrayNotes,
            int dispensedUpper,
            int dispensedLower,
            int dispenseFramesReceived,
            int nearEndThreshold)
        {
            IsOpen = isOpen;
            IsCashoutLocked = isCashoutLocked;
            CashoutLockReason = cashoutLockReason;
            IsStalled = isStalled;
            PickUpErrorActive = pickUpErrorActive;
            InitialUpperNotes = initialUpperNotes;
            InitialLowerNotes = initialLowerNotes;
            UpperCassetteNotes = upperCassetteNotes;
            LowerCassetteNotes = lowerCassetteNotes;
            RejectTrayNotes = rejectTrayNotes;
            DispensedUpper = dispensedUpper;
            DispensedLower = dispensedLower;
            DispenseFramesReceived = dispenseFramesReceived;
            NearEndThreshold = nearEndThreshold;
        }
    }

    public sealed class CashCodeDeviceSnapshot
    {
        public bool IsOpen { get; }
        public string State { get; }
        public bool IsEnabled { get; }
        public bool IsEscrowEnabled { get; }
        public byte? EscrowNoteCode { get; }
        public bool IsCassetteRemoved { get; }
        public int StackBoxCount { get; }
        public int StackBoxAmount { get; }
        public int AcceptedBillsCount { get; }
        public int AcceptedBillsAmount { get; }
        public int ReturnedEscrowCount { get; }
        public int RejectedBillsCount { get; }

        public CashCodeDeviceSnapshot(
            bool isOpen,
            string state,
            bool isEnabled,
            bool isEscrowEnabled,
            byte? escrowNoteCode,
            bool isCassetteRemoved,
            int stackBoxCount,
            int stackBoxAmount,
            int acceptedBillsCount,
            int acceptedBillsAmount,
            int returnedEscrowCount,
            int rejectedBillsCount)
        {
            IsOpen = isOpen;
            State = state;
            IsEnabled = isEnabled;
            IsEscrowEnabled = isEscrowEnabled;
            EscrowNoteCode = escrowNoteCode;
            IsCassetteRemoved = isCassetteRemoved;
            StackBoxCount = stackBoxCount;
            StackBoxAmount = stackBoxAmount;
            AcceptedBillsCount = acceptedBillsCount;
            AcceptedBillsAmount = acceptedBillsAmount;
            ReturnedEscrowCount = returnedEscrowCount;
            RejectedBillsCount = rejectedBillsCount;
        }
    }

    public sealed class CcTalkDeviceSnapshot
    {
        public bool IsOpen { get; }
        public byte EventCounter { get; }
        public int TotalCoinsInserted { get; }
        public int AcceptedCoinsCount { get; }
        public decimal AcceptedCoinsAmount { get; }
        public ushort InhibitMask { get; }
        public bool MasterInhibitEnabled { get; }

        public CcTalkDeviceSnapshot(
            bool isOpen,
            byte eventCounter,
            int totalCoinsInserted,
            int acceptedCoinsCount,
            decimal acceptedCoinsAmount,
            ushort inhibitMask,
            bool masterInhibitEnabled)
        {
            IsOpen = isOpen;
            EventCounter = eventCounter;
            TotalCoinsInserted = totalCoinsInserted;
            AcceptedCoinsCount = acceptedCoinsCount;
            AcceptedCoinsAmount = acceptedCoinsAmount;
            InhibitMask = inhibitMask;
            MasterInhibitEnabled = masterInhibitEnabled;
        }
    }

    public sealed class ModemDeviceSnapshot
    {
        public bool IsOpen { get; }
        public int ActiveSimSlot { get; }
        public int SignalRssi { get; }
        public int SignalDbm { get; }
        public bool IsRegistered { get; }
        public bool IsDataConnected { get; }
        public string? ConnectedApn { get; }
        public string? LastUssdCode { get; }
        public string? LastUssdReply { get; }
        public int CommandsHandled { get; }

        public ModemDeviceSnapshot(
            bool isOpen,
            int activeSimSlot,
            int signalRssi,
            int signalDbm,
            bool isRegistered,
            bool isDataConnected,
            string? connectedApn,
            string? lastUssdCode,
            string? lastUssdReply,
            int commandsHandled)
        {
            IsOpen = isOpen;
            ActiveSimSlot = activeSimSlot;
            SignalRssi = signalRssi;
            SignalDbm = signalDbm;
            IsRegistered = isRegistered;
            IsDataConnected = isDataConnected;
            ConnectedApn = connectedApn;
            LastUssdCode = lastUssdCode;
            LastUssdReply = lastUssdReply;
            CommandsHandled = commandsHandled;
        }
    }

    public sealed class Vkp80PrinterSnapshot
    {
        public bool IsOpen { get; }
        public int InitialPaperLines { get; }
        public int PaperLinesRemaining { get; }
        public int NearEndThreshold { get; }
        public bool IsPaperNearEnd { get; }
        public bool IsPaperOut { get; }
        public bool IsCoverOpen { get; }
        public bool IsPaperJammed { get; }
        public bool HasCutterError { get; }
        public bool HasTicketInPresenter { get; }
        public int PrintedJobsCount { get; }
        public int TotalCutsCount { get; }
        public int RetractedTicketsCount { get; }
        public string LastReceiptText { get; }

        public Vkp80PrinterSnapshot(
            bool isOpen,
            int initialPaperLines,
            int paperLinesRemaining,
            int nearEndThreshold,
            bool isPaperNearEnd,
            bool isPaperOut,
            bool isCoverOpen,
            bool isPaperJammed,
            bool hasCutterError,
            bool hasTicketInPresenter,
            int printedJobsCount,
            int totalCutsCount,
            int retractedTicketsCount,
            string lastReceiptText)
        {
            IsOpen = isOpen;
            InitialPaperLines = initialPaperLines;
            PaperLinesRemaining = paperLinesRemaining;
            NearEndThreshold = nearEndThreshold;
            IsPaperNearEnd = isPaperNearEnd;
            IsPaperOut = isPaperOut;
            IsCoverOpen = isCoverOpen;
            IsPaperJammed = isPaperJammed;
            HasCutterError = hasCutterError;
            HasTicketInPresenter = hasTicketInPresenter;
            PrintedJobsCount = printedJobsCount;
            TotalCutsCount = totalCutsCount;
            RetractedTicketsCount = retractedTicketsCount;
            LastReceiptText = lastReceiptText;
        }
    }
}
