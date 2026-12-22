namespace RaptorQ;

/// <summary>
/// Rebuilds one object from encoding symbols produced by a RaptorQ encoder that follows RFC 6330.
/// Symbols may arrive in any order, with any of them missing; the object is recovered once enough
/// of them have arrived for each source block.
/// </summary>
/// <remarks>
/// <para>
/// A source block with K source symbols is recovered at once if all K source symbols arrive.
/// Otherwise the decoder solves for the block as soon as K symbols of any kind have arrived, and
/// again with each further symbol until it succeeds. With K symbols the solve fails rarely, and
/// each extra symbol makes failure about a hundred times less likely (RFC 6330 section 5.8). The
/// call that completes a block does the solving, so it takes longer than the others.
/// </para>
/// <para>
/// The decoder trusts its input. It cannot tell a corrupted symbol from a good one, and one
/// corrupted symbol can corrupt the whole object, so check the integrity of the result (RFC 6330
/// section 6).
/// </para>
/// <para>
/// The decoder also takes the transmission information at its word. A source block's memory, the
/// number of source symbols times the symbol size, is allocated when the block's first symbol
/// arrives, and a recovered block stays in memory until <see cref="ReleaseSourceBlock"/> is called.
/// When the transmission information comes from a network, compare its
/// <see cref="ObjectTransmissionInformation.TransferLength"/> and symbol size with what the
/// application expects before creating a decoder.
/// </para>
/// <para>A decoder is not safe to use from several threads at once.</para>
/// </remarks>
public sealed class RaptorQDecoder
{
    private readonly ObjectTransmissionInformation _information;
    private readonly ObjectPartition _partition;
    private readonly SourceBlockDecoder?[] _blocks;
    private readonly InactivationSolver _solver = new();
    private readonly bool[] _released;
    private int _incompleteBlocks;

    /// <summary>Creates a decoder for the object that the transmission information describes.</summary>
    /// <param name="transmissionInformation">The parameters the sender encoded with.</param>
    public RaptorQDecoder(ObjectTransmissionInformation transmissionInformation)
    {
        _partition = new ObjectPartition(transmissionInformation);
        _information = transmissionInformation;
        _blocks = new SourceBlockDecoder?[_partition.SourceBlockCount];
        _released = new bool[_blocks.Length];

        // A block without symbols has nothing to receive.
        for (int sbn = 0; sbn < _blocks.Length; sbn++)
        {
            if (_partition.GetSourceSymbolCount(sbn) > 0)
            {
                _incompleteBlocks++;
            }
        }
    }

    /// <summary>The parameters the object was encoded with.</summary>
    public ObjectTransmissionInformation TransmissionInformation => _information;

    /// <summary>F, the length of the object in octets.</summary>
    public long TransferLength => _information.TransferLength;

    /// <summary>T, the size in octets of every symbol.</summary>
    public int SymbolSize => _information.SymbolSize;

    /// <summary>Z, the number of source blocks.</summary>
    public int SourceBlockCount => _information.SourceBlockCount;

    /// <summary>True once every source block has been recovered.</summary>
    public bool IsComplete => _incompleteBlocks == 0;

    /// <summary>Returns K, the number of source symbols in a source block.</summary>
    public int GetSourceSymbolCount(int sourceBlockNumber)
    {
        CheckSourceBlockNumber(sourceBlockNumber, nameof(sourceBlockNumber));
        return _partition.GetSourceSymbolCount(sourceBlockNumber);
    }

    /// <summary>True once the given source block has been recovered.</summary>
    public bool IsSourceBlockComplete(int sourceBlockNumber)
    {
        CheckSourceBlockNumber(sourceBlockNumber, nameof(sourceBlockNumber));
        return _released[sourceBlockNumber]
            || _partition.GetSourceSymbolCount(sourceBlockNumber) == 0
            || _blocks[sourceBlockNumber] is { IsComplete: true };
    }

    /// <summary>Returns the number of octets of the object that the given source block holds.</summary>
    public long GetSourceBlockLength(int sourceBlockNumber)
    {
        CheckSourceBlockNumber(sourceBlockNumber, nameof(sourceBlockNumber));
        return _partition.GetBlockLength(sourceBlockNumber);
    }

