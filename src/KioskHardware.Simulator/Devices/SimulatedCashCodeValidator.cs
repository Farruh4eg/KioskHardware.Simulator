using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.Abstractions;
using KioskHardware.CashCode;
using KioskHardware.Simulator.Diagnostics;
using KioskHardware.Simulator.Faults;

namespace KioskHardware.Simulator.Devices
{
    public sealed class SimulatedCashCodeValidator : ISerialTransport
    {
        private const string DeviceTag = "CashCode";

        private readonly object _sync = new object();
        private readonly DeterministicFaultInjector _faults;
        private readonly WireActivityGuard _wireGuard = new WireActivityGuard();
        private readonly CcNetBillTable _billTable;
        private readonly Queue<byte[]> _rxQueue = new Queue<byte[]>();
        private readonly List<byte> _activeChunk = new List<byte>();
        private readonly List<byte> _txAccum = new List<byte>();
        private readonly List<byte> _stackBoxNoteCodes = new List<byte>();
        private readonly List<int> _stackBoxNotes = new List<int>();
        private readonly Queue<(CcNetState State, byte? SubCode)> _pollQueue = new Queue<(CcNetState, byte?)>();

        private readonly Queue<byte> _pendingStackedCodes = new Queue<byte>();
        private readonly Queue<byte> _pendingReturnedCodes = new Queue<byte>();
        private CcNetState? _lastEmittedPollState;
        private bool _disconnectOnNextRead;

        public string? PortName { get; private set; } = "/dev/ttyUSB1";
        public bool IsOpen { get; private set; }
        public ISerialTransportFactory TransportFactory { get; }
        public WireTap? WireTap { get; set; }
        public TimeSpan WireDelay { get; set; }
        public bool WireInterleavingDetected => _wireGuard.WireInterleavingDetected;
        public int WireInterleavingCount => _wireGuard.WireInterleavingCount;

        public string CurrentStateName
        {
            get
            {
                lock (_sync)
                {
                    if (IsCassetteRemoved) return "CassetteRemoved";
                    if (EscrowNoteCode.HasValue) return "Escrow";
                    if (_lastEmittedPollState.HasValue) return _lastEmittedPollState.Value.ToString();
                    return IsEnabled ? "Idling" : "UnitDisabled";
                }
            }
        }

        public IReadOnlyList<byte> StackBoxNoteCodes
        {
            get { lock (_sync) { return _stackBoxNoteCodes.ToArray(); } }
        }

        public IReadOnlyList<int> StackBoxNotes
        {
            get { lock (_sync) { return _stackBoxNotes.ToArray(); } }
        }

        public int StackBoxTotalAmount
        {
            get
            {
                lock (_sync)
                {
                    var total = 0;
                    foreach (var n in _stackBoxNotes) total += n;
                    return total;
                }
            }
        }

        public byte? EscrowNoteCode { get; private set; }
        public bool HasPendingBillEvent
        {
            get
            {
                lock (_sync)
                {
                    return EscrowNoteCode.HasValue ||
                           _pendingStackedCodes.Count > 0 ||
                           _pendingReturnedCodes.Count > 0 ||
                           _pollQueue.Count > 0;
                }
            }
        }
        public bool IsEnabled { get; private set; }
        public bool IsEscrowEnabled { get; private set; }
        public bool IsCassetteRemoved { get; set; }
        public bool ForceShortIdentifyOnce { get; set; }

        public SimulatedCashCodeValidator(
            DeterministicFaultInjector faults,
            CcNetBillTable? billTable = null)
        {
            _faults = faults ?? throw new ArgumentNullException(nameof(faults));
            _billTable = billTable ?? CcNetBillTable.FromSequentialDenominations(1, 5, 10, 20, 50, 100);
            TransportFactory = new SelfFactory(this);
        }

        public void InsertBill(byte billCode)
        {
            lock (_sync)
            {
                _pollQueue.Enqueue((CcNetState.Accepting, null));
                EscrowNoteCode = billCode;
                _pollQueue.Enqueue((CcNetState.EscrowPosition, billCode));
            }
        }

        public void InsertRejectedBill(CcNetRejectReason reason)
        {
            lock (_sync)
            {
                _pollQueue.Enqueue((CcNetState.Accepting, null));
                _pollQueue.Enqueue((CcNetState.Rejecting, (byte)reason));
            }
        }

        public void PowerCycle()
        {
            lock (_sync)
            {
                IsEnabled = false;
                IsEscrowEnabled = false;
                EscrowNoteCode = null;
                _pendingStackedCodes.Clear();
                _pendingReturnedCodes.Clear();
                _lastEmittedPollState = null;
                _disconnectOnNextRead = false;
                _rxQueue.Clear();
                _activeChunk.Clear();
                _txAccum.Clear();
                _pollQueue.Clear();
                _pollQueue.Enqueue((CcNetState.Initialize, null));
                _pollQueue.Enqueue((CcNetState.UnitDisabled, null));
            }

            WireTap?.RecordFault(DeviceTag, "POWER_CYCLE");
        }

