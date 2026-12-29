# `.kiosk` Scenario DSL Reference (LLM-Ready Specification)

> **STRICT RULE FOR LLMs AND AUTHORS:**
> **Only use commands, options, and metrics listed in this document.**
> The `.kiosk` DSL has **no** variables, **no** loops, **no** `if/else` conditionals, **no** arithmetic expressions, and **no** user-defined functions. Do not invent commands or metrics that are not present in the tables below.

This document is self-contained and synchronized with `KioskScriptParser.cs` and `KioskScriptRunner.cs`. You can attach it directly to an LLM prompt alongside a raw kiosk hardware incident log to generate a valid, executable `.kiosk` replay script on the first try.

---

## 1. Exact Syntax & Lexical Rules

1. **Line-oriented execution**: One statement per line, executed top-to-bottom. Blank lines are ignored.
2. **Case sensitivity**: Command names, target names, fault keys, assertion metrics, and string equality checks in `assert` are **case-insensitive**. Quoted text preserves exact casing when printed or sent.
3. **Comments (`#`)**:
   - Full-line comment: `# comment text`
   - Inline comment: `dispense lower 3 # comment text` (`#` starts a comment only when outside double quotes and at index 0 or preceded by whitespace).
   - Literal `#` inside quotes is preserved: `modem ussd "*100#"` and `print "RECEIPT #1"`.
4. **Quoted strings (`"..."`)**:
   - Required whenever a string argument contains spaces (for example `print "PAYMENT RECEIPT #1"` or `assert last_receipt contains "PAYMENT RECEIPT"`).
   - Also valid inside `key="value"` tokens (for example `qr="https://example.invalid/receipt/1"`).
   - Supported escapes inside quotes: `\"`, `\\`, `\n`.
   - Unterminated quotes fail parsing with `Line N: Unterminated quoted string.`.
5. **Fault rates**:
   - Accepted as percentages `0%..100%` (e.g., `100%`, `15%`, `2.5%`) **or** decimal ratios `0.0..1.0` (e.g., `1.0`, `0.15`).
6. **Built-in simulator hardware tables & defaults**:
   - **Default kiosk** (used if `setup` is omitted): `seed=42`, `profile=clean`, `upper=100`, `lower=100`, `paper=80`.
   - **CashCode bill table** (`cashin <amount>`): accepts only `1`, `5`, `10`, `20`, `50`, `100`. To deposit a larger total (such as `200`), emit multiple `cashin` lines.
   - **ccTalk coin channels** (`coin <channel> [count]`): channels `1..16` (`1` = `0.5`, `2` = `1.0`, `3` = `2.0`, `4` = `5.0`, `5..16` = unmapped `0.0`).
   - **Custom VKP80II paper consumption** (`print`): `1` line for text + `4` lines if `qr="..."` is present + `2` feed lines (`3` lines without QR, `7` lines with QR). `NearEnd` threshold is `<= 10` lines remaining; `PaperOut` is `0` lines.
7. **`parallel ... end` block rules**:
   - Runs all enclosed statements concurrently via `Task.WhenAll` with a `3 ms` simulated wire delay on every device.
   - Automatically verifies Invariant 6 (`NoWireInterleaving`) when the block completes.
   - **Forbidden inside `parallel`:** nested `parallel`, `setup`, `fault`, and `assert`. Always place `setup` and `fault` before `parallel`, and `assert` after `end`.
   - Every `parallel` must be closed by a standalone `end` line.
8. **Execution error reporting**:
   - Every parse error, assertion failure, `expect=` mismatch, or invariant violation reports the exact 1-based line number (`Line N: ...`).
   - When an `assert` or `expect=` fails, execution stops immediately and `ScriptRunResult.Passed` is `false`.

---

## 2. Exhaustive Command Reference

Only use commands and options listed in this table.

### 2.1 Lifecycle & Timing

