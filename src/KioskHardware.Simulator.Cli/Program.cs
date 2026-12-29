using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.Simulator.Dsl;
using KioskHardware.Simulator.Faults;
using KioskHardware.Simulator.Simulation;
using Spectre.Console;

namespace KioskHardware.Simulator.Cli
{
    public static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            if (args.Length == 0)
            {
                PrintUsage();
                return 1;
            }

            try
            {
                var command = args[0].Trim().ToLowerInvariant();
                switch (command)
                {
                    case "fuzz":
                        return await RunFuzzAsync(args).ConfigureAwait(false);
                    case "chaos":
                        return await RunChaosAsync(args).ConfigureAwait(false);
                    case "replay":
                        return await RunReplayAsync(args).ConfigureAwait(false);
                    case "scenarios":
                        return await RunScenariosAsync().ConfigureAwait(false);
                    case "tui":
                        return await RunTuiAsync(args).ConfigureAwait(false);
                    case "script":
                        return await RunScriptCommandAsync(args).ConfigureAwait(false);
                    default:
                        Console.Error.WriteLine($"Unknown command: {args[0]}");
                        PrintUsage();
                        return 1;
                }
            }
            catch (KioskInvariantViolationException ex)
            {
                Console.Error.WriteLine($"FAIL: {ex.Message}");
                return 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"ERROR: {ex.Message}");
                return 1;
            }
        }

        private static async Task<int> RunFuzzAsync(string[] args)
        {
            var isForever = HasFlag(args, "--forever");
            var seeds = isForever ? 0L : GetLongOption(args, "--seeds", 200L);
            if (seeds < 0)
                throw new ArgumentException("Seeds must be >= 0 (0 = forever).");

            var steps = GetIntOption(args, "--steps", 35);
            var startSeed = GetLongOption(args, "--start-seed", 1L);
            var profileName = GetStringOption(args, "--profile", "harsh");
            var profile = FaultProfile.FromName(profileName);
            var parallel = GetIntOption(args, "--parallel", Environment.ProcessorCount);
            var outDir = GetOptionalStringOption(args, "--out");
            var stopOnFail = HasFlag(args, "--stop-on-fail");
            var durationText = GetOptionalStringOption(args, "--duration");
            TimeSpan? maxDuration = !string.IsNullOrWhiteSpace(durationText)
                ? SoakDurationParser.Parse(durationText!)
                : null;

            var engine = new SoakFuzzEngine(new SoakFuzzOptions
            {
                StartSeed = startSeed,
                TotalSeeds = seeds,
                StepsPerSeed = steps,
                Profile = profile,
                DegreeOfParallelism = parallel,
                MaxDuration = maxDuration,
                StopOnFirstFailure = stopOnFail,
                OutputDirectory = outDir
            });

            var isInteractive = Environment.UserInteractive && !Console.IsOutputRedirected;
            var console = TuiDashboard.CreateConsole(isInteractive);

            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            };
            Console.CancelKeyPress += cancelHandler;

            SoakFuzzProgress finalProgress;
            try
            {
                if (isInteractive)
                {
                    var runTask = Task.Run(() => engine.RunAsync(cts.Token));
                    await console.Live(BuildFuzzLiveTable(engine.CaptureProgress()))
                        .AutoClear(true)
                        .StartAsync(async ctx =>
                        {
                            while (!runTask.IsCompleted)
                            {
                                ctx.UpdateTarget(BuildFuzzLiveTable(engine.CaptureProgress()));
                                ctx.Refresh();
                                await Task.WhenAny(runTask, Task.Delay(500)).ConfigureAwait(false);
                            }
                        }).ConfigureAwait(false);

                    finalProgress = await runTask.ConfigureAwait(false);
                }
                else
                {
                    finalProgress = await engine.RunAsync(cts.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
            }

            var statusLabel = finalProgress.FailedSeedsCount == 0 ? "PASS" : "FAIL";
            var statusColor = finalProgress.FailedSeedsCount == 0 ? "green" : "red";
            var seedTargetLabel = finalProgress.TargetSeeds == 0
                ? "forever"
                : finalProgress.TargetSeeds.ToString("N0");

            var summaryTable = new Table()
                .Border(TableBorder.Rounded)
                .Title($"[bold {statusColor}]DST SOAK FUZZ {statusLabel} ({Markup.Escape(finalProgress.ProfileName)})[/]")
                .AddColumn("Metric")
                .AddColumn("Value");

            summaryTable.AddRow("Seeds Completed", $"{finalProgress.CompletedSeeds:N0} / {seedTargetLabel} (start={finalProgress.StartSeed:N0}, last={finalProgress.LastSeed:N0})");
            summaryTable.AddRow("Steps / Seed", finalProgress.StepsPerSeed.ToString());
            summaryTable.AddRow("Parallel Workers", finalProgress.Parallelism.ToString());
            summaryTable.AddRow("Total Operations", finalProgress.TotalOps.ToString("N0"));
            summaryTable.AddRow("Speed (seeds/s)", finalProgress.SeedsPerSec.ToString("F1"));
            summaryTable.AddRow("Speed (ops/s)", finalProgress.OpsPerSec.ToString("F0"));
            summaryTable.AddRow("Faults Injected", finalProgress.TotalFaults.ToString("N0"));
            summaryTable.AddRow("Invariant Checks", finalProgress.TotalInvariants.ToString("N0"));
            summaryTable.AddRow("Failed Seeds", finalProgress.FailedSeedsCount.ToString("N0"));
            summaryTable.AddRow("RAM (Working Set)", $"{finalProgress.WorkingSetMb:F1} MB");
            summaryTable.AddRow("Elapsed", $"{finalProgress.ElapsedMs:F0} ms");
            if (!string.IsNullOrEmpty(finalProgress.CheckpointPath))
            {
                summaryTable.AddRow("Checkpoint", Markup.Escape(finalProgress.CheckpointPath));
            }

            var breakdownTable = new Table()
                .Border(TableBorder.Rounded)
                .Title("Fault Breakdown (9 Canonical Types)")
                .AddColumn("Fault Type")
                .AddColumn(new TableColumn("Count").RightAligned());

            foreach (FaultKind kind in Enum.GetValues(typeof(FaultKind)))
            {
                breakdownTable.AddRow(kind.ToString(), finalProgress.PerFaultCounts.GetCount(kind).ToString("N0"));
            }

            console.Write(summaryTable);
            console.Write(breakdownTable);

            if (finalProgress.RecentFailures.Count > 0)
            {
                var failTable = new Table()
                    .Border(TableBorder.Rounded)
                    .Title("Recent Failures")
                    .AddColumn("Seed")
                    .AddColumn("Step")
                    .AddColumn("Invariant")
                    .AddColumn("Message");

                foreach (var f in finalProgress.RecentFailures)
                {
                    failTable.AddRow(f.Seed.ToString(), f.Step.ToString(), Markup.Escape(f.InvariantName), Markup.Escape(f.Message));
                }

                console.Write(failTable);
            }

            return finalProgress.FailedSeedsCount == 0 ? 0 : 1;
        }

        private static Table BuildFuzzLiveTable(SoakFuzzProgress p)
        {
            var target = p.TargetSeeds == 0 ? "forever" : p.TargetSeeds.ToString("N0");
            return new Table()
                .Border(TableBorder.Rounded)
                .Title($"[bold cyan]Soak Fuzz Running ({Markup.Escape(p.ProfileName)}, {p.Parallelism} workers) - Ctrl+C to stop[/]")
                .AddColumn("Seeds")
                .AddColumn("seeds/s")
                .AddColumn("ops/s")
                .AddColumn("Faults")
                .AddColumn("Invariants")
                .AddColumn("Fails")
                .AddColumn("RAM MB")
                .AddRow(
                    $"{p.CompletedSeeds:N0} / {target}",
                    $"{p.SeedsPerSec:F1}",
                    $"{p.OpsPerSec:F0}",
                    $"{p.TotalFaults:N0}",
                    $"{p.TotalInvariants:N0}",
                    p.FailedSeedsCount > 0 ? $"[red]{p.FailedSeedsCount}[/]" : "0",
                    $"{p.WorkingSetMb:F1}");
        }

        private static async Task<int> RunChaosAsync(string[] args)
        {
            var isForever = HasFlag(args, "--forever");
            var rounds = isForever ? 0L : GetLongOption(args, "--rounds", 50L);
            if (rounds < 0)
                throw new ArgumentException("Rounds must be >= 0 (0 = forever).");

            var roundMs = GetIntOption(args, "--round-ms", 300);
            var watchdogMs = GetIntOption(args, "--watchdog-ms", 10000);
            var startSeed = GetLongOption(args, "--start-seed", 1L);
            var profileName = GetStringOption(args, "--profile", "harsh");
            var profile = FaultProfile.FromName(profileName);
            var outDir = GetOptionalStringOption(args, "--out");
            var stopOnFail = HasFlag(args, "--stop-on-fail");
            var durationText = GetOptionalStringOption(args, "--duration");
            TimeSpan? maxDuration = !string.IsNullOrWhiteSpace(durationText)
                ? SoakDurationParser.Parse(durationText!)
                : null;

            var engine = new ChaosSoakEngine(new ChaosSoakOptions
            {
                StartSeed = startSeed,
                TotalRounds = rounds,
                RoundDurationMs = roundMs,
                WatchdogTimeoutMs = watchdogMs,
                Profile = profile,
                MaxDuration = maxDuration,
                StopOnFirstFailure = stopOnFail,
                OutputDirectory = outDir
            });

            var isInteractive = Environment.UserInteractive && !Console.IsOutputRedirected;
            var console = TuiDashboard.CreateConsole(isInteractive);

            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            };
            Console.CancelKeyPress += cancelHandler;

            ChaosSoakProgress finalProgress;
            try
            {
                if (isInteractive)
                {
                    var runTask = Task.Run(() => engine.RunAsync(cts.Token));
                    await console.Live(BuildChaosLiveTable(engine.CaptureProgress()))
                        .AutoClear(true)
                        .StartAsync(async ctx =>
                        {
                            while (!runTask.IsCompleted)
                            {
                                ctx.UpdateTarget(BuildChaosLiveTable(engine.CaptureProgress()));
                                ctx.Refresh();
                                await Task.WhenAny(runTask, Task.Delay(500)).ConfigureAwait(false);
                            }
                        }).ConfigureAwait(false);

                    finalProgress = await runTask.ConfigureAwait(false);
                }
                else
                {
                    finalProgress = await engine.RunAsync(cts.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
            }

            var statusLabel = finalProgress.FailedRounds == 0 ? "PASS" : "FAIL";
            var statusColor = finalProgress.FailedRounds == 0 ? "green" : "red";
            var targetLabel = finalProgress.TargetRounds == 0
                ? "forever"
                : finalProgress.TargetRounds.ToString("N0");

            var summaryTable = new Table()
                .Border(TableBorder.Rounded)
                .Title($"[bold {statusColor}]CONCURRENT CHAOS {statusLabel} ({Markup.Escape(finalProgress.ProfileName)})[/]")
                .AddColumn("Metric")
                .AddColumn("Value");

            summaryTable.AddRow("Rounds Completed", $"{finalProgress.CompletedRounds:N0} / {targetLabel} (start={finalProgress.StartSeed:N0}, last={finalProgress.LastSeed:N0})");
            summaryTable.AddRow("Round Duration", $"{finalProgress.RoundDurationMs} ms");
            summaryTable.AddRow("Watchdog Timeout", $"{finalProgress.WatchdogTimeoutMs} ms");
            summaryTable.AddRow("Total Operations", finalProgress.TotalOps.ToString("N0"));
            summaryTable.AddRow("Speed (rounds/s)", finalProgress.RoundsPerSec.ToString("F2"));
            summaryTable.AddRow("Wire Interleavings", finalProgress.WireInterleavings.ToString("N0"));
            summaryTable.AddRow("Deadlocks", finalProgress.Deadlocks.ToString("N0"));
            summaryTable.AddRow("Invariant Failures", finalProgress.InvariantFailures.ToString("N0"));
            summaryTable.AddRow("Unexpected Exceptions", finalProgress.UnexpectedExceptions.ToString("N0"));
            summaryTable.AddRow("Failed Rounds", finalProgress.FailedRounds.ToString("N0"));
            summaryTable.AddRow("RAM (Working Set)", $"{finalProgress.WorkingSetMb:F1} MB");
            summaryTable.AddRow("Elapsed", $"{finalProgress.ElapsedMs:F0} ms");
            if (!string.IsNullOrEmpty(finalProgress.CheckpointPath))
            {
                summaryTable.AddRow("Checkpoint", Markup.Escape(finalProgress.CheckpointPath));
            }

            console.Write(summaryTable);

            if (finalProgress.RecentFailures.Count > 0)
            {
                var failTable = new Table()
                    .Border(TableBorder.Rounded)
                    .Title("Recent Chaos Failures")
                    .AddColumn("Round")
                    .AddColumn("Seed")
                    .AddColumn("Type")
                    .AddColumn("Invariant")
                    .AddColumn("Message");

                foreach (var f in finalProgress.RecentFailures)
                {
                    failTable.AddRow(
                        f.Round.ToString(),
                        f.Seed.ToString(),
                        f.FailureType.ToString(),
                        Markup.Escape(f.InvariantName),
                        Markup.Escape(f.Message));
                }

                console.Write(failTable);
            }

            return finalProgress.FailedRounds == 0 ? 0 : 1;
        }

        private static Table BuildChaosLiveTable(ChaosSoakProgress p)
        {
            var target = p.TargetRounds == 0 ? "forever" : p.TargetRounds.ToString("N0");
            return new Table()
                .Border(TableBorder.Rounded)
                .Title($"[bold cyan]Concurrent Chaos Running ({Markup.Escape(p.ProfileName)}, {p.RoundDurationMs}ms/round) - Ctrl+C to stop[/]")
                .AddColumn("Rounds")
                .AddColumn("rounds/s")
                .AddColumn("Ops")
                .AddColumn("Interleavings")
                .AddColumn("Deadlocks")
                .AddColumn("Inv Fails")
                .AddColumn("Excs")
                .AddColumn("RAM MB")
                .AddRow(
                    $"{p.CompletedRounds:N0} / {target}",
                    $"{p.RoundsPerSec:F2}",
                    $"{p.TotalOps:N0}",
                    p.WireInterleavings > 0 ? $"[red]{p.WireInterleavings}[/]" : "0",
                    p.Deadlocks > 0 ? $"[red]{p.Deadlocks}[/]" : "0",
                    p.InvariantFailures > 0 ? $"[red]{p.InvariantFailures}[/]" : "0",
                    p.UnexpectedExceptions > 0 ? $"[red]{p.UnexpectedExceptions}[/]" : "0",
                    $"{p.WorkingSetMb:F1}");
        }

        private static async Task<int> RunReplayAsync(string[] args)
        {
            if (!TryGetIntOption(args, "--seed", out var seed))
            {
                Console.Error.WriteLine("Missing required option: --seed <N>");
                return 1;
            }

            var steps = GetIntOption(args, "--steps", 35);
            var profileName = GetStringOption(args, "--profile", "harsh");
            var profile = FaultProfile.FromName(profileName);

            var isInteractive = Environment.UserInteractive && !Console.IsOutputRedirected;
            var console = TuiDashboard.CreateConsole(isInteractive);

            var result = await SimulationRunner.RunSeedAsync(seed, steps, profile, recordTrace: true).ConfigureAwait(false);
            if (result.Trace != null)
            {
                console.Write(new Panel(new Text(result.Trace.Format().TrimEnd()))
                {
                    Header = new PanelHeader($" Replay Trace: Seed {result.Seed} ({result.ProfileName}) "),
                    Border = BoxBorder.Rounded
                });
            }

            var table = new Table()
                .Border(TableBorder.Rounded)
                .AddColumn("Metric")
                .AddColumn("Value");

            table.AddRow("Status", "[green]PASS[/]");
            table.AddRow("Seed", result.Seed.ToString());
            table.AddRow("Profile", Markup.Escape(result.ProfileName));
            table.AddRow("Operations", result.OperationsExecuted.ToString());
            table.AddRow("Faults Injected", result.FaultsInjected.ToString());
            table.AddRow("Invariant Checks", result.InvariantChecksPassed.ToString());
            table.AddRow("Cashout Locked At End", result.IsCashoutLockedAtEnd.ToString());
            table.AddRow("SHA-256 Digest", result.TraceDigest);

            console.Write(table);
            return 0;
        }

        private static async Task<int> RunScenariosAsync()
        {
            var isInteractive = Environment.UserInteractive && !Console.IsOutputRedirected;
            var console = TuiDashboard.CreateConsole(isInteractive);

            var results = await RealWorldScenarios.RunAllAsync().ConfigureAwait(false);
            var allPassed = true;

            var table = new Table()
                .Border(TableBorder.Rounded)
                .Title("Real-World Incident Scenarios")
                .AddColumn("Status")
                .AddColumn("Scenario")
                .AddColumn("Details");

            foreach (var r in results)
            {
                var status = r.Passed ? "[green]PASS[/]" : "[red]FAIL[/]";
                table.AddRow(status, Markup.Escape(r.Name), Markup.Escape(r.Summary));
                if (!r.Passed)
                {
                    allPassed = false;
                }
            }

            console.Write(table);
            return allPassed ? 0 : 1;
        }

        private static async Task<int> RunTuiAsync(string[] args)
        {
            var seed = GetIntOption(args, "--seed", 42);
            var profileName = GetStringOption(args, "--profile", "flaky");
            var profile = FaultProfile.FromName(profileName);
            return await TuiDashboard.RunAsync(seed, profile).ConfigureAwait(false);
        }

        private static async Task<int> RunScriptCommandAsync(string[] args)
        {
            var isInteractive = Environment.UserInteractive && !Console.IsOutputRedirected;
            var console = TuiDashboard.CreateConsole(isInteractive);

            if (args.Length < 2)
            {
                Console.Error.WriteLine("Missing script path or --all flag.");
                PrintUsage();
                return 1;
            }

            if (string.Equals(args[1], "--all", StringComparison.OrdinalIgnoreCase))
            {
                var scripts = KioskScenarioCatalog.DiscoverBuiltInScripts();
                if (scripts.Count == 0)
                {
                    Console.Error.WriteLine("No built-in *.kiosk scripts found in scenarios/.");
                    return 1;
                }

                var table = new Table()
                    .Border(TableBorder.Rounded)
                    .Title("DSL Scenario Scripts (.kiosk)")
                    .AddColumn("Status")
                    .AddColumn("Script")
                    .AddColumn(new TableColumn("Steps").RightAligned())
                    .AddColumn(new TableColumn("Time").RightAligned())
                    .AddColumn("Details");

                var allPassed = true;
                foreach (var info in scripts)
                {
                    var result = await KioskScriptRunner.RunTextAsync(info.Content, info.Name).ConfigureAwait(false);
                    var status = result.Passed ? "[green]PASS[/]" : "[red]FAIL[/]";
                    var detail = result.Passed
                        ? "All assertions and invariants passed"
                        : Markup.Escape(result.ErrorMessage ?? "Failed");
                    table.AddRow(status, Markup.Escape(result.ScriptName), result.Steps.Count.ToString(), $"{result.TotalElapsedMs:F0} ms", detail);
                    if (!result.Passed)
                    {
                        allPassed = false;
                    }
                }

                console.Write(table);
                return allPassed ? 0 : 1;
            }

            var path = args[1];
            if (!File.Exists(path))
            {
                Console.Error.WriteLine($"Script file not found: {path}");
                return 1;
            }

            var text = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            var runResult = await KioskScriptRunner.RunTextAsync(text, Path.GetFileName(path)).ConfigureAwait(false);

            if (runResult.IsParseError)
            {
                Console.Error.WriteLine($"PARSE ERROR: {runResult.ErrorMessage}");
                return 1;
            }

            var stepTable = new Table()
                .Border(TableBorder.Rounded)
                .Title($"Script: {Markup.Escape(runResult.ScriptName)}")
                .AddColumn(new TableColumn("Line").RightAligned())
                .AddColumn("Status")
                .AddColumn("Command")
                .AddColumn(new TableColumn("Time").RightAligned())
                .AddColumn("Detail");

            foreach (var step in runResult.Steps)
            {
                var status = step.Passed ? "[green]PASS[/]" : "[red]FAIL[/]";
                stepTable.AddRow(
                    step.LineNumber.ToString(),
                    status,
                    Markup.Escape(step.Command),
                    $"{step.ElapsedMs:F0} ms",
                    Markup.Escape(step.Detail));
            }

            console.Write(stepTable);

            if (!runResult.Passed)
            {
                Console.Error.WriteLine($"SCRIPT FAIL: {runResult.ErrorMessage}");
                return 1;
            }

            console.MarkupLine($"[green]SCRIPT PASS[/] ({runResult.Steps.Count} steps, {runResult.TotalElapsedMs:F0} ms)");
            return 0;
        }

        private static int GetIntOption(string[] args, string name, int defaultValue)
            => TryGetIntOption(args, name, out var value) ? value : defaultValue;

        private static bool TryGetIntOption(string[] args, string name, out int value)
        {
            value = 0;
            for (var i = 1; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    if (!int.TryParse(args[i + 1], out value))
                        throw new ArgumentException($"Invalid integer value for {name}: '{args[i + 1]}'.");
                    return true;
                }
            }

            return false;
        }

        private static string GetStringOption(string[] args, string name, string defaultValue)
        {
            for (var i = 1; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1];
                }
            }

            return defaultValue;
        }

        private static long GetLongOption(string[] args, string name, long defaultValue)
            => TryGetLongOption(args, name, out var value) ? value : defaultValue;

        private static bool TryGetLongOption(string[] args, string name, out long value)
        {
            value = 0;
            for (var i = 1; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    if (!long.TryParse(args[i + 1], out value))
                        throw new ArgumentException($"Invalid integer value for {name}: '{args[i + 1]}'.");
                    return true;
                }
            }

            return false;
        }

        private static string? GetOptionalStringOption(string[] args, string name)
        {
            for (var i = 1; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1];
                }
            }

            return null;
        }

        private static bool HasFlag(string[] args, string name)
        {
            for (var i = 1; i < args.Length; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Usage:");
            Console.WriteLine("  fuzz [--seeds N | --forever] [--steps 35] [--profile harsh|flaky|clean] [--start-seed 1] [--parallel N] [--duration 30s|10m|8h] [--out dir] [--stop-on-fail]");
            Console.WriteLine("  chaos [--rounds 50 | --forever] [--round-ms 300] [--watchdog-ms 10000] [--duration 5m] [--profile harsh|flaky|clean] [--start-seed 1] [--out dir] [--stop-on-fail]");
            Console.WriteLine("  replay --seed <N> [--steps 35] [--profile harsh|flaky|clean]");
            Console.WriteLine("  scenarios");
            Console.WriteLine("  tui [--seed 42] [--profile flaky|harsh|clean]");
            Console.WriteLine("  script <path-to-file.kiosk> | script --all");
        }
    }
}
