using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using KioskHardware.EscPos;
using KioskHardware.Simulator.Diagnostics;
using KioskHardware.Simulator.Dsl;
using KioskHardware.Simulator.Faults;
using KioskHardware.Simulator.Simulation;

namespace KioskHardware.Simulator.Web
{
    public sealed class ResetRequest
    {
        public int Seed { get; set; } = 42;
        public string Profile { get; set; } = "flaky";
        public CustomFaultRates? CustomFaults { get; set; }
    }

    public sealed class CustomFaultRates
    {
        public double? AckDropBeforeExecuteRate { get; set; }
        public double? AckDropAfterExecuteRate { get; set; }
        public double? ResponseTimeoutAfterAckRate { get; set; }
        public double? TruncatedFrameRate { get; set; }
        public double? CorruptChecksumRate { get; set; }
        public double? LeadingNoiseRate { get; set; }
        public double? ChunkedReadRate { get; set; }
        public double? PortDisconnectRate { get; set; }
        public double? StallAfterDispenseRate { get; set; }
    }

    public sealed class FuzzRequest
    {
        public int StartSeed { get; set; } = 1;
        public int Seeds { get; set; } = 100;
        public int Steps { get; set; } = 35;
        public string Profile { get; set; } = "harsh";
    }

    public sealed class SoakFuzzStartRequest
    {
        public long StartSeed { get; set; } = 1;
        public long Seeds { get; set; } = 1000; // 0 = forever
        public int Steps { get; set; } = 35;
        public string Profile { get; set; } = "harsh";
        public int Parallel { get; set; } = Environment.ProcessorCount;
        public string? OutDir { get; set; }
        public string? Duration { get; set; }
        public bool StopOnFirstFailure { get; set; }
    }

    public sealed class ChaosStartRequest
    {
        public long StartSeed { get; set; } = 1;
        public long Rounds { get; set; } = 50; // 0 = forever
        public int RoundMs { get; set; } = 300;
        public int WatchdogMs { get; set; } = 10000;
        public string Profile { get; set; } = "harsh";
        public string? OutDir { get; set; }
        public string? Duration { get; set; }
        public bool StopOnFirstFailure { get; set; }
    }

    public sealed class ActionResponse
    {
        public string Action { get; }
        public string Message { get; }
        public KioskSnapshot Snapshot { get; }

        public ActionResponse(string action, string message, KioskSnapshot snapshot)
        {
            Action = action;
            Message = message;
            Snapshot = snapshot;
        }
    }

    public sealed class ScriptRunRequest
    {
        public string Script { get; set; } = string.Empty;
        public string? Name { get; set; }
        public bool SlowMo { get; set; }
    }

    public sealed class BuiltInScriptDto
    {
        public string Name { get; }
        public string Content { get; }

        public BuiltInScriptDto(string name, string content)
        {
            Name = name;
            Content = content;
        }
    }

    public sealed class KioskDashboardHost : IAsyncDisposable
    {
        private static readonly JsonSerializerOptions SseJsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);
        private readonly object _fuzzSync = new object();
        private readonly object _chaosSync = new object();
        private readonly ConcurrentDictionary<Guid, Channel<string>> _subscribers = new ConcurrentDictionary<Guid, Channel<string>>();
        private SimulatedKiosk? _kiosk;
        private int _step;

        private SoakFuzzEngine? _activeFuzzEngine;
        private CancellationTokenSource? _activeFuzzCts;
        private Task? _activeFuzzTask;
        private SoakFuzzProgress _lastFuzzProgress = SoakFuzzProgress.Idle();

        private ChaosSoakEngine? _activeChaosEngine;
        private CancellationTokenSource? _activeChaosCts;
        private Task? _activeChaosTask;
        private ChaosSoakProgress _lastChaosProgress = ChaosSoakProgress.Idle();

