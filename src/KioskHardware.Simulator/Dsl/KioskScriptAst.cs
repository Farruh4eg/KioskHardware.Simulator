using System;
using System.Collections.Generic;
using KioskHardware.Simulator.Diagnostics;
using KioskHardware.Simulator.Faults;

namespace KioskHardware.Simulator.Dsl
{
    public sealed class KioskScriptParseException : Exception
    {
        public int LineNumber { get; }

        public KioskScriptParseException(int lineNumber, string message)
            : base($"Line {lineNumber}: {message}")
        {
            LineNumber = lineNumber;
        }
    }

    public sealed class KioskScript
    {
        public string Name { get; }
        public IReadOnlyList<KioskScriptStatement> Statements { get; }

        public KioskScript(string name, IReadOnlyList<KioskScriptStatement> statements)
        {
            Name = name;
            Statements = statements;
        }
    }

    public abstract class KioskScriptStatement
    {
        public int LineNumber { get; }
        public string RawLine { get; }

        protected KioskScriptStatement(int lineNumber, string rawLine)
        {
            LineNumber = lineNumber;
            RawLine = rawLine;
        }
    }

    public sealed class SetupStatement : KioskScriptStatement
    {
        public int Seed { get; }
        public string Profile { get; }
        public int UpperNotes { get; }
        public int LowerNotes { get; }
        public int PaperLines { get; }

        public SetupStatement(int lineNumber, string rawLine, int seed, string profile, int upperNotes, int lowerNotes, int paperLines)
            : base(lineNumber, rawLine)
        {
            Seed = seed;
            Profile = profile;
            UpperNotes = upperNotes;
            LowerNotes = lowerNotes;
            PaperLines = paperLines;
        }
    }

    public sealed class PowerCycleStatement : KioskScriptStatement
    {
        public string Target { get; }

        public PowerCycleStatement(int lineNumber, string rawLine, string target)
            : base(lineNumber, rawLine) => Target = target;
    }

    public sealed class DisconnectStatement : KioskScriptStatement
    {
        public string Target { get; }

        public DisconnectStatement(int lineNumber, string rawLine, string target)
            : base(lineNumber, rawLine) => Target = target;
    }

    public sealed class ReconnectStatement : KioskScriptStatement
    {
        public string Target { get; }

        public ReconnectStatement(int lineNumber, string rawLine, string target)
            : base(lineNumber, rawLine) => Target = target;
    }

    public sealed class UnlockCashoutStatement : KioskScriptStatement
    {
        public UnlockCashoutStatement(int lineNumber, string rawLine)
            : base(lineNumber, rawLine)
        {
        }
    }

    public sealed class SleepStatement : KioskScriptStatement
    {
        public int Milliseconds { get; }

        public SleepStatement(int lineNumber, string rawLine, int milliseconds)
            : base(lineNumber, rawLine) => Milliseconds = milliseconds;
    }

    public sealed class FaultConfigureStatement : KioskScriptStatement
    {
        public string Target { get; }
        public IReadOnlyList<(FaultKind Kind, double Rate)> Rates { get; }

        public FaultConfigureStatement(int lineNumber, string rawLine, string target, IReadOnlyList<(FaultKind Kind, double Rate)> rates)
            : base(lineNumber, rawLine)
        {
            Target = target;
            Rates = rates;
        }
    }

    public sealed class FaultClearStatement : KioskScriptStatement
    {
        public FaultClearStatement(int lineNumber, string rawLine)
            : base(lineNumber, rawLine)
        {
        }
    }

    public sealed class DispenseStatement : KioskScriptStatement
    {
        public string Mode { get; }
        public int UpperCount { get; }
        public int LowerCount { get; }
        public string? ExpectedOutcome { get; }

        public DispenseStatement(int lineNumber, string rawLine, string mode, int upperCount, int lowerCount, string? expectedOutcome)
            : base(lineNumber, rawLine)
        {
            Mode = mode;
            UpperCount = upperCount;
            LowerCount = lowerCount;
            ExpectedOutcome = expectedOutcome;
        }
    }

    public sealed class PuloonActionStatement : KioskScriptStatement
    {
        public string Action { get; }
        public bool? ToggleValue { get; }

        public PuloonActionStatement(int lineNumber, string rawLine, string action, bool? toggleValue = null)
            : base(lineNumber, rawLine)
        {
            Action = action;
            ToggleValue = toggleValue;
        }
    }

    public sealed class CashInStatement : KioskScriptStatement
    {
        public int Amount { get; }
        public bool ReturnFromEscrow { get; }

