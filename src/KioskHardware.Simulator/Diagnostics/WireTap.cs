using System;
using System.Collections.Generic;
using System.Text;

namespace KioskHardware.Simulator.Diagnostics
{
    public enum WireDirection
    {
        Tx,
        Rx,
        Fault
    }

    public sealed class WireFrame
    {
        public long Sequence { get; }
        public DateTimeOffset Timestamp { get; }
        public string Device { get; }
        public WireDirection Direction { get; }
        public string HexBytes { get; }
        public string Note { get; }

        public WireFrame(
            long sequence,
            DateTimeOffset timestamp,
            string device,
            WireDirection direction,
            string hexBytes,
            string note)
        {
            Sequence = sequence;
            Timestamp = timestamp;
            Device = device;
            Direction = direction;
            HexBytes = hexBytes;
            Note = note;
        }
    }

    public sealed class WireTap
    {
        private readonly object _sync = new object();
        private readonly WireFrame?[] _ring;
        private int _head;
        private int _count;
        private long _nextSequence = 1;

        public Action<WireFrame>? OnFrame { get; set; }
        public int Capacity => _ring.Length;

        public WireTap(int capacity = 256)
        {
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "WireTap capacity must be positive.");

            _ring = new WireFrame?[capacity];
        }

        public void RecordTx(string device, ReadOnlySpan<byte> data, string note = "")
        {
            var hex = FormatHex(data);
            Append(device, WireDirection.Tx, hex, note);
        }

        public void RecordRx(string device, ReadOnlySpan<byte> data, string note = "")
        {
            var hex = FormatHex(data);
            Append(device, WireDirection.Rx, hex, note);
        }

        public void RecordFault(string device, string note, ReadOnlySpan<byte> data = default)
        {
            var hex = data.IsEmpty ? string.Empty : FormatHex(data);
            Append(device, WireDirection.Fault, hex, note);
        }

        public IReadOnlyList<WireFrame> GetRecent(int maxCount = 100)
        {
            if (maxCount <= 0)
                return Array.Empty<WireFrame>();

            lock (_sync)
            {
                var take = Math.Min(maxCount, _count);
                if (take == 0)
                    return Array.Empty<WireFrame>();

                var result = new WireFrame[take];
                var start = (_head - take + _ring.Length) % _ring.Length;
                for (var i = 0; i < take; i++)
                {
                    result[i] = _ring[(start + i) % _ring.Length]!;
                }

                return result;
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                Array.Clear(_ring, 0, _ring.Length);
                _head = 0;
                _count = 0;
            }
        }

        public static string FormatHex(ReadOnlySpan<byte> bytes, int maxBytes = 64)
        {
            if (bytes.IsEmpty)
                return string.Empty;

            var limit = Math.Min(bytes.Length, maxBytes);
            var sb = new StringBuilder(limit * 3 + 4);
            for (var i = 0; i < limit; i++)
            {
                if (i > 0)
                {
                    sb.Append(' ');
                }

                sb.Append(bytes[i].ToString("X2"));
            }

            if (bytes.Length > maxBytes)
            {
                sb.Append(" ...");
            }

            return sb.ToString();
        }

        private void Append(string device, WireDirection direction, string hexBytes, string note)
        {
            WireFrame frame;
            Action<WireFrame>? callback;

            lock (_sync)
            {
                frame = new WireFrame(
                    _nextSequence++,
                    DateTimeOffset.UtcNow,
                    device,
                    direction,
                    hexBytes,
                    note);

                _ring[_head] = frame;
                _head = (_head + 1) % _ring.Length;
                if (_count < _ring.Length)
                {
                    _count++;
                }

                callback = OnFrame;
            }

            if (callback != null)
            {
                try
                {
                    callback(frame);
                }
                catch
                {
                    // Observers must never break hardware simulation flow.
                }
            }
        }
    }
}
