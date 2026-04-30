using System;
using System.Collections.Generic;

namespace SatsaviDB.Utils.Memory
{
    public sealed class SatsaviParameterPool : IDisposable
    {
        private static readonly SatsaviParameterPool _instance = new(32, 128);
        
        private readonly Stack<SatsaviParameter> _available = new();
        private readonly HashSet<SatsaviParameter> _rented = new();
        private readonly int _maxPoolSize;
        private bool _disposed;

        public SatsaviParameterPool(int initialSize = 16, int maxPoolSize = 64)
        {
            _maxPoolSize = maxPoolSize;
            
            for (int i = 0; i < initialSize; i++)
            {
                _available.Push(new SatsaviParameter());
            }
        }
        
        public static SatsaviParameter Rent() => _instance.RentInternal();
        public static void Return(SatsaviParameter param) => _instance.ReturnInternal(param);
        
        private SatsaviParameter RentInternal()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SatsaviParameterPool));

            SatsaviParameter param;
            
            lock (_available)
            {
                if (_available.Count > 0)
                {
                    param = _available.Pop();
                }
                else
                {
                    param = new SatsaviParameter();
                }
                
                _rented.Add(param);
            }

            ResetParameter(param);
            return param;
        }

        public void ReturnInternal(SatsaviParameter param)
        {
            if (_disposed || param == null)
                return;

            lock (_available)
            {
                if (!_rented.Remove(param))
                    return;

                if (_available.Count < _maxPoolSize)
                {
                    ResetParameter(param);
                    _available.Push(param);
                }
            }
        }
        
        private static void ResetParameter(SatsaviParameter param)
        {
            param.ParameterName = string.Empty;
            param.Value = null;
            param.ParameterIndex = 0;
            param.TypedKind = SatsaviParameter.TypeKind.None;
            param.HasTypedValue = false;
            param.TypedStr = null;
            param.TypedBlob = null;
        }

        public PooledParameter RentWith(string name, long value)
        {
            var param = Rent();
            param.ParameterName = name;
            param.SetInt64(value);
            return new PooledParameter(param, this);
        }

        public PooledParameter RentWith(string name, double value)
        {
            var param = Rent();
            param.ParameterName = name;
            param.SetDouble(value);
            return new PooledParameter(param, this);
        }

        public PooledParameter RentWith(string name, string? value)
        {
            var param = Rent();
            param.ParameterName = name;
            param.SetText(value);
            return new PooledParameter(param, this);
        }

        public PooledParameter RentWith(string name, byte[]? value)
        {
            var param = Rent();
            param.ParameterName = name;
            param.SetBlob(value);
            return new PooledParameter(param, this);
        }
        
        public (int Available, int Rented, int MaxSize) GetStats()
        {
            lock (_available)
            {
                return (_available.Count, _rented.Count, _maxPoolSize);
            }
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
        
        public struct PooledParameter : IDisposable
        {
            private SatsaviParameter? _param;
            private readonly SatsaviParameterPool? _pool;

            internal PooledParameter(SatsaviParameter param, SatsaviParameterPool pool)
            {
                _param = param;
                _pool = pool;
            }

            public SatsaviParameter Parameter => _param!;

            public void Dispose()
            {
                if (_param != null && _pool != null)
                {
                    _pool.ReturnInternal(_param);
                    _param = null;
                }
            }
        }
    }
}
