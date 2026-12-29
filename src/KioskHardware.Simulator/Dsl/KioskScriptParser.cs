using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using KioskHardware.Simulator.Faults;

namespace KioskHardware.Simulator.Dsl
{
    public static class KioskScriptParser
    {
        private static readonly HashSet<string> PowerCycleTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "puloon", "cashcode", "cctalk", "modem", "printer", "all"
        };

        private static readonly HashSet<string> DisconnectTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "puloon", "cashcode", "cctalk", "modem", "printer"
        };

        private static readonly HashSet<string> ReconnectTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "puloon", "cashcode", "cctalk", "modem", "printer", "all"
        };

        private static readonly HashSet<string> FaultTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "all", "puloon", "cashcode", "cctalk", "modem", "printer"
        };

        private static readonly HashSet<string> NumericMetrics = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "wire_interleaving",
            "upper_notes", "lower_notes", "reject_notes", "dispensed_upper", "dispensed_lower", "dispense_frames",
            "cashin_bills", "cashin_amount", "cashin_returned",
            "coins_count", "cctalk_counter",
            "modem_sim", "modem_rssi",
            "printer_paper", "printer_jobs"
        };

        private static readonly HashSet<string> BoolMetrics = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "locked", "last_ok", "modem_registered", "modem_data", "printer_presenter"
        };

        private static readonly HashSet<string> StringMetrics = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "last_status", "invariants", "last_ussd", "printer_status", "last_receipt"
        };

        private static readonly HashSet<string> AssertOperators = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "==", "!=", ">", ">=", "<", "<=", "contains"
        };

        public static KioskScript Parse(string scriptText, string scriptName = "inline.kiosk")
        {
            if (scriptText == null)
                throw new ArgumentNullException(nameof(scriptText));

            var lines = scriptText.Split('\n');
            var statements = new List<KioskScriptStatement>();
            List<KioskScriptStatement>? parallelCommands = null;
            var parallelStartLine = 0;
            var parallelStartRaw = string.Empty;

            for (var i = 0; i < lines.Length; i++)
            {
                var lineNumber = i + 1;
                var raw = lines[i].TrimEnd('\r');
                var tokens = Tokenize(raw, lineNumber);
                if (tokens.Count == 0)
                    continue;

                var head = tokens[0].ToLowerInvariant();
                if (head == "end")
                {
                    if (tokens.Count != 1)
                        throw new KioskScriptParseException(lineNumber, "'end' does not accept arguments.");
                    if (parallelCommands == null)
                        throw new KioskScriptParseException(lineNumber, "Unexpected 'end' without matching 'parallel'.");

                    statements.Add(new ParallelBlockStatement(parallelStartLine, parallelStartRaw, parallelCommands));
                    parallelCommands = null;
                    continue;
                }

                if (head == "parallel")
                {
                    if (tokens.Count != 1)
                        throw new KioskScriptParseException(lineNumber, "'parallel' does not accept arguments.");
                    if (parallelCommands != null)
                        throw new KioskScriptParseException(lineNumber, "Nested 'parallel' blocks are not allowed.");

                    parallelCommands = new List<KioskScriptStatement>();
                    parallelStartLine = lineNumber;
                    parallelStartRaw = raw.Trim();
                    continue;
                }

                var stmt = ParseStatement(tokens, lineNumber, raw.Trim());

                if (parallelCommands != null)
                {
                    if (stmt is SetupStatement)
                        throw new KioskScriptParseException(lineNumber, "'setup' is not allowed inside a 'parallel' block.");
                    if (stmt is AssertStatement)
                        throw new KioskScriptParseException(lineNumber, "'assert' is not allowed inside a 'parallel' block.");
                    if (stmt is FaultConfigureStatement || stmt is FaultClearStatement)
                        throw new KioskScriptParseException(lineNumber, "'fault' configuration is not allowed inside a 'parallel' block.");

                    parallelCommands.Add(stmt);
                }
                else
                {
                    statements.Add(stmt);
                }
            }

            if (parallelCommands != null)
            {
                throw new KioskScriptParseException(parallelStartLine, "Unclosed 'parallel' block (missing 'end').");
            }

            return new KioskScript(scriptName, statements);
        }

        private static KioskScriptStatement ParseStatement(List<string> tokens, int line, string raw)
        {
            var head = tokens[0].ToLowerInvariant();
            return head switch
            {
                "setup" => ParseSetup(tokens, line, raw),
                "powercycle" => ParseTargetStatement(tokens, line, raw, PowerCycleTargets, t => new PowerCycleStatement(line, raw, t)),
                "disconnect" => ParseTargetStatement(tokens, line, raw, DisconnectTargets, t => new DisconnectStatement(line, raw, t)),
                "reconnect" => ParseTargetStatement(tokens, line, raw, ReconnectTargets, t => new ReconnectStatement(line, raw, t)),
                "unlock_cashout" => RequireExactCount(tokens, 1, line, () => new UnlockCashoutStatement(line, raw)),
                "sleep" => ParseSleep(tokens, line, raw),
                "fault" => ParseFault(tokens, line, raw),
                "dispense" => ParseDispense(tokens, line, raw),
                "puloon" => ParsePuloon(tokens, line, raw),
                "cashin" => ParseCashIn(tokens, line, raw),
                "cashcode" => ParseCashCode(tokens, line, raw),
                "coin" => ParseCoin(tokens, line, raw),
                "cctalk" => ParseCcTalk(tokens, line, raw),
                "modem" => ParseModem(tokens, line, raw),
                "print" => ParsePrint(tokens, line, raw),
                "printer" => ParsePrinter(tokens, line, raw),
                "assert" => ParseAssert(tokens, line, raw),
                _ => throw new KioskScriptParseException(line, $"Unknown command '{tokens[0]}'.")
            };
        }

        private static SetupStatement ParseSetup(List<string> tokens, int line, string raw)
        {
            var seed = 42;
            var profile = "clean";
            var upper = 100;
            var lower = 100;
            var paper = 80;

            for (var i = 1; i < tokens.Count; i++)
            {
                var (key, value) = SplitKeyValue(tokens[i], line);
                switch (key.ToLowerInvariant())
                {
                    case "seed":
                        seed = ParseInt(value, line, "seed");
                        break;
                    case "profile":
                        var p = value.ToLowerInvariant();
                        if (p != "clean" && p != "flaky" && p != "harsh")
                            throw new KioskScriptParseException(line, $"Invalid profile '{value}'. Expected clean, flaky, or harsh.");
                        profile = p;
                        break;
                    case "upper":
                        upper = ParseInt(value, line, "upper", 0, 10000);
                        break;
                    case "lower":
                        lower = ParseInt(value, line, "lower", 0, 10000);
                        break;
                    case "paper":
                        paper = ParseInt(value, line, "paper", 0, 10000);
                        break;
                    default:
                        throw new KioskScriptParseException(line, $"Unknown setup option '{key}'.");
                }
            }

            return new SetupStatement(line, raw, seed, profile, upper, lower, paper);
        }

        private static KioskScriptStatement ParseTargetStatement(
            List<string> tokens,
            int line,
            string raw,
            HashSet<string> allowed,
            Func<string, KioskScriptStatement> factory)
        {
            if (tokens.Count != 2)
                throw new KioskScriptParseException(line, $"'{tokens[0]}' expects exactly 1 target argument.");

            var target = tokens[1].ToLowerInvariant();
            if (!allowed.Contains(target))
                throw new KioskScriptParseException(line, $"Invalid target '{tokens[1]}' for '{tokens[0]}'.");

            return factory(target);
        }

        private static SleepStatement ParseSleep(List<string> tokens, int line, string raw)
        {
            if (tokens.Count != 2)
                throw new KioskScriptParseException(line, "'sleep' expects milliseconds argument (0..5000).");

            var ms = ParseInt(tokens[1], line, "sleep", 0, 5000);
            return new SleepStatement(line, raw, ms);
        }

        private static KioskScriptStatement ParseFault(List<string> tokens, int line, string raw)
        {
            if (tokens.Count < 2)
                throw new KioskScriptParseException(line, "'fault' requires 'clear' or a target device.");

            if (string.Equals(tokens[1], "clear", StringComparison.OrdinalIgnoreCase))
            {
                if (tokens.Count != 2)
                    throw new KioskScriptParseException(line, "'fault clear' does not accept extra arguments.");
                return new FaultClearStatement(line, raw);
            }

            var target = tokens[1].ToLowerInvariant();
            if (!FaultTargets.Contains(target))
                throw new KioskScriptParseException(line, $"Invalid fault target '{tokens[1]}'. Expected all, puloon, cashcode, cctalk, modem, or printer.");

            if (tokens.Count < 3)
                throw new KioskScriptParseException(line, "'fault' requires at least one rate=N% parameter.");

            var rates = new List<(FaultKind Kind, double Rate)>();
            for (var i = 2; i < tokens.Count; i++)
            {
                var (key, value) = SplitKeyValue(tokens[i], line);
                var kind = key.ToLowerInvariant() switch
                {
                    "ack_drop_before" => FaultKind.AckDropBefore,
                    "ack_drop_after" => FaultKind.AckDropAfter,
                    "timeout_after_ack" => FaultKind.ResponseTimeoutAfterAck,
                    "truncated" => FaultKind.TruncatedFrame,
                    "corrupt_crc" => FaultKind.CorruptChecksum,
                    "noise" => FaultKind.LeadingNoise,
                    "chunked" => FaultKind.ChunkedRead,
                    "disconnect" => FaultKind.PortDisconnect,
                    "stall" => FaultKind.StallAfterDispense,
                    _ => throw new KioskScriptParseException(line, $"Unknown fault parameter '{key}'.")
                };

                var rate = ParseRate(value, line, key);
                rates.Add((kind, rate));
            }

            return new FaultConfigureStatement(line, raw, target, rates);
        }

        private static DispenseStatement ParseDispense(List<string> tokens, int line, string raw)
        {
            if (tokens.Count < 3)
                throw new KioskScriptParseException(line, "'dispense' requires mode (upper|lower|dual) and count(s).");

            var mode = tokens[1].ToLowerInvariant();
            var upper = 0;
            var lower = 0;
            var nextIdx = 2;

            if (mode == "upper")
            {
                upper = ParseInt(tokens[2], line, "count", 1, 60);
                nextIdx = 3;
            }
            else if (mode == "lower")
            {
                lower = ParseInt(tokens[2], line, "count", 1, 60);
                nextIdx = 3;
            }
            else if (mode == "dual")
            {
                if (tokens.Count < 4)
                    throw new KioskScriptParseException(line, "'dispense dual' requires upper and lower counts.");
                upper = ParseInt(tokens[2], line, "upper", 1, 60);
                lower = ParseInt(tokens[3], line, "lower", 1, 60);
                nextIdx = 4;
            }
            else
            {
                throw new KioskScriptParseException(line, $"Invalid dispense mode '{tokens[1]}'. Expected upper, lower, or dual.");
            }

            string? expected = null;
            for (var i = nextIdx; i < tokens.Count; i++)
            {
                var (key, value) = SplitKeyValue(tokens[i], line);
                if (!string.Equals(key, "expect", StringComparison.OrdinalIgnoreCase))
                    throw new KioskScriptParseException(line, $"Unknown dispense option '{key}'.");

                var e = value.ToLowerInvariant();
                if (e != "ok" && e != "locked" && e != "error")
                    throw new KioskScriptParseException(line, $"Invalid dispense expect value '{value}'. Expected ok, locked, or error.");
                expected = e;
            }

            return new DispenseStatement(line, raw, mode, upper, lower, expected);
        }

        private static PuloonActionStatement ParsePuloon(List<string> tokens, int line, string raw)
        {
            if (tokens.Count < 2)
                throw new KioskScriptParseException(line, "'puloon' requires an action (status|rom|purge|pickup_error|stall).");

            var action = tokens[1].ToLowerInvariant();
            switch (action)
            {
                case "status":
                case "rom":
                case "purge":
                    if (tokens.Count != 2)
                        throw new KioskScriptParseException(line, $"'puloon {action}' does not accept extra arguments.");
                    return new PuloonActionStatement(line, raw, action);
                case "pickup_error":
                case "stall":
                    if (tokens.Count != 3)
                        throw new KioskScriptParseException(line, $"'puloon {action}' requires 'on' or 'off'.");
                    return new PuloonActionStatement(line, raw, action, ParseOnOff(tokens[2], line));
                default:
                    throw new KioskScriptParseException(line, $"Unknown puloon action '{tokens[1]}'.");
            }
        }

        private static CashInStatement ParseCashIn(List<string> tokens, int line, string raw)
        {
            if (tokens.Count < 2 || tokens.Count > 3)
                throw new KioskScriptParseException(line, "'cashin' expects <amount> [escrow=stack|return].");

            var amount = ParseInt(tokens[1], line, "amount", 1, 10000);
            var returnFromEscrow = false;

            if (tokens.Count == 3)
            {
                var (key, value) = SplitKeyValue(tokens[2], line);
                if (!string.Equals(key, "escrow", StringComparison.OrdinalIgnoreCase))
                    throw new KioskScriptParseException(line, $"Unknown cashin option '{key}'.");

                var mode = value.ToLowerInvariant();
                if (mode == "return")
                    returnFromEscrow = true;
                else if (mode != "stack")
                    throw new KioskScriptParseException(line, $"Invalid escrow mode '{value}'. Expected stack or return.");
            }

            return new CashInStatement(line, raw, amount, returnFromEscrow);
        }

        private static CashCodeActionStatement ParseCashCode(List<string> tokens, int line, string raw)
        {
            if (tokens.Count < 2)
                throw new KioskScriptParseException(line, "'cashcode' requires an action (short_identify|identify).");

            var action = tokens[1].ToLowerInvariant();
            if (action == "identify")
            {
                if (tokens.Count != 2)
                    throw new KioskScriptParseException(line, "'cashcode identify' does not accept extra arguments.");
                return new CashCodeActionStatement(line, raw, action);
            }

            if (action == "short_identify")
            {
                if (tokens.Count != 3)
                    throw new KioskScriptParseException(line, "'cashcode short_identify' requires 'on' or 'off'.");
                return new CashCodeActionStatement(line, raw, action, ParseOnOff(tokens[2], line));
            }

            throw new KioskScriptParseException(line, $"Unknown cashcode action '{tokens[1]}'.");
        }

        private static CoinStatement ParseCoin(List<string> tokens, int line, string raw)
        {
            if (tokens.Count < 2 || tokens.Count > 3)
                throw new KioskScriptParseException(line, "'coin' expects <channel> [count].");

            var channel = (byte)ParseInt(tokens[1], line, "channel", 1, 16);
            var count = tokens.Count == 3 ? ParseInt(tokens[2], line, "count", 1, 100) : 1;
            return new CoinStatement(line, raw, channel, count);
        }

        private static CcTalkActionStatement ParseCcTalk(List<string> tokens, int line, string raw)
        {
            if (tokens.Count < 2)
                throw new KioskScriptParseException(line, "'cctalk' requires an action (poll|set_counter).");

            var action = tokens[1].ToLowerInvariant();
            if (action == "poll")
            {
                if (tokens.Count != 2)
                    throw new KioskScriptParseException(line, "'cctalk poll' does not accept extra arguments.");
                return new CcTalkActionStatement(line, raw, action);
            }

            if (action == "set_counter")
            {
                if (tokens.Count != 3)
                    throw new KioskScriptParseException(line, "'cctalk set_counter' requires a value (0..255).");
                var value = (byte)ParseInt(tokens[2], line, "counter", 0, 255);
                return new CcTalkActionStatement(line, raw, action, value);
            }

            throw new KioskScriptParseException(line, $"Unknown cctalk action '{tokens[1]}'.");
        }

        private static ModemActionStatement ParseModem(List<string> tokens, int line, string raw)
        {
            if (tokens.Count < 2)
                throw new KioskScriptParseException(line, "'modem' requires an action (ping|ussd|sim|signal|data|usb_unplug).");

            var action = tokens[1].ToLowerInvariant();
            return action switch
            {
                "ping" or "usb_unplug" => (ModemActionStatement)RequireExactCount(tokens, 2, line, () => new ModemActionStatement(line, raw, action)),
                "ussd" => tokens.Count == 3
                    ? new ModemActionStatement(line, raw, action, stringArg: tokens[2])
                    : throw new KioskScriptParseException(line, "'modem ussd' requires a code argument."),
                "sim" => tokens.Count == 3
                    ? new ModemActionStatement(line, raw, action, intArg: ParseInt(tokens[2], line, "sim", 0, 1))
                    : throw new KioskScriptParseException(line, "'modem sim' requires slot 0 or 1."),
                "signal" => tokens.Count == 3
                    ? new ModemActionStatement(line, raw, action, intArg: ParseModemSignal(tokens[2], line))
                    : throw new KioskScriptParseException(line, "'modem signal' requires RSSI (0..31 or 99)."),
                "data" => tokens.Count == 3
                    ? new ModemActionStatement(line, raw, action, boolArg: ParseUpDown(tokens[2], line))
                    : throw new KioskScriptParseException(line, "'modem data' requires 'up' or 'down'."),
                _ => throw new KioskScriptParseException(line, $"Unknown modem action '{tokens[1]}'.")
            };
        }

        private static PrintStatement ParsePrint(List<string> tokens, int line, string raw)
        {
            if (tokens.Count < 2 || tokens.Count > 3)
                throw new KioskScriptParseException(line, "'print' expects \"<text>\" [qr=\"<data>\"].");

            string? qr = null;
            if (tokens.Count == 3)
            {
                var (key, value) = SplitKeyValue(tokens[2], line);
                if (!string.Equals(key, "qr", StringComparison.OrdinalIgnoreCase))
                    throw new KioskScriptParseException(line, $"Unknown print option '{key}'.");
                qr = value;
            }

            return new PrintStatement(line, raw, tokens[1], qr);
        }

        private static PrinterActionStatement ParsePrinter(List<string> tokens, int line, string raw)
        {
            if (tokens.Count < 2)
                throw new KioskScriptParseException(line, "'printer' requires an action (status|cover|jam|paper|eject|retract).");

            var action = tokens[1].ToLowerInvariant();
            switch (action)
            {
                case "status":
                case "eject":
                case "retract":
                    if (tokens.Count != 2)
                        throw new KioskScriptParseException(line, $"'printer {action}' does not accept extra arguments.");
                    return new PrinterActionStatement(line, raw, action);
                case "cover":
                    if (tokens.Count != 3)
                        throw new KioskScriptParseException(line, "'printer cover' requires 'open' or 'close'.");
                    var c = tokens[2].ToLowerInvariant();
                    if (c != "open" && c != "close")
                        throw new KioskScriptParseException(line, $"Invalid cover state '{tokens[2]}'. Expected open or close.");
                    return new PrinterActionStatement(line, raw, action, boolArg: c == "open");
                case "jam":
                    if (tokens.Count != 3)
                        throw new KioskScriptParseException(line, "'printer jam' requires 'on' or 'off'.");
                    return new PrinterActionStatement(line, raw, action, boolArg: ParseOnOff(tokens[2], line));
                case "paper":
                    if (tokens.Count != 3)
                        throw new KioskScriptParseException(line, "'printer paper' requires a line count (0..10000).");
                    return new PrinterActionStatement(line, raw, action, intArg: ParseInt(tokens[2], line, "paper", 0, 10000));
                default:
                    throw new KioskScriptParseException(line, $"Unknown printer action '{tokens[1]}'.");
            }
        }

        private static AssertStatement ParseAssert(List<string> tokens, int line, string raw)
        {
            if (tokens.Count != 4)
                throw new KioskScriptParseException(line, "'assert' syntax: assert <metric> <op> <value>.");

            var metric = tokens[1].ToLowerInvariant();
            var op = tokens[2].ToLowerInvariant();
            var expected = tokens[3];

            if (!NumericMetrics.Contains(metric) && !BoolMetrics.Contains(metric) && !StringMetrics.Contains(metric))
                throw new KioskScriptParseException(line, $"Unknown assert metric '{tokens[1]}'.");

            if (!AssertOperators.Contains(op))
                throw new KioskScriptParseException(line, $"Invalid assert operator '{tokens[2]}'.");

            if (NumericMetrics.Contains(metric))
            {
                if (op == "contains")
                    throw new KioskScriptParseException(line, $"Operator 'contains' is not valid for numeric metric '{metric}'.");
                if (!double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    throw new KioskScriptParseException(line, $"Metric '{metric}' expects a numeric value, got '{expected}'.");
            }
            else if (BoolMetrics.Contains(metric))
            {
                if (op != "==" && op != "!=")
                    throw new KioskScriptParseException(line, $"Boolean metric '{metric}' only supports '==' and '!=' operators.");
                var lower = expected.ToLowerInvariant();
                var valid = lower == "true" || lower == "false" ||
                            (metric == "modem_data" && (lower == "up" || lower == "down"));
                if (!valid)
                    throw new KioskScriptParseException(line, $"Metric '{metric}' expects true/false, got '{expected}'.");
            }
            else if (op != "==" && op != "!=" && op != "contains")
            {
                throw new KioskScriptParseException(line, $"String metric '{metric}' only supports '==', '!=', or 'contains'.");
            }

            return new AssertStatement(line, raw, metric, op, expected);
        }

        private static KioskScriptStatement RequireExactCount(
            List<string> tokens,
            int expected,
            int line,
            Func<KioskScriptStatement> factory)
        {
            if (tokens.Count != expected)
                throw new KioskScriptParseException(line, $"'{tokens[0]}' expects exactly {expected - 1} argument(s).");
            return factory();
        }

        private static (string Key, string Value) SplitKeyValue(string token, int line)
        {
            var idx = token.IndexOf('=');
            if (idx <= 0 || idx == token.Length - 1)
                throw new KioskScriptParseException(line, $"Expected key=value token, got '{token}'.");
            return (token.Substring(0, idx), token.Substring(idx + 1));
        }

        private static int ParseInt(string text, int line, string name, int min = int.MinValue, int max = int.MaxValue)
        {
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                throw new KioskScriptParseException(line, $"Invalid integer for '{name}': '{text}'.");
            if (value < min || value > max)
                throw new KioskScriptParseException(line, $"Value {value} for '{name}' is out of range ({min}..{max}).");
            return value;
        }

        private static int ParseModemSignal(string text, int line)
        {
            var rssi = ParseInt(text, line, "signal", 0, 99);
            if (rssi > 31 && rssi != 99)
                throw new KioskScriptParseException(line, $"Invalid modem RSSI {rssi}. Expected 0..31 or 99.");
            return rssi;
        }

        private static double ParseRate(string text, int line, string name)
        {
            var isPercent = text.EndsWith("%", StringComparison.Ordinal);
            var numText = isPercent ? text.Substring(0, text.Length - 1) : text;
            if (!double.TryParse(numText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                throw new KioskScriptParseException(line, $"Invalid fault rate for '{name}': '{text}'.");

            var rate = isPercent ? parsed / 100.0 : parsed;
            if (rate < 0.0 || rate > 1.0)
                throw new KioskScriptParseException(line, $"Fault rate for '{name}' must be between 0% and 100%, got '{text}'.");
            return rate;
        }

        private static bool ParseOnOff(string text, int line)
        {
            var lower = text.ToLowerInvariant();
            if (lower == "on") return true;
            if (lower == "off") return false;
            throw new KioskScriptParseException(line, $"Expected 'on' or 'off', got '{text}'.");
        }

        private static bool ParseUpDown(string text, int line)
        {
            var lower = text.ToLowerInvariant();
            if (lower == "up") return true;
            if (lower == "down") return false;
            throw new KioskScriptParseException(line, $"Expected 'up' or 'down', got '{text}'.");
        }

        private static List<string> Tokenize(string line, int lineNumber)
        {
            var tokens = new List<string>();
            var sb = new StringBuilder();
            var inQuotes = false;
            var hasToken = false;

            for (var i = 0; i < line.Length; i++)
            {
                var ch = line[i];

                if (!inQuotes && ch == '#' && (!hasToken && (i == 0 || char.IsWhiteSpace(line[i - 1]))))
                {
                    break;
                }

                if (ch == '"')
                {
                    inQuotes = !inQuotes;
                    hasToken = true;
                    continue;
                }

                if (inQuotes && ch == '\\' && i + 1 < line.Length)
                {
                    var next = line[i + 1];
                    sb.Append(next == 'n' ? '\n' : next);
                    i++;
                    hasToken = true;
                    continue;
                }

                if (!inQuotes && char.IsWhiteSpace(ch))
                {
                    if (hasToken)
                    {
                        tokens.Add(sb.ToString());
                        sb.Clear();
                        hasToken = false;
                    }
                    continue;
                }

                sb.Append(ch);
                hasToken = true;
            }

            if (inQuotes)
                throw new KioskScriptParseException(lineNumber, "Unterminated quoted string.");

            if (hasToken)
            {
                tokens.Add(sb.ToString());
            }

            return tokens;
        }
    }
}
