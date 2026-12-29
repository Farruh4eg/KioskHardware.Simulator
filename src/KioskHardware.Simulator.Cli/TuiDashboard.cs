using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.EscPos;
using KioskHardware.Simulator.Diagnostics;
using KioskHardware.Simulator.Faults;
using KioskHardware.Simulator.Simulation;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace KioskHardware.Simulator.Cli
{
    public static class TuiDashboard
    {
        public static async Task<int> RunAsync(int seed, FaultProfile profile, CancellationToken cancellationToken = default)
        {
            var isInteractive = Environment.UserInteractive && !Console.IsInputRedirected && !Console.IsOutputRedirected;
            var console = CreateConsole(isInteractive);

            var currentSeed = seed;
            var step = 0;
            var lastAction = "Initialized virtual kiosk";

            var kiosk = await CreateAndConnectKioskAsync(currentSeed, profile, cancellationToken).ConfigureAwait(false);
            try
            {
                if (!isInteractive)
                {
                    step = 1;
                    await SimulationRunner.ExecuteRandomStepAsync(kiosk, step, cancellationToken).ConfigureAwait(false);
                    lastAction = $"Non-interactive snapshot after step {step}";
                    var snapshot = kiosk.CaptureSnapshot(maxWireFrames: 12, maxTraceEntries: 10);
                    console.Write(BuildDashboard(snapshot, lastAction));
                    return 0;
                }

                await console.Live(BuildDashboard(kiosk.CaptureSnapshot(12, 10), lastAction))
                    .AutoClear(false)
                    .StartAsync(async ctx =>
                    {
                        var running = true;
                        while (running && !cancellationToken.IsCancellationRequested)
                        {
                            ctx.UpdateTarget(BuildDashboard(kiosk.CaptureSnapshot(12, 10), lastAction));
                            ctx.Refresh();

                            if (!Console.KeyAvailable)
                            {
                                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                                continue;
                            }

                            var key = Console.ReadKey(intercept: true);
                            switch (key.Key)
                            {
                                case ConsoleKey.Q:
                                case ConsoleKey.Escape:
                                    running = false;
                                    break;

                                case ConsoleKey.Spacebar:
                                    step++;
                                    await SimulationRunner.ExecuteRandomStepAsync(kiosk, step, cancellationToken).ConfigureAwait(false);
                                    lastAction = $"Executed random step #{step}";
                                    break;

                                case ConsoleKey.D1:
                                case ConsoleKey.NumPad1:
                                    step++;
                                    kiosk.SetStep(step);
                                    await kiosk.DispenseDualAsync(2, 2, cancellationToken).ConfigureAwait(false);
                                    kiosk.VerifyAllInvariants(currentSeed, step);
                                    lastAction = "Manual Puloon dual dispense (2+2)";
                                    break;

                                case ConsoleKey.D2:
                                case ConsoleKey.NumPad2:
                                    step++;
                                    kiosk.SetStep(step);
                                    await kiosk.ProcessBillFlowAsync(0x03, pollCycles: 6, cancellationToken).ConfigureAwait(false);
                                    kiosk.VerifyAllInvariants(currentSeed, step);
                                    lastAction = "Manual CashCode bill flow (20)";
                                    break;

                                case ConsoleKey.D3:
                                case ConsoleKey.NumPad3:
                                    step++;
                                    kiosk.SetStep(step);
                                    await kiosk.ProcessCoinInsertionAsync(0x02, cancellationToken).ConfigureAwait(false);
                                    kiosk.VerifyAllInvariants(currentSeed, step);
                                    lastAction = "Manual ccTalk coin insert (ch 2)";
                                    break;

                                case ConsoleKey.D4:
                                case ConsoleKey.NumPad4:
                                    step++;
                                    kiosk.SetStep(step);
                                    await kiosk.CheckModemAsync(sendUssd: true, switchSim: false, cancellationToken).ConfigureAwait(false);
                                    kiosk.VerifyAllInvariants(currentSeed, step);
                                    lastAction = "Manual Modem USSD query";
                                    break;

                                case ConsoleKey.D5:
                                case ConsoleKey.NumPad5:
                                    step++;
                                    kiosk.SetStep(step);
                                    await PrintSampleReceiptAsync(kiosk, step, cancellationToken).ConfigureAwait(false);
                                    kiosk.VerifyAllInvariants(currentSeed, step);
                                    lastAction = "Manual VKP80II receipt print";
                                    break;

                                case ConsoleKey.R:
                                    kiosk.ResetCashoutLockAfterInspection();
                                    lastAction = "Cashout lock cleared after inspection";
                                    break;

                                case ConsoleKey.S:
                                    currentSeed++;
                                    step = 0;
                                    await kiosk.DisposeAsync().ConfigureAwait(false);
                                    kiosk = await CreateAndConnectKioskAsync(currentSeed, profile, cancellationToken).ConfigureAwait(false);
                                    lastAction = $"Switched to seed {currentSeed}";
                                    break;
                            }
                        }
                    }).ConfigureAwait(false);

                return 0;
            }
            finally
            {
                await kiosk.DisposeAsync().ConfigureAwait(false);
            }
        }

        public static IAnsiConsole CreateConsole(bool isInteractive)
        {
            if (isInteractive)
            {
                return AnsiConsole.Console;
            }

            return AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(Console.Out)
            });
        }

        private static async Task<SimulatedKiosk> CreateAndConnectKioskAsync(
            int seed,
            FaultProfile profile,
            CancellationToken cancellationToken)
        {
            var kiosk = new SimulatedKiosk(seed, profile, initialUpperNotes: 100, initialLowerNotes: 100, initialPaperLines: 80);
            kiosk.EnableWireTap(120);
            await kiosk.ConnectAllAsync(cancellationToken).ConfigureAwait(false);

            kiosk.Faults.FaultsEnabled = false;
            await kiosk.CoinAcceptor.PollOnceAsync(cancellationToken).ConfigureAwait(false);
            kiosk.Faults.FaultsEnabled = true;
            return kiosk;
        }

        private static async Task PrintSampleReceiptAsync(SimulatedKiosk kiosk, int step, CancellationToken cancellationToken)
        {
            kiosk.SetStep(step);
            if (!kiosk.Printer.IsOpen)
            {
                await kiosk.Printer.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            var status = await kiosk.Printer.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            if (!status.IsReady)
            {
                kiosk.Trace.Add(step, $"PRINTER_NOT_READY out={status.IsPaperOut} near={status.IsPaperNearEnd} cover={status.IsCoverOpen}");
                return;
            }

            var receipt = new EscPosReceiptBuilder()
                .Initialize()
                .SelectCodePage(EscPosCodePage.Pc866)
                .Align(EscPosAlignment.Center)
                .Bold(true)
                .Line($"KIOSK RECEIPT #{step}")
                .Bold(false)
                .Align(EscPosAlignment.Left)
                .Line("ITEM: PAYMENT SERVICE")
                .QrCode($"https://example.invalid/r/{step}")
                .Feed(1)
                .Cut(EscPosCutMode.Partial)
                .Vkp80PresenterEject()
                .Build();

            await kiosk.Printer.PrintAsync(receipt, cancellationToken).ConfigureAwait(false);
            kiosk.Trace.Add(step, $"PRINTER_OK paper={kiosk.PrinterDeviceSim.PaperLinesRemaining}");
        }

        private static IRenderable BuildDashboard(KioskSnapshot snapshot, string lastAction)
        {
            var headerText =
                $"[bold cyan]KioskHardware DST Live Monitor[/]  " +
                $"Seed: [yellow]{snapshot.Seed}[/]  " +
                $"Profile: [magenta]{Markup.Escape(snapshot.ProfileName)}[/]  " +
                $"Step: [bold]{snapshot.CurrentStep}[/]  " +
                $"Ops: [bold]{snapshot.OperationsExecuted}[/]  " +
                $"Faults: [red]{snapshot.TotalFaultsInjected}[/]  " +
                $"Invariants: [green]{snapshot.InvariantChecksPassed}[/]\n" +
                $"[grey]Last:[/] {Markup.Escape(lastAction)}";

            var header = new Panel(new Markup(headerText))
            {
                Border = BoxBorder.Rounded,
                Padding = new Padding(1, 0)
            };

            var row1 = new Columns(
                BuildPuloonPanel(snapshot.Puloon),
                BuildCashCodePanel(snapshot.CashCode),
                BuildCcTalkPanel(snapshot.CcTalk))
            {
                Expand = true
            };

            var row2 = new Columns(
                BuildModemPanel(snapshot.Modem),
                BuildPrinterPanel(snapshot.Printer))
            {
                Expand = true
            };

            var traceLines = new StringBuilder();
            if (snapshot.RecentTrace.Count == 0)
            {
                traceLines.Append("[grey]No trace entries yet.[/]");
            }
            else
            {
                var start = Math.Max(0, snapshot.RecentTrace.Count - 8);
                for (var i = start; i < snapshot.RecentTrace.Count; i++)
                {
                    if (traceLines.Length > 0) traceLines.Append('\n');
                    var line = snapshot.RecentTrace[i];
                    var color = line.Contains("FAULT", StringComparison.Ordinal) || line.Contains("LOCKED", StringComparison.Ordinal)
                        ? "red"
                        : "white";
                    traceLines.Append($"[{color}]{Markup.Escape(line)}[/]");
                }
            }

            var wireLines = new StringBuilder();
            if (snapshot.RecentWireFrames.Count == 0)
            {
                wireLines.Append("[grey]No wire frames yet.[/]");
            }
            else
            {
                var start = Math.Max(0, snapshot.RecentWireFrames.Count - 8);
                for (var i = start; i < snapshot.RecentWireFrames.Count; i++)
                {
                    if (wireLines.Length > 0) wireLines.Append('\n');
                    var f = snapshot.RecentWireFrames[i];
                    var dirColor = f.Direction switch
                    {
                        WireDirection.Tx => "cyan",
                        WireDirection.Rx => "green",
                        WireDirection.Fault => "red",
                        _ => "white"
                    };
                    var hex = f.HexBytes.Length > 28 ? f.HexBytes.Substring(0, 28) + "..." : f.HexBytes;
                    wireLines.Append(
                        $"[grey]{f.Sequence:D3}[/] [{dirColor}]{f.Direction,-5}[/] [yellow]{Markup.Escape(f.Device),-8}[/] " +
                        $"{Markup.Escape(f.Note)} [grey]{Markup.Escape(hex)}[/]");
                }
            }

            var logsRow = new Columns(
                new Panel(new Markup(traceLines.ToString()))
                {
                    Header = new PanelHeader(" Recent Trace "),
                    Border = BoxBorder.Rounded,
                    Expand = true
                },
                new Panel(new Markup(wireLines.ToString()))
                {
                    Header = new PanelHeader(" Wire Inspector "),
                    Border = BoxBorder.Rounded,
                    Expand = true
                })
            {
                Expand = true
            };

            var legend = new Panel(
                new Markup("[bold]Keys:[/] [cyan]Space[/] Step  [cyan]1[/] Cashout  [cyan]2[/] Cash-In  [cyan]3[/] Coin  [cyan]4[/] USSD  [cyan]5[/] Print  [cyan]R[/] Reset Lock  [cyan]S[/] Next Seed  [cyan]Q[/] Quit"))
            {
                Border = BoxBorder.Ascii,
                Padding = new Padding(1, 0)
            };

            return new Rows(header, row1, row2, logsRow, legend);
        }

        private static Panel BuildPuloonPanel(PuloonDeviceSnapshot p)
        {
            var badge = p.IsCashoutLocked
                ? "[bold red]LOCKED[/]"
                : "[bold green]READY[/]";
            var upperBar = RenderBar(p.UpperCassetteNotes, p.InitialUpperNotes, 12, p.UpperCassetteNotes <= p.NearEndThreshold ? "yellow" : "green");
            var lowerBar = RenderBar(p.LowerCassetteNotes, p.InitialLowerNotes, 12, p.LowerCassetteNotes <= p.NearEndThreshold ? "yellow" : "green");
            var reason = string.IsNullOrEmpty(p.CashoutLockReason) ? "none" : Markup.Escape(p.CashoutLockReason);

            var content =
                $"Status: {badge}  Stall: {(p.IsStalled ? "[red]YES[/]" : "no")}\n" +
                $"Upper:  {upperBar} {p.UpperCassetteNotes}/{p.InitialUpperNotes}\n" +
                $"Lower:  {lowerBar} {p.LowerCassetteNotes}/{p.InitialLowerNotes}\n" +
                $"Rej: {p.RejectTrayNotes}  Out: {p.DispensedUpper}+{p.DispensedLower}  TxFrm: {p.DispenseFramesReceived}\n" +
                $"[grey]Lock:[/] {reason}";

            return new Panel(new Markup(content))
            {
                Header = new PanelHeader(" Puloon LCDM-2000 "),
                Border = BoxBorder.Rounded,
                Expand = true
            };
        }

        private static Panel BuildCashCodePanel(CashCodeDeviceSnapshot c)
        {
            var content =
                $"State: [cyan]{Markup.Escape(c.State)}[/]\n" +
                $"Stacker: [bold]{c.StackBoxCount}[/] bills ({c.StackBoxAmount})\n" +
                $"Accepted: {c.AcceptedBillsCount} ({c.AcceptedBillsAmount})\n" +
                $"Returned: {c.ReturnedEscrowCount}  Rejected: {c.RejectedBillsCount}\n" +
                $"Enabled: {(c.IsEnabled ? "[green]YES[/]" : "[grey]NO[/]")}  Escrow: {(c.EscrowNoteCode.HasValue ? c.EscrowNoteCode.Value.ToString() : "none")}";

            return new Panel(new Markup(content))
            {
                Header = new PanelHeader(" CashCode CCNet "),
                Border = BoxBorder.Rounded,
                Expand = true
            };
        }

        private static Panel BuildCcTalkPanel(CcTalkDeviceSnapshot c)
        {
            var content =
                $"Counter: [yellow]{c.EventCounter}[/]/255\n" +
                $"Coins In: [bold]{c.TotalCoinsInserted}[/]\n" +
                $"Accepted: {c.AcceptedCoinsCount} ({c.AcceptedCoinsAmount:F2})\n" +
                $"Inhibit: 0x{c.InhibitMask:X4}\n" +
                $"Master: {(c.MasterInhibitEnabled ? "[green]ON[/]" : "[grey]OFF[/]")}";

            return new Panel(new Markup(content))
            {
                Header = new PanelHeader(" ccTalk Coin "),
                Border = BoxBorder.Rounded,
                Expand = true
            };
        }

        private static Panel BuildModemPanel(ModemDeviceSnapshot m)
        {
            var signalRatio = Math.Clamp((m.SignalRssi == 99 ? 0 : m.SignalRssi), 0, 31);
            var bar = RenderBar(signalRatio, 31, 10, m.SignalDbm >= -85 ? "green" : "yellow");
            var ussd = string.IsNullOrEmpty(m.LastUssdReply) ? "[grey]none[/]" : Markup.Escape(m.LastUssdReply);

            var content =
                $"Signal: {bar} {m.SignalDbm} dBm (RSSI {m.SignalRssi})\n" +
                $"SIM: [cyan]SIM {m.ActiveSimSlot + 1}[/]  Reg: {(m.IsRegistered ? "[green]OK[/]" : "[red]NO[/]")}  Data: {(m.IsDataConnected ? "UP" : "DOWN")}\n" +
                $"USSD: {ussd}  Cmds: {m.CommandsHandled}";

            return new Panel(new Markup(content))
            {
                Header = new PanelHeader(" 3GPP / LTE Modem "),
                Border = BoxBorder.Rounded,
                Expand = true
            };
        }

        private static Panel BuildPrinterPanel(Vkp80PrinterSnapshot p)
        {
            var color = p.IsPaperOut ? "red" : p.IsPaperNearEnd ? "yellow" : "green";
            var bar = RenderBar(p.PaperLinesRemaining, Math.Max(1, p.InitialPaperLines), 12, color);
            var paperState = p.IsPaperOut ? "[red]OUT[/]" : p.IsPaperNearEnd ? "[yellow]NEAR END[/]" : "[green]OK[/]";
            var firstLine = string.IsNullOrWhiteSpace(p.LastReceiptText)
                ? "[grey]none[/]"
                : Markup.Escape(p.LastReceiptText.Split('\n')[0]);

            var content =
                $"Paper: {bar} {p.PaperLinesRemaining}/{p.InitialPaperLines} {paperState}\n" +
                $"Cover: {(p.IsCoverOpen ? "[red]OPEN[/]" : "closed")}  Presenter: {(p.HasTicketInPresenter ? "[yellow]TICKET[/]" : "empty")}  Jobs: {p.PrintedJobsCount}\n" +
                $"[grey]Last Receipt:[/] {firstLine}";

            return new Panel(new Markup(content))
            {
                Header = new PanelHeader(" Custom VKP80II "),
                Border = BoxBorder.Rounded,
                Expand = true
            };
        }

        private static string RenderBar(int value, int max, int width, string color)
        {
            if (max <= 0) max = 1;
            var clamped = Math.Clamp(value, 0, max);
            var filled = (int)Math.Round((double)clamped / max * width);
            var empty = Math.Max(0, width - filled);
            return $"[{color}]{new string('#', filled)}[/][grey]{new string('-', empty)}[/]";
        }
    }
}
