namespace RaptorQ;

/// <summary>
/// Encodes one object with the RaptorQ code of RFC 6330. The encoder produces the source symbols of
/// the object and as many repair symbols as are asked for; a receiver can rebuild the object from
/// any sufficiently large set of them.
/// </summary>
/// <remarks>
/// <para>
/// The object is divided into source blocks, and each block is encoded on its own. A symbol is
/// identified by its Source Block Number (SBN) and Encoding Symbol ID (ESI). In a block with K
/// source symbols, ESIs 0 to K - 1 are the source symbols and every ESI from K to 2^24 - 1 is a
/// repair symbol.
/// </para>
/// <para>
/// The first repair symbol requested from a block makes the encoder compute that block's
/// intermediate symbols, which takes time and memory in proportion to the block. Source symbols
/// do not need them.
/// </para>
/// <para>All members are safe to call from several threads at once.</para>
/// </remarks>
public sealed class RaptorQEncoder
{
    private readonly ObjectTransmissionInformation _information;
    private readonly ObjectPartition _partition;
    private readonly ReadOnlyMemory<byte> _memory;
    private readonly Stream? _stream;
    private readonly long _streamOrigin;
    private readonly SourceBlockEncoder?[] _blocks;
    private readonly object _gate = new();

    /// <summary>
    /// Creates an encoder for an object held in memory, with transmission information chosen by
    /// <see cref="ObjectTransmissionInformation.Create"/>.
    /// </summary>
    /// <param name="data">The object. It must not change while the encoder is in use.</param>
    /// <param name="symbolSize">T, the size of a symbol in octets.</param>
    public RaptorQEncoder(ReadOnlyMemory<byte> data, int symbolSize)
        : this(data, ObjectTransmissionInformation.Create(data.Length, symbolSize))
    {
    }

    /// <summary>Creates an encoder for an object held in memory.</summary>
    /// <param name="data">The object. It must not change while the encoder is in use.</param>
    /// <param name="transmissionInformation">The parameters to encode with. Its transfer length must equal the length of <paramref name="data"/>.</param>
    public RaptorQEncoder(ReadOnlyMemory<byte> data, ObjectTransmissionInformation transmissionInformation)
    {
        _partition = new ObjectPartition(transmissionInformation);
        if (transmissionInformation.TransferLength != data.Length)
        {
            throw new ArgumentException("The transfer length in the transmission information must equal the length of the data.", nameof(transmissionInformation));
        }

        _information = transmissionInformation;
        _memory = data;
        _blocks = new SourceBlockEncoder?[_partition.SourceBlockCount];
    }

    /// <summary>
    /// Creates an encoder for an object read from a stream. This is the way to encode an object too
    /// large for one array.
    /// </summary>
    /// <param name="data">
    /// A readable, seekable stream. The object starts at the stream's current position and is as
    /// long as the transfer length. Each source block is read when it is first used. The stream
    /// must stay open, and nothing else may use it, while the encoder is in use.
    /// </param>
    /// <param name="transmissionInformation">The parameters to encode with.</param>
    public RaptorQEncoder(Stream data, ObjectTransmissionInformation transmissionInformation)
    {
        ArgumentNullException.ThrowIfNull(data);
        _partition = new ObjectPartition(transmissionInformation);
        if (!data.CanRead || !data.CanSeek)
        {
            throw new ArgumentException("The stream must be readable and seekable.", nameof(data));
        }

        if (data.Length - data.Position < transmissionInformation.TransferLength)
        {
            throw new ArgumentException("The stream holds fewer octets than the transfer length in the transmission information.", nameof(transmissionInformation));
        }

        _information = transmissionInformation;
        _stream = data;
        _streamOrigin = data.Position;
        _blocks = new SourceBlockEncoder?[_partition.SourceBlockCount];
    }

    /// <summary>The parameters the object is encoded with. The receiver needs them to decode.</summary>
    public ObjectTransmissionInformation TransmissionInformation => _information;

    /// <summary>T, the size in octets of every symbol.</summary>
    public int SymbolSize => _information.SymbolSize;

    /// <summary>Z, the number of source blocks.</summary>
    public int SourceBlockCount => _information.SourceBlockCount;

    /// <summary>
    /// Returns K, the number of source symbols in a source block. The block's source symbols have
    /// ESIs 0 to K - 1.
    /// </summary>
    public int GetSourceSymbolCount(int sourceBlockNumber)
    {
        CheckSourceBlockNumber(sourceBlockNumber);
        return _partition.GetSourceSymbolCount(sourceBlockNumber);
    }