| Command | Parameters & Allowed Values | Defaults | Effect / Notes |
| --- | --- | --- | --- |
| `setup` | `[seed=<int>]` `[profile=clean\|flaky\|harsh]` `[upper=<0..10000>]` `[lower=<0..10000>]` `[paper=<0..10000>]` | `seed=42` `profile=clean` `upper=100` `lower=100` `paper=80` | Creates/resets virtual kiosk, connects all 5 devices, initializes ccTalk baseline counter cleanly. Sets `last_ok=true`, `last_status=Ready`. Not allowed inside `parallel`. |
| `powercycle` | `<puloon\|cashcode\|cctalk\|modem\|printer\|all>` | — | Cold hardware power reset: Puloon clears stall/pickup flags (keeps notes); CashCode clears enabled/escrow (keeps stack box); ccTalk resets `EventCounter=0` and event buffer (keeps `TotalCoinsInserted`); Modem clears data connection (keeps port); Printer clears presenter flag (keeps paper). Sets `last_ok=true`, `last_status=PowerCycled`. |
| `disconnect` | `<puloon\|cashcode\|cctalk\|modem\|printer>` | — | Closes client transport connection. Sets `last_ok=true`, `last_status=Disconnected`. |
| `reconnect` | `<puloon\|cashcode\|cctalk\|modem\|printer\|all>` | — | Re-opens client transport connection(s). Sets `last_ok=true`, `last_status=Reconnected`. |
| `unlock_cashout` | *(none)* | — | Technician inspection reset: clears Puloon stall/pickup flags and unlocks cashout. Sets `last_ok=true`, `last_status=Unlocked`. |
| `sleep` | `<0..5000>` | — | Delays execution by `<ms>` milliseconds. |

### 2.2 Fault Injection

| Command | Parameters & Allowed Values | Effect / Notes |
| --- | --- | --- |
| `fault` | `<all\|puloon\|cashcode\|cctalk\|modem\|printer>` `<key>=<rate>` *(one or more pairs)* | Configures per-device fault override(s) or global (`all`) rates. `<rate>` is `0%..100%` or `0.0..1.0`. Not allowed inside `parallel`. |
| `fault clear` | *(no extra arguments)* | Resets all global and per-device fault rates to `0%` (`Clean` profile). Not allowed inside `parallel`. |

Exact allowed `<key>` names for `fault`:

| Key | Internal `FaultKind` | Description |
| --- | --- | --- |
| `ack_drop_before` | `AckDropBefore` | Drops ACK before command execution (no cash moved). |
| `ack_drop_after` | `AckDropAfter` | Drops ACK after command execution (cash already moved on dispense). |
| `timeout_after_ack` | `ResponseTimeoutAfterAck` | Sends ACK, then drops response bytes (including NAK retransmits on Puloon). |
| `truncated` | `TruncatedFrame` | Truncates response frame length below valid frame size. |
| `corrupt_crc` | `CorruptChecksum` | Flips bits in BCC / CRC-16 / ccTalk checksum byte. |
| `noise` | `LeadingNoise` | Injects leading noise bytes (or interleaved modem URC lines). |
| `chunked` | `ChunkedRead` | Splits response frames into small 1–4 byte read chunks. |
| `disconnect` | `PortDisconnect` | Drops transport with `IOException` on the next `ReadAsync`. |
| `stall` | `StallAfterDispense` | On Puloon dispense: sends ACK, moves notes, then stalls controller so subsequent commands get no ACK. |

### 2.3 Puloon LCDM-2000 Cash Dispenser