        public async Task<KioskSnapshot> GetStateAsync(CancellationToken cancellationToken = default)
        {
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var kiosk = await EnsureInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
                return kiosk.CaptureSnapshot(maxWireFrames: 120, maxTraceEntries: 60);
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task<KioskSnapshot> ResetAsync(ResetRequest request, CancellationToken cancellationToken = default)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_kiosk != null)
                {
                    if (_kiosk.WireTap != null)
                    {
                        _kiosk.WireTap.OnFrame = null;
                    }
                    await _kiosk.DisposeAsync().ConfigureAwait(false);
                    _kiosk = null;
                }

                var profile = ResolveProfile(request.Profile, request.CustomFaults);
                _kiosk = await CreateKioskAsync(request.Seed, profile, cancellationToken).ConfigureAwait(false);
                _step = 0;

                var snapshot = _kiosk.CaptureSnapshot(maxWireFrames: 120, maxTraceEntries: 60);
                BroadcastSse("state", snapshot);
                return snapshot;
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task<KioskSnapshot> StepAsync(CancellationToken cancellationToken = default)
        {
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var kiosk = await EnsureInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
                _step++;
                await SimulationRunner.ExecuteRandomStepAsync(kiosk, _step, cancellationToken).ConfigureAwait(false);
                var snapshot = kiosk.CaptureSnapshot(maxWireFrames: 120, maxTraceEntries: 60);
                BroadcastSse("state", snapshot);
                return snapshot;
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task<ActionResponse> ExecuteActionAsync(string name, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Action name must not be empty.", nameof(name));

            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var kiosk = await EnsureInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
                var action = name.Trim().ToLowerInvariant();
                _step++;
                kiosk.SetStep(_step);
                string message;

                switch (action)
                {
                    case "dispense-upper":
                        var ru = await kiosk.DispenseUpperAsync(2, cancellationToken).ConfigureAwait(false);
                        message = ru == null ? "Dispense upper blocked by cashout lock." : $"Dispense upper: status={ru.DispenserStatus}, parsed={ru.CountersParsed}.";
                        break;

                    case "dispense-lower":
                        var rl = await kiosk.DispenseLowerAsync(2, cancellationToken).ConfigureAwait(false);
                        message = rl == null ? "Dispense lower blocked by cashout lock." : $"Dispense lower: status={rl.DispenserStatus}, parsed={rl.CountersParsed}.";
                        break;

                    case "dispense-dual":
                        var rd = await kiosk.DispenseDualAsync(2, 2, cancellationToken).ConfigureAwait(false);
                        message = rd == null ? "Dispense dual blocked by cashout lock." : $"Dispense dual: status={rd.DispenserStatus}, parsed={rd.CountersParsed}.";
                        break;

                    case "cash-in":
                        await kiosk.ProcessBillFlowAsync(0x03, pollCycles: 6, cancellationToken).ConfigureAwait(false);
                        message = $"Processed Cash-In bill (20). Accepted={kiosk.AcceptedBillsCount}.";
                        break;

                    case "escrow-return":
                        kiosk.ConfigureNextEscrowActionReturn();
                        await kiosk.ProcessBillFlowAsync(0x04, pollCycles: 6, cancellationToken).ConfigureAwait(false);
                        message = $"Escrow bill returned. Returned={kiosk.ReturnedEscrowBillsCount}.";
                        break;

                    case "coin-insert":
                        await kiosk.ProcessCoinInsertionAsync(0x02, cancellationToken).ConfigureAwait(false);
                        message = $"Coin inserted. Counter={kiosk.CoinDevice.EventCounter}.";
                        break;

                    case "coin-wrap":
                        kiosk.CoinDevice.SetEventCounter(255);
                        await kiosk.ProcessCoinInsertionAsync(0x03, cancellationToken).ConfigureAwait(false);
                        message = $"Coin counter wraparound executed. Counter={kiosk.CoinDevice.EventCounter}.";
                        break;

                    case "modem-ussd":
                        await kiosk.CheckModemAsync(sendUssd: true, switchSim: false, cancellationToken).ConfigureAwait(false);
                        message = $"USSD reply: {kiosk.ModemDevice.LastUssdReply ?? "timeout/error"}.";
                        break;

                    case "modem-sim-switch":
                        await kiosk.CheckModemAsync(sendUssd: false, switchSim: true, cancellationToken).ConfigureAwait(false);
                        message = $"Switched to SIM {kiosk.ModemDevice.ActiveSimSlot + 1}.";
                        break;

                    case "print-receipt":
                        message = await PrintRichReceiptAsync(kiosk, _step, cancellationToken).ConfigureAwait(false);
                        break;

                    case "replace-paper":
                        kiosk.PrinterDeviceSim.ReplacePaperRoll(120);
                        kiosk.Trace.Add(_step, "PRINTER_ROLL_REPLACED (120 lines)");
                        message = "Paper roll replaced (120 lines).";
                        break;

                    case "toggle-cover":
                        kiosk.PrinterDeviceSim.IsCoverOpen = !kiosk.PrinterDeviceSim.IsCoverOpen;
                        kiosk.Trace.Add(_step, $"PRINTER_COVER_OPEN={kiosk.PrinterDeviceSim.IsCoverOpen}");
                        message = kiosk.PrinterDeviceSim.IsCoverOpen ? "Printer cover opened." : "Printer cover closed.";
                        break;

                    case "reset-lock":
                        kiosk.ResetCashoutLockAfterInspection();
                        message = "Cashout lock cleared after inspection.";
                        break;

                    case "trigger-stall":
                        kiosk.DispenserDevice.StallOnNextDispenseAfterMovingNotes = true;
                        await kiosk.DispenseDualAsync(2, 2, cancellationToken).ConfigureAwait(false);
                        message = "Triggered dispenser stall after moving notes.";
                        break;

                    case "trigger-usb-disconnect":
                        kiosk.ModemDevice.FailNextUssdWithUsbDisconnect = true;
                        kiosk.ModemDevice.ThrowOnNextClose = true;
                        try
                        {
                            if (!kiosk.Modem.IsConnected)
                            {
                                await kiosk.Modem.ConnectAsync(SimulatedKiosk.ModemPort, cancellationToken: cancellationToken).ConfigureAwait(false);
                            }
                            await kiosk.Modem.ExecuteUssdAsync("*100#").ConfigureAwait(false);
                            message = "Modem disconnect fault armed.";
                        }
                        catch (System.IO.IOException)
                        {
                            await kiosk.Modem.DisconnectAsync(cancellationToken).ConfigureAwait(false);
                            kiosk.Trace.Add(_step, "MODEM_USB_DISCONNECT_RECOVERABLE");
                            message = "USB disconnect simulated and modem lock released.";
                        }
                        break;

                    default:
                        throw new ArgumentException($"Unknown action '{name}'.", nameof(name));
                }

                kiosk.VerifyAllInvariants(kiosk.Faults.Seed, _step);
                var snapshot = kiosk.CaptureSnapshot(maxWireFrames: 120, maxTraceEntries: 60);
                BroadcastSse("state", snapshot);
                return new ActionResponse(action, message, snapshot);
            }
            finally
            {
                _lock.Release();
            }
        }

