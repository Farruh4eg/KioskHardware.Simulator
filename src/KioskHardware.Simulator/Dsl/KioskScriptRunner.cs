using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.CashCode;
using KioskHardware.EscPos;
using KioskHardware.Puloon;
using KioskHardware.Simulator.Diagnostics;
using KioskHardware.Simulator.Faults;
using KioskHardware.Simulator.Simulation;

namespace KioskHardware.Simulator.Dsl
{
    public static class KioskScriptRunner
    {
        private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromMilliseconds(300);

        public static async Task<ScriptRunResult> RunTextAsync(
            string scriptText,
            string scriptName = "inline.kiosk",
            CancellationToken cancellationToken = default)
        {
            KioskScript script;
            try
            {
                script = KioskScriptParser.Parse(scriptText, scriptName);
            }
            catch (KioskScriptParseException ex)
            {
                return new ScriptRunResult(
                    scriptName,
                    passed: false,
                    isParseError: true,
                    failedLine: ex.LineNumber,
                    errorMessage: ex.Message,
                    totalElapsedMs: 0,
                    steps: Array.Empty<ScriptStepResult>(),
                    snapshot: null);
            }

            return await RunAsync(script, cancellationToken).ConfigureAwait(false);
        }

        public static async Task<ScriptRunResult> RunAsync(
            KioskScript script,
            CancellationToken cancellationToken = default)
        {
            var (result, finalKiosk) = await RunCoreAsync(script, null, null, cancellationToken).ConfigureAwait(false);
            if (finalKiosk != null)
            {
                await finalKiosk.DisposeAsync().ConfigureAwait(false);
            }

            return result;
        }

        public static async Task<(ScriptRunResult Result, SimulatedKiosk? FinalKiosk)> RunInteractiveAsync(
            string scriptText,
            string scriptName,
            Action<WireFrame>? onWireFrame,
            Func<KioskSnapshot, Task>? onStepCompleted,
            CancellationToken cancellationToken = default)
        {
            KioskScript script;
            try
            {
                script = KioskScriptParser.Parse(scriptText, scriptName);
            }
            catch (KioskScriptParseException ex)
            {
                var failed = new ScriptRunResult(
                    scriptName,
                    passed: false,
                    isParseError: true,
                    failedLine: ex.LineNumber,
                    errorMessage: ex.Message,
                    totalElapsedMs: 0,
                    steps: Array.Empty<ScriptStepResult>(),
                    snapshot: null);
                return (failed, null);
            }

            return await RunCoreAsync(script, onWireFrame, onStepCompleted, cancellationToken).ConfigureAwait(false);
        }

        private static async Task<(ScriptRunResult Result, SimulatedKiosk? FinalKiosk)> RunCoreAsync(
            KioskScript script,
            Action<WireFrame>? onWireFrame,
            Func<KioskSnapshot, Task>? onStepCompleted,
            CancellationToken cancellationToken)
        {
            var totalSw = Stopwatch.StartNew();
            var stepResults = new List<ScriptStepResult>(script.Statements.Count);
            var ctx = new ExecutionContext(onWireFrame);
            int? failedLine = null;
            string? errorMessage = null;

            foreach (var stmt in script.Statements)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stepSw = Stopwatch.StartNew();
                try
                {
                    if (stmt is SetupStatement setup)
                    {
                        await ctx.SetupAsync(setup, cancellationToken).ConfigureAwait(false);
                        stepSw.Stop();
                        stepResults.Add(new ScriptStepResult(stmt.LineNumber, stmt.RawLine, true, stepSw.Elapsed.TotalMilliseconds,
                            $"seed={setup.Seed} profile={setup.Profile} upper={setup.UpperNotes} lower={setup.LowerNotes} paper={setup.PaperLines}"));
                    }
                    else
                    {
                        await ctx.EnsureKioskAsync(cancellationToken).ConfigureAwait(false);
                        ctx.Kiosk!.SetStep(stmt.LineNumber);
                        var detail = await ExecuteStatementAsync(ctx, stmt, cancellationToken).ConfigureAwait(false);
                        ctx.Kiosk.VerifyAllInvariants(ctx.Kiosk.Faults.Seed, stmt.LineNumber);
                        stepSw.Stop();
                        stepResults.Add(new ScriptStepResult(stmt.LineNumber, stmt.RawLine, true, stepSw.Elapsed.TotalMilliseconds, detail));
                    }

                    if (onStepCompleted != null && ctx.Kiosk != null)
                    {
                        await onStepCompleted(ctx.Kiosk.CaptureSnapshot(120, 60)).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    stepSw.Stop();
                    failedLine = stmt.LineNumber;
                    errorMessage = $"Line {stmt.LineNumber}: {ex.Message}";
                    stepResults.Add(new ScriptStepResult(stmt.LineNumber, stmt.RawLine, false, stepSw.Elapsed.TotalMilliseconds, ex.Message));
                    break;
                }
            }

            if (ctx.Kiosk == null)
            {
                await ctx.EnsureKioskAsync(cancellationToken).ConfigureAwait(false);
            }

            totalSw.Stop();
            var snapshot = ctx.Kiosk!.CaptureSnapshot(maxWireFrames: 160, maxTraceEntries: 80);
            var runResult = new ScriptRunResult(
                script.Name,
                passed: failedLine == null,
                isParseError: false,
                failedLine: failedLine,
                errorMessage: errorMessage,
                totalElapsedMs: totalSw.Elapsed.TotalMilliseconds,
                steps: stepResults,
                snapshot: snapshot);

            return (runResult, ctx.Kiosk);
        }

