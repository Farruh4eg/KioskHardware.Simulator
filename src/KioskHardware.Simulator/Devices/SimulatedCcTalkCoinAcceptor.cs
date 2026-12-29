using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.Abstractions;
using KioskHardware.CcTalk;
using KioskHardware.Simulator.Diagnostics;
using KioskHardware.Simulator.Faults;

namespace KioskHardware.Simulator.Devices
{
    public sealed class SimulatedCcTalkCoinAcceptor : ISerialTransport
    {
        private const string DeviceTag = "CcTalk";
        private const int BufferSlots = 5;

        private readonly object _sync = new object();
        private readonly DeterministicFaultInjector _faults;
        private readonly WireActivityGuard _wireGuard = new WireActivityGuard();
        private readonly Queue<byte[]> _rxQueue = new Queue<byte[]>();
        private readonly List<byte> _activeChunk = new List<byte>();
        private readonly CcTalkEventEntry[] _events = new CcTalkEventEntry[BufferSlots];
        private readonly List<byte> _insertedChannels = new List<byte>();

        private bool _disconnectOnNextRead;

        public string? PortName { get; private set; } = "/dev/ttyUSB2";
        public bool IsOpen { get; private set; }
        public ISerialTransportFactory TransportFactory { get; }
        public WireTap? WireTap { get; set; }
        public TimeSpan WireDelay { get; set; }
        public bool WireInterleavingDetected => _wireGuard.WireInterleavingDetected;
        public int WireInterleavingCount => _wireGuard.WireInterleavingCount;

        public byte EventCounter { get; private set; }
        public int TotalCoinsInserted { get; private set; }
        public ushort InhibitMask { get; private set; }
        public bool MasterInhibitEnabled { get; private set; }
        public bool EmitTxEcho { get; set; } = true;

        public IReadOnlyList<byte> InsertedChannels
        {
            get { lock (_sync) { return _insertedChannels.ToArray(); } }
        }

        public SimulatedCcTalkCoinAcceptor(DeterministicFaultInjector faults)
        {
            _faults = faults ?? throw new ArgumentNullException(nameof(faults));
            TransportFactory = new SelfFactory(this);
        }

        public void SetEventCounter(byte counter)
        {
            lock (_sync)
            {
                EventCounter = counter;
            }
        }

        public void InsertCoin(byte channel, byte route = 1)
        {
            lock (_sync)
            {
                ShiftAndPushEventLocked(new CcTalkEventEntry(channel, route));
                TotalCoinsInserted++;
                _insertedChannels.Add(channel);
            }
        }

        public void InjectError(byte errorCode)
        {
            lock (_sync)
            {
                ShiftAndPushEventLocked(new CcTalkEventEntry(0, errorCode));
            }
        }

