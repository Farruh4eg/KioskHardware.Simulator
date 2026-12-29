using System;

namespace KioskHardware.Simulator.Faults
{
    public enum FaultKind
    {
        AckDropBefore = 0,
        AckDropAfter = 1,
        ResponseTimeoutAfterAck = 2,
        TruncatedFrame = 3,
        CorruptChecksum = 4,
        LeadingNoise = 5,
        ChunkedRead = 6,
        PortDisconnect = 7,
        StallAfterDispense = 8
    }

    public sealed class FaultBreakdown
    {
        public int AckDropBefore { get; }
        public int AckDropAfter { get; }
        public int ResponseTimeoutAfterAck { get; }
        public int TruncatedFrame { get; }
        public int CorruptChecksum { get; }
        public int LeadingNoise { get; }
        public int ChunkedRead { get; }
        public int PortDisconnect { get; }
        public int StallAfterDispense { get; }

        public int Total =>
            AckDropBefore +
            AckDropAfter +
            ResponseTimeoutAfterAck +
            TruncatedFrame +
            CorruptChecksum +
            LeadingNoise +
            ChunkedRead +
            PortDisconnect +
            StallAfterDispense;

        public static FaultBreakdown Empty { get; } = new FaultBreakdown(0, 0, 0, 0, 0, 0, 0, 0, 0);

        public FaultBreakdown(
            int ackDropBefore,
            int ackDropAfter,
            int responseTimeoutAfterAck,
            int truncatedFrame,
            int corruptChecksum,
            int leadingNoise,
            int chunkedRead,
            int portDisconnect,
            int stallAfterDispense)
        {
            AckDropBefore = ackDropBefore;
            AckDropAfter = ackDropAfter;
            ResponseTimeoutAfterAck = responseTimeoutAfterAck;
            TruncatedFrame = truncatedFrame;
            CorruptChecksum = corruptChecksum;
            LeadingNoise = leadingNoise;
            ChunkedRead = chunkedRead;
            PortDisconnect = portDisconnect;
            StallAfterDispense = stallAfterDispense;
        }

        public int GetCount(FaultKind kind)
        {
            return kind switch
            {
                FaultKind.AckDropBefore => AckDropBefore,
                FaultKind.AckDropAfter => AckDropAfter,
                FaultKind.ResponseTimeoutAfterAck => ResponseTimeoutAfterAck,
                FaultKind.TruncatedFrame => TruncatedFrame,
                FaultKind.CorruptChecksum => CorruptChecksum,
                FaultKind.LeadingNoise => LeadingNoise,
                FaultKind.ChunkedRead => ChunkedRead,
                FaultKind.PortDisconnect => PortDisconnect,
                FaultKind.StallAfterDispense => StallAfterDispense,
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown fault kind.")
            };
        }

        public static FaultBreakdown FromArray(int[] counts)
        {
            if (counts == null)
                throw new ArgumentNullException(nameof(counts));
            if (counts.Length < 9)
                throw new ArgumentException("Expected at least 9 fault counters.", nameof(counts));

            return new FaultBreakdown(
                counts[(int)FaultKind.AckDropBefore],
                counts[(int)FaultKind.AckDropAfter],
                counts[(int)FaultKind.ResponseTimeoutAfterAck],
                counts[(int)FaultKind.TruncatedFrame],
                counts[(int)FaultKind.CorruptChecksum],
                counts[(int)FaultKind.LeadingNoise],
                counts[(int)FaultKind.ChunkedRead],
                counts[(int)FaultKind.PortDisconnect],
                counts[(int)FaultKind.StallAfterDispense]);
        }

        public static FaultBreakdown Combine(FaultBreakdown a, FaultBreakdown b)
        {
            return new FaultBreakdown(
                a.AckDropBefore + b.AckDropBefore,
                a.AckDropAfter + b.AckDropAfter,
                a.ResponseTimeoutAfterAck + b.ResponseTimeoutAfterAck,
                a.TruncatedFrame + b.TruncatedFrame,
                a.CorruptChecksum + b.CorruptChecksum,
                a.LeadingNoise + b.LeadingNoise,
                a.ChunkedRead + b.ChunkedRead,
                a.PortDisconnect + b.PortDisconnect,
                a.StallAfterDispense + b.StallAfterDispense);
        }
    }
}