        private static async Task<string> ExecuteStatementAsync(
            ExecutionContext ctx,
            KioskScriptStatement stmt,
            CancellationToken ct)
        {
            var kiosk = ctx.Kiosk!;
            switch (stmt)
            {
                case PowerCycleStatement pc:
                    ApplyPowerCycle(kiosk, pc.Target);
                    ctx.SetLast(true, "PowerCycled");
                    kiosk.Trace.Add(pc.LineNumber, $"DSL POWERCYCLE {pc.Target}");
                    return $"powercycled {pc.Target}";

                case DisconnectStatement dc:
                    await ApplyDisconnectAsync(kiosk, dc.Target, ct).ConfigureAwait(false);
                    ctx.SetLast(true, "Disconnected");
                    return $"disconnected {dc.Target}";

                case ReconnectStatement rc:
                    await ApplyReconnectAsync(kiosk, rc.Target, ct).ConfigureAwait(false);
                    ctx.SetLast(true, "Reconnected");
                    return $"reconnected {rc.Target}";

                case UnlockCashoutStatement:
                    kiosk.ResetCashoutLockAfterInspection();
                    ctx.SetLast(true, "Unlocked");
                    return "cashout lock cleared";

                case SleepStatement sleep:
                    await Task.Delay(sleep.Milliseconds, ct).ConfigureAwait(false);
                    return $"slept {sleep.Milliseconds}ms";

                case FaultConfigureStatement fc:
                    foreach (var (kind, rate) in fc.Rates)
                    {
                        kiosk.Faults.SetFaultRate(fc.Target, kind, rate);
                    }
                    return $"configured {fc.Rates.Count} fault rate(s) on {fc.Target}";

                case FaultClearStatement:
                    kiosk.Faults.ClearAllFaultRates();
                    return "cleared all fault rates";

                case DispenseStatement disp:
                    return await ExecuteDispenseAsync(ctx, disp, ct).ConfigureAwait(false);

                case PuloonActionStatement pa:
                    return await ExecutePuloonActionAsync(ctx, pa, ct).ConfigureAwait(false);

                case CashInStatement ci:
                    return await ExecuteCashInAsync(ctx, ci, ct).ConfigureAwait(false);

                case CashCodeActionStatement cca:
                    return await ExecuteCashCodeActionAsync(ctx, cca, ct).ConfigureAwait(false);

                case CoinStatement coin:
                    return await ExecuteCoinAsync(ctx, coin, ct).ConfigureAwait(false);

                case CcTalkActionStatement cta:
                    return await ExecuteCcTalkActionAsync(ctx, cta, ct).ConfigureAwait(false);

                case ModemActionStatement ma:
                    return await ExecuteModemActionAsync(ctx, ma, ct).ConfigureAwait(false);

                case PrintStatement pr:
                    return await ExecutePrintAsync(ctx, pr, ct).ConfigureAwait(false);

                case PrinterActionStatement pra:
                    return await ExecutePrinterActionAsync(ctx, pra, ct).ConfigureAwait(false);

                case ParallelBlockStatement pb:
                    return await ExecuteParallelAsync(ctx, pb, ct).ConfigureAwait(false);

                case AssertStatement assertStmt:
                    return EvaluateAssert(ctx, assertStmt);

                default:
                    throw new InvalidOperationException($"Unsupported statement type: {stmt.GetType().Name}.");
            }
        }

