using System.Numerics;

namespace RaptorQ;

/// <summary>
/// Storage for symbols of one fixed size. The symbols are kept in several arrays so that the total
/// may exceed the largest array .NET allows, and so that the buffer can grow without copying.
/// </summary>
internal sealed class SymbolBuffer
{
    // Each array holds a power-of-two number of symbols and at most this many bytes, unless a
    // single symbol is larger.
    private const int TargetChunkBytes = 1 << 24;

    private readonly int _symbolSize;
    private readonly int _shift;
    private readonly int _mask;
    private byte[][] _chunks;
    private int _count;

    public SymbolBuffer(int symbolSize, int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(symbolSize, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        _symbolSize = symbolSize;
        int perChunk = Math.Max(1, TargetChunkBytes / symbolSize);
        _shift = BitOperations.Log2((uint)perChunk);
        _mask = (1 << _shift) - 1;
        _chunks = Array.Empty<byte[]>();
        EnsureCount(count);
    }

    public int SymbolSize => _symbolSize;

    public int Count => _count;

    public Span<byte> this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            return new Span<byte>(_chunks[index >> _shift], (index & _mask) * _symbolSize, _symbolSize);
        }
    }

    /// <summary>Grows the buffer to hold at least <paramref name="count"/> symbols. New symbols are zero.</summary>
    public void EnsureCount(int count)
    {
        if (count <= _count)
        {
            return;
        }

        int perChunk = _mask + 1;
        int chunksNeeded = (int)(((long)count + perChunk - 1) >> _shift);
        if (chunksNeeded > _chunks.Length)
        {
            Array.Resize(ref _chunks, chunksNeeded);
        }

        for (int i = Math.Max(0, (_count - 1) >> _shift); i < chunksNeeded; i++)
        {
            // Every array but the last is full size. The last one is only as large as it has to
            // be, and doubles when it grows, so a small buffer stays small.
            int required = Math.Min(perChunk, count - (i << _shift));
            int current = _chunks[i] is null ? 0 : _chunks[i].Length / _symbolSize;
            if (current < required)
            {
                int capacity = i < chunksNeeded - 1 ? perChunk : Math.Min(perChunk, Math.Max(required, current * 2));
                Array.Resize(ref _chunks[i], capacity * _symbolSize);
            }
        }

        _count = count;
    }

    /// <summary>Appends a zero symbol and returns its index.</summary>
    public int Add()
    {
        int index = _count;
        EnsureCount(index + 1);
        return index;
    }

    public void Clear()
    {
        foreach (byte[] chunk in _chunks)
        {
            Array.Clear(chunk);
        }
    }
}
