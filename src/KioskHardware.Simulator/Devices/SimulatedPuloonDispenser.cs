using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.Abstractions;
using KioskHardware.Puloon;
using KioskHardware.Simulator.Diagnostics;
using KioskHardware.Simulator.Faults;

namespace KioskHardware.Simulator.Devices
{
    public sealed class SimulatedPuloonDispenser : ISerialTransport
    {
        private const string DeviceTag = "Puloon";

        private readonly object _sync = new object();
        private readonly DeterministicFaultInjector _faults;
        private readonly WireActivityGuard _wireGuard = new WireActivityGuard();
        private readonly Queue<byte[]> _rxQueue = new Queue<byte[]>();
        private readonly List<byte> _activeChunk = new List<byte>();

        private byte[]? _lastResponseFrame;
        private bool _disconnectOnNextRead;

        public string? PortName { get; private set; } = "/dev/ttyUSB0";
        public bool IsOpen { get; private set; }
        public ISerialTransportFactory TransportFactory { get; }
        public WireTap? WireTap { get; set; }
        public TimeSpan WireDelay { get; set; }
        public bool WireInterleavingDetected => _wireGuard.WireInterleavingDetected;
        public int WireInterleavingCount => _wireGuard.WireInterleavingCount;

        public int InitialUpperNotes { get; }
        public int InitialLowerNotes { get; }
        public int UpperCassetteNotes { get; private set; }
        public int LowerCassetteNotes { get; private set; }
        public int RejectTrayNotes { get; private set; }
        public int DispensedToCustomerUpper { get; private set; }
        public int DispensedToCustomerLower { get; private set; }
        public int DispenseFramesReceived { get; private set; }
        public int NearEndThreshold { get; set; } = 15;

        public bool IsStalled { get; set; }
        public bool PickUpErrorActive { get; set; }
        public bool IsRejectTrayOut { get; set; }

        // One-shot deterministic hooks for targeted incident replays
        public bool StallOnNextDispenseAfterMovingNotes { get; set; }
        public bool TimeoutResponseAfterAckOnce { get; set; }
        public bool DropAckBeforeExecuteOnce { get; set; }
        public bool DropAckAfterExecuteOnce { get; set; }
        public bool CorruptNextBccOnce { get; set; }
        public int? TruncateNextResponseToLength { get; set; }

        public int TotalAccountedNotes =>
            UpperCassetteNotes +
            LowerCassetteNotes +
            RejectTrayNotes +
            DispensedToCustomerUpper +
            DispensedToCustomerLower;

        public SimulatedPuloonDispenser(
            DeterministicFaultInjector faults,
            int initialUpperNotes = 500,
            int initialLowerNotes = 500)
        {
            _faults = faults ?? throw new ArgumentNullException(nameof(faults));
            InitialUpperNotes = initialUpperNotes;
            InitialLowerNotes = initialLowerNotes;
            UpperCassetteNotes = initialUpperNotes;
            LowerCassetteNotes = initialLowerNotes;
            TransportFactory = new SelfFactory(this);
        }

        public void ResetHardwareJamAndUnstall()
        {
            lock (_sync)
            {
                IsStalled = false;
                PickUpErrorActive = false;
                _disconnectOnNextRead = false;
                _rxQueue.Clear();
                _activeChunk.Clear();
            }
        }

        public void PowerCycle()
        {
            lock (_sync)
            {
                IsStalled = false;
                PickUpErrorActive = false;
                _disconnectOnNextRead = false;
                _lastResponseFrame = null;
                _rxQueue.Clear();
                _activeChunk.Clear();
            }

            WireTap?.RecordFault(DeviceTag, "POWER_CYCLE");
        }

        public void ClearLastResponse()
        {
            lock (_sync)
            {
                _lastResponseFrame = null;
            }
        }

        public void ClearPendingDisconnect()
        {
            lock (_sync)
            {
                _disconnectOnNextRead = false;
            }
        }

        public void TamperCassetteNotesForNegativeTest(int upperDelta, int lowerDelta)
        {
            lock (_sync)
            {
                UpperCassetteNotes = Math.Max(0, UpperCassetteNotes + upperDelta);
                LowerCassetteNotes = Math.Max(0, LowerCassetteNotes + lowerDelta);
            }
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
            }

            return Task.CompletedTask;
        }

        public Task CloseAsync(CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                IsOpen = false;
                _rxQueue.Clear();
                _activeChunk.Clear();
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
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            WriteCore(buffer, cancellationToken);
        }

