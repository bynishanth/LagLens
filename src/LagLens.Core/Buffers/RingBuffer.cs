namespace LagLens.Core.Buffers;

/// <summary>
/// Thread-safe, fixed-capacity circular buffer for rolling performance history.
/// Overwrites the oldest items once capacity is reached with zero per-push allocations
/// beyond the backing array.
/// </summary>
public sealed class RingBuffer<T>
{
    private readonly object _gate = new();
    private T[] _buffer;
    private int _head;
    private int _count;

    public RingBuffer(int capacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be positive.");
        }

        _buffer = new T[capacity];
    }

    public int Capacity
    {
        get
        {
            lock (_gate)
            {
                return _buffer.Length;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    public void Push(T item)
    {
        lock (_gate)
        {
            int capacity = _buffer.Length;
            if (_count < capacity)
            {
                int writeIndex = (_head + _count) % capacity;
                _buffer[writeIndex] = item;
                _count++;
            }
            else
            {
                _buffer[_head] = item;
                _head = (_head + 1) % capacity;
            }
        }
    }

    public bool TryGetLatest(out T item)
    {
        lock (_gate)
        {
            if (_count == 0)
            {
                item = default!;
                return false;
            }

            int lastIndex = (_head + _count - 1) % _buffer.Length;
            item = _buffer[lastIndex];
            return true;
        }
    }

    /// <summary>
    /// Returns a chronological snapshot copy (oldest to newest) without interrupting writers.
    /// </summary>
    public T[] Snapshot()
    {
        lock (_gate)
        {
            if (_count == 0)
            {
                return [];
            }

            var result = new T[_count];
            int capacity = _buffer.Length;
            int firstChunk = Math.Min(_count, capacity - _head);
            Array.Copy(_buffer, _head, result, 0, firstChunk);
            if (firstChunk < _count)
            {
                Array.Copy(_buffer, 0, result, firstChunk, _count - firstChunk);
            }

            return result;
        }
    }

    /// <summary>
    /// Resizes capacity while preserving as many of the newest items as fit.
    /// </summary>
    public void Resize(int newCapacity)
    {
        if (newCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newCapacity), "Capacity must be positive.");
        }

        lock (_gate)
        {
            if (newCapacity == _buffer.Length)
            {
                return;
            }

            var newBuffer = new T[newCapacity];
            int keep = Math.Min(_count, newCapacity);
            int skip = _count - keep;
            int capacity = _buffer.Length;

            for (int i = 0; i < keep; i++)
            {
                newBuffer[i] = _buffer[(_head + skip + i) % capacity];
            }

            _buffer = newBuffer;
            _head = 0;
            _count = keep;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_buffer, 0, _buffer.Length);
            _head = 0;
            _count = 0;
        }
    }
}