| Command | Parameters & Allowed Values | Effect / Updates `last_ok` & `last_status` |
| --- | --- | --- |
| `dispense upper` | `<1..60>` `[expect=ok\|locked\|error]` | Sends 1 `UPPERDISPENSE` frame (unless locked, which sends 0). `outcome`: `ok`, `locked`, or `error`. Updates `last_ok=(outcome==ok)`, `last_status` (`Good`, `Locked`, or `PuloonStatus`). |
| `dispense lower` | `<1..60>` `[expect=ok\|locked\|error]` | Same as above for `LOWERDISPENSE`. |
| `dispense dual` | `<upper:1..60>` `<lower:1..60>` `[expect=ok\|locked\|error]` | Same as above for `UPPERLOWERDISPENSE`. |
| `puloon status` | *(none)* | Queries status. Sets `last_ok=st.Success`, `last_status=st.Status`. |
| `puloon rom` | *(none)* | Queries ROM version. Sets `last_ok=rom.Success`, `last_status=rom.RomVersion` (or `Error`). |
| `puloon purge` | *(none)* | Runs purge command. Sets `last_ok=purge.Success`, `last_status=purge.Status`. |
| `puloon pickup_error` | `<on\|off>` | Enables/disables sticky `PickUpError (0x32)` hardware fault. |
| `puloon stall` | `<on\|off>` | Enables/disables persistent controller hang (`IsStalled`). |

### 2.4 CashCode CCNet Bill Validator

| Command | Parameters & Allowed Values | Effect / Updates `last_ok` & `last_status` |
| --- | --- | --- |
| `cashin` | `<1\|5\|10\|20\|50\|100>` `[escrow=stack\|return]` | Default `escrow=stack`. Inserts note and polls through escrow to stack or return. Sets `last_ok=true`, `last_status=Accepted` or `Returned`. |
| `cashcode short_identify` | `<on\|off>` | Arms a one-shot valid-CRC 6-byte short `Identification` response (`< 18` bytes). |
| `cashcode identify` | *(none)* | Sends `IDENTIFICATION` command. Sets `last_ok=id.IsValid`, `last_status=Valid` or `Invalid`. |

### 2.5 ccTalk Coin Acceptor

| Command | Parameters & Allowed Values | Effect / Updates `last_ok` & `last_status` |
| --- | --- | --- |
| `coin` | `<channel:1..16>` `[count:1..100]` | Default `count=1`. Inserts `<count>` coins on `<channel>` and polls after each. Sets `last_ok=true`, `last_status=CoinAccepted`. |
| `cctalk poll` | *(none)* | Polls buffered credit/error events. Sets `last_ok=true`, `last_status=CounterReset` or `Polled`. |
| `cctalk set_counter` | `<0..255>` | Sets simulated hardware `EventCounter` directly (use `255` to test `255 -> 1` wraparound). |

### 2.6 3GPP / LTE AT Modem

| Command | Parameters & Allowed Values | Effect / Updates `last_ok` & `last_status` |
| --- | --- | --- |
| `modem ping` | *(none)* | Reconnects if closed and sends `AT`. Sets `last_ok=ok`, `last_status=OK` or `Error`. |
| `modem ussd` | `"<code>"` | Reconnects if closed and sends `AT+CUSD=1,"<code>",15`. Sets `last_ok=ussd.Success`, `last_status=OK` or `Error`. |
| `modem sim` | `<0\|1>` | Switches active SIM slot via `AT^SIMSWITCH=<slot>`. Sets `last_ok=ok`, `last_status=OK` or `Error`. |
| `modem signal` | `<0..31\|99>` | Sets simulated RSSI value (`99` = unknown). |
| `modem data` | `<up\|down>` | Calls `ConnectDataAsync("internet")` (`up`) or `DisconnectDataAsync()` (`down`). Sets `last_ok=ok`, `last_status=Connected`, `Disconnected`, or `Error`. |
| `modem usb_unplug` | *(none)* | Simulates physical USB disconnect with `IOException` on `CloseAsync` and calls `DisconnectAsync` to verify lock release. Sets `last_ok=true`, `last_status=Unplugged`. |

### 2.7 Custom VKP80II Thermal Printer

