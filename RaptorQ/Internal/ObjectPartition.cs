namespace RaptorQ;

/// <summary>
/// The partitioning of an object into source blocks and sub-blocks, RFC 6330 section 4.4.1.2.
/// </summary>
internal readonly struct ObjectPartition
{
    private readonly long _transferLength;
    private readonly int _symbolSize;
    private readonly int _symbolAlignment;

    // (KL, KS, ZL, ZS) = Partition[Kt, Z]
    private readonly int _largeBlockSymbols;
    private readonly int _smallBlockSymbols;
    private readonly int _largeBlockCount;

    // (TL, TS, NL, NS) = Partition[T/Al, N]
    private readonly int _largeSubSymbolUnits;
    private readonly int _smallSubSymbolUnits;
    private readonly int _largeSubBlockCount;

    public ObjectPartition(ObjectTransmissionInformation information)
    {
        if (information.SymbolSize == 0)
        {
            throw new ArgumentException("The transmission information is not initialized.", "transmissionInformation");
        }

        _transferLength = information.TransferLength;
        _symbolSize = information.SymbolSize;
        _symbolAlignment = information.SymbolAlignment;
        SourceBlockCount = information.SourceBlockCount;
        SubBlockCount = information.SubBlockCount;

        long totalSymbols = (_transferLength + _symbolSize - 1) / _symbolSize;
        TotalSymbols = totalSymbols;

        // Partition[I, J]: IL = ceil(I/J), IS = floor(I/J), JL = I - IS*J, JS = J - JL.
        _largeBlockSymbols = (int)((totalSymbols + SourceBlockCount - 1) / SourceBlockCount);
        _smallBlockSymbols = (int)(totalSymbols / SourceBlockCount);
        _largeBlockCount = (int)(totalSymbols - ((long)_smallBlockSymbols * SourceBlockCount));

        int units = _symbolSize / _symbolAlignment;
        _largeSubSymbolUnits = (units + SubBlockCount - 1) / SubBlockCount;
        _smallSubSymbolUnits = units / SubBlockCount;
        _largeSubBlockCount = units - (_smallSubSymbolUnits * SubBlockCount);
    }

    /// <summary>Z, the number of source blocks.</summary>
    public int SourceBlockCount { get; }

    /// <summary>N, the number of sub-blocks in each source block.</summary>
    public int SubBlockCount { get; }

    /// <summary>Kt, the number of symbols that hold the object.</summary>
    public long TotalSymbols { get; }

    public long TransferLength => _transferLength;

    public int SymbolSize => _symbolSize;

    /// <summary>K for the given source block. Zero if there are more source blocks than symbols.</summary>
    public int GetSourceSymbolCount(int sourceBlockNumber)
    {
        return sourceBlockNumber < _largeBlockCount ? _largeBlockSymbols : _smallBlockSymbols;
    }

    /// <summary>The offset in the object of the first octet of the given source block.</summary>
    public long GetBlockOffset(int sourceBlockNumber)
    {
        long symbols = sourceBlockNumber < _largeBlockCount
            ? (long)sourceBlockNumber * _largeBlockSymbols
            : ((long)_largeBlockCount * _largeBlockSymbols) + ((long)(sourceBlockNumber - _largeBlockCount) * _smallBlockSymbols);
        return symbols * _symbolSize;
    }

    /// <summary>The number of octets of the object in the given source block, without padding.</summary>
    public long GetBlockLength(int sourceBlockNumber)
    {
        long offset = GetBlockOffset(sourceBlockNumber);
        long padded = (long)GetSourceSymbolCount(sourceBlockNumber) * _symbolSize;
        return Math.Max(0, Math.Min(padded, _transferLength - offset));
    }

    /// <summary>The size in octets of the sub-symbols of the given sub-block.</summary>
    public int GetSubSymbolSize(int subBlock)
    {
        return (subBlock < _largeSubBlockCount ? _largeSubSymbolUnits : _smallSubSymbolUnits) * _symbolAlignment;
    }

    /// <summary>The offset within a symbol of its sub-symbol from the given sub-block.</summary>
    public int GetSubSymbolOffset(int subBlock)
    {
        int units = subBlock < _largeSubBlockCount
            ? subBlock * _largeSubSymbolUnits
            : (_largeSubBlockCount * _largeSubSymbolUnits) + ((subBlock - _largeSubBlockCount) * _smallSubSymbolUnits);
        return units * _symbolAlignment;
    }
}
