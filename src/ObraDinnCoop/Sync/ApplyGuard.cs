using System;

namespace ObraDinnCoop.Sync
{
    /// <summary>
    /// Scoped re-entrancy guard used when applying remote state so outbound Harmony
    /// postfixes never echo remote updates back onto the network.
    /// </summary>
    public static class ApplyGuard
    {
        [ThreadStatic]
        private static int _depth;

        public static bool IsActive
        {
            get { return _depth > 0; }
        }

        public static IDisposable Enter()
        {
            _depth++;
            return new Scope();
        }

        private sealed class Scope : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (!_disposed)
                {
                    _disposed = true;
                    if (_depth > 0)
                    {
                        _depth--;
                    }
                }
            }
        }
    }
}