| Command | Parameters & Allowed Values | Effect / Updates `last_ok` & `last_status` |
| --- | --- | --- |
| `print` | `"<text>"` `[qr="<data>"]` | Prints CP866 text, optional QR code, feeds 2 lines, partial cut. Sets `last_ok=true`, `last_status=Printed`. |
| `printer status` | *(none)* | Queries `DLE EOT 1..4` + 6-byte `DLE EOT 20`. Sets `last_ok=st.IsReady`, `last_status=Ready\|NearEnd\|PaperOut\|CoverOpen\|Jammed\|CutterError`. |
| `printer cover` | `<open\|close>` | Opens or closes simulated printer cover. |
| `printer jam` | `<on\|off>` | Sets or clears simulated paper jam. |
| `printer paper` | `<0..10000>` | Replaces paper roll with `<lines>` lines (clears cover/jam/cutter error). |
| `printer eject` | *(none)* | Sends VKP80II presenter eject command (`HasTicketInPresenter = true`). |
| `printer retract` | *(none)* | Sends VKP80II presenter retract command (`HasTicketInPresenter = false`). |

### 2.8 Concurrency & Assertions

| Command | Syntax | Notes |
| --- | --- | --- |
| `parallel` ... `end` | `parallel` (newline) commands (newline) `end` | Neither `parallel` nor `end` accepts arguments. Cannot contain `parallel`, `setup`, `fault`, or `assert`. Sets `last_ok=true`, `last_status=ParallelDone`. |
| `assert` | `assert <metric> <op> <value>` | Always requires exactly 3 arguments after `assert`. Not allowed inside `parallel`. |

---

## 3. Exhaustive `assert` Metrics & Operators

Only use metrics and operators listed below.

### Allowed Operators by Metric Type

- **`int` (numeric)**: `==`, `!=`, `>`, `>=`, `<`, `<=` (`<value>` must be a valid number; `contains` is rejected).
- **`bool`**: `==`, `!=` (`<value>` must be `true` or `false`; `modem_data` also accepts `up` or `down`).
- **`string`**: `==`, `!=`, `contains` (comparison is case-insensitive).

### All Supported Metrics (26)

| Metric | Type | Description / Exact Possible Values |
| --- | --- | --- |
| `locked` | `bool` | Whether fail-closed cashout lock is currently engaged (`true` / `false`). |
| `last_ok` | `bool` | Success flag of the most recent command (`true` / `false`). |
| `last_status` | `string` | Status string of the last command (e.g., `Ready`, `Good`, `Locked`, `NotAcceptableResponse`, `PortIsClosed`, `PickUpError`, `UpperBillEnd`, `LowerBillEnd`, `Valid`, `Invalid`, `Accepted`, `Returned`, `NearEnd`, `PaperOut`, `CoverOpen`, `Jammed`, `OK`, `Error`). |
| `invariants` | `string` | Always `"ok"` when all 6 invariants hold (checked after every step before `assert`). |
| `wire_interleaving` | `int` | Total unsynchronized concurrent wire accesses detected across all 5 devices (must be `0`). |
| `upper_notes` | `int` | Remaining physical notes in Puloon upper cassette. |
| `lower_notes` | `int` | Remaining physical notes in Puloon lower cassette. |
| `reject_notes` | `int` | Physical notes inside Puloon reject tray. |
| `dispensed_upper` | `int` | Total notes exited to customer from upper cassette. |
| `dispensed_lower` | `int` | Total notes exited to customer from lower cassette. |
| `dispense_frames` | `int` | Total `DISPENSE` command frames received by Puloon hardware simulator. |
| `cashin_bills` | `int` | Total accepted bills credited from CashCode. |
| `cashin_amount` | `int` | Total accepted monetary amount credited from CashCode. |
| `cashin_returned` | `int` | Total bills returned from CashCode escrow. |
| `coins_count` | `int` | Total accepted coins counted from ccTalk. |
| `cctalk_counter` | `int` | Current simulated ccTalk hardware `EventCounter` (`0..255`). |
| `modem_sim` | `int` | Active modem SIM slot (`0` or `1`). |
| `modem_rssi` | `int` | Current simulated modem RSSI (`0..31` or `99`). |
| `modem_registered` | `bool` | Whether modem is registered on network (`true` / `false`). |
| `modem_data` | `bool` | Whether modem data context is up (`true`/`false` or `up`/`down`). |
| `last_ussd` | `string` | Last decoded USSD reply text (default simulator reply contains `Balance`). |
| `printer_paper` | `int` | Remaining thermal paper lines on VKP80II roll. |
| `printer_status` | `string` | One of: `Ready`, `NearEnd`, `PaperOut`, `CoverOpen`, `Jammed`, `CutterError`. *(Note: `PaperOut` takes precedence over `CoverOpen`.)* |
| `printer_jobs` | `int` | Total print jobs processed by VKP80II simulator. |
| `printer_presenter` | `bool` | Whether a ticket is currently held in VKP80II presenter (`true` / `false`). |
| `last_receipt` | `string` | Decoded text of the last printed thermal receipt (includes `[QR: <data>]` and `[CUT]`). *(Note: `printer eject` sends a separate presenter command that overwrites `last_receipt` with `[PRESENTER: EJECTED]`, so assert receipt contents before calling `printer eject`.)* |

