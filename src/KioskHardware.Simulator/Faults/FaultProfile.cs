using System;

namespace KioskHardware.Simulator.Faults
{
    public sealed class FaultProfile
    {
        public string Name { get; set; } = "Custom";
        public double AckDropBeforeExecuteRate { get; set; }
        public double AckDropAfterExecuteRate { get; set; }
        public double ResponseTimeoutAfterAckRate { get; set; }
        public double TruncatedFrameRate { get; set; }
        public double CorruptChecksumRate { get; set; }
        public double LeadingNoiseRate { get; set; }
        public double ChunkedReadRate { get; set; }
        public double PortDisconnectRate { get; set; }
        public double StallAfterDispenseRate { get; set; }

        public static FaultProfile Clean => new FaultProfile
        {
            Name = "Clean"
        };

        public static FaultProfile Flaky => new FaultProfile
        {
            Name = "Flaky",
            AckDropBeforeExecuteRate = 0.05,
            AckDropAfterExecuteRate = 0.02,
            ResponseTimeoutAfterAckRate = 0.05,
            TruncatedFrameRate = 0.05,
            CorruptChecksumRate = 0.06,
            LeadingNoiseRate = 0.10,
            ChunkedReadRate = 0.25,
            PortDisconnectRate = 0.03,
            StallAfterDispenseRate = 0.02
        };

        public static FaultProfile Harsh => new FaultProfile
        {
            Name = "Harsh",
            AckDropBeforeExecuteRate = 0.14,
            AckDropAfterExecuteRate = 0.06,
            ResponseTimeoutAfterAckRate = 0.12,
            TruncatedFrameRate = 0.10,
            CorruptChecksumRate = 0.12,
            LeadingNoiseRate = 0.22,
            ChunkedReadRate = 0.45,
            PortDisconnectRate = 0.08,
            StallAfterDispenseRate = 0.06
        };

        public FaultProfile Clone() => new FaultProfile
        {
            Name = Name,
            AckDropBeforeExecuteRate = AckDropBeforeExecuteRate,
            AckDropAfterExecuteRate = AckDropAfterExecuteRate,
            ResponseTimeoutAfterAckRate = ResponseTimeoutAfterAckRate,
            TruncatedFrameRate = TruncatedFrameRate,
            CorruptChecksumRate = CorruptChecksumRate,
            LeadingNoiseRate = LeadingNoiseRate,
            ChunkedReadRate = ChunkedReadRate,
            PortDisconnectRate = PortDisconnectRate,
            StallAfterDispenseRate = StallAfterDispenseRate
        };

        public static FaultProfile FromName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Profile name must not be empty.", nameof(name));

            return name.Trim().ToLowerInvariant() switch
            {
                "clean" => Clean,
                "flaky" => Flaky,
                "harsh" => Harsh,
                _ => throw new ArgumentException($"Unknown fault profile '{name}'. Expected: clean, flaky, or harsh.", nameof(name))
            };
        }
    }
}
