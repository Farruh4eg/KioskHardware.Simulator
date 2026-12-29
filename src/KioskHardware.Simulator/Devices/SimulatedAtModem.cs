using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.Abstractions;
using KioskHardware.Simulator.Diagnostics;
using KioskHardware.Simulator.Faults;

namespace KioskHardware.Simulator.Devices
{
    public sealed class SimulatedAtModem : ISerialTransport
    {
        private const string DeviceTag = "Modem";

        private readonly object _sync = new object();
        private readonly DeterministicFaultInjector _faults;
        private readonly WireActivityGuard _wireGuard = new WireActivityGuard();
        private readonly Queue<byte[]> _rxQueue = new Queue<byte[]>();
        private readonly List<byte> _activeChunk = new List<byte>();

        private bool _disconnectOnNextRead;
        private CancellationTokenSource _connectionCts = new CancellationTokenSource();

        public string? PortName { get; private set; } = "/dev/ttyUSB3";
        public bool IsOpen { get; private set; }
        public ISerialTransportFactory TransportFactory { get; }
        public WireTap? WireTap { get; set; }
        public TimeSpan WireDelay { get; set; }
        public bool WireInterleavingDetected => _wireGuard.WireInterleavingDetected;
        public int WireInterleavingCount => _wireGuard.WireInterleavingCount;

        public int ActiveSimSlot { get; set; } = 1;
        public int SignalRssi { get; set; } = 21;
        public int SignalDbm => SignalRssi == 99 ? -113 : -113 + (2 * SignalRssi);
        public bool IsRegistered { get; set; } = true;
        public bool IsDataConnected { get; set; }
        public string? ConnectedApn { get; private set; }
        public bool ReplyUssdInUcs2 { get; set; }
        public string UssdReplyText { get; set; } = "Balance: 100.00";
        public string? LastUssdCode { get; private set; }
        public string? LastUssdReply { get; private set; }
        public bool FailNextUssdWithUsbDisconnect { get; set; }
        public bool ThrowOnNextClose { get; set; }
        public int CommandsHandled { get; private set; }

        public SimulatedAtModem(DeterministicFaultInjector faults)
        {
            _faults = faults ?? throw new ArgumentNullException(nameof(faults));
            TransportFactory = new SelfFactory(this);
        }

        public Task OpenAsync(SerialPortSettings settings, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                PortName = settings.PortName;
                IsOpen = true;
                _disconnectOnNextRead = false;
                _rxQueue.Clear();
                _activeChunk.Clear();
                var oldCts = _connectionCts;
                _connectionCts = new CancellationTokenSource();
                oldCts.Dispose();
            }

            return Task.CompletedTask;
        }

        public void SimulatePhysicalUsbDisconnect()
        {
            CancellationTokenSource ctsToCancel;
            lock (_sync)
            {
                IsOpen = false;
                _disconnectOnNextRead = false;
                _rxQueue.Clear();
                _activeChunk.Clear();
                ctsToCancel = _connectionCts;
            }

            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            WireTap?.RecordFault(DeviceTag, "PHYSICAL_USB_DISCONNECT");
        }

        public void ClearPendingDisconnect()
        {
            lock (_sync)
            {
                _disconnectOnNextRead = false;
            }
        }

        public void PowerCycle()
        {
            CancellationTokenSource ctsToCancel;
            lock (_sync)
            {
                IsDataConnected = false;
                ConnectedApn = null;
                IsRegistered = true;
                FailNextUssdWithUsbDisconnect = false;
                ThrowOnNextClose = false;
                _disconnectOnNextRead = false;
                _rxQueue.Clear();
                _activeChunk.Clear();
                ctsToCancel = _connectionCts;
                _connectionCts = new CancellationTokenSource();
            }

            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                ctsToCancel.Dispose();
            }