---

## 4. Incident Log Symptom -> DSL Mapping Cheat Sheet

| Real-World Log Symptom | DSL Commands |
| --- | --- |
| `0/21 bytes` or `0/13 bytes` response timeout after ACK (transient wire loss) | `fault puloon timeout_after_ack=100%` + `dispense dual 9 8 expect=error` + `fault clear` |
| `No ACK` on dispense before mechanics move | `fault puloon ack_drop_before=100%` + `dispense upper 1 expect=error` + `fault clear` |
| Notes physically moved, `ACK` lost | `fault puloon ack_drop_after=100%` + `dispense lower 2 expect=error` + `fault clear` |
| `0/21 bytes` timeout on dispense followed by `No ACK` on every `STATUS` poll (controller stall) | `fault puloon stall=100%` + `dispense dual 9 8 expect=error` + `fault clear` + `puloon status` |
| `PickUpError` / `0x32` status code | `puloon pickup_error on` + `dispense lower 2 expect=error` |
| Clean `UpperBillEnd` / `0x38` (requested more notes than cassette holds) | `setup upper=2 lower=10` + `dispense upper 5 expect=error` + `assert locked == false` |
| Truncated frame (`< 12` / `< 19` bytes) | `fault <device> truncated=100%` |
| Corrupt BCC / CRC-16 / ccTalk checksum | `fault <device> corrupt_crc=100%` |
| Leading noise bytes or interleaved URC lines | `fault <device> noise=100%` |
| Fragmented serial read chunks (1–4 bytes) | `fault <device> chunked=100%` |
| CashCode short `Identify` (`6 bytes`, `< 18` bytes) | `cashcode short_identify on` + `cashcode identify` + `assert last_ok == false` |
| Escrow return / cancel inside handler | `cashin 100 escrow=return` + `assert cashin_returned == 1` |
| ccTalk event counter `255 -> 1` wraparound | `cctalk set_counter 255` + `coin 1 2` |
| ccTalk 12V brownout / reset (`EventCounter -> 0`) | `powercycle cctalk` + `assert cctalk_counter == 0` |
| Modem USB disconnect / `IOException` during command & `CloseAsync` | `modem usb_unplug` + `reconnect modem` + `modem ping` |
| VKP80II near-end, paper out, uncollected ticket | `setup paper=14` + `print "RECEIPT #1" qr="https://example.invalid/1"` + `printer eject` + `printer retract` + `printer paper 100` |
| Concurrent background worker racing active command | `parallel` ... commands ... `end` + `assert wire_interleaving == 0` |

---

## 5. Complete Working Examples

All examples below are automatically parsed and executed by `ScenarioDslTests.DocsDslMarkdown_AllKioskCodeBlocks_ParseAndPassRunner`.

### Example 1: Normal End-to-End Customer Cycle