    /// <summary>Adds one encoding symbol. Duplicates and symbols of a recovered block are ignored.</summary>
    /// <param name="sourceBlockNumber">SBN, the source block the symbol belongs to.</param>
    /// <param name="encodingSymbolId">ESI, the identifier of the symbol within its block.</param>
    /// <param name="symbol">
    /// The symbol, <see cref="SymbolSize"/> octets. The last source symbol of the object may be given
    /// without the zero padding that was added to fill it, when the object has no sub-blocks.
    /// </param>
    /// <returns>True if the whole object has now been recovered.</returns>
    /// <exception cref="ArgumentException">The symbol does not fit the transmission information.</exception>
    public bool AddSymbol(int sourceBlockNumber, int encodingSymbolId, ReadOnlySpan<byte> symbol)
    {
        CheckSourceBlockNumber(sourceBlockNumber, nameof(sourceBlockNumber));
        if (encodingSymbolId < 0 || encodingSymbolId > PayloadId.MaxEncodingSymbolId)
        {
            throw new ArgumentOutOfRangeException(nameof(encodingSymbolId), encodingSymbolId, "The encoding symbol ID must be between 0 and 16777215.");
        }

        if (symbol.Length != SymbolSize && !IsUnpaddedLastSymbol(sourceBlockNumber, encodingSymbolId, symbol.Length))
        {
            throw new ArgumentException("The symbol must be exactly one symbol size long.", nameof(symbol));
        }

        AddSymbolCore(sourceBlockNumber, encodingSymbolId, symbol);
        return IsComplete;
    }

    /// <summary>
    /// Adds an encoding packet: the 4-octet FEC Payload ID followed by one or more consecutive
    /// symbols of one source block (RFC 6330 section 4.4.2).
    /// </summary>
    /// <param name="packet">The packet.</param>
    /// <returns>True if the whole object has now been recovered.</returns>
    /// <exception cref="ArgumentException">The packet does not fit the transmission information.</exception>
    public bool AddPacket(ReadOnlySpan<byte> packet)
    {
        if (packet.Length <= PayloadId.EncodedLength)
        {
            throw new ArgumentException("A packet holds a 4-octet payload ID and at least one symbol.", nameof(packet));
        }

        PayloadId id = PayloadId.Parse(packet);
        ReadOnlySpan<byte> symbols = packet.Slice(PayloadId.EncodedLength);
        int t = SymbolSize;
        int sbn = id.SourceBlockNumber;
        CheckSourceBlockNumber(sbn, nameof(packet));

        long symbolCount = ((long)symbols.Length + t - 1) / t;
        long lastSymbolId = id.EncodingSymbolId + symbolCount - 1;
        if (lastSymbolId > PayloadId.MaxEncodingSymbolId)
        {
            throw new ArgumentException("The packet holds symbols past the largest encoding symbol ID, 16777215.", nameof(packet));
        }

        int count = (int)symbolCount;
        int lastEsi = (int)lastSymbolId;
        int lastLength = symbols.Length - ((count - 1) * t);
        if (lastLength != t && !IsUnpaddedLastSymbol(sbn, lastEsi, lastLength))
        {
            throw new ArgumentException("The packet does not hold a whole number of symbols.", nameof(packet));
        }

        for (int i = 0; i < count; i++)
        {
            AddSymbolCore(sbn, id.EncodingSymbolId + i, symbols.Slice(i * t, i == count - 1 ? lastLength : t));
        }

        return IsComplete;
    }

    /// <summary>Copies the recovered object.</summary>
    /// <param name="destination">At least <see cref="TransferLength"/> octets.</param>
    /// <exception cref="InvalidOperationException">The object is not complete, or one of its source blocks has been released.</exception>
    /// <exception cref="ArgumentException">The destination is shorter than the object.</exception>
    public void CopyTo(Span<byte> destination)
    {
        ThrowIfIncomplete();
        if (destination.Length < TransferLength)
        {
            throw new ArgumentException("The destination is shorter than the object.", nameof(destination));
        }

        for (int sbn = 0; sbn < _blocks.Length; sbn++)
        {
            long offset = _partition.GetBlockOffset(sbn);
            long length = _partition.GetBlockLength(sbn);
            if (length > 0)
            {
                CopyBlock(sbn, destination.Slice((int)offset, (int)length), null);
            }
        }
    }

    /// <summary>Returns the recovered object as a new array.</summary>
    /// <exception cref="InvalidOperationException">The object is not complete, is too large for one array, or one of its source blocks has been released.</exception>
    public byte[] ToArray()
    {
        ThrowIfIncomplete();
        if (TransferLength > Array.MaxLength)
        {
            throw new InvalidOperationException("The object is too large for one array. Use WriteTo instead.");
        }

        byte[] result = new byte[TransferLength];
        CopyTo(result);
        return result;
    }

    /// <summary>
    /// Writes the recovered object to a stream. Unlike <see cref="ToArray"/>, this is not limited to
    /// the size of one array, but the whole object is still held in memory. For an object too large
    /// for that, write each source block with <see cref="WriteSourceBlockTo"/> as it completes and
    /// then call <see cref="ReleaseSourceBlock"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The object is not complete, or one of its source blocks has been released.</exception>
    public void WriteTo(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ThrowIfIncomplete();

        for (int sbn = 0; sbn < _blocks.Length; sbn++)
        {
            if (_partition.GetBlockLength(sbn) > 0)
            {
                CopyBlock(sbn, default, destination);
            }
        }
    }