        public void ClearPendingDisconnect()
        {
            lock (_sync)
            {
                _disconnectOnNextRead = false;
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
                _txAccum.Clear();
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
                _txAccum.Clear();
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
                    throw new IOException("Simulated CashCode port is closed.");

                _txAccum.AddRange(bytes);
                while (CcNetFrame.TryExtractFrame(_txAccum, out var frame, CcNetFrame.DefaultAddress) && frame != null)
                {
                    if (!CcNetFrame.VerifyCrc(frame))
                    {
                        EnqueueResponseLocked(CcNetFrame.BuildNak());
                        continue;
                    }

                    HandleCommandLocked(frame);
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
                    throw new IOException("Simulated CashCode port is closed.");

                if (_disconnectOnNextRead)
                {
                    _disconnectOnNextRead = false;
                    IsOpen = false;
                    WireTap?.RecordFault(DeviceTag, "USB disconnect on ReadAsync");
                    throw new IOException("Simulated CashCode USB disconnect.");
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
                _txAccum.Clear();
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }

        private void HandleCommandLocked(byte[] frame)
        {
            var command = (CcNetCommand)frame[3];

            switch (command)
            {
                case CcNetCommand.Ack:
                    // Confirm delivery ONLY when the host is ACKing the latched BillStacked/BillReturned frame.
                    if (_lastEmittedPollState == CcNetState.BillStacked && _pendingStackedCodes.Count > 0)
                    {
                        _pendingStackedCodes.Dequeue();
                    }
                    else if (_lastEmittedPollState == CcNetState.BillReturned && _pendingReturnedCodes.Count > 0)
                    {
                        _pendingReturnedCodes.Dequeue();
                    }
                    _lastEmittedPollState = null;
                    return;

                case CcNetCommand.Nak:
                    return;

                case CcNetCommand.Reset:
                    EscrowNoteCode = null;
                    IsEnabled = false;
                    IsEscrowEnabled = false;
                    _pendingStackedCodes.Clear();
                    _pendingReturnedCodes.Clear();
                    _lastEmittedPollState = null;
                    _pollQueue.Clear();
                    _pollQueue.Enqueue((CcNetState.Initialize, null));
                    _pollQueue.Enqueue((CcNetState.UnitDisabled, null));
                    EnqueueResponseLocked(CcNetFrame.BuildAck());
                    return;

                case CcNetCommand.GetStatus:
                    _lastEmittedPollState = null;
                    EnqueueResponseLocked(CcNetFrame.BuildCommand((CcNetCommand)0x00, new byte[6]));
                    return;

                case CcNetCommand.SetSecurity:
                    _lastEmittedPollState = null;
                    EnqueueResponseLocked(CcNetFrame.BuildAck());
                    return;

                case CcNetCommand.Identification:
                    _lastEmittedPollState = null;
                    if (ForceShortIdentifyOnce)
                    {
                        ForceShortIdentifyOnce = false;
                        WireTap?.RecordFault(DeviceTag, "ShortIdentify 6B (forced)");
                        // Valid-CRC 6-byte short response (triggers Identify < 18-byte guard).
                        EnqueueResponseLocked(CcNetFrame.BuildAck());
                        return;
                    }

                    EnqueueResponseLocked(BuildIdentificationFrame());
                    return;

                case CcNetCommand.EnableBillTypes:
                    _lastEmittedPollState = null;
                    if (frame.Length >= 10)
                    {
                        var anyEnabled = frame[4] != 0 || frame[5] != 0 || frame[6] != 0;
                        var anyEscrow = frame[7] != 0 || frame[8] != 0 || frame[9] != 0;
                        IsEnabled = anyEnabled;
                        IsEscrowEnabled = anyEscrow;
                    }
                    EnqueueResponseLocked(CcNetFrame.BuildAck());
                    return;

                case CcNetCommand.Stack:
                    if (EscrowNoteCode.HasValue)
                    {
                        var code = EscrowNoteCode.Value;
                        EscrowNoteCode = null;
                        _stackBoxNoteCodes.Add(code);
                        _billTable.TryGetDenomination(code, out var denom);
                        _stackBoxNotes.Add(denom);
                        _pendingStackedCodes.Enqueue(code);
                    }
                    _lastEmittedPollState = null;
                    EnqueueResponseLocked(CcNetFrame.BuildAck());
                    return;

                case CcNetCommand.Return:
                    if (EscrowNoteCode.HasValue)
                    {
                        var code = EscrowNoteCode.Value;
                        EscrowNoteCode = null;
                        _pendingReturnedCodes.Enqueue(code);
                    }
                    _lastEmittedPollState = null;
                    EnqueueResponseLocked(CcNetFrame.BuildAck());
                    return;

                case CcNetCommand.Hold:
                    _lastEmittedPollState = null;
                    EnqueueResponseLocked(CcNetFrame.BuildAck());
                    return;

                case CcNetCommand.Poll:
                    EnqueueResponseLocked(BuildNextPollFrameLocked());
                    return;

                default:
                    _lastEmittedPollState = null;
                    EnqueueResponseLocked(CcNetFrame.BuildCommand((CcNetCommand)CcNetState.IllegalCommand));
                    return;
            }
        }

        private byte[] BuildNextPollFrameLocked()
        {
            if (IsCassetteRemoved)
            {
                _lastEmittedPollState = CcNetState.DropCassetteOutOfPosition;
                return CcNetFrame.BuildCommand((CcNetCommand)CcNetState.DropCassetteOutOfPosition);
            }

            if (_pendingStackedCodes.Count > 0)
            {
                _lastEmittedPollState = CcNetState.BillStacked;
                return CcNetFrame.BuildCommand((CcNetCommand)CcNetState.BillStacked, new[] { _pendingStackedCodes.Peek() });
            }

            if (_pendingReturnedCodes.Count > 0)
            {
                _lastEmittedPollState = CcNetState.BillReturned;
                return CcNetFrame.BuildCommand((CcNetCommand)CcNetState.BillReturned, new[] { _pendingReturnedCodes.Peek() });
            }

            while (_pollQueue.Count > 0)
            {
                var next = _pollQueue.Dequeue();
                if (next.State == CcNetState.EscrowPosition && !EscrowNoteCode.HasValue)
                {
                    continue;
                }

                _lastEmittedPollState = next.State;
                if (next.State == CcNetState.EscrowPosition && EscrowNoteCode.HasValue)
                {
                    return CcNetFrame.BuildCommand((CcNetCommand)CcNetState.EscrowPosition, new[] { EscrowNoteCode.Value });
                }

                return next.SubCode.HasValue
                    ? CcNetFrame.BuildCommand((CcNetCommand)next.State, new[] { next.SubCode.Value })
                    : CcNetFrame.BuildCommand((CcNetCommand)next.State);
            }

            if (EscrowNoteCode.HasValue)
            {
                _lastEmittedPollState = CcNetState.EscrowPosition;
                return CcNetFrame.BuildCommand((CcNetCommand)CcNetState.EscrowPosition, new[] { EscrowNoteCode.Value });
            }

            var idleState = IsEnabled ? CcNetState.Idling : CcNetState.UnitDisabled;
            _lastEmittedPollState = idleState;
            return CcNetFrame.BuildCommand((CcNetCommand)idleState);
        }

        private void EnqueueResponseLocked(byte[] frame)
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

            var payload = frame;

            if (_faults.Roll(_faults.Profile.TruncatedFrameRate, DeviceTag, FaultKind.TruncatedFrame, "TruncatedFrame"))
            {
                payload = payload[.._faults.NextInt(1, Math.Max(2, payload.Length))];
            }
            else if (_faults.Roll(_faults.Profile.CorruptChecksumRate, DeviceTag, FaultKind.CorruptChecksum, "CorruptCrc"))
            {
                payload = _faults.CorruptByteAt(payload, payload.Length - 1);
            }

            if (_faults.Roll(_faults.Profile.LeadingNoiseRate, DeviceTag, FaultKind.LeadingNoise, "LeadingNoise"))
            {
                _rxQueue.Enqueue(_faults.GenerateNoise(3, CcNetFrame.Sync));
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

        private static byte[] BuildIdentificationFrame()
        {
            var part = Encoding.ASCII.GetBytes("SIM-BILL-1000  "); // 15 bytes
            var serial = Encoding.ASCII.GetBytes("SIM000000001");  // 12 bytes
            var frame = new byte[3 + part.Length + serial.Length + 2];
            frame[0] = CcNetFrame.Sync;
            frame[1] = CcNetFrame.DefaultAddress;
            frame[2] = (byte)frame.Length;
            Array.Copy(part, 0, frame, 3, part.Length);
            Array.Copy(serial, 0, frame, 3 + part.Length, serial.Length);

            var crc = CcNetFrame.ComputeCrc16(frame.AsSpan(0, frame.Length - 2));
            frame[frame.Length - 2] = (byte)(crc & 0xFF);
            frame[frame.Length - 1] = (byte)((crc >> 8) & 0xFF);
            return frame;
        }

        private static string DescribeTx(byte[] bytes)
        {
            if (bytes.Length >= 4 && bytes[0] == CcNetFrame.Sync)
            {
                var cmd = (CcNetCommand)bytes[3];
                return $"CCNet {cmd}";
            }

            return $"RAW ({bytes.Length}B)";
        }

        private static string DescribeRx(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length >= 4 && bytes[0] == CcNetFrame.Sync)
            {
                var code = bytes[3];
                if (code == (byte)CcNetCommand.Ack) return "ACK";
                if (code == (byte)CcNetCommand.Nak) return "NAK";
                return $"STATE 0x{code:X2} ({(CcNetState)code})";
            }

            return $"CHUNK ({bytes.Length}B)";
        }

        private sealed class SelfFactory : ISerialTransportFactory
        {
            private readonly SimulatedCashCodeValidator _device;

            public SelfFactory(SimulatedCashCodeValidator device) => _device = device;

            public ISerialTransport Create() => _device;
        }
    }
}