    /// <summary>Writes one encoding symbol.</summary>
    /// <param name="sourceBlockNumber">SBN, from 0 to <see cref="SourceBlockCount"/> - 1.</param>
    /// <param name="encodingSymbolId">ESI, from 0 to 2^24 - 1.</param>
    /// <param name="destination">Exactly <see cref="SymbolSize"/> octets.</param>
    public void WriteSymbol(int sourceBlockNumber, int encodingSymbolId, Span<byte> destination)
    {
        CheckSourceBlockNumber(sourceBlockNumber);
        if (encodingSymbolId < 0 || encodingSymbolId > PayloadId.MaxEncodingSymbolId)
        {
            throw new ArgumentOutOfRangeException(nameof(encodingSymbolId), encodingSymbolId, "The encoding symbol ID must be between 0 and 16777215.");
        }

        if (destination.Length != SymbolSize)
        {
            throw new ArgumentException("The destination must be exactly one symbol long.", nameof(destination));
        }

        GetBlock(sourceBlockNumber).WriteSymbol(encodingSymbolId, destination);
    }

    /// <summary>
    /// Writes an encoding packet that carries one symbol: the 4-octet FEC Payload ID followed by the
    /// symbol (RFC 6330 section 4.4.2).
    /// </summary>
    /// <param name="sourceBlockNumber">SBN, from 0 to <see cref="SourceBlockCount"/> - 1.</param>
    /// <param name="encodingSymbolId">ESI, from 0 to 2^24 - 1.</param>
    /// <param name="destination">At least 4 + <see cref="SymbolSize"/> octets.</param>
    /// <returns>The number of octets written.</returns>
    public int WritePacket(int sourceBlockNumber, int encodingSymbolId, Span<byte> destination)
    {
        return WritePacket(sourceBlockNumber, encodingSymbolId, 1, destination);
    }

    /// <summary>
    /// Writes an encoding packet that carries several consecutive symbols of one source block: the
    /// 4-octet FEC Payload ID of the first symbol followed by the symbols (RFC 6330 section 4.4.2).
    /// </summary>
    /// <param name="sourceBlockNumber">SBN, from 0 to <see cref="SourceBlockCount"/> - 1.</param>
    /// <param name="encodingSymbolId">The ESI of the first symbol in the packet.</param>
    /// <param name="symbolCount">The number of symbols. They must be all source symbols or all repair symbols.</param>
    /// <param name="destination">At least 4 + <paramref name="symbolCount"/> * <see cref="SymbolSize"/> octets.</param>
    /// <returns>The number of octets written.</returns>
    public int WritePacket(int sourceBlockNumber, int encodingSymbolId, int symbolCount, Span<byte> destination)
    {
        CheckSourceBlockNumber(sourceBlockNumber);
        ArgumentOutOfRangeException.ThrowIfLessThan(symbolCount, 1);
        if (encodingSymbolId < 0 || (long)encodingSymbolId + symbolCount - 1 > PayloadId.MaxEncodingSymbolId)
        {
            throw new ArgumentOutOfRangeException(nameof(encodingSymbolId), encodingSymbolId, "Every encoding symbol ID in the packet must be between 0 and 16777215.");
        }

        int sourceSymbols = _partition.GetSourceSymbolCount(sourceBlockNumber);
        if (encodingSymbolId < sourceSymbols && encodingSymbolId + symbolCount > sourceSymbols)
        {
            throw new ArgumentException("A packet holds only source symbols or only repair symbols.", nameof(symbolCount));
        }

        long length = PayloadId.EncodedLength + ((long)symbolCount * SymbolSize);
        if (destination.Length < length)
        {
            throw new ArgumentException("The destination is too short for the packet.", nameof(destination));
        }

        new PayloadId(sourceBlockNumber, encodingSymbolId).WriteTo(destination);
        SourceBlockEncoder block = GetBlock(sourceBlockNumber);
        for (int i = 0; i < symbolCount; i++)
        {
            block.WriteSymbol(encodingSymbolId + i, destination.Slice(PayloadId.EncodedLength + (i * SymbolSize), SymbolSize));
        }

        return (int)length;
    }

    /// <summary>
    /// Frees the memory the encoder holds for a source block. The block is prepared again if one of
    /// its symbols is requested later.
    /// </summary>
    public void ReleaseSourceBlock(int sourceBlockNumber)
    {
        CheckSourceBlockNumber(sourceBlockNumber);
        lock (_gate)
        {
            _blocks[sourceBlockNumber] = null;
        }
    }

