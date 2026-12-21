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
/// <para>A decoder is not safe to use from several threads at once.</para>
/// </remarks>
public sealed class RaptorQDecoder
{
    private readonly ObjectTransmissionInformation _information;
    private readonly ObjectPartition _partition;
    private readonly SourceBlockDecoder?[] _blocks;
    private readonly InactivationSolver _solver = new();
    private int _incompleteBlocks;

    /// <summary>Creates a decoder for the object that the transmission information describes.</summary>
    /// <param name="transmissionInformation">The parameters the sender encoded with.</param>
    public RaptorQDecoder(ObjectTransmissionInformation transmissionInformation)
    {
        _partition = new ObjectPartition(transmissionInformation);
        _information = transmissionInformation;
        _blocks = new SourceBlockDecoder?[_partition.SourceBlockCount];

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
        return _partition.GetSourceSymbolCount(sourceBlockNumber) == 0 || _blocks[sourceBlockNumber] is { IsComplete: true };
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

        int count = (symbols.Length + t - 1) / t;
        int lastLength = symbols.Length - ((count - 1) * t);
        int lastEsi = id.EncodingSymbolId + count - 1;
        if (lastEsi > PayloadId.MaxEncodingSymbolId
            || (lastLength != t && !IsUnpaddedLastSymbol(sbn, lastEsi, lastLength)))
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
    /// <exception cref="InvalidOperationException">The object is not complete.</exception>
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
    /// <exception cref="InvalidOperationException">The object is not complete, or is too large for one array.</exception>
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

    /// <summary>Writes the recovered object to a stream. This works for objects of any size.</summary>
    /// <exception cref="InvalidOperationException">The object is not complete.</exception>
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

    private void AddSymbolCore(int sourceBlockNumber, int encodingSymbolId, ReadOnlySpan<byte> symbol)
    {
        int k = _partition.GetSourceSymbolCount(sourceBlockNumber);
        if (k == 0)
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
    }
}