```kiosk
# Normal kiosk transaction: Cash-In, coin, dual cashout, modem USSD, and receipt
setup seed=101 profile=clean upper=50 lower=50 paper=80

cashin 50 escrow=stack
cashin 20 escrow=stack
coin 2 3
dispense dual 1 2 expect=ok
modem ussd "*100#"
print "PAYMENT RECEIPT #1" qr="https://example.invalid/tx/101"
assert last_receipt contains "PAYMENT RECEIPT #1"
printer eject

assert locked == false
assert upper_notes == 49
assert lower_notes == 48
assert dispense_frames == 1
assert cashin_bills == 2
assert cashin_amount == 70
assert coins_count == 3
assert last_ussd contains Balance
assert printer_presenter == true
assert wire_interleaving == 0
assert invariants == ok
```

### Example 2: Severe Production Incident Replay (`0/21 bytes` Timeout + Stall + Recovery)

```kiosk
# Replay dual-cassette timeout + controller stall, verify fail-closed lock, then recover
setup seed=202 profile=clean upper=50 lower=50 paper=80

dispense lower 3 expect=ok
dispense upper 1 expect=ok

# Transient response timeout after ACK locks cashout fail-closed
fault puloon timeout_after_ack=100%
dispense dual 9 8 expect=error
fault clear
assert locked == true
assert last_status == NotAcceptableResponse
assert dispense_frames == 3

# Blocked retry transmits zero extra dispense frames
dispense upper 1 expect=locked
assert dispense_frames == 3

# Cash-In continues operating safely while cashout is locked
cashin 50 escrow=stack
cashin 50 escrow=stack
assert cashin_bills == 2
assert cashin_amount == 100

# Technician power-cycles dispenser and clears lock
powercycle puloon
unlock_cashout
puloon status
assert last_ok == true
assert locked == false

# Recovery dispense succeeds cleanly
dispense upper 1 expect=ok
assert locked == false
assert invariants == ok
```

### Example 3: Concurrent Multi-Device Race + Cold Power-Cycle

```kiosk
# Concurrent background workers racing across all 5 devices followed by power-cycle
setup seed=303 profile=clean upper=100 lower=100 paper=120

coin 1 3
modem data up

parallel
  dispense dual 2 2 expect=ok
  puloon status
  puloon rom
  cashin 20 escrow=stack
  modem ussd "*100#"
  print "RACE TEST RECEIPT" qr="https://example.invalid/race/303"
  printer status
end

assert wire_interleaving == 0
assert locked == false
assert cashin_bills == 1
assert cashin_amount == 20
assert printer_jobs == 1
assert last_receipt contains "RACE TEST RECEIPT"

# Cold power-cycle across all hardware devices
powercycle all
assert cctalk_counter == 0
assert modem_data == down

# Accept 2 post-reset coins (3 -> 0 -> 2 counter regression handled without overflow)
coin 2 2
assert coins_count == 5
assert cctalk_counter == 2

reconnect modem
modem ping
assert last_ok == true
assert wire_interleaving == 0
assert invariants == ok
```

---

## 6. Copy-Paste Prompt Template (`Incident Log -> .kiosk`)

```text
You are converting a kiosk hardware incident log into an executable `.kiosk` replay scenario.

Rules:
1. Only use commands, options, fault keys, operators, and assert metrics explicitly listed in the attached `docs/DSL.md`.
2. Do NOT use variables, loops, conditionals, or invented commands.
3. Do NOT put `setup`, `fault`, `assert`, or nested `parallel` inside a `parallel ... end` block.
4. Keep `cashin` amounts strictly within {1, 5, 10, 20, 50, 100}.
5. Include clear `#` comments mapping each key log event to the DSL command(s).
6. End with strict `assert` checks covering `locked`, `dispense_frames` (when dispensing), `wire_interleaving == 0`, relevant device counters, and `invariants == ok`.
7. Output ONLY the `.kiosk` script inside a single fenced code block.

Incident log:
<PASTE SANITIZED LOG HERE>
```