    private void CheckSourceBlockNumber(int sourceBlockNumber)
    {
        if ((uint)sourceBlockNumber >= (uint)_blocks.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceBlockNumber), sourceBlockNumber, "The source block number must be less than the number of source blocks.");
        }
    }

    private SourceBlockEncoder GetBlock(int sourceBlockNumber)
    {
        SourceBlockEncoder? block = Volatile.Read(ref _blocks[sourceBlockNumber]);
        if (block is not null)
        {
            return block;
        }

        lock (_gate)
        {
            block = _blocks[sourceBlockNumber];
            if (block is null)
            {
                block = CreateBlock(sourceBlockNumber);
                Volatile.Write(ref _blocks[sourceBlockNumber], block);
            }

            return block;
        }
    }

    private SourceBlockEncoder CreateBlock(int sourceBlockNumber)
    {
        int k = _partition.GetSourceSymbolCount(sourceBlockNumber);
        if (k == 0)
        {
            throw new InvalidOperationException("This source block has no symbols: the object has fewer symbols than source blocks.");
        }

        int t = SymbolSize;
        long offset = _partition.GetBlockOffset(sourceBlockNumber);
        long length = _partition.GetBlockLength(sourceBlockNumber);

        if (_stream is null && _partition.SubBlockCount == 1)
        {
            // The symbols are consecutive pieces of the object, so they are read in place.
            return new SourceBlockEncoder(k, t, new ContiguousSymbols(_memory.Slice((int)offset, (int)length), t));
        }

        // With sub-blocks, a symbol is the concatenation of one sub-symbol from each sub-block
        // (section 4.4.1.2), so the symbols are assembled into a buffer. Octets past the end of the
        // object are the zero padding of the last symbol.
        var symbols = new SymbolBuffer(t, k);
        byte[] run = new byte[Math.Max(t, 1 << 16)];
        for (int subBlock = 0; subBlock < _partition.SubBlockCount; subBlock++)
        {
            int size = _partition.GetSubSymbolSize(subBlock);
            int within = _partition.GetSubSymbolOffset(subBlock);
            long subBlockOffset = offset + ((long)k * within);
            int perRun = run.Length / size;

            for (int first = 0; first < k; first += perRun)
            {
                int count = Math.Min(perRun, k - first);
                Span<byte> octets = run.AsSpan(0, count * size);
                ReadObject(subBlockOffset + ((long)first * size), octets);
                for (int i = 0; i < count; i++)
                {
                    octets.Slice(i * size, size).CopyTo(symbols[first + i].Slice(within, size));
                }
            }
        }

        return new SourceBlockEncoder(k, t, new BufferedSymbols(symbols));
    }

    /// <summary>Reads octets of the object, with zeros past its end.</summary>
    private void ReadObject(long offset, Span<byte> destination)
    {
        long available = Math.Clamp(_information.TransferLength - offset, 0, destination.Length);
        Span<byte> present = destination.Slice(0, (int)available);
        destination.Slice((int)available).Clear();
        if (present.IsEmpty)
        {
            return;
        }

        if (_stream is null)
        {
            _memory.Span.Slice((int)offset, present.Length).CopyTo(present);
        }
        else
        {
            _stream.Position = _streamOrigin + offset;
            _stream.ReadExactly(present);
        }
    }

    private sealed class ContiguousSymbols : SymbolSource
    {
        private readonly ReadOnlyMemory<byte> _block;
        private readonly int _symbolSize;
        private readonly int _wholeSymbols;
        private readonly byte[]? _lastSymbol;

        public ContiguousSymbols(ReadOnlyMemory<byte> block, int symbolSize)
        {
            _block = block;
            _symbolSize = symbolSize;
            _wholeSymbols = block.Length / symbolSize;

            int remainder = block.Length - (_wholeSymbols * symbolSize);
            if (remainder > 0)
            {
                _lastSymbol = new byte[symbolSize];
                block.Span.Slice(_wholeSymbols * symbolSize).CopyTo(_lastSymbol);
            }
        }

        public override ReadOnlySpan<byte> GetSymbol(int index)
        {
            return index < _wholeSymbols ? _block.Span.Slice(index * _symbolSize, _symbolSize) : _lastSymbol;
        }
    }

    private sealed class BufferedSymbols : SymbolSource
    {
        private readonly SymbolBuffer _symbols;

        public BufferedSymbols(SymbolBuffer symbols)
        {
            _symbols = symbols;
        }

        public override ReadOnlySpan<byte> GetSymbol(int index) => _symbols[index];
    }
}