        private void WriteCore(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = buffer.ToArray();

            var tap = WireTap;
            if (tap != null)
            {
                tap.RecordTx(DeviceTag, bytes, DescribeTx(bytes));
            }

            lock (_sync)
            {
                if (!IsOpen)
                    throw new IOException("Simulated Puloon port is closed.");

                if (bytes.Length == 0 || IsStalled)
                    return;

                if (bytes.Length == 1)
                {
                    if (bytes[0] == PuloonProtocol.Nak && _lastResponseFrame != null)
                    {
                        if (_faults.Roll(_faults.Profile.ResponseTimeoutAfterAckRate, DeviceTag, FaultKind.ResponseTimeoutAfterAck, "ResponseTimeoutOnNakRetry"))
                            return;

                        // Retransmit the cached response without re-executing the command or re-dispensing cash.
                        EnqueueWithWireFaults(_lastResponseFrame, isRetry: true);
                    }

                    return;
                }

                HandleCommandFrameLocked(bytes);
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
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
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
                    throw new IOException("Simulated Puloon port is closed.");

                if (_disconnectOnNextRead)
                {
                    _disconnectOnNextRead = false;
                    IsOpen = false;
                    var disconnectTap = WireTap;
                    if (disconnectTap != null)
                    {
                        disconnectTap.RecordFault(DeviceTag, "USB disconnect on ReadAsync");
                    }
                    throw new IOException("Simulated Puloon USB disconnect.");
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
                    rxTap.RecordRx(DeviceTag, slice, DescribeRx(slice));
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

        private void HandleCommandFrameLocked(byte[] frame)
        {
            if (frame.Length < 6 ||
                frame[0] != PuloonProtocol.Eot ||
                frame[1] != PuloonProtocol.DeviceId ||
                frame[2] != PuloonProtocol.Stx ||
                frame[frame.Length - 2] != PuloonProtocol.Etx)
            {
                _rxQueue.Enqueue(new[] { PuloonProtocol.Nak });
                return;
            }

            var expectedBcc = PuloonProtocol.ComputeBcc(frame.AsSpan(0, frame.Length - 1));
            if (frame[frame.Length - 1] != expectedBcc)
            {
                _rxQueue.Enqueue(new[] { PuloonProtocol.Nak });
                return;
            }

            var command = (PuloonCommand)frame[3];
            var isDispense = IsDispenseCommand(command);

            if (isDispense)
            {
                DispenseFramesReceived++;
            }

            if (DropAckBeforeExecuteOnce || _faults.Roll(_faults.Profile.AckDropBeforeExecuteRate, DeviceTag, FaultKind.AckDropBefore, "AckDropBeforeExecute"))
            {
                if (DropAckBeforeExecuteOnce)
                {
                    WireTap?.RecordFault(DeviceTag, "AckDropBeforeExecute (forced)");
                }
                DropAckBeforeExecuteOnce = false;
                return;
            }

            var response = ExecuteCommandLocked(command, frame);
            _lastResponseFrame = response;

            if (DropAckAfterExecuteOnce || (isDispense && _faults.Roll(_faults.Profile.AckDropAfterExecuteRate, DeviceTag, FaultKind.AckDropAfter, "AckDropAfterExecute")))
            {
                if (DropAckAfterExecuteOnce)
                {
                    WireTap?.RecordFault(DeviceTag, "AckDropAfterExecute (forced)");
                }
                DropAckAfterExecuteOnce = false;
                return;
            }

            // Enqueue optional leading noise before ACK.
            if (_faults.Roll(_faults.Profile.LeadingNoiseRate, DeviceTag, FaultKind.LeadingNoise, "LeadingNoiseBeforeAck"))
            {
                _rxQueue.Enqueue(_faults.GenerateNoise(3, PuloonProtocol.Ack, PuloonProtocol.Nak, PuloonProtocol.Soh));
            }

            _rxQueue.Enqueue(new[] { PuloonProtocol.Ack });

            if (StallOnNextDispenseAfterMovingNotes && isDispense)
            {
                StallOnNextDispenseAfterMovingNotes = false;
                IsStalled = true;
                WireTap?.RecordFault(DeviceTag, "StallAfterDispense (forced)");
                return;
            }

            if (isDispense && _faults.Roll(_faults.Profile.StallAfterDispenseRate, DeviceTag, FaultKind.StallAfterDispense, "StallAfterDispense"))
            {
                IsStalled = true;
                return;
            }

            if (TimeoutResponseAfterAckOnce || _faults.Roll(_faults.Profile.ResponseTimeoutAfterAckRate, DeviceTag, FaultKind.ResponseTimeoutAfterAck, "ResponseTimeoutAfterAck"))
            {
                if (TimeoutResponseAfterAckOnce)
                {
                    WireTap?.RecordFault(DeviceTag, "ResponseTimeoutAfterAck (forced)");
                }
                TimeoutResponseAfterAckOnce = false;
                return;
            }

            if (_faults.Roll(_faults.Profile.PortDisconnectRate, DeviceTag, FaultKind.PortDisconnect, "PortDisconnect"))
            {
                _disconnectOnNextRead = true;
                return;
            }

            EnqueueWithWireFaults(response, isRetry: false);
        }

        private byte[] ExecuteCommandLocked(PuloonCommand command, byte[] frame)
        {
            switch (command)
            {
                case PuloonCommand.Purge:
                    return BuildResponse(PuloonCommand.Purge, 0x31);

                case PuloonCommand.Status:
                {
                    byte statusByte = PickUpErrorActive ? (byte)0x32 : (byte)0x31;
                    byte sensor0 = 0x80; // bit 7 always 1 on LCDM-2000
                    if (UpperCassetteNotes <= NearEndThreshold)
                        sensor0 |= 0x40;

                    byte sensor1 = 0x00;
                    if (LowerCassetteNotes <= NearEndThreshold)
                        sensor1 |= 0x20;
                    if (IsRejectTrayOut)
                        sensor1 |= 0x40;

                    return BuildResponse(PuloonCommand.Status, 0x30, statusByte, sensor0, sensor1);
                }

                case PuloonCommand.RomVersion:
                    return BuildResponse(
                        PuloonCommand.RomVersion,
                        (byte)'T', (byte)'3', (byte)'0', (byte)'T',
                        0x1A, (byte)'2', (byte)'3', 0x4B);

                case PuloonCommand.UpperDispense:
                {
                    var requested = ParseRequestCount(frame, 4);
                    if (requested <= 0 || requested > 60)
                    {
                        return BuildSingleDispenseResponse(command, 0, 0, 0, 0x3B, GetCassetteStatusByte(UpperCassetteNotes));
                    }

                    if (PickUpErrorActive)
                    {
                        return BuildSingleDispenseResponse(command, 0, 0, 0, 0x32, GetCassetteStatusByte(UpperCassetteNotes));
                    }

                    var (picked, exited, rejected, status) = MoveNotesFromUpper(requested);
                    return BuildSingleDispenseResponse(command, picked, exited, rejected, status, GetCassetteStatusByte(UpperCassetteNotes));
                }

                case PuloonCommand.LowerDispense:
                {
                    var requested = ParseRequestCount(frame, 4);
                    if (requested <= 0 || requested > 60)
                    {
                        return BuildSingleDispenseResponse(command, 0, 0, 0, 0x3B, GetCassetteStatusByte(LowerCassetteNotes));
                    }

                    if (PickUpErrorActive)
                    {
                        return BuildSingleDispenseResponse(command, 0, 0, 0, 0x32, GetCassetteStatusByte(LowerCassetteNotes));
                    }

                    var (picked, exited, rejected, status) = MoveNotesFromLower(requested);
                    return BuildSingleDispenseResponse(command, picked, exited, rejected, status, GetCassetteStatusByte(LowerCassetteNotes));
                }

                case PuloonCommand.UpperAndLowerDispense:
                {
                    var reqUpper = ParseRequestCount(frame, 4);
                    var reqLower = ParseRequestCount(frame, 6);
                    if (reqUpper <= 0 || reqUpper > 60 || reqLower <= 0 || reqLower > 60)
                    {
                        return BuildDualDispenseResponse(
                            0, 0, 0, 0, 0, 0,
                            0x3B,
                            GetCassetteStatusByte(UpperCassetteNotes),
                            GetCassetteStatusByte(LowerCassetteNotes));
                    }

                    if (PickUpErrorActive)
                    {
                        return BuildDualDispenseResponse(
                            0, 0, 0, 0, 0, 0,
                            0x32,
                            GetCassetteStatusByte(UpperCassetteNotes),
                            GetCassetteStatusByte(LowerCassetteNotes));
                    }

                    var upper = MoveNotesFromUpper(reqUpper);
                    var lower = MoveNotesFromLower(reqLower);
                    var combinedStatus = upper.Status != 0x31 ? upper.Status : lower.Status;

                    return BuildDualDispenseResponse(
                        upper.Picked, upper.Exited, upper.Rejected,
                        lower.Picked, lower.Exited, lower.Rejected,
                        combinedStatus,
                        GetCassetteStatusByte(UpperCassetteNotes),
                        GetCassetteStatusByte(LowerCassetteNotes));
                }

                case PuloonCommand.TestDispense:
                {
                    if (UpperCassetteNotes <= 0)
                        return BuildSingleDispenseResponse(command, 0, 0, 0, 0x38, GetCassetteStatusByte(UpperCassetteNotes));

                    UpperCassetteNotes--;
                    RejectTrayNotes++;
                    return BuildSingleDispenseResponse(command, 1, 0, 1, 0x31, GetCassetteStatusByte(UpperCassetteNotes));
                }

                case PuloonCommand.LowerTestDispense:
                {
                    if (LowerCassetteNotes <= 0)
                        return BuildSingleDispenseResponse(command, 0, 0, 0, 0x40, GetCassetteStatusByte(LowerCassetteNotes));

                    LowerCassetteNotes--;
                    RejectTrayNotes++;
                    return BuildSingleDispenseResponse(command, 1, 0, 1, 0x31, GetCassetteStatusByte(LowerCassetteNotes));
                }

                default:
                    return BuildResponse(command, 0x37);
            }
        }

        private (int Picked, int Exited, int Rejected, byte Status) MoveNotesFromUpper(int requested)
        {
            var available = Math.Min(requested, UpperCassetteNotes);
            var status = available < requested ? (byte)0x38 : (byte)0x31; // UpperBillEnd if short
            var rejected = (available > 0 && _faults.FaultsEnabled && _faults.NextDouble() < 0.05) ? 1 : 0;
            var exited = available - rejected;

            UpperCassetteNotes -= available;
            DispensedToCustomerUpper += exited;
            RejectTrayNotes += rejected;

            return (available, exited, rejected, status);
        }

        private (int Picked, int Exited, int Rejected, byte Status) MoveNotesFromLower(int requested)
        {
            var available = Math.Min(requested, LowerCassetteNotes);
            var status = available < requested ? (byte)0x40 : (byte)0x31; // LowerBillEnd if short
            var rejected = (available > 0 && _faults.FaultsEnabled && _faults.NextDouble() < 0.05) ? 1 : 0;
            var exited = available - rejected;

            LowerCassetteNotes -= available;
            DispensedToCustomerLower += exited;
            RejectTrayNotes += rejected;

            return (available, exited, rejected, status);
        }

        private void EnqueueWithWireFaults(byte[] frame, bool isRetry)
        {
            var payload = frame;

            if (TruncateNextResponseToLength.HasValue && !isRetry)
            {
                var len = Math.Clamp(TruncateNextResponseToLength.Value, 1, payload.Length);
                TruncateNextResponseToLength = null;
                WireTap?.RecordFault(DeviceTag, $"TruncatedFrame to {len}B (forced)");
                payload = payload[..len];
            }
            else if (!isRetry && _faults.Roll(_faults.Profile.TruncatedFrameRate, DeviceTag, FaultKind.TruncatedFrame, "TruncatedFrame"))
            {
                var len = _faults.NextInt(1, Math.Max(2, payload.Length));
                payload = payload[..len];
            }

            if (CorruptNextBccOnce && !isRetry)
            {
                CorruptNextBccOnce = false;
                WireTap?.RecordFault(DeviceTag, "CorruptBcc (forced)");
                payload = _faults.CorruptByteAt(payload, payload.Length - 1);
            }
            else if (!isRetry && _faults.Roll(_faults.Profile.CorruptChecksumRate, DeviceTag, FaultKind.CorruptChecksum, "CorruptBcc"))
            {
                payload = _faults.CorruptByteAt(payload, payload.Length - 1);
            }

            if (_faults.Roll(_faults.Profile.LeadingNoiseRate, DeviceTag, FaultKind.LeadingNoise, "LeadingNoiseBeforeFrame"))
            {
                _rxQueue.Enqueue(_faults.GenerateNoise(3, PuloonProtocol.Soh));
            }

            if (_faults.Roll(_faults.Profile.ChunkedReadRate, DeviceTag, FaultKind.ChunkedRead, "ChunkedRead"))
            {
                foreach (var chunk in _faults.SplitIntoChunks(payload))
                {
                    _rxQueue.Enqueue(chunk);
                }
            }
            else
            {
                _rxQueue.Enqueue(payload);
            }
        }

        private byte GetCassetteStatusByte(int notesRemaining)
            => notesRemaining <= NearEndThreshold ? (byte)0x31 : (byte)0x30;

        private static bool IsDispenseCommand(PuloonCommand command) =>
            command == PuloonCommand.UpperDispense ||
            command == PuloonCommand.LowerDispense ||
            command == PuloonCommand.UpperAndLowerDispense ||
            command == PuloonCommand.TestDispense ||
            command == PuloonCommand.LowerTestDispense;

        private static int ParseRequestCount(byte[] frame, int offset)
        {
            if (frame.Length <= offset + 1)
                return -1;

            return PuloonProtocol.TryParseTwoAsciiDigits(frame[offset], frame[offset + 1], out var value)
                ? value
                : -1;
        }

        private static byte[] BuildSingleDispenseResponse(
            PuloonCommand command,
            int picked,
            int exited,
            int rejected,
            byte status,
            byte cassetteStatus)
        {
            var p = PuloonProtocol.EncodeTwoAsciiDigits(picked);
            var e = PuloonProtocol.EncodeTwoAsciiDigits(exited);
            var r = PuloonProtocol.EncodeTwoAsciiDigits(rejected);
            return BuildResponse(command, p[0], p[1], e[0], e[1], status, cassetteStatus, r[0], r[1]);
        }

        private static byte[] BuildDualDispenseResponse(
            int upperPicked, int upperExited, int upperRejected,
            int lowerPicked, int lowerExited, int lowerRejected,
            byte status,
            byte upperCassetteStatus,
            byte lowerCassetteStatus)
        {
            var up = PuloonProtocol.EncodeTwoAsciiDigits(upperPicked);
            var ue = PuloonProtocol.EncodeTwoAsciiDigits(upperExited);
            var ur = PuloonProtocol.EncodeTwoAsciiDigits(upperRejected);
            var lp = PuloonProtocol.EncodeTwoAsciiDigits(lowerPicked);
            var le = PuloonProtocol.EncodeTwoAsciiDigits(lowerExited);
            var lr = PuloonProtocol.EncodeTwoAsciiDigits(lowerRejected);

            return BuildResponse(
                PuloonCommand.UpperAndLowerDispense,
                up[0], up[1], ue[0], ue[1],
                lp[0], lp[1], le[0], le[1],
                status,
                upperCassetteStatus,
                lowerCassetteStatus,
                ur[0], ur[1], lr[0], lr[1]);
        }

        private static byte[] BuildResponse(PuloonCommand command, params byte[] payload)
        {
            var frame = new byte[4 + payload.Length + 2];
            frame[0] = PuloonProtocol.Soh;
            frame[1] = PuloonProtocol.DeviceId;
            frame[2] = PuloonProtocol.Stx;
            frame[3] = (byte)command;
            Array.Copy(payload, 0, frame, 4, payload.Length);
            frame[frame.Length - 2] = PuloonProtocol.Etx;
            frame[frame.Length - 1] = PuloonProtocol.ComputeBcc(frame.AsSpan(0, frame.Length - 1));
            return frame;
        }

        private static string DescribeTx(byte[] bytes)
        {
            if (bytes.Length == 1)
            {
                if (bytes[0] == PuloonProtocol.Ack) return "ACK";
                if (bytes[0] == PuloonProtocol.Nak) return "NAK";
            }

            if (bytes.Length >= 4 && bytes[0] == PuloonProtocol.Eot && bytes[2] == PuloonProtocol.Stx)
            {
                var cmd = (PuloonCommand)bytes[3];
                return $"CMD 0x{bytes[3]:X2} ({cmd})";
            }

            return $"RAW ({bytes.Length}B)";
        }

        private static string DescribeRx(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length == 1)
            {
                if (bytes[0] == PuloonProtocol.Ack) return "ACK";
                if (bytes[0] == PuloonProtocol.Nak) return "NAK";
            }

            if (bytes.Length >= 4 && bytes[0] == PuloonProtocol.Soh && bytes[2] == PuloonProtocol.Stx)
            {
                var cmd = (PuloonCommand)bytes[3];
                return $"RESP 0x{bytes[3]:X2} ({cmd})";
            }

            return $"CHUNK ({bytes.Length}B)";
        }

        private sealed class SelfFactory : ISerialTransportFactory
        {
            private readonly SimulatedPuloonDispenser _device;

            public SelfFactory(SimulatedPuloonDispenser device) => _device = device;

            public ISerialTransport Create() => _device;
        }
    }
}
