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
    public sealed class SimulatedVkp80Printer : IByteTransport
    {
        private const string DeviceTag = "Printer";

        private readonly object _sync = new object();
        private readonly DeterministicFaultInjector _faults;
        private readonly WireActivityGuard _wireGuard = new WireActivityGuard();
        private readonly Queue<byte[]> _rxQueue = new Queue<byte[]>();
        private readonly List<byte> _activeChunk = new List<byte>();

        public string? DeviceName { get; set; } = "/dev/usb/lp0";
        public bool IsOpen { get; private set; }
        public WireTap? WireTap { get; set; }
        public TimeSpan WireDelay { get; set; }
        public bool WireInterleavingDetected => _wireGuard.WireInterleavingDetected;
        public int WireInterleavingCount => _wireGuard.WireInterleavingCount;

        public int InitialPaperLines { get; private set; }
        public int PaperLinesRemaining { get; private set; }
        public int NearEndLinesThreshold { get; set; } = 10;
        public bool IsCoverOpen { get; set; }
        public bool IsPaperJammed { get; set; }
        public bool HasCutterError { get; set; }
        public bool HasTicketInPresenter { get; private set; }
        public int PrintedJobsCount { get; private set; }
        public int PresentedTicketsCount { get; private set; }
        public int RetractedTicketsCount { get; private set; }
        public int TotalCutsCount { get; private set; }
        public string LastReceiptText { get; private set; } = string.Empty;

        public SimulatedVkp80Printer(DeterministicFaultInjector faults, int initialPaperLines = 200)
        {
            _faults = faults ?? throw new ArgumentNullException(nameof(faults));
            InitialPaperLines = Math.Max(0, initialPaperLines);
            PaperLinesRemaining = InitialPaperLines;
        }

        public void ReplacePaperRoll(int lines)
        {
            lock (_sync)
            {
                var safeLines = Math.Max(0, lines);
                InitialPaperLines = Math.Max(InitialPaperLines, safeLines);
                PaperLinesRemaining = safeLines;
                IsPaperJammed = false;
                HasCutterError = false;
                IsCoverOpen = false;
            }
        }

        public void CollectPresentedTicket()
        {
            lock (_sync)
            {
                HasTicketInPresenter = false;
            }
        }

        public void PowerCycle()
        {
            lock (_sync)
            {
                HasTicketInPresenter = false;
                _rxQueue.Clear();
                _activeChunk.Clear();
            }

            WireTap?.RecordFault(DeviceTag, "POWER_CYCLE");
        }

        public Task OpenAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                IsOpen = true;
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
            var data = buffer.ToArray();

            var tap = WireTap;
            if (tap != null)
            {
                var note = (data.Length == 3 && data[0] == 0x10 && data[1] == 0x04)
                    ? $"DLE EOT {data[2]}"
                    : $"PrintJob ({data.Length}B)";
                tap.RecordTx(DeviceTag, data, note);
            }

            lock (_sync)
            {
                if (!IsOpen)
                    throw new IOException("Simulated printer device is closed.");

                if (data.Length == 3 && data[0] == 0x10 && data[1] == 0x04)
                {
                    HandleStatusQueryLocked(data[2]);
                    return;
                }

                HandlePrintJobLocked(data);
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
                    throw new IOException("Simulated printer device is closed.");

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
                    var note = (count >= 2 && slice[0] == 0x10 && slice[1] == 0x0F)
                        ? "VKP80 FullStatus"
                        : $"StatusByte ({count}B)";
                    rxTap.RecordRx(DeviceTag, slice, note);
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

        private void HandleStatusQueryLocked(byte statusId)
        {
            if (_faults.Roll(_faults.Profile.ResponseTimeoutAfterAckRate, DeviceTag, FaultKind.ResponseTimeoutAfterAck, "StatusTimeout"))
                return;

            var isPaperOut = PaperLinesRemaining <= 0;
            var isPaperNearEnd = PaperLinesRemaining > 0 && PaperLinesRemaining <= NearEndLinesThreshold;
            var isOffline = IsCoverOpen || IsPaperJammed || HasCutterError || isPaperOut;

            byte[] response;
            switch (statusId)
            {
                case 1: // Printer status
                    response = new[] { (byte)(0x12 | (isOffline ? 0x08 : 0x00)) };
                    break;

                case 2: // Offline status
                {
                    byte b = 0x12;
                    if (IsCoverOpen) b |= 0x04;
                    if (isPaperOut) b |= 0x20;
                    if (IsPaperJammed || HasCutterError) b |= 0x40;
                    response = new[] { b };
                    break;
                }

                case 3: // Error status
                {
                    byte b = 0x12;
                    if (HasCutterError) b |= 0x08;
                    if (IsPaperJammed) b |= 0x20;
                    response = new[] { b };
                    break;
                }

                case 4: // Paper sensor status
                {
                    byte b = 0x12;
                    if (isPaperNearEnd) b |= 0x0C;
                    if (isPaperOut) b |= 0x60;
                    response = new[] { b };
                    break;
                }

                case 20: // Custom VKP80II 6-byte full status: [0x10, 0x0F, paper, user, recoverable, unrecoverable]
                {
                    byte paper = 0x00;
                    if (isPaperOut) paper |= 0x01;
                    if (isPaperNearEnd) paper |= 0x04;
                    if (HasTicketInPresenter) paper |= 0x20;

                    byte user = 0x00;
                    if (IsCoverOpen) user |= 0x01;

                    byte recoverable = 0x00;
                    byte unrecoverable = 0x00;
                    if (HasCutterError) unrecoverable |= 0x01;
                    if (IsPaperJammed) unrecoverable |= 0x40;

                    response = new byte[] { 0x10, 0x0F, paper, user, recoverable, unrecoverable };
                    break;
                }

                default:
                    response = new[] { (byte)0x12 };
                    break;
            }

            if (statusId == 20 && _faults.Roll(_faults.Profile.LeadingNoiseRate, DeviceTag, FaultKind.LeadingNoise, "LeadingNoise"))
            {
                _rxQueue.Enqueue(_faults.GenerateNoise(2, 0x10));
            }

            if (statusId == 20 && _faults.Roll(_faults.Profile.ChunkedReadRate, DeviceTag, FaultKind.ChunkedRead, "ChunkedRead"))
            {
                foreach (var chunk in _faults.SplitIntoChunks(response))
                {
                    _rxQueue.Enqueue(chunk);
                }
            }
            else
            {
                _rxQueue.Enqueue(response);
            }
        }

        private void HandlePrintJobLocked(byte[] data)
        {
            if (data.Length == 0)
                return;

            var consumedLines = 0;
            var codePage = 0;
            string? pendingQrPayload = null;
            var receiptText = new StringBuilder();

            for (var i = 0; i < data.Length; i++)
            {
                var b = data[i];

                // ESC 0x40 (initialize printer)
                if (b == 0x1B && i + 1 < data.Length && data[i + 1] == 0x40)
                {
                    codePage = 0;
                    i += 1;
                    continue;
                }

                // ESC t n (select character code page)
                if (b == 0x1B && i + 2 < data.Length && data[i + 1] == 0x74)
                {
                    codePage = data[i + 2];
                    i += 2;
                    continue;
                }

                // ESC a n / ESC E n / ESC ! n (formatting sequences)
                if (b == 0x1B && i + 2 < data.Length && (data[i + 1] == 0x61 || data[i + 1] == 0x45 || data[i + 1] == 0x21))
                {
                    i += 2;
                    continue;
                }

                // ESC d n (feed n lines)
                if (b == 0x1B && i + 2 < data.Length && data[i + 1] == 0x64)
                {
                    var feed = data[i + 2];
                    consumedLines += feed;
                    for (var f = 0; f < Math.Min((int)feed, 4); f++)
                    {
                        receiptText.Append('\n');
                    }
                    i += 2;
                    continue;
                }

                // GS ( k pL pH 31 ... (QR code blocks)
                if (b == 0x1D && i + 4 < data.Length && data[i + 1] == 0x28 && data[i + 2] == 0x6B)
                {
                    var len = data[i + 3] | (data[i + 4] << 8);
                    if (len >= 3 && i + 5 + len <= data.Length)
                    {
                        if (data[i + 5] == 0x31 && data[i + 6] == 0x50 && len > 3)
                        {
                            pendingQrPayload = Encoding.UTF8.GetString(data, i + 8, len - 3);
                        }
                        else if (data[i + 5] == 0x31 && data[i + 6] == 0x51)
                        {
                            consumedLines += 4;
                            receiptText.Append("[QR: ");
                            receiptText.Append(pendingQrPayload ?? "?");
                            receiptText.Append("]\n");
                        }

                        i += 4 + len;
                        continue;
                    }
                }

                // GS V m [n] (cut)
                if (b == 0x1D && i + 2 < data.Length && data[i + 1] == 0x56)
                {
                    TotalCutsCount++;
                    receiptText.Append("------------------------ [CUT]\n");
                    var mode = data[i + 2];
                    if (mode == 0x41 || mode == 0x42)
                    {
                        if (i + 3 < data.Length)
                        {
                            consumedLines += data[i + 3];
                            i += 3;
                        }
                        else
                        {
                            i += 2;
                        }
                    }
                    else
                    {
                        i += 2;
                    }
                    continue;
                }

                // Custom VKP80II presenter: GS e 3 steps (eject) / GS e 2 (retract)
                if (b == 0x1D && i + 2 < data.Length && data[i + 1] == 0x65)
                {
                    if (data[i + 2] == 0x03 && i + 3 < data.Length)
                    {
                        HasTicketInPresenter = true;
                        PresentedTicketsCount++;
                        receiptText.Append("[PRESENTER: EJECTED]\n");
                        i += 3;
                        continue;
                    }
                    if (data[i + 2] == 0x02)
                    {
                        HasTicketInPresenter = false;
                        RetractedTicketsCount++;
                        i += 2;
                        continue;
                    }
                }

                // LF
                if (b == 0x0A)
                {
                    consumedLines++;
                    receiptText.Append('\n');
                    continue;
                }

                if (b == 0x0D)
                    continue;

                if (b >= 0x20)
                {
                    receiptText.Append(DecodeByteForCodePage(b, codePage));
                }
            }

            if (receiptText.Length > 0)
            {
                var decoded = receiptText.ToString().TrimEnd('\n');
                if (decoded.Length > 0)
                {
                    LastReceiptText = decoded;
                }
            }

            if (consumedLines > 0)
            {
                PaperLinesRemaining = Math.Max(0, PaperLinesRemaining - consumedLines);
                PrintedJobsCount++;
            }
        }

        private static char DecodeByteForCodePage(byte b, int codePage)
        {
            if (b < 0x80)
                return (char)b;

            // CP866 (PC866 Cyrillic)
            if (codePage == 17)
            {
                if (b >= 0x80 && b <= 0xAF) return (char)(0x0410 + (b - 0x80));
                if (b >= 0xE0 && b <= 0xEF) return (char)(0x0440 + (b - 0xE0));
                if (b == 0xF0) return '\u0401';
                if (b == 0xF1) return '\u0451';
                if (b == 0xFC) return '\u2116';
            }

            // CP1251 (Windows Cyrillic)
            if (codePage == 73)
            {
                if (b >= 0xC0) return (char)(0x0410 + (b - 0xC0));
                if (b == 0xA8) return '\u0401';
                if (b == 0xB8) return '\u0451';
                if (b == 0xB9) return '\u2116';
            }

            return '.';
        }
    }
}
