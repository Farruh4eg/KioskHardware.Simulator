using System;
using System.Collections.Generic;
using KioskHardware.Simulator.Diagnostics;

namespace KioskHardware.Simulator.Faults
{
    public sealed class DeterministicFaultInjector
    {
        private readonly Random _random;
        private readonly Dictionary<string, int> _faultCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, double?[]> _deviceOverrides = new Dictionary<string, double?[]>(StringComparer.OrdinalIgnoreCase);
        private readonly int[] _kindCounts = new int[9];

        public int Seed { get; }
        public FaultProfile Profile { get; }
        public bool FaultsEnabled { get; set; } = true;
        public int TotalFaultsInjected { get; private set; }
        public IReadOnlyDictionary<string, int> FaultCountsByKind => _faultCounts;
        public Action<string>? OnFaultInjected { get; set; }
        public WireTap? WireTap { get; set; }

        public DeterministicFaultInjector(int seed, FaultProfile profile)
        {
            Seed = seed;
            Profile = profile ?? throw new ArgumentNullException(nameof(profile));
            _random = new Random(seed);
        }

        public int NextInt(int minInclusive, int maxExclusive)
            => _random.Next(minInclusive, maxExclusive);

        public double NextDouble()
            => _random.NextDouble();

        public void SetFaultRate(string targetDeviceOrAll, FaultKind kind, double rate)
        {
            var clamped = Math.Clamp(rate, 0.0, 1.0);
            FaultsEnabled = true;

            if (string.Equals(targetDeviceOrAll, "all", StringComparison.OrdinalIgnoreCase))
            {
                Profile.Name = "Custom";
                SetProfileRate(kind, clamped);
                foreach (var overrides in _deviceOverrides.Values)
                {
                    overrides[(int)kind] = null;
                }
                return;
            }

            var tag = NormalizeDeviceTag(targetDeviceOrAll);
            if (!_deviceOverrides.TryGetValue(tag, out var arr))
            {
                arr = new double?[9];
                _deviceOverrides[tag] = arr;
            }

            arr[(int)kind] = clamped;
        }

        public void ClearAllFaultRates()
        {
            Profile.Name = "Clean";
            Profile.AckDropBeforeExecuteRate = 0.0;
            Profile.AckDropAfterExecuteRate = 0.0;
            Profile.ResponseTimeoutAfterAckRate = 0.0;
            Profile.TruncatedFrameRate = 0.0;
            Profile.CorruptChecksumRate = 0.0;
            Profile.LeadingNoiseRate = 0.0;
            Profile.ChunkedReadRate = 0.0;
            Profile.PortDisconnectRate = 0.0;
            Profile.StallAfterDispenseRate = 0.0;
            _deviceOverrides.Clear();
        }

        public bool Roll(double rate, string device, FaultKind kind, string? detail = null)
        {
            var effectiveRate = TryGetDeviceOverride(device, kind, out var overrideRate) ? overrideRate : rate;
            if (!FaultsEnabled || effectiveRate <= 0.0)
                return false;

            if (effectiveRate >= 1.0 || _random.NextDouble() < effectiveRate)
            {
                RecordFault(device, kind, detail);
                return true;
            }

            return false;
        }

        private bool TryGetDeviceOverride(string device, FaultKind kind, out double rate)
        {
            if (_deviceOverrides.TryGetValue(device, out var arr))
            {
                var value = arr[(int)kind];
                if (value.HasValue)
                {
                    rate = value.Value;
                    return true;
                }
            }

            rate = 0.0;
            return false;
        }

        private void SetProfileRate(FaultKind kind, double rate)
        {
            switch (kind)
            {
                case FaultKind.AckDropBefore:
                    Profile.AckDropBeforeExecuteRate = rate;
                    break;
                case FaultKind.AckDropAfter:
                    Profile.AckDropAfterExecuteRate = rate;
                    break;
                case FaultKind.ResponseTimeoutAfterAck:
                    Profile.ResponseTimeoutAfterAckRate = rate;
                    break;
                case FaultKind.TruncatedFrame:
                    Profile.TruncatedFrameRate = rate;
                    break;
                case FaultKind.CorruptChecksum:
                    Profile.CorruptChecksumRate = rate;
                    break;
                case FaultKind.LeadingNoise:
                    Profile.LeadingNoiseRate = rate;
                    break;
                case FaultKind.ChunkedRead:
                    Profile.ChunkedReadRate = rate;
                    break;
                case FaultKind.PortDisconnect:
                    Profile.PortDisconnectRate = rate;
                    break;
                case FaultKind.StallAfterDispense:
                    Profile.StallAfterDispenseRate = rate;
                    break;
            }
        }