            WireTap?.RecordFault(DeviceTag, "POWER_CYCLE");
        }

        public Task CloseAsync(CancellationToken cancellationToken = default)
        {
            bool shouldThrow;
            lock (_sync)
            {
                IsOpen = false;
                _rxQueue.Clear();
                _activeChunk.Clear();
                shouldThrow = ThrowOnNextClose;
                ThrowOnNextClose = false;
            }

            if (shouldThrow)
            {
                WireTap?.RecordFault(DeviceTag, "IOException during CloseAsync (USB disconnect)");
                throw new IOException("Simulated modem USB disconnect during CloseAsync.");
            }

            return Task.CompletedTask;
        }

        public Task WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var delay = WireDelay;
            if (delay > TimeSpan.Zero)
            {
                return WriteWithDelayAsync(buffer, delay, cancellationToken);
            }

            using var wireScope = _wireGuard.Enter();
            WriteCore(buffer, cancellationToken);
            return Task.CompletedTask;
        }

        private async Task WriteWithDelayAsync(ReadOnlyMemory<byte> buffer, TimeSpan delay, CancellationToken cancellationToken)
        {
            using var wireScope = _wireGuard.Enter();
            CancellationToken connToken;
            lock (_sync)
            {
                connToken = _connectionCts.Token;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connToken);
            try
            {
                await Task.Delay(delay, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException("Simulated modem USB disconnect during WriteAsync.");
            }

            WriteCore(buffer, cancellationToken);
        }

        private void WriteCore(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rawBytes = buffer.ToArray();
            var rawCommand = Encoding.ASCII.GetString(rawBytes).Trim();

            var tap = WireTap;
            if (tap != null)
            {
                tap.RecordTx(DeviceTag, rawBytes, rawCommand.Length > 0 ? rawCommand : "AT");
            }

            lock (_sync)
            {
                if (!IsOpen)
                    throw new IOException("Simulated modem port is closed.");

                CommandsHandled++;
                var response = BuildResponseLocked(rawCommand);
                if (response != null)
                {
                    EnqueueResponseLocked(response);
                }
            }
        }

        public Task<int> ReadAsync(Memory<byte> buffer, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var delay = WireDelay;
            if (delay > TimeSpan.Zero)
            {
                return ReadWithDelayAsync(buffer, delay, cancellationToken);
            }

            using var wireScope = _wireGuard.Enter();
            return Task.FromResult(ReadCore(buffer, cancellationToken));
        }

        private async Task<int> ReadWithDelayAsync(Memory<byte> buffer, TimeSpan delay, CancellationToken cancellationToken)
        {
            using var wireScope = _wireGuard.Enter();
            CancellationToken connToken;
            lock (_sync)
            {
                connToken = _connectionCts.Token;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connToken);
            try
            {
                await Task.Delay(delay, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException("Simulated modem USB disconnect during ReadAsync.");
            }

            return ReadCore(buffer, cancellationToken);
        }

        private int ReadCore(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.Length == 0)
                return 0;

            lock (_sync)
            {
                if (!IsOpen)
                    throw new IOException("Simulated modem port is closed.");

                if (_disconnectOnNextRead)
                {
                    _disconnectOnNextRead = false;
                    IsOpen = false;
                    WireTap?.RecordFault(DeviceTag, "USB disconnect on ReadAsync");
                    throw new IOException("Simulated modem USB disconnect during ReadAsync.");
                }

                if (_activeChunk.Count == 0)
                {
                    if (_rxQueue.Count == 0)
                        return 0;

                    _activeChunk.AddRange(_rxQueue.Dequeue());
                }

                var count = Math.Min(buffer.Length, _activeChunk.Count);
                for (var i = 0; i < count; i++)
                {
                    buffer.Span[i] = _activeChunk[i];
                }

                _activeChunk.RemoveRange(0, count);
                var rxTap = WireTap;
                if (rxTap != null)
                {
                    var slice = buffer.Span.Slice(0, count);
                    var preview = FormatAsciiPreview(slice);
                    rxTap.RecordRx(DeviceTag, slice, preview);
                }
                return count;
            }
        }

        public void DiscardBuffers()
        {
            lock (_sync)
            {
                _rxQueue.Clear();
                _activeChunk.Clear();
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                IsOpen = false;
                _rxQueue.Clear();
                _activeChunk.Clear();
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }

        private string? BuildResponseLocked(string command)
        {
            var urcPrefix = _faults.Roll(_faults.Profile.LeadingNoiseRate, DeviceTag, FaultKind.LeadingNoise, "InterleavedUrc")
                ? $"^RSSI: {SignalRssi}\r\n"
                : string.Empty;

            if (string.Equals(command, "AT", StringComparison.OrdinalIgnoreCase))
                return $"{command}\r\n{urcPrefix}OK\r\n";

            if (string.Equals(command, "ATI", StringComparison.OrdinalIgnoreCase))
                return $"{command}\r\n{urcPrefix}Simulated LTE Modem\r\nOK\r\n";

            if (string.Equals(command, "AT+CGMI", StringComparison.OrdinalIgnoreCase))
                return $"{command}\r\n{urcPrefix}SIM-MODEM\r\nOK\r\n";

            if (string.Equals(command, "AT+CGMM", StringComparison.OrdinalIgnoreCase))
                // Starts with "OK-" to exercise fragmented terminal-line detection.
                return $"{command}\r\n{urcPrefix}OK-LTE-900\r\nOK\r\n";

            if (string.Equals(command, "AT+CGMR", StringComparison.OrdinalIgnoreCase))
                return $"{command}\r\n{urcPrefix}1.0.0\r\nOK\r\n";

            if (string.Equals(command, "AT+CGSN", StringComparison.OrdinalIgnoreCase))
                return $"{command}\r\n{urcPrefix}123456789012345\r\nOK\r\n";

            if (string.Equals(command, "AT+CIMI", StringComparison.OrdinalIgnoreCase))
                return $"{command}\r\n{urcPrefix}001010123456789\r\nOK\r\n";

            if (string.Equals(command, "AT+CCID", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(command, "AT^ICCID?", StringComparison.OrdinalIgnoreCase))
                return $"{command}\r\n{urcPrefix}89001010000000000099\r\nOK\r\n";

            if (string.Equals(command, "AT+CSQ", StringComparison.OrdinalIgnoreCase))
                return $"{command}\r\n{urcPrefix}+CSQ: {SignalRssi},0\r\nOK\r\n";

            if (string.Equals(command, "AT+COPS?", StringComparison.OrdinalIgnoreCase))
                return $"{command}\r\n{urcPrefix}+COPS: 0,0,\"SIM-NET\",7\r\nOK\r\n";

            if (string.Equals(command, "AT+CREG?", StringComparison.OrdinalIgnoreCase))
                return $"{command}\r\n{urcPrefix}+CREG: 0,{(IsRegistered ? 1 : 2)}\r\nOK\r\n";

            if (command.StartsWith("AT+CUSD=", StringComparison.OrdinalIgnoreCase))
            {
                LastUssdCode = ExtractQuotedOrRawUssdCode(command);

                if (FailNextUssdWithUsbDisconnect)
                {
                    FailNextUssdWithUsbDisconnect = false;
                    _disconnectOnNextRead = true;
                    LastUssdReply = "USB DISCONNECT";
                    WireTap?.RecordFault(DeviceTag, "USSD USB disconnect (forced)");
                    return null;
                }

                LastUssdReply = UssdReplyText;

                if (ReplyUssdInUcs2)
                {
                    var ucs2 = EncodeUcs2Hex(UssdReplyText);
                    return $"OK\r\n+CUSD: 0,\"{ucs2}\",72\r\n";
                }

                return $"OK\r\n+CUSD: 0,\"{UssdReplyText}\",15\r\n";
            }

            if (string.Equals(command, "AT^SIMSWITCH?", StringComparison.OrdinalIgnoreCase))
                return $"{command}\r\n^SIMSWITCH: {ActiveSimSlot}\r\nOK\r\n";

            if (command.StartsWith("AT^SIMSWITCH=", StringComparison.OrdinalIgnoreCase))
            {
                var arg = command.Substring("AT^SIMSWITCH=".Length).Trim();
                if (int.TryParse(arg, out var slot) && slot >= 0)
                {
                    ActiveSimSlot = slot;
                    return $"{command}\r\nOK\r\n";
                }

                return $"{command}\r\nERROR\r\n";
            }

            if (command.StartsWith("AT^NDISDUP=", StringComparison.OrdinalIgnoreCase))
            {
                var args = command.Substring("AT^NDISDUP=".Length).Split(',');
                if (args.Length >= 2 && args[1].Trim() == "0")
                {
                    IsDataConnected = false;
                    ConnectedApn = null;
                    return "OK\r\n^NDISSTAT: 0,,,\"IPV4\"\r\n";
                }

                if (args.Length >= 3 && args[1].Trim() == "1")
                {
                    ConnectedApn = args[2].Trim().Trim('"');
                    IsDataConnected = true;
                    return "OK\r\n^NDISSTAT: 1,,,\"IPV4\"\r\n";
                }

                return "+CME ERROR: 50\r\n";
            }

            if (string.Equals(command, "AT^DHCP?", StringComparison.OrdinalIgnoreCase))
            {
                return IsDataConnected
                    ? "^DHCP: 0A00A8C0,00FFFFFF,0100A8C0,0100A8C0,08080808,04040808\r\nOK\r\n"
                    : "ERROR\r\n";
            }

            return "ERROR\r\n";
        }

        private void EnqueueResponseLocked(string text)
        {
            if (_faults.Roll(_faults.Profile.PortDisconnectRate, DeviceTag, FaultKind.PortDisconnect, "PortDisconnect"))
            {
                _disconnectOnNextRead = true;
                return;
            }

            if (_faults.Roll(_faults.Profile.ResponseTimeoutAfterAckRate, DeviceTag, FaultKind.ResponseTimeoutAfterAck, "ResponseTimeout"))
            {
                return;
            }

            var bytes = Encoding.ASCII.GetBytes(text);

            if (_faults.Roll(_faults.Profile.ChunkedReadRate, DeviceTag, FaultKind.ChunkedRead, "ChunkedRead"))
            {
                foreach (var chunk in _faults.SplitIntoChunks(bytes))
                {
                    _rxQueue.Enqueue(chunk);
                }
            }
            else
            {
                _rxQueue.Enqueue(bytes);
            }
        }

        private static string ExtractQuotedOrRawUssdCode(string command)
        {
            var firstQuote = command.IndexOf('"');
            if (firstQuote >= 0)
            {
                var secondQuote = command.IndexOf('"', firstQuote + 1);
                if (secondQuote > firstQuote)
                {
                    return command.Substring(firstQuote + 1, secondQuote - firstQuote - 1);
                }
            }

            return command;
        }

        private static string FormatAsciiPreview(ReadOnlySpan<byte> bytes)
        {
            var limit = Math.Min(bytes.Length, 40);
            var sb = new StringBuilder(limit);
            for (var i = 0; i < limit; i++)
            {
                var b = bytes[i];
                sb.Append(b >= 0x20 && b <= 0x7E ? (char)b : '.');
            }

            return sb.ToString();
        }

        private static string EncodeUcs2Hex(string text)
        {
            var bytes = Encoding.BigEndianUnicode.GetBytes(text);
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes)
            {
                sb.Append(b.ToString("X2"));
            }

            return sb.ToString();
        }

        private sealed class SelfFactory : ISerialTransportFactory
        {
            private readonly SimulatedAtModem _device;

            public SelfFactory(SimulatedAtModem device) => _device = device;

            public ISerialTransport Create() => _device;
        }
    }
}
