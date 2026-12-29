# KioskHardware.Simulator

Standalone Deterministic Simulation Testing (DST) harness, Spectre.Console TUI, offline Web dashboard, and xUnit suite for `KioskHardware`. It consumes `KioskHardware` strictly through its public API via relative `ProjectReference` links (no `InternalsVisibleTo`).

## Projects

| Project | Description |
| --- | --- |
| `src/KioskHardware.Simulator` | Deterministic fault injector with canonical 9-fault breakdown, zero-allocation `WireTap`, `KioskSnapshot`, 5 stateful hardware simulators, `SimulatedKiosk` invariant checker, `SimulationRunner`, and 5 real-world incident scenarios. |
| `src/KioskHardware.Simulator.Cli` | `Spectre.Console` CLI and interactive live TUI (`fuzz`, `replay`, `scenarios`, `tui`). Automatically degrades cleanly to plain text when stdout is redirected. |
| `src/KioskHardware.Simulator.Web` | Self-contained offline Web dashboard (`wwwroot/index.html`, zero npm/Node/CDN) with Minimal API endpoints and live SSE streaming on `http://127.0.0.1:5055`. |
| `tests/KioskHardware.Simulator.Tests` | xUnit DST suite (200 seeds under `Flaky` and `Harsh`, all-9-fault coverage assertion, negative invariant tests, `WireTap`/`KioskSnapshot` tests, 5 real-world incident replays, and Web `TestServer` integration test). |

## Stateful Hardware Simulators

- **`SimulatedPuloonDispenser`** (`ISerialTransport`): Puloon LCDM-2000 protocol with upper/lower cassettes, reject tray, BCC, ACK/NAK retransmit semantics, `NearEnd`/`BillEnd`, and `PickUpError` (`0x32`).
- **`SimulatedCashCodeValidator`** (`ISerialTransport`): CCNet protocol with CRC-16 (`0x8408`), stack box accounting, escrow accept/return, latched stacked/returned events, and short 6-byte `Identify` injection.
- **`SimulatedCcTalkCoinAcceptor`** (`ISerialTransport`): ccTalk protocol with simple checksum, TX echo + glitch bytes, 5-slot ring buffer, and `255 -> 1` event counter wraparound.
- **`SimulatedAtModem`** (`ISerialTransport`): 3GPP + vendor AT commands (`AT+CSQ`, `AT+CUSD` ASCII/UCS-2, `AT^SIMSWITCH`, `AT^NDISDUP`, `AT^DHCP?`), interleaved URCs, fragmented lines, and USB disconnect simulation including `IOException` during `CloseAsync`.
- **`SimulatedVkp80Printer`** (`IByteTransport`): ESC/POS + Custom VKP80II presenter commands (`GS e 3`/`GS e 2`), `DLE EOT 1..4`, 6-byte `DLE EOT 20` (`[0x10, 0x0F, ...]`) full status, and CP866/CP1251 receipt text decoding for UI preview.

## Checked Invariants

1. **No Double Dispense**: At most 1 dispense frame is transmitted per cashout operation (`0` while cashout is locked), regardless of ACK loss, NAK, timeouts, or disconnects.
2. **Fail-Closed Unknown Cash Position**: Any ambiguous dispense result (`CountersParsed == false`, `NotAcceptableResponse`, `PortIsClosed`, `PickUpError`, or counter mismatch) engages the cashout lock while keeping Cash-In operational.
3. **Conservation of Cash**: `InitialUpper + InitialLower == UpperCassette + LowerCassette + RejectTray + DispensedUpper + DispensedLower` after every step.
4. **Cash-In Accounting and No Deadlock**: Accepted bills match physical stack box contents with zero returned escrow notes credited, and re-entrant `ReturnAsync()` / `DisableBillTypesAsync()` calls inside event handlers never deadlock.
5. **No Stuck Locks / Recovery**: All clients release locks and recover cleanly after disconnects and `IOException` failures.

## CLI and Live TUI

```bash
dotnet run --project src/KioskHardware.Simulator.Cli --no-build -- scenarios
dotnet run --project src/KioskHardware.Simulator.Cli --no-build -- fuzz --seeds 5000 --steps 35 --profile harsh --parallel 4 --out ./fuzz-runs/smoke
dotnet run --project src/KioskHardware.Simulator.Cli --no-build -- fuzz --forever --profile harsh --out ./fuzz-runs/overnight
dotnet run --project src/KioskHardware.Simulator.Cli --no-build -- fuzz --seeds 0 --duration 8h --profile harsh --out ./fuzz-runs/8h
dotnet run --project src/KioskHardware.Simulator.Cli --no-build -- chaos --rounds 50 --round-ms 300 --profile harsh --out ./chaos-runs/run
dotnet run --project src/KioskHardware.Simulator.Cli --no-build -- chaos --forever --round-ms 300 --profile harsh --out ./chaos-runs/overnight
dotnet run --project src/KioskHardware.Simulator.Cli --no-build -- chaos --rounds 0 --duration 5m --profile harsh --out ./chaos-runs/5m
dotnet run --project src/KioskHardware.Simulator.Cli --no-build -- replay --seed 42 --steps 35 --profile harsh
dotnet run --project src/KioskHardware.Simulator.Cli --no-build -- tui --seed 42 --profile flaky
dotnet run --project src/KioskHardware.Simulator.Cli --no-build -- script --all
dotnet run --project src/KioskHardware.Simulator.Cli --no-build -- script scenarios/01-dual-timeout-stall.kiosk
```