        private static async Task<string> ExecuteDispenseAsync(ExecutionContext ctx, DispenseStatement disp, CancellationToken ct)
        {
            var kiosk = ctx.Kiosk!;
            string outcome;
            string status;

            if (disp.Mode == "upper")
            {
                var r = await kiosk.DispenseUpperAsync(disp.UpperCount, ct).ConfigureAwait(false);
                if (r == null) { outcome = "locked"; status = "Locked"; }
                else if (r.CountersParsed && r.DispenserStatus == PuloonStatus.Good) { outcome = "ok"; status = r.DispenserStatus.ToString(); }
                else { outcome = "error"; status = r.DispenserStatus.ToString(); }
            }
            else if (disp.Mode == "lower")
            {
                var r = await kiosk.DispenseLowerAsync(disp.LowerCount, ct).ConfigureAwait(false);
                if (r == null) { outcome = "locked"; status = "Locked"; }
                else if (r.CountersParsed && r.DispenserStatus == PuloonStatus.Good) { outcome = "ok"; status = r.DispenserStatus.ToString(); }
                else { outcome = "error"; status = r.DispenserStatus.ToString(); }
            }
            else
            {
                var r = await kiosk.DispenseDualAsync(disp.UpperCount, disp.LowerCount, ct).ConfigureAwait(false);
                if (r == null) { outcome = "locked"; status = "Locked"; }
                else if (r.CountersParsed && r.DispenserStatus == PuloonStatus.Good) { outcome = "ok"; status = r.DispenserStatus.ToString(); }
                else { outcome = "error"; status = r.DispenserStatus.ToString(); }
            }

            ctx.SetLast(outcome == "ok", status);

            if (disp.ExpectedOutcome != null && !string.Equals(disp.ExpectedOutcome, outcome, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Dispense outcome mismatch: expected '{disp.ExpectedOutcome}', got '{outcome}' (status={status}).");
            }

            return $"outcome={outcome} status={status}";
        }

        private static async Task<string> ExecutePuloonActionAsync(ExecutionContext ctx, PuloonActionStatement pa, CancellationToken ct)
        {
            var kiosk = ctx.Kiosk!;
            switch (pa.Action)
            {
                case "status":
                {
                    var st = await kiosk.Dispenser.GetStatusAsync(ct).ConfigureAwait(false);
                    ctx.SetLast(st.Success, st.Status.ToString());
                    return $"ok={st.Success} status={st.Status}";
                }
                case "rom":
                {
                    var rom = await kiosk.Dispenser.GetRomVersionAsync(ct).ConfigureAwait(false);
                    ctx.SetLast(rom.Success, rom.Success ? rom.RomVersion : "Error");
                    return $"ok={rom.Success} rom={rom.RomVersion}";
                }
                case "purge":
                {
                    var purge = await kiosk.Dispenser.PurgeAsync(ct).ConfigureAwait(false);
                    ctx.SetLast(purge.Success, purge.Status.ToString());
                    return $"ok={purge.Success} status={purge.Status}";
                }
                case "pickup_error":
                    kiosk.DispenserDevice.PickUpErrorActive = pa.ToggleValue == true;
                    return $"pickup_error={(pa.ToggleValue == true ? "on" : "off")}";
                case "stall":
                    kiosk.DispenserDevice.IsStalled = pa.ToggleValue == true;
                    return $"stall={(pa.ToggleValue == true ? "on" : "off")}";
                default:
                    throw new InvalidOperationException($"Unknown puloon action '{pa.Action}'.");
            }
        }

        private static async Task<string> ExecuteCashInAsync(ExecutionContext ctx, CashInStatement ci, CancellationToken ct)
        {
            var kiosk = ctx.Kiosk!;
            var billCode = ResolveBillCode(kiosk.BillTable, ci.Amount);
            if (ci.ReturnFromEscrow)
            {
                kiosk.ConfigureNextEscrowActionReturn();
            }

            await kiosk.ProcessBillFlowAsync(billCode, pollCycles: 6, ct).ConfigureAwait(false);
            ctx.SetLast(true, ci.ReturnFromEscrow ? "Returned" : "Accepted");
            return $"amount={ci.Amount} code=0x{billCode:X2} escrow={(ci.ReturnFromEscrow ? "return" : "stack")}";
        }

        private static async Task<string> ExecuteCashCodeActionAsync(ExecutionContext ctx, CashCodeActionStatement cca, CancellationToken ct)
        {
            var kiosk = ctx.Kiosk!;
            if (cca.Action == "short_identify")
            {
                kiosk.ValidatorDevice.ForceShortIdentifyOnce = cca.ToggleValue == true;
                return $"short_identify={(cca.ToggleValue == true ? "on" : "off")}";
            }

            var id = await kiosk.Validator.IdentifyAsync(ct).ConfigureAwait(false);
            ctx.SetLast(id.IsValid, id.IsValid ? "Valid" : "Invalid");
            return $"valid={id.IsValid} part={id.PartNumber}";
        }

        private static async Task<string> ExecuteCoinAsync(ExecutionContext ctx, CoinStatement coin, CancellationToken ct)
        {
            var kiosk = ctx.Kiosk!;
            for (var i = 0; i < coin.Count; i++)
            {
                await kiosk.ProcessCoinInsertionAsync(coin.Channel, ct).ConfigureAwait(false);
            }

            ctx.SetLast(true, "CoinAccepted");
            return $"channel={coin.Channel} count={coin.Count} counter={kiosk.CoinDevice.EventCounter}";
        }

        private static async Task<string> ExecuteCcTalkActionAsync(ExecutionContext ctx, CcTalkActionStatement cta, CancellationToken ct)
        {
            var kiosk = ctx.Kiosk!;
            if (cta.Action == "set_counter")
            {
                kiosk.CoinDevice.SetEventCounter(cta.CounterValue);
                return $"counter={cta.CounterValue}";
            }

            var poll = await kiosk.CoinAcceptor.PollOnceAsync(ct).ConfigureAwait(false);
            ctx.SetLast(true, poll.CounterResetDetected ? "CounterReset" : "Polled");
            return $"counter={poll.EventCounter} new={poll.NewEventsCount} reset={poll.CounterResetDetected}";
        }

        private static async Task<string> ExecuteModemActionAsync(ExecutionContext ctx, ModemActionStatement ma, CancellationToken ct)
        {
            var kiosk = ctx.Kiosk!;
            switch (ma.Action)
            {
                case "ping":
                {
                    if (!kiosk.Modem.IsConnected)
                        await kiosk.Modem.ConnectAsync(SimulatedKiosk.ModemPort, cancellationToken: ct).ConfigureAwait(false);
                    var ok = await kiosk.Modem.PingAsync(ct).ConfigureAwait(false);
                    ctx.SetLast(ok, ok ? "OK" : "Error");
                    return $"ping={ok}";
                }
                case "ussd":
                {
                    if (!kiosk.Modem.IsConnected)
                        await kiosk.Modem.ConnectAsync(SimulatedKiosk.ModemPort, cancellationToken: ct).ConfigureAwait(false);
                    var ussd = await kiosk.Modem.ExecuteUssdAsync(ma.StringArg!, cancellationToken: ct).ConfigureAwait(false);
                    ctx.SetLast(ussd.Success, ussd.Success ? "OK" : "Error");
                    return $"ussd={ma.StringArg} ok={ussd.Success} reply={kiosk.ModemDevice.LastUssdReply}";
                }
                case "sim":
                {
                    if (!kiosk.Modem.IsConnected)
                        await kiosk.Modem.ConnectAsync(SimulatedKiosk.ModemPort, cancellationToken: ct).ConfigureAwait(false);
                    var ok = await kiosk.Modem.SwitchSimSlotAsync(ma.IntArg, ct).ConfigureAwait(false);
                    ctx.SetLast(ok, ok ? "OK" : "Error");
                    return $"sim={ma.IntArg} ok={ok}";
                }
                case "signal":
                    kiosk.ModemDevice.SignalRssi = ma.IntArg;
                    return $"rssi={ma.IntArg} dbm={kiosk.ModemDevice.SignalDbm}";
                case "data":
                {
                    if (!kiosk.Modem.IsConnected)
                        await kiosk.Modem.ConnectAsync(SimulatedKiosk.ModemPort, cancellationToken: ct).ConfigureAwait(false);
                    var ok = ma.BoolArg
                        ? await kiosk.Modem.ConnectDataAsync("internet", cancellationToken: ct).ConfigureAwait(false)
                        : await kiosk.Modem.DisconnectDataAsync(cancellationToken: ct).ConfigureAwait(false);
                    ctx.SetLast(ok, ok ? (ma.BoolArg ? "Connected" : "Disconnected") : "Error");
                    return $"data={(ma.BoolArg ? "up" : "down")} ok={ok}";
                }
                case "usb_unplug":
                    kiosk.ModemDevice.ThrowOnNextClose = true;
                    kiosk.ModemDevice.SimulatePhysicalUsbDisconnect();
                    await kiosk.Modem.DisconnectAsync(ct).ConfigureAwait(false);
                    ctx.SetLast(true, "Unplugged");
                    return "usb unplugged and lock released";
                default:
                    throw new InvalidOperationException($"Unknown modem action '{ma.Action}'.");
            }
        }

        private static async Task<string> ExecutePrintAsync(ExecutionContext ctx, PrintStatement pr, CancellationToken ct)
        {
            var kiosk = ctx.Kiosk!;
            if (!kiosk.Printer.IsOpen)
                await kiosk.Printer.OpenAsync(ct).ConfigureAwait(false);

            var builder = new EscPosReceiptBuilder()
                .Initialize()
                .SelectCodePage(EscPosCodePage.Pc866)
                .Line(pr.Text);

            if (!string.IsNullOrEmpty(pr.QrData))
            {
                builder.QrCode(pr.QrData!);
            }

            builder.Feed(2).Cut(EscPosCutMode.Partial);
            await kiosk.Printer.PrintAsync(builder.Build(), ct).ConfigureAwait(false);
            ctx.SetLast(true, "Printed");
            return $"printed paper={kiosk.PrinterDeviceSim.PaperLinesRemaining}";
        }

        private static async Task<string> ExecutePrinterActionAsync(ExecutionContext ctx, PrinterActionStatement pra, CancellationToken ct)
        {
            var kiosk = ctx.Kiosk!;
            switch (pra.Action)
            {
                case "status":
                {
                    if (!kiosk.Printer.IsOpen)
                        await kiosk.Printer.OpenAsync(ct).ConfigureAwait(false);
                    var st = await kiosk.Printer.GetStatusAsync(ct).ConfigureAwait(false);
                    var label = FormatPrinterStatus(kiosk);
                    ctx.SetLast(st.IsReady, label);
                    return $"status={label} paper={kiosk.PrinterDeviceSim.PaperLinesRemaining}";
                }
                case "cover":
                    kiosk.PrinterDeviceSim.IsCoverOpen = pra.BoolArg;
                    return $"cover={(pra.BoolArg ? "open" : "closed")}";
                case "jam":
                    kiosk.PrinterDeviceSim.IsPaperJammed = pra.BoolArg;
                    return $"jam={(pra.BoolArg ? "on" : "off")}";
                case "paper":
                    kiosk.PrinterDeviceSim.ReplacePaperRoll(pra.IntArg);
                    return $"paper={kiosk.PrinterDeviceSim.PaperLinesRemaining}";
                case "eject":
                    await kiosk.Printer.PrintAsync(new EscPosReceiptBuilder().Vkp80PresenterEject().Build(), ct).ConfigureAwait(false);
                    return $"presenter={kiosk.PrinterDeviceSim.HasTicketInPresenter}";
                case "retract":
                    await kiosk.Printer.PrintAsync(new EscPosReceiptBuilder().Vkp80PresenterRetract().Build(), ct).ConfigureAwait(false);
                    return $"presenter={kiosk.PrinterDeviceSim.HasTicketInPresenter}";
                default:
                    throw new InvalidOperationException($"Unknown printer action '{pra.Action}'.");
            }
        }

        private static async Task<string> ExecuteParallelAsync(ExecutionContext ctx, ParallelBlockStatement pb, CancellationToken ct)
        {
            var kiosk = ctx.Kiosk!;
            var oldDispenser = kiosk.DispenserDevice.WireDelay;
            var oldValidator = kiosk.ValidatorDevice.WireDelay;
            var oldCoin = kiosk.CoinDevice.WireDelay;
            var oldModem = kiosk.ModemDevice.WireDelay;
            var oldPrinter = kiosk.PrinterDeviceSim.WireDelay;

            var wireDelay = TimeSpan.FromMilliseconds(3);
            kiosk.DispenserDevice.WireDelay = wireDelay;
            kiosk.ValidatorDevice.WireDelay = wireDelay;
            kiosk.CoinDevice.WireDelay = wireDelay;
            kiosk.ModemDevice.WireDelay = wireDelay;
            kiosk.PrinterDeviceSim.WireDelay = wireDelay;

            try
            {
                var tasks = new List<Task>(pb.Commands.Count);
                foreach (var inner in pb.Commands)
                {
                    tasks.Add(Task.Run(() => ExecuteStatementAsync(ctx, inner, ct), ct));
                }

                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            }
            finally
            {
                kiosk.DispenserDevice.WireDelay = oldDispenser;
                kiosk.ValidatorDevice.WireDelay = oldValidator;
                kiosk.CoinDevice.WireDelay = oldCoin;
                kiosk.ModemDevice.WireDelay = oldModem;
                kiosk.PrinterDeviceSim.WireDelay = oldPrinter;
            }

            ctx.SetLast(true, "ParallelDone");
            return $"parallel({pb.Commands.Count}) interleaving={kiosk.TotalWireInterleavingCount}";
        }

        private static string EvaluateAssert(ExecutionContext ctx, AssertStatement a)
        {
            var kiosk = ctx.Kiosk!;
            var (isNumeric, numActual, boolActual, strActual) = ReadMetric(ctx, kiosk, a.Metric);

            bool ok;
            string actualDisplay;

            if (isNumeric)
            {
                var expectedNum = double.Parse(a.ExpectedValue, NumberStyles.Float, CultureInfo.InvariantCulture);
                actualDisplay = numActual.ToString(CultureInfo.InvariantCulture);
                ok = a.Operator switch
                {
                    "==" => Math.Abs(numActual - expectedNum) < 0.0001,
                    "!=" => Math.Abs(numActual - expectedNum) >= 0.0001,
                    ">" => numActual > expectedNum,
                    ">=" => numActual >= expectedNum,
                    "<" => numActual < expectedNum,
                    "<=" => numActual <= expectedNum,
                    _ => false
                };
            }
            else if (boolActual.HasValue)
            {
                var expectedLower = a.ExpectedValue.ToLowerInvariant();
                var expectedBool = expectedLower == "true" || expectedLower == "up";
                actualDisplay = boolActual.Value ? "true" : "false";
                ok = a.Operator == "==" ? boolActual.Value == expectedBool : boolActual.Value != expectedBool;
            }
            else
            {
                actualDisplay = strActual;
                ok = a.Operator switch
                {
                    "==" => string.Equals(strActual, a.ExpectedValue, StringComparison.OrdinalIgnoreCase),
                    "!=" => !string.Equals(strActual, a.ExpectedValue, StringComparison.OrdinalIgnoreCase),
                    "contains" => strActual.IndexOf(a.ExpectedValue, StringComparison.OrdinalIgnoreCase) >= 0,
                    _ => false
                };
            }

            if (!ok)
            {
                throw new InvalidOperationException(
                    $"Assertion failed: {a.Metric} {a.Operator} {a.ExpectedValue} (actual={actualDisplay}).");
            }

            return $"{a.Metric} {a.Operator} {a.ExpectedValue} (actual={actualDisplay})";
        }

        private static (bool IsNumeric, double Num, bool? Bool, string Str) ReadMetric(
            ExecutionContext ctx,
            SimulatedKiosk kiosk,
            string metric)
        {
            return metric switch
            {
                "locked" => (false, 0, kiosk.IsCashoutLocked, string.Empty),
                "last_ok" => (false, 0, ctx.LastOk, string.Empty),
                "last_status" => (false, 0, null, ctx.LastStatus),
                "invariants" => (false, 0, null, "ok"),
                "wire_interleaving" => (true, kiosk.TotalWireInterleavingCount, null, string.Empty),
                "upper_notes" => (true, kiosk.DispenserDevice.UpperCassetteNotes, null, string.Empty),
                "lower_notes" => (true, kiosk.DispenserDevice.LowerCassetteNotes, null, string.Empty),
                "reject_notes" => (true, kiosk.DispenserDevice.RejectTrayNotes, null, string.Empty),
                "dispensed_upper" => (true, kiosk.DispenserDevice.DispensedToCustomerUpper, null, string.Empty),
                "dispensed_lower" => (true, kiosk.DispenserDevice.DispensedToCustomerLower, null, string.Empty),
                "dispense_frames" => (true, kiosk.DispenserDevice.DispenseFramesReceived, null, string.Empty),
                "cashin_bills" => (true, kiosk.AcceptedBillsCount, null, string.Empty),
                "cashin_amount" => (true, kiosk.AcceptedBillsAmount, null, string.Empty),
                "cashin_returned" => (true, kiosk.ReturnedEscrowBillsCount, null, string.Empty),
                "coins_count" => (true, kiosk.AcceptedCoinsCount, null, string.Empty),
                "cctalk_counter" => (true, kiosk.CoinDevice.EventCounter, null, string.Empty),
                "modem_sim" => (true, kiosk.ModemDevice.ActiveSimSlot, null, string.Empty),
                "modem_rssi" => (true, kiosk.ModemDevice.SignalRssi, null, string.Empty),
                "modem_registered" => (false, 0, kiosk.ModemDevice.IsRegistered, string.Empty),
                "modem_data" => (false, 0, kiosk.ModemDevice.IsDataConnected, string.Empty),
                "last_ussd" => (false, 0, null, kiosk.ModemDevice.LastUssdReply ?? string.Empty),
                "printer_paper" => (true, kiosk.PrinterDeviceSim.PaperLinesRemaining, null, string.Empty),
                "printer_status" => (false, 0, null, FormatPrinterStatus(kiosk)),
                "printer_jobs" => (true, kiosk.PrinterDeviceSim.PrintedJobsCount, null, string.Empty),
                "printer_presenter" => (false, 0, kiosk.PrinterDeviceSim.HasTicketInPresenter, string.Empty),
                "last_receipt" => (false, 0, null, kiosk.PrinterDeviceSim.LastReceiptText),
                _ => throw new InvalidOperationException($"Unknown metric '{metric}'.")
            };
        }

        private static string FormatPrinterStatus(SimulatedKiosk kiosk)
        {
            var p = kiosk.PrinterDeviceSim;
            if (p.PaperLinesRemaining <= 0) return "PaperOut";
            if (p.IsCoverOpen) return "CoverOpen";
            if (p.IsPaperJammed) return "Jammed";
            if (p.HasCutterError) return "CutterError";
            if (p.PaperLinesRemaining <= p.NearEndLinesThreshold) return "NearEnd";
            return "Ready";
        }

        private static byte ResolveBillCode(CcNetBillTable table, int amount)
        {
            for (byte code = 0; code < 24; code++)
            {
                if (table.TryGetDenomination(code, out var denom) && denom == amount)
                {
                    return code;
                }
            }

            throw new InvalidOperationException($"Unsupported bill denomination: {amount}. Configured denominations: 1, 5, 10, 20, 50, 100.");
        }

        private static void ApplyPowerCycle(SimulatedKiosk kiosk, string target)
        {
            if (target == "all" || target == "puloon") kiosk.DispenserDevice.PowerCycle();
            if (target == "all" || target == "cashcode") kiosk.ValidatorDevice.PowerCycle();
            if (target == "all" || target == "cctalk") kiosk.CoinDevice.PowerCycle();
            if (target == "all" || target == "modem") kiosk.ModemDevice.PowerCycle();
            if (target == "all" || target == "printer") kiosk.PrinterDeviceSim.PowerCycle();
        }

        private static async Task ApplyDisconnectAsync(SimulatedKiosk kiosk, string target, CancellationToken ct)
        {
            switch (target)
            {
                case "puloon": await kiosk.Dispenser.DisconnectAsync(ct).ConfigureAwait(false); break;
                case "cashcode": await kiosk.Validator.DisconnectAsync(ct).ConfigureAwait(false); break;
                case "cctalk": await kiosk.CoinAcceptor.DisconnectAsync(ct).ConfigureAwait(false); break;
                case "modem": await kiosk.Modem.DisconnectAsync(ct).ConfigureAwait(false); break;
                case "printer": await kiosk.Printer.CloseAsync(ct).ConfigureAwait(false); break;
            }
        }

        private static async Task ApplyReconnectAsync(SimulatedKiosk kiosk, string target, CancellationToken ct)
        {
            if (target == "all" || target == "puloon")
                await kiosk.Dispenser.ConnectAsync(SimulatedKiosk.DispenserPort, cancellationToken: ct).ConfigureAwait(false);
            if (target == "all" || target == "cashcode")
                await kiosk.Validator.ConnectAsync(SimulatedKiosk.ValidatorPort, cancellationToken: ct).ConfigureAwait(false);
            if (target == "all" || target == "cctalk")
                await kiosk.CoinAcceptor.ConnectAsync(SimulatedKiosk.CoinPort, cancellationToken: ct).ConfigureAwait(false);
            if (target == "all" || target == "modem")
                await kiosk.Modem.ConnectAsync(SimulatedKiosk.ModemPort, cancellationToken: ct).ConfigureAwait(false);
            if (target == "all" || target == "printer")
                await kiosk.Printer.OpenAsync(ct).ConfigureAwait(false);
        }

        private sealed class ExecutionContext
        {
            private readonly object _statusSync = new object();
            private readonly Action<WireFrame>? _onWireFrame;
            private bool _lastOk = true;
            private string _lastStatus = "Ready";

            public SimulatedKiosk? Kiosk { get; private set; }

            public bool LastOk
            {
                get { lock (_statusSync) { return _lastOk; } }
            }

            public string LastStatus
            {
                get { lock (_statusSync) { return _lastStatus; } }
            }

            public ExecutionContext(Action<WireFrame>? onWireFrame)
            {
                _onWireFrame = onWireFrame;
            }

            public void SetLast(bool ok, string status)
            {
                lock (_statusSync)
                {
                    _lastOk = ok;
                    _lastStatus = status;
                }
            }

            public async Task SetupAsync(SetupStatement setup, CancellationToken ct)
            {
                if (Kiosk != null)
                {
                    if (Kiosk.WireTap != null)
                    {
                        Kiosk.WireTap.OnFrame = null;
                    }
                    await Kiosk.DisposeAsync().ConfigureAwait(false);
                    Kiosk = null;
                }

                var profile = FaultProfile.FromName(setup.Profile);
                var kiosk = new SimulatedKiosk(
                    setup.Seed,
                    profile,
                    initialUpperNotes: setup.UpperNotes,
                    initialLowerNotes: setup.LowerNotes,
                    initialPaperLines: setup.PaperLines,
                    commandTimeout: DefaultCommandTimeout);

                var tap = kiosk.EnableWireTap(256);
                tap.OnFrame = _onWireFrame;
                await kiosk.ConnectAllAsync(ct).ConfigureAwait(false);

                var prevFaults = kiosk.Faults.FaultsEnabled;
                kiosk.Faults.FaultsEnabled = false;
                await kiosk.CoinAcceptor.PollOnceAsync(ct).ConfigureAwait(false);
                kiosk.Faults.FaultsEnabled = prevFaults;

                Kiosk = kiosk;
                SetLast(true, "Ready");
            }

            public async Task EnsureKioskAsync(CancellationToken ct)
            {
                if (Kiosk != null)
                    return;

                await SetupAsync(new SetupStatement(0, "setup", 42, "clean", 100, 100, 80), ct).ConfigureAwait(false);
            }
        }
    }
}