    /// <summary>
    /// Writes the octets of the object that one recovered source block holds. The blocks of an
    /// object follow one another in order of source block number.
    /// </summary>
    /// <exception cref="InvalidOperationException">The source block is not complete, or has been released.</exception>
    public void WriteSourceBlockTo(int sourceBlockNumber, Stream destination)
    {
        CheckSourceBlockNumber(sourceBlockNumber, nameof(sourceBlockNumber));
        ArgumentNullException.ThrowIfNull(destination);
        if (!IsSourceBlockComplete(sourceBlockNumber))
        {
            throw new InvalidOperationException("The source block has not been recovered yet.");
        }

        if (_released[sourceBlockNumber])
        {
            throw new InvalidOperationException("The source block has been released.");
        }

        if (_partition.GetBlockLength(sourceBlockNumber) > 0)
        {
            CopyBlock(sourceBlockNumber, default, destination);
        }
    }

    /// <summary>
    /// Frees the memory held for a recovered source block. The block stays complete, further
    /// symbols for it are ignored, and its octets can no longer be read from this decoder.
    /// </summary>
    /// <exception cref="InvalidOperationException">The source block is not complete.</exception>
    public void ReleaseSourceBlock(int sourceBlockNumber)
    {
        CheckSourceBlockNumber(sourceBlockNumber, nameof(sourceBlockNumber));
        if (!IsSourceBlockComplete(sourceBlockNumber))
        {
            throw new InvalidOperationException("The source block has not been recovered yet.");
        }

        _released[sourceBlockNumber] = true;
        _blocks[sourceBlockNumber] = null;
    }

    private void AddSymbolCore(int sourceBlockNumber, int encodingSymbolId, ReadOnlySpan<byte> symbol)
    {
        int k = _partition.GetSourceSymbolCount(sourceBlockNumber);
        if (k == 0 || _released[sourceBlockNumber])
        {
            return;
        }

        SourceBlockDecoder block = _blocks[sourceBlockNumber] ??= new SourceBlockDecoder(k, SymbolSize);
        if (block.IsComplete)
        {
            return;
        }

        block.AddSymbol(encodingSymbolId, symbol, _solver);
        if (block.IsComplete)
        {
            _incompleteBlocks--;
        }
    }

    /// <summary>
    /// A source packet need not carry the padding octets of the object's last source symbol
    /// (section 4.4.2). That is only meaningful without sub-blocks, where the padding is at the end
    /// of that symbol.
    /// </summary>
    private bool IsUnpaddedLastSymbol(int sourceBlockNumber, int encodingSymbolId, int length)
    {
        long padding = (_partition.TotalSymbols * SymbolSize) - TransferLength;
        return _partition.SubBlockCount == 1
            && padding > 0
            && sourceBlockNumber == LastNonEmptyBlock()
            && encodingSymbolId == _partition.GetSourceSymbolCount(sourceBlockNumber) - 1
            && length < SymbolSize
            && length >= SymbolSize - padding;
    }

    private int LastNonEmptyBlock()
    {
        int sbn = _blocks.Length - 1;
        while (sbn > 0 && _partition.GetSourceSymbolCount(sbn) == 0)
        {
            sbn--;
        }

        return sbn;
    }

    /// <summary>
    /// Writes the object's octets of one source block, in object order, to a span or to a stream.
    /// With sub-blocks, that is the sub-blocks one after another, each as its sub-symbols in ESI
    /// order (section 4.4.3).
    /// </summary>
    private void CopyBlock(int sourceBlockNumber, Span<byte> span, Stream? stream)
    {
        SourceBlockDecoder block = _blocks[sourceBlockNumber]!;
        int k = block.SourceSymbolCount;
        long remaining = _partition.GetBlockLength(sourceBlockNumber);
        int written = 0;

        for (int subBlock = 0; subBlock < _partition.SubBlockCount && remaining > 0; subBlock++)
        {
            int size = _partition.GetSubSymbolSize(subBlock);
            int within = _partition.GetSubSymbolOffset(subBlock);

            for (int i = 0; i < k && remaining > 0; i++)
            {
                int count = (int)Math.Min(size, remaining);
                ReadOnlySpan<byte> octets = block.GetSourceSymbol(i).Slice(within, count);
                if (stream is null)
                {
                    octets.CopyTo(span.Slice(written));
                    written += count;
                }
                else
                {
                    stream.Write(octets);
                }

                remaining -= count;
            }
        }
    }

    private void CheckSourceBlockNumber(int sourceBlockNumber, string parameterName)
    {
        if ((uint)sourceBlockNumber >= (uint)_blocks.Length)
        {
            throw new ArgumentOutOfRangeException(parameterName, sourceBlockNumber, "The source block number must be less than the number of source blocks.");
        }
    }

    private void ThrowIfIncomplete()
    {
        if (!IsComplete)
        {
            throw new InvalidOperationException("The object has not been recovered yet.");
        }

        if (Array.IndexOf(_released, true) >= 0)
        {
            throw new InvalidOperationException("A source block of the object has been released, so the whole object is no longer available.");
        }
    }
}