        private static string NormalizeDeviceTag(string target)
        {
            return target.Trim().ToLowerInvariant() switch
            {
                "puloon" => "Puloon",
                "cashcode" => "CashCode",
                "cctalk" => "CcTalk",
                "modem" => "Modem",
                "printer" => "Printer",
                _ => throw new ArgumentException($"Unknown fault target '{target}'.", nameof(target))
            };
        }

        public bool Roll(double rate, string device, string faultKind)
        {
            if (!FaultsEnabled || rate <= 0.0)
                return false;

            if (rate >= 1.0 || _random.NextDouble() < rate)
            {
                RecordFault(device, MapLegacyFaultKind(faultKind), faultKind);
                return true;
            }

            return false;
        }

        public void RecordFault(string device, FaultKind kind, string? detail = null)
        {
            TotalFaultsInjected++;
            _kindCounts[(int)kind]++;
            var label = detail ?? kind.ToString();
            var key = $"{device}:{label}";
            _faultCounts[key] = _faultCounts.TryGetValue(key, out var count) ? count + 1 : 1;
            OnFaultInjected?.Invoke($"FAULT {key}");

            var tap = WireTap;
            if (tap != null)
            {
                tap.RecordFault(device, label);
            }
        }

        public void RecordFault(string device, string faultKind)
            => RecordFault(device, MapLegacyFaultKind(faultKind), faultKind);

        public FaultBreakdown CaptureBreakdown()
            => FaultBreakdown.FromArray(_kindCounts);

        private static FaultKind MapLegacyFaultKind(string faultKind)
        {
            return faultKind switch
            {
                "AckDropBeforeExecute" => FaultKind.AckDropBefore,
                "AckDropAfterExecute" => FaultKind.AckDropAfter,
                "ResponseTimeoutAfterAck" or "ResponseTimeout" or "StatusTimeout" => FaultKind.ResponseTimeoutAfterAck,
                "TruncatedFrame" => FaultKind.TruncatedFrame,
                "CorruptBcc" or "CorruptCrc" or "CorruptChecksum" => FaultKind.CorruptChecksum,
                "LeadingNoise" or "LeadingNoiseBeforeAck" or "LeadingNoiseBeforeFrame" or "LeadingGlitch" or "InterleavedUrc" => FaultKind.LeadingNoise,
                "ChunkedRead" => FaultKind.ChunkedRead,
                "PortDisconnect" => FaultKind.PortDisconnect,
                "StallAfterDispense" => FaultKind.StallAfterDispense,
                _ => FaultKind.LeadingNoise
            };
        }

        public byte[] GenerateNoise(int maxBytes, params byte[] excludedBytes)
        {
            var length = _random.Next(1, Math.Max(2, maxBytes + 1));
            var noise = new byte[length];
            for (var i = 0; i < length; i++)
            {
                byte candidate;
                var guard = 0;
                do
                {
                    candidate = (byte)_random.Next(0, 256);
                    guard++;
                }
                while (guard < 32 && Array.IndexOf(excludedBytes, candidate) >= 0);

                noise[i] = candidate;
            }

            return noise;
        }

        public byte[] CorruptByteAt(byte[] data, int index)
        {
            var copy = (byte[])data.Clone();
            if (copy.Length == 0)
                return copy;

            var safeIndex = Math.Clamp(index, 0, copy.Length - 1);
            var mask = (byte)_random.Next(1, 256);
            copy[safeIndex] ^= mask;
            return copy;
        }

        public byte[][] SplitIntoChunks(byte[] data)
        {
            if (data.Length <= 1)
                return new[] { data };

            var chunks = new List<byte[]>();
            var offset = 0;
            while (offset < data.Length)
            {
                var remaining = data.Length - offset;
                var size = remaining == 1 ? 1 : _random.Next(1, Math.Min(remaining, 4) + 1);
                var chunk = new byte[size];
                Array.Copy(data, offset, chunk, 0, size);
                chunks.Add(chunk);
                offset += size;
            }

            return chunks.ToArray();
        }
    }
}