        public Task<SimulationSummary> RunFuzzAsync(FuzzRequest request, CancellationToken cancellationToken = default)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            var seeds = Math.Max(1, request.Seeds);
            var steps = Math.Clamp(request.Steps, 1, 1000);
            var profile = FaultProfile.FromName(request.Profile);
            return SimulationRunner.RunFuzzSummaryAsync(request.StartSeed, seeds, steps, profile, cancellationToken);
        }

        public bool TryStartSoakFuzz(
            SoakFuzzStartRequest request,
            out SoakFuzzProgress progress,
            out string? conflictError)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            if (request.Seeds < 0)
                throw new ArgumentException("Seeds must be >= 0 (0 = forever).", nameof(request));

            var steps = Math.Clamp(request.Steps, 1, 1000);
            var profile = FaultProfile.FromName(request.Profile);
            var parallel = Math.Max(1, request.Parallel);
            TimeSpan? maxDuration = !string.IsNullOrWhiteSpace(request.Duration)
                ? SoakDurationParser.Parse(request.Duration!)
                : null;

            lock (_fuzzSync)
            {
                if (_activeFuzzTask != null && !_activeFuzzTask.IsCompleted)
                {
                    progress = _activeFuzzEngine?.CaptureProgress() ?? _lastFuzzProgress;
                    conflictError = "A soak fuzz job is already running.";
                    return false;
                }

                var engine = new SoakFuzzEngine(new SoakFuzzOptions
                {
                    StartSeed = request.StartSeed,
                    TotalSeeds = request.Seeds,
                    StepsPerSeed = steps,
                    Profile = profile,
                    DegreeOfParallelism = parallel,
                    MaxDuration = maxDuration,
                    StopOnFirstFailure = request.StopOnFirstFailure,
                    OutputDirectory = string.IsNullOrWhiteSpace(request.OutDir) ? null : request.OutDir!.Trim()
                });

                var cts = new CancellationTokenSource();
                _activeFuzzEngine = engine;
                _activeFuzzCts = cts;
                _activeFuzzTask = Task.Run(() => RunSoakFuzzBackgroundAsync(engine, cts));
                progress = engine.CaptureProgress();
                conflictError = null;
                return true;
            }
        }

        public async Task<SoakFuzzProgress> StopSoakFuzzAsync()
        {
            CancellationTokenSource? cts;
            Task? task;
            lock (_fuzzSync)
            {
                cts = _activeFuzzCts;
                task = _activeFuzzTask;
            }

            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }

            if (task != null)
            {
                try
                {
                    await task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }

            return GetSoakFuzzStatus();
        }

        public SoakFuzzProgress GetSoakFuzzStatus()
        {
            lock (_fuzzSync)
            {
                if (_activeFuzzEngine != null && _activeFuzzTask != null && !_activeFuzzTask.IsCompleted)
                {
                    return _activeFuzzEngine.CaptureProgress();
                }

                return _lastFuzzProgress;
            }
        }

        private async Task RunSoakFuzzBackgroundAsync(SoakFuzzEngine engine, CancellationTokenSource cts)
        {
            var runTask = engine.RunAsync(cts.Token);
            try
            {
                while (!runTask.IsCompleted)
                {
                    BroadcastSse("fuzz", engine.CaptureProgress());
                    await Task.WhenAny(runTask, Task.Delay(500)).ConfigureAwait(false);
                }

                var final = await runTask.ConfigureAwait(false);
                lock (_fuzzSync)
                {
                    _lastFuzzProgress = final;
                }
                BroadcastSse("fuzz", final);
            }
            catch (Exception)
            {
                var final = engine.CaptureProgress();
                lock (_fuzzSync)
                {
                    _lastFuzzProgress = final;
                }
                BroadcastSse("fuzz", final);
            }
            finally
            {
                lock (_fuzzSync)
                {
                    if (ReferenceEquals(_activeFuzzCts, cts))
                    {
                        _activeFuzzEngine = null;
                        _activeFuzzCts = null;
                        _activeFuzzTask = null;
                    }
                }

                cts.Dispose();
            }
        }

        public bool TryStartChaos(
            ChaosStartRequest request,
            out ChaosSoakProgress progress,
            out string? conflictError)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            if (request.Rounds < 0)
                throw new ArgumentException("Rounds must be >= 0 (0 = forever).", nameof(request));

            var roundMs = Math.Max(20, request.RoundMs);
            var watchdogMs = Math.Max(200, request.WatchdogMs);
            var profile = FaultProfile.FromName(request.Profile);
            TimeSpan? maxDuration = !string.IsNullOrWhiteSpace(request.Duration)
                ? SoakDurationParser.Parse(request.Duration!)
                : null;

            lock (_chaosSync)
            {
                if (_activeChaosTask != null && !_activeChaosTask.IsCompleted)
                {
                    progress = _activeChaosEngine?.CaptureProgress() ?? _lastChaosProgress;
                    conflictError = "A concurrent chaos job is already running.";
                    return false;
                }

                var engine = new ChaosSoakEngine(new ChaosSoakOptions
                {
                    StartSeed = request.StartSeed,
                    TotalRounds = request.Rounds,
                    RoundDurationMs = roundMs,
                    WatchdogTimeoutMs = watchdogMs,
                    Profile = profile,
                    MaxDuration = maxDuration,
                    StopOnFirstFailure = request.StopOnFirstFailure,
                    OutputDirectory = string.IsNullOrWhiteSpace(request.OutDir) ? null : request.OutDir!.Trim()
                });

                var cts = new CancellationTokenSource();
                _activeChaosEngine = engine;
                _activeChaosCts = cts;
                _activeChaosTask = Task.Run(() => RunChaosBackgroundAsync(engine, cts));
                progress = engine.CaptureProgress();
                conflictError = null;
                return true;
            }
        }

        public async Task<ChaosSoakProgress> StopChaosAsync()
        {
            CancellationTokenSource? cts;
            Task? task;
            lock (_chaosSync)
            {
                cts = _activeChaosCts;
                task = _activeChaosTask;
            }

            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }

            if (task != null)
            {
                try
                {
                    await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }

            return GetChaosStatus();
        }

        public ChaosSoakProgress GetChaosStatus()
        {
            lock (_chaosSync)
            {
                if (_activeChaosEngine != null && _activeChaosTask != null && !_activeChaosTask.IsCompleted)
                {
                    return _activeChaosEngine.CaptureProgress();
                }

                return _lastChaosProgress;
            }
        }

        private async Task RunChaosBackgroundAsync(ChaosSoakEngine engine, CancellationTokenSource cts)
        {
            var runTask = engine.RunAsync(cts.Token);
            try
            {
                while (!runTask.IsCompleted)
                {
                    BroadcastSse("chaos", engine.CaptureProgress());
                    await Task.WhenAny(runTask, Task.Delay(500)).ConfigureAwait(false);
                }

                var final = await runTask.ConfigureAwait(false);
                lock (_chaosSync)
                {
                    _lastChaosProgress = final;
                }
                BroadcastSse("chaos", final);
            }
            catch (Exception)
            {
                var final = engine.CaptureProgress();
                lock (_chaosSync)
                {
                    _lastChaosProgress = final;
                }
                BroadcastSse("chaos", final);
            }
            finally
            {
                lock (_chaosSync)
                {
                    if (ReferenceEquals(_activeChaosCts, cts))
                    {
                        _activeChaosEngine = null;
                        _activeChaosCts = null;
                        _activeChaosTask = null;
                    }
                }

                cts.Dispose();
            }
        }

        public async Task<IReadOnlyList<ScenarioDetailedResult>> RunScenarioAsync(string id, CancellationToken cancellationToken = default)
        {
            if (string.Equals(id, "all", StringComparison.OrdinalIgnoreCase))
            {
                return await RealWorldScenarios.RunAllDetailedAsync().ConfigureAwait(false);
            }

            if (!int.TryParse(id, out var scenarioId) || scenarioId < 1 || scenarioId > 11)
            {
                throw new ArgumentException($"Unknown scenario id '{id}'. Expected 1..11 or all.", nameof(id));
            }

            var detail = await RealWorldScenarios.RunDetailedByIdAsync(scenarioId).ConfigureAwait(false);
            BroadcastSse("state", detail.Snapshot);
            return new[] { detail };
        }

        public IReadOnlyList<BuiltInScriptDto> GetBuiltInScripts()
        {
            var scripts = KioskScenarioCatalog.DiscoverBuiltInScripts();
            var list = new BuiltInScriptDto[scripts.Count];
            for (var i = 0; i < scripts.Count; i++)
            {
                list[i] = new BuiltInScriptDto(scripts[i].Name, scripts[i].Content);
            }

            return list;
        }

        public async Task<ScriptRunResult> RunScriptAsync(ScriptRunRequest request, CancellationToken cancellationToken = default)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(request.Script))
                throw new ArgumentException("Script text must not be empty.", nameof(request));

            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var (result, finalKiosk) = await KioskScriptRunner.RunInteractiveAsync(
                    request.Script,
                    string.IsNullOrWhiteSpace(request.Name) ? "editor.kiosk" : request.Name!.Trim(),
                    onWireFrame: frame => BroadcastSse("wire", frame),
                    onStepCompleted: async snapshot =>
                    {
                        BroadcastSse("state", snapshot);
                        if (request.SlowMo)
                        {
                            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                        }
                    },
                    cancellationToken).ConfigureAwait(false);

                if (finalKiosk != null)
                {
                    if (_kiosk != null)
                    {
                        if (_kiosk.WireTap != null)
                        {
                            _kiosk.WireTap.OnFrame = null;
                        }
                        await _kiosk.DisposeAsync().ConfigureAwait(false);
                    }

                    _kiosk = finalKiosk;
                    _step = finalKiosk.CurrentStep;
                }

                if (result.Snapshot != null)
                {
                    BroadcastSse("state", result.Snapshot);
                }

                return result;
            }
            finally
            {
                _lock.Release();
            }
        }

        public (Guid Id, ChannelReader<string> Reader) SubscribeSse()
        {
            var id = Guid.NewGuid();
            var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(128)
            {
                FullMode = BoundedChannelFullMode.DropOldest
            });
            _subscribers[id] = channel;
            return (id, channel.Reader);
        }

        public void UnsubscribeSse(Guid id)
        {
            if (_subscribers.TryRemove(id, out var channel))
            {
                channel.Writer.TryComplete();
            }
        }

        public static string FormatSseEvent(string eventName, object payload)
        {
            var json = JsonSerializer.Serialize(payload, SseJsonOptions);
            return $"event: {eventName}\ndata: {json}\n\n";
        }

        private async Task<SimulatedKiosk> EnsureInitializedLockedAsync(CancellationToken cancellationToken)
        {
            if (_kiosk != null)
            {
                return _kiosk;
            }

            _kiosk = await CreateKioskAsync(42, FaultProfile.Flaky, cancellationToken).ConfigureAwait(false);
            _step = 0;
            return _kiosk;
        }

        private async Task<SimulatedKiosk> CreateKioskAsync(
            int seed,
            FaultProfile profile,
            CancellationToken cancellationToken)
        {
            var kiosk = new SimulatedKiosk(seed, profile, initialUpperNotes: 100, initialLowerNotes: 100, initialPaperLines: 80);
            var tap = kiosk.EnableWireTap(256);
            tap.OnFrame = frame => BroadcastSse("wire", frame);
            await kiosk.ConnectAllAsync(cancellationToken).ConfigureAwait(false);

            kiosk.Faults.FaultsEnabled = false;
            await kiosk.CoinAcceptor.PollOnceAsync(cancellationToken).ConfigureAwait(false);
            kiosk.Faults.FaultsEnabled = true;
            return kiosk;
        }

        private static async Task<string> PrintRichReceiptAsync(SimulatedKiosk kiosk, int step, CancellationToken cancellationToken)
        {
            if (!kiosk.Printer.IsOpen)
            {
                await kiosk.Printer.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            var status = await kiosk.Printer.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            if (!status.IsReady)
            {
                kiosk.Trace.Add(step, $"PRINTER_NOT_READY out={status.IsPaperOut} near={status.IsPaperNearEnd} cover={status.IsCoverOpen}");
                return $"Printer not ready (out={status.IsPaperOut}, cover={status.IsCoverOpen}).";
            }

            var receipt = new EscPosReceiptBuilder()
                .Initialize()
                .SelectCodePage(EscPosCodePage.Pc866)
                .Align(EscPosAlignment.Center)
                .Bold(true)
                .Line($"ЧЕК ОПЛАТЫ №{step}")
                .Bold(false)
                .Align(EscPosAlignment.Left)
                .Line("SERVICE: SELF-SERVICE KIOSK")
                .Line($"SEED: {kiosk.Faults.Seed}  PROFILE: {kiosk.Faults.Profile.Name}")
                .Line($"DATE: {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}Z")
                .Line("AMOUNT: 20.00")
                .QrCode($"https://example.invalid/receipt/{kiosk.Faults.Seed}/{step}")
                .Feed(2)
                .Cut(EscPosCutMode.Partial)
                .Vkp80PresenterEject()
                .Build();

            await kiosk.Printer.PrintAsync(receipt, cancellationToken).ConfigureAwait(false);
            kiosk.Trace.Add(step, $"PRINTER_OK paper={kiosk.PrinterDeviceSim.PaperLinesRemaining}");
            return $"Receipt #{step} printed. Remaining paper: {kiosk.PrinterDeviceSim.PaperLinesRemaining} lines.";
        }

        private static FaultProfile ResolveProfile(string name, CustomFaultRates? overrides)
        {
            var isCustom = string.Equals(name, "custom", StringComparison.OrdinalIgnoreCase);
            var profile = isCustom ? FaultProfile.Flaky : FaultProfile.FromName(name);
            if (isCustom)
            {
                profile.Name = "Custom";
            }

            if (overrides != null)
            {
                if (overrides.AckDropBeforeExecuteRate.HasValue)
                    profile.AckDropBeforeExecuteRate = Math.Clamp(overrides.AckDropBeforeExecuteRate.Value, 0.0, 1.0);
                if (overrides.AckDropAfterExecuteRate.HasValue)
                    profile.AckDropAfterExecuteRate = Math.Clamp(overrides.AckDropAfterExecuteRate.Value, 0.0, 1.0);
                if (overrides.ResponseTimeoutAfterAckRate.HasValue)
                    profile.ResponseTimeoutAfterAckRate = Math.Clamp(overrides.ResponseTimeoutAfterAckRate.Value, 0.0, 1.0);
                if (overrides.TruncatedFrameRate.HasValue)
                    profile.TruncatedFrameRate = Math.Clamp(overrides.TruncatedFrameRate.Value, 0.0, 1.0);
                if (overrides.CorruptChecksumRate.HasValue)
                    profile.CorruptChecksumRate = Math.Clamp(overrides.CorruptChecksumRate.Value, 0.0, 1.0);
                if (overrides.LeadingNoiseRate.HasValue)
                    profile.LeadingNoiseRate = Math.Clamp(overrides.LeadingNoiseRate.Value, 0.0, 1.0);
                if (overrides.ChunkedReadRate.HasValue)
                    profile.ChunkedReadRate = Math.Clamp(overrides.ChunkedReadRate.Value, 0.0, 1.0);
                if (overrides.PortDisconnectRate.HasValue)
                    profile.PortDisconnectRate = Math.Clamp(overrides.PortDisconnectRate.Value, 0.0, 1.0);
                if (overrides.StallAfterDispenseRate.HasValue)
                    profile.StallAfterDispenseRate = Math.Clamp(overrides.StallAfterDispenseRate.Value, 0.0, 1.0);
            }

            return profile;
        }

        private void BroadcastSse(string eventName, object payload)
        {
            if (_subscribers.IsEmpty)
                return;

            var message = FormatSseEvent(eventName, payload);
            foreach (var pair in _subscribers)
            {
                pair.Value.Writer.TryWrite(message);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopSoakFuzzAsync().ConfigureAwait(false);
            await StopChaosAsync().ConfigureAwait(false);

            foreach (var pair in _subscribers)
            {
                pair.Value.Writer.TryComplete();
            }
            _subscribers.Clear();

            if (_kiosk != null)
            {
                if (_kiosk.WireTap != null)
                {
                    _kiosk.WireTap.OnFrame = null;
                }
                await _kiosk.DisposeAsync().ConfigureAwait(false);
                _kiosk = null;
            }

            _lock.Dispose();
        }
    }
}