        public CashInStatement(int lineNumber, string rawLine, int amount, bool returnFromEscrow)
            : base(lineNumber, rawLine)
        {
            Amount = amount;
            ReturnFromEscrow = returnFromEscrow;
        }
    }

    public sealed class CashCodeActionStatement : KioskScriptStatement
    {
        public string Action { get; }
        public bool? ToggleValue { get; }

        public CashCodeActionStatement(int lineNumber, string rawLine, string action, bool? toggleValue = null)
            : base(lineNumber, rawLine)
        {
            Action = action;
            ToggleValue = toggleValue;
        }
    }

    public sealed class CoinStatement : KioskScriptStatement
    {
        public byte Channel { get; }
        public int Count { get; }

        public CoinStatement(int lineNumber, string rawLine, byte channel, int count)
            : base(lineNumber, rawLine)
        {
            Channel = channel;
            Count = count;
        }
    }

    public sealed class CcTalkActionStatement : KioskScriptStatement
    {
        public string Action { get; }
        public byte CounterValue { get; }

        public CcTalkActionStatement(int lineNumber, string rawLine, string action, byte counterValue = 0)
            : base(lineNumber, rawLine)
        {
            Action = action;
            CounterValue = counterValue;
        }
    }

    public sealed class ModemActionStatement : KioskScriptStatement
    {
        public string Action { get; }
        public string? StringArg { get; }
        public int IntArg { get; }
        public bool BoolArg { get; }

        public ModemActionStatement(int lineNumber, string rawLine, string action, string? stringArg = null, int intArg = 0, bool boolArg = false)
            : base(lineNumber, rawLine)
        {
            Action = action;
            StringArg = stringArg;
            IntArg = intArg;
            BoolArg = boolArg;
        }
    }

    public sealed class PrintStatement : KioskScriptStatement
    {
        public string Text { get; }
        public string? QrData { get; }

        public PrintStatement(int lineNumber, string rawLine, string text, string? qrData)
            : base(lineNumber, rawLine)
        {
            Text = text;
            QrData = qrData;
        }
    }

    public sealed class PrinterActionStatement : KioskScriptStatement
    {
        public string Action { get; }
        public bool BoolArg { get; }
        public int IntArg { get; }

        public PrinterActionStatement(int lineNumber, string rawLine, string action, bool boolArg = false, int intArg = 0)
            : base(lineNumber, rawLine)
        {
            Action = action;
            BoolArg = boolArg;
            IntArg = intArg;
        }
    }

    public sealed class ParallelBlockStatement : KioskScriptStatement
    {
        public IReadOnlyList<KioskScriptStatement> Commands { get; }

        public ParallelBlockStatement(int lineNumber, string rawLine, IReadOnlyList<KioskScriptStatement> commands)
            : base(lineNumber, rawLine)
        {
            Commands = commands;
        }
    }

    public sealed class AssertStatement : KioskScriptStatement
    {
        public string Metric { get; }
        public string Operator { get; }
        public string ExpectedValue { get; }

        public AssertStatement(int lineNumber, string rawLine, string metric, string op, string expectedValue)
            : base(lineNumber, rawLine)
        {
            Metric = metric;
            Operator = op;
            ExpectedValue = expectedValue;
        }
    }

    public sealed class ScriptStepResult
    {
        public int LineNumber { get; }
        public string Command { get; }
        public bool Passed { get; }
        public double ElapsedMs { get; }
        public string Detail { get; }

        public ScriptStepResult(int lineNumber, string command, bool passed, double elapsedMs, string detail)
        {
            LineNumber = lineNumber;
            Command = command;
            Passed = passed;
            ElapsedMs = elapsedMs;
            Detail = detail;
        }
    }

    public sealed class ScriptRunResult
    {
        public string ScriptName { get; }
        public bool Passed { get; }
        public bool IsParseError { get; }
        public int? FailedLine { get; }
        public string? ErrorMessage { get; }
        public double TotalElapsedMs { get; }
        public IReadOnlyList<ScriptStepResult> Steps { get; }
        public KioskSnapshot? Snapshot { get; }

        public ScriptRunResult(
            string scriptName,
            bool passed,
            bool isParseError,
            int? failedLine,
            string? errorMessage,
            double totalElapsedMs,
            IReadOnlyList<ScriptStepResult> steps,
            KioskSnapshot? snapshot)
        {
            ScriptName = scriptName;
            Passed = passed;
            IsParseError = isParseError;
            FailedLine = failedLine;
            ErrorMessage = errorMessage;
            TotalElapsedMs = totalElapsedMs;
            Steps = steps;
            Snapshot = snapshot;
        }
    }
}