        public void PowerCycle()
        {
            lock (_sync)
            {
                EventCounter = 0;
                Array.Clear(_events, 0, _events.Length);
                InhibitMask = 0;
                MasterInhibitEnabled = false;
                _disconnectOnNextRead = false;
                _rxQueue.Clear();
                _activeChunk.Clear();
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
            var request = buffer.ToArray();

            var tap = WireTap;
            if (tap != null)
            {
                var note = request.Length >= 4 ? $"HDR {request[3]} ({(CcTalkCommand)request[3]})" : $"RAW ({request.Length}B)";
                tap.RecordTx(DeviceTag, request, note);
            }

            lock (_sync)
            {
                if (!IsOpen)
                    throw new IOException("Simulated ccTalk port is closed.");

                if (!CcTalkFrame.TryParse(request, out var message) || message == null)
                    return;

                var reply = BuildReplyLocked(message);
                EnqueueReplyLocked(request, reply);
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
                    throw new IOException("Simulated ccTalk port is closed.");

                if (_disconnectOnNextRead)
                {
                    _disconnectOnNextRead = false;
                    IsOpen = false;
                    WireTap?.RecordFault(DeviceTag, "USB disconnect on ReadAsync");
                    throw new IOException("Simulated ccTalk USB disconnect.");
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
                    rxTap.RecordRx(DeviceTag, slice, $"RX ({count}B)");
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

        private void ShiftAndPushEventLocked(CcTalkEventEntry entry)
        {
            // ccTalk event counter wraps 255 -> 1 (skipping 0, which indicates power-up reset).
            EventCounter = EventCounter == 255 ? (byte)1 : (byte)(EventCounter + 1);

            for (var i = BufferSlots - 1; i > 0; i--)
            {
                _events[i] = _events[i - 1];
            }

            _events[0] = entry;
        }

        private byte[] BuildReplyLocked(CcTalkMessage request)
        {
            var command = (CcTalkCommand)request.Header;

            switch (command)
            {
                case CcTalkCommand.SimplePoll:
                    return BuildHostReply(0x00);

                case CcTalkCommand.RequestManufacturerId:
                    return BuildHostReply(0x00, Encoding.ASCII.GetBytes("SIM-CORP"));

                case CcTalkCommand.RequestEquipmentCategoryId:
                    return BuildHostReply(0x00, Encoding.ASCII.GetBytes("Coin Acceptor"));

                case CcTalkCommand.RequestProductCode:
                    return BuildHostReply(0x00, Encoding.ASCII.GetBytes("SIM-CA1"));

                case CcTalkCommand.RequestSoftwareRevision:
                    return BuildHostReply(0x00, Encoding.ASCII.GetBytes("v1.0"));

                case CcTalkCommand.ModifyInhibitStatus:
                    if (request.Data.Length >= 2)
                    {
                        InhibitMask = (ushort)(request.Data[0] | (request.Data[1] << 8));
                    }
                    return BuildHostReply(0x00);

                case CcTalkCommand.ModifyMasterInhibitStatus:
                    if (request.Data.Length >= 1)
                    {
                        MasterInhibitEnabled = request.Data[0] != 0;
                    }
                    return BuildHostReply(0x00);

                case CcTalkCommand.ReadBufferedCreditOrErrorCodes:
                {
                    var payload = new byte[1 + (BufferSlots * 2)];
                    payload[0] = EventCounter;
                    for (var i = 0; i < BufferSlots; i++)
                    {
                        payload[1 + (i * 2)] = _events[i].CreditOrErrorCode;
                        payload[2 + (i * 2)] = _events[i].ErrorOrRouteCode;
                    }
                    return BuildHostReply(0x00, payload);
                }

                default:
                    return BuildHostReply(0x00);
            }
        }

        private void EnqueueReplyLocked(byte[] request, byte[] reply)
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

            var effectiveReply = reply;
            if (_faults.Roll(_faults.Profile.TruncatedFrameRate, DeviceTag, FaultKind.TruncatedFrame, "TruncatedFrame"))
            {
                effectiveReply = effectiveReply[.._faults.NextInt(1, Math.Max(2, effectiveReply.Length))];
            }
            else if (_faults.Roll(_faults.Profile.CorruptChecksumRate, DeviceTag, FaultKind.CorruptChecksum, "CorruptChecksum"))
            {
                effectiveReply = _faults.CorruptByteAt(effectiveReply, effectiveReply.Length - 1);
            }

            if (_faults.Roll(_faults.Profile.LeadingNoiseRate, DeviceTag, FaultKind.LeadingNoise, "LeadingGlitch"))
            {
                _rxQueue.Enqueue(_faults.GenerateNoise(2, CcTalkFrame.DefaultHostAddress, CcTalkFrame.DefaultDeviceAddress));
            }

            var wire = new List<byte>();
            if (EmitTxEcho)
            {
                wire.AddRange(request);
            }

            wire.AddRange(effectiveReply);
            var combined = wire.ToArray();

            if (_faults.Roll(_faults.Profile.ChunkedReadRate, DeviceTag, FaultKind.ChunkedRead, "ChunkedRead"))
            {
                foreach (var chunk in _faults.SplitIntoChunks(combined))
                {
                    _rxQueue.Enqueue(chunk);
                }
            }
            else
            {
                _rxQueue.Enqueue(combined);
            }
        }

        private static byte[] BuildHostReply(byte header, params byte[] data)
            => CcTalkFrame.Build(CcTalkFrame.DefaultHostAddress, CcTalkFrame.DefaultDeviceAddress, header, data);

        private sealed class SelfFactory : ISerialTransportFactory
        {
            private readonly SimulatedCcTalkCoinAcceptor _device;

            public SelfFactory(SimulatedCcTalkCoinAcceptor device) => _device = device;

            public ISerialTransport Create() => _device;
        }
    }
}
