using System;
using System.Runtime.CompilerServices;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Mirage.SocketLayer
{
    public readonly struct PoolMetrics
    {
        public readonly int InPool;
        public readonly int Created;
        public readonly int PoolSize;

        public PoolMetrics(int inPool, int created, int poolSize)
        {
            InPool = inPool;
            Created = created;
            PoolSize = poolSize;
        }

        public override string ToString()
        {
            return $"Pool({InPool}/{PoolSize}, Created={Created})";
        }
    }

    /// <summary>
    /// Holds a collection of <see cref="ByteBuffer"/> so they can be re-used without allocations
    /// </summary>
    public class Pool<T> where T : class
    {
        private const int POOL_EMPTY = -1;

        private readonly ILogger _logger;
        private readonly CreateNewItem _createNew;
        private readonly int _bufferSize;
        private T[] _pool;
        private int _maxPoolSize;
        private int _next = -1;
        private int _created = 0;

        public PoolMetrics Metrics => new PoolMetrics(CountInPool, _created, _maxPoolSize);

        /// <summary>
        /// Number of items currently in the pool, ready to be taken without creating new ones
        /// </summary>
        public int CountInPool => _next + 1;

        private OverMaxLog _overMaxLog = new OverMaxLog();

        /// <summary>
        /// sets max pool size and then creates writers up to new start size
        /// </summary>
        /// <param name="startPoolSize"></param>
        /// <param name="maxPoolSize"></param>
        public void Configure(int startPoolSize, int maxPoolSize)
        {
            if (startPoolSize > maxPoolSize) throw new ArgumentException("Start Size must be less than max size", nameof(startPoolSize));

            if (_maxPoolSize != maxPoolSize)
            {
                _maxPoolSize = maxPoolSize;
                Array.Resize(ref _pool, maxPoolSize);
            }

            for (var i = _created; i < startPoolSize; i++)
            {
                Put(CreateNewBuffer());
            }

            if (_logger.Enabled(LogType.Log)) _logger.Log(LogType.Log, $"Configuring buffer, start Size {startPoolSize}, max size {maxPoolSize}");
        }

        /// <summary>
        /// Creates pool, that does not require Buffer size
        /// </summary>
        /// <param name="bufferSize">size of each buffer</param>
        /// <param name="startPoolSize">how many buffers to create at start</param>
        /// <param name="maxPoolSize">max number of buffers in pool</param>
        /// <param name="logger"></param>
        public Pool(CreateNewItemNoCount createNew, int startPoolSize, int maxPoolSize, ILogger logger = null)
            : this((_, p) => createNew.Invoke(p), default, startPoolSize, maxPoolSize, logger) { }

        /// <summary>
        /// Creates pool where buffer size will be passed to items when created them
        /// </summary>
        /// <param name="bufferSize">size of each buffer</param>
        /// <param name="startPoolSize">how many buffers to create at start</param>
        /// <param name="maxPoolSize">max number of buffers in pool</param>
        /// <param name="logger"></param>
        public Pool(CreateNewItem createNew, int bufferSize, int startPoolSize, int maxPoolSize, ILogger logger = null)
        {
            if (startPoolSize > maxPoolSize) throw new ArgumentException("Start size must be less than max size", nameof(startPoolSize));
            _createNew = createNew ?? throw new ArgumentNullException(nameof(createNew));

            _bufferSize = bufferSize;
            _maxPoolSize = maxPoolSize;
            _logger = logger;

            _pool = new T[maxPoolSize];
            for (var i = 0; i < startPoolSize; i++)
            {
                Put(CreateNewBuffer());
            }
        }


        private T CreateNewBuffer()
        {
            _created++;
            _overMaxLog.CheckLimit(this);
            return _createNew.Invoke(_bufferSize, this);
        }

        public T Take()
        {
            if (_next == POOL_EMPTY)
            {
                return CreateNewBuffer();
            }
            else
            {
                // todo is it a security risk to not clear buffer?

                // take then decrement
                var item = _pool[_next];
                _pool[_next] = null;
                _next--;
                return item;
            }
        }

        /// <summary>
        /// Puts item back in pool, or leaves it for GC if pool is full.
        /// </summary>
        /// <param name="buffer"></param>
        /// <returns>returns false if pool is full, in this case, any unmanaged objects should be cleared up</returns>
        public bool Put(T buffer)
        {
            if (_next < _maxPoolSize - 1)
            {
                // increment then put
                _pool[++_next] = buffer;
                return true;
            }
            else
            {
                // buffer is left for GC, so decrement created
                _created--;
                return false;
            }
        }

        /// <summary>
        /// Call when items were created outside of the pool (eg InstantiateAsync), so Created count stays correct.
        /// Items can be used directly, and returned with Put later like normal
        /// </summary>
        /// <param name="count">number of items created</param>
        public void AddCreated(int count)
        {
            _created += count;
            _overMaxLog.CheckLimit(this);
        }

        /// <summary>
        /// Removes all items currently in the pool. Items that have been taken are not affected.
        /// </summary>
        /// <param name="onRemove">called for each removed item, use it to clean up items not handled by GC, eg Destroy GameObjects</param>
        public void Clear(Action<T> onRemove = null)
        {
            for (var i = 0; i <= _next; i++)
            {
                onRemove?.Invoke(_pool[i]);
                _pool[i] = null;
            }

            // removed items are no longer tracked by pool, same as Put when full
            _created -= CountInPool;
            _next = POOL_EMPTY;
        }

        public delegate T CreateNewItemNoCount(Pool<T> pool);
        public delegate T CreateNewItem(int bufferSize, Pool<T> pool);

        private struct OverMaxLog
        {
            // 10 seconds log interval
            private const float LOG_INTERVAL = 10;

            private float _nextLogTime;
            private int _lastLogValue;

            private float GetTime()
            {
                return Stopwatch.GetTimestamp() / (float)Stopwatch.Frequency;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void CheckLimit(Pool<T> pool)
            {
                if (pool._created >= pool._maxPoolSize && pool._logger.Enabled(LogType.Warning))
                {
                    var now = GetTime();

                    // if has been enough time since last log, then log again 
                    if (now > _nextLogTime)
                    {
                        _lastLogValue = pool._created;
                        _nextLogTime = now + LOG_INTERVAL;
                        pool._logger.Log(LogType.Warning, $"Pool Max Size reached, type:{typeof(T).Name} created:{pool._created + 1} max:{pool._maxPoolSize}");
                        return;
                    }

                    // if pool has grown enough since last log (but has been less than LogInterval) then log again now
                    if (pool._created > _lastLogValue + pool._maxPoolSize)
                    {
                        _lastLogValue = pool._created;
                        _nextLogTime = now + LOG_INTERVAL;
                        pool._logger.Log(LogType.Warning, $"Pool Max Size reached, type:{typeof(T).Name} created:{pool._created + 1} max:{pool._maxPoolSize}");
                    }
                }
            }
        }
    }
}