Soak fuzz flags: `--seeds <N>` (`0` = forever, no 2000 limit), `--forever`, `--duration <30s|10m|8h>`, `--parallel <N>`, `--out <dir>` (writes atomic `progress.json`, `failures.log`, and `fail_seed_<seed>.txt`), `--stop-on-fail`. Press `Ctrl+C` for graceful shutdown with summary output.

`fuzz` vs `chaos`:
- `fuzz` (`SoakFuzzEngine`) is sequential per seed, 100% deterministic, zero wire delay, and maximizes protocol/fault throughput (~600K ops/s) with exact seed replay.
- `chaos` (`ChaosSoakEngine`) runs 6 real concurrent `Task.Run` workers on one `SimulatedKiosk` with `1..4 ms` wire delay, mid-read `CancellationToken` aborts, physical USB disconnects, `PowerCycle`, a deadlock watchdog, quiet drain verification of all 6 invariants, and `fail_chaos_round_<N>_seed_<S>.txt` dumps including the last 200 wire frames (`--rounds`, `--round-ms`, `--watchdog-ms`, `--duration`, `--forever`, `--profile`, `--start-seed`, `--out`, `--stop-on-fail`).

Interactive keys in `tui`: `Space` (random step), `1` (dual cashout), `2` (cash-in), `3` (coin), `4` (modem USSD), `5` (print receipt), `R` (reset cashout lock), `S` (next seed), `Q` (quit).

## Scenario DSL (`.kiosk`)

Full LLM-ready language specification, exhaustive command/metric tables, log-to-DSL cheat sheet, and prompt template: **[docs/DSL.md](docs/DSL.md)**.

Declarative line-oriented scenario language (`#` comments, no loops/variables/branches) with built-in scripts in `scenarios/`:

- **Lifecycle:** `setup [seed=42] [profile=clean|flaky|harsh] [upper=100] [lower=100] [paper=80]`, `powercycle <target|all>`, `disconnect <target>`, `reconnect <target|all>`, `unlock_cashout`, `sleep <0..5000>`
- **Faults:** `fault <all|puloon|cashcode|cctalk|modem|printer> [ack_drop_before=N%] [ack_drop_after=N%] [timeout_after_ack=N%] [truncated=N%] [corrupt_crc=N%] [noise=N%] [chunked=N%] [disconnect=N%] [stall=N%]`, `fault clear`
- **Puloon:** `dispense upper <n> [expect=ok|locked|error]`, `dispense lower <n> [...]`, `dispense dual <u> <l> [...]`, `puloon status|rom|purge`, `puloon pickup_error|stall on|off`
- **CashCode:** `cashin <amount> [escrow=stack|return]`, `cashcode short_identify on|off`, `cashcode identify`
- **ccTalk:** `coin <channel> [count]`, `cctalk poll`, `cctalk set_counter <0..255>`
- **Modem:** `modem ping`, `modem ussd "<code>"`, `modem sim <0|1>`, `modem signal <rssi>`, `modem data up|down`, `modem usb_unplug`
- **Custom VKP80II:** `print "<text>" [qr="<data>"]`, `printer status`, `printer cover open|close`, `printer jam on|off`, `printer paper <lines>`, `printer eject|retract`
- **Concurrency:** `parallel` ... commands ... `end` (runs commands concurrently via `Task.WhenAll`, checked by Invariant 6 `NoWireInterleaving`)
- **Assertions:** `assert <metric> <==|!=|>|>=|<|<=|contains> <value>` (`locked`, `last_status`, `last_ok`, `invariants`, `wire_interleaving`, `upper_notes`, `lower_notes`, `reject_notes`, `dispensed_upper`, `dispensed_lower`, `dispense_frames`, `cashin_bills`, `cashin_amount`, `cashin_returned`, `coins_count`, `cctalk_counter`, `modem_sim`, `modem_rssi`, `modem_registered`, `modem_data`, `last_ussd`, `printer_paper`, `printer_status`, `printer_jobs`, `printer_presenter`, `last_receipt`)

## Web HTML Dashboard

```bash
dotnet run --project src/KioskHardware.Simulator.Web
```

Open `http://127.0.0.1:5055` (override with `--urls http://127.0.0.1:5060`). Features:

- 5 live hardware cards with SSE updates (including monospace VKP80II thermal receipt preview).
- Manual device action buttons and 11 real-world and concurrency scenarios (normal or slow-mo replay).
- Chaos / Fault Injection panel (`Clean` / `Flaky` / `Harsh` presets, 9 probability sliders, and batch DST fuzz runner with 9-fault breakdown).
- Built-in `.kiosk` DSL Scenario Script editor and step-by-step runner (`GET /api/scripts`, `POST /api/script/run`).
- Live Wire Inspector (`TX` / `RX` / `FAULT` hex frames with `ACK`/`NAK` highlighting and device filter).

API endpoints: `GET /api/state`, `POST /api/reset`, `POST /api/step`, `POST /api/action/{name}`, `POST /api/fuzz`, `POST /api/fuzz/start`, `POST /api/fuzz/stop`, `GET /api/fuzz/status`, `POST /api/chaos/start`, `POST /api/chaos/stop`, `GET /api/chaos/status`, `POST /api/scenarios/{id}`, `GET /api/scripts`, `POST /api/script/run`, `GET /api/events` (SSE).

## Build and Test

```bash
dotnet restore KioskHardware.Simulator.sln
dotnet build KioskHardware.Simulator.sln --no-restore -warnaserror
dotnet test tests/KioskHardware.Simulator.Tests/KioskHardware.Simulator.Tests.csproj --no-build --no-restore
```

## License

MIT — see [LICENSE](LICENSE).
