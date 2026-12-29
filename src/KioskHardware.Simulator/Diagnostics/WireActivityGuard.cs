using System;
using System.Threading;

namespace KioskHardware.Simulator.Diagnostics
{
    /// <summary>
    /// Detects unsynchronized concurrent entry into a hardware transport's WriteAsync/ReadAsync wire methods.
    /// Zero-allocation on the hot path using a value-type scope.
    /// </summary>
    public sealed class WireActivityGuard
    {
        private int _activeOperations;
        private int _interleavingCount;

        public bool WireInterleavingDetected => Volatile.Read(ref _interleavingCount) > 0;
        public int WireInterleavingCount => Volatile.Read(ref _interleavingCount);

        public Scope Enter()
        {
            var active = Interlocked.Increment(ref _activeOperations);
            if (active > 1)
            {
                Interlocked.Increment(ref _interleavingCount);
            }

            return new Scope(this);
        }

        public void Reset()
        {
            Interlocked.Exchange(ref _interleavingCount, 0);
        }

        public readonly struct Scope : IDisposable
        {
            private readonly WireActivityGuard? _owner;

            public Scope(WireActivityGuard owner)
            {
                _owner = owner;
            }

            public void Dispose()
            {
                if (_owner != null)
                {
                    Interlocked.Decrement(ref _owner._activeOperations);
                }
            }
        }
    }
}
