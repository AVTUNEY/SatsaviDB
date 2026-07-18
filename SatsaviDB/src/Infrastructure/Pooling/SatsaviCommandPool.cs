using System;
using System.Collections.Generic;

namespace SatsaviDB.Infrastructure
{
    internal sealed class SatsaviCommandPool : IDisposable
    {
        private static readonly SatsaviCommandPool _instance = new(16, 32);

        private readonly Stack<SatsaviCommand> _available = new();
        private readonly HashSet<SatsaviCommand> _rented = new();
        private readonly int _maxPoolSize;
        private bool _disposed;

        public SatsaviCommandPool(int initialSize = 16, int maxPoolSize = 32)
        {
            _maxPoolSize = maxPoolSize;

            for (int i = 0; i < initialSize; i++)
            {
                _available.Push(new SatsaviCommand());
            }
        }

        public static SatsaviCommand Rent() => _instance.RentInternal();
        public static void Return(SatsaviCommand cmd) => _instance.ReturnInternal(cmd);

        private SatsaviCommand RentInternal()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SatsaviCommandPool));

            SatsaviCommand cmd;

            lock (_available)
            {
                if (_available.Count > 0)
                {
                    cmd = _available.Pop();
                }
                else
                {
                    cmd = new SatsaviCommand();
                }

                _rented.Add(cmd);
            }

            ResetCommand(cmd);
            return cmd;
        }

        public void ReturnInternal(SatsaviCommand cmd)
        {
            if (_disposed || cmd == null)
                return;

            lock (_available)
            {
                if (!_rented.Remove(cmd))
                    return;

                if (_available.Count < _maxPoolSize)
                {
                    if (!cmd.IsDisposedForPool)
                        cmd.PrepareForPoolStorage();
                    _available.Push(cmd);
                }
                else
                {
                    if (!cmd.IsDisposedForPool)
                        cmd.PrepareForPoolDiscard();
                }
            }
        }

        private static void ResetCommand(SatsaviCommand cmd)
        {
            cmd.ResetForReuse();
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            lock (_available)
            {
                _available.Clear();
                _rented.Clear();
            }

            _disposed = true;
        }
    }
}
