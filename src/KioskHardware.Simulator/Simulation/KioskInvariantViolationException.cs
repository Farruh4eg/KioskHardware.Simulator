using System;

namespace KioskHardware.Simulator.Simulation
{
    public sealed class KioskInvariantViolationException : Exception
    {
        public string InvariantName { get; }
        public int Seed { get; }
        public int Step { get; }

        public KioskInvariantViolationException(
            string invariantName,
            int seed,
            int step,
            string message)
            : base($"Invariant '{invariantName}' violated [seed={seed}, step={step}]: {message}")
        {
            InvariantName = invariantName;
            Seed = seed;
            Step = step;
        }
    }
}
