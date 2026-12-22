using System.Buffers.Binary;

namespace RaptorQ;

/// <summary>
/// The FEC Object Transmission Information of RFC 6330 section 3.3: the parameters a receiver needs
/// before it can decode an object. The sender must communicate them to the receiver.
/// </summary>
public readonly struct ObjectTransmissionInformation : IEquatable<ObjectTransmissionInformation>
{
    /// <summary>The largest transfer length, in octets, that RFC 6330 allows.</summary>
    public const long MaxTransferLength = 942574504275;

    /// <summary>The largest symbol size, in octets.</summary>
    public const int MaxSymbolSize = 65535;

    /// <summary>The largest number of source blocks.</summary>
    public const int MaxSourceBlockCount = 255;

    /// <summary>The largest number of source symbols in one source block (K'_max).</summary>
    public const int MaxSourceSymbolsPerBlock = BlockParameters.MaxSourceSymbols;

    /// <summary>The length in octets of the encoded form written by <see cref="WriteTo"/>.</summary>
    public const int EncodedLength = 12;

    private readonly long _transferLength;
    private readonly ushort _symbolSize;
    private readonly ushort _subBlockCount;
    private readonly byte _sourceBlockCount;
    private readonly byte _symbolAlignment;

    /// <summary>
    /// Creates transmission information from explicit values. Use <see cref="Create"/> or
    /// <see cref="Derive"/> to have suitable values chosen.
    /// </summary>
    /// <param name="transferLength">F, the length of the object in octets.</param>
    /// <param name="symbolSize">T, the size of a symbol in octets. A multiple of <paramref name="symbolAlignment"/>.</param>
    /// <param name="sourceBlockCount">Z, the number of source blocks.</param>
    /// <param name="subBlockCount">N, the number of sub-blocks in each source block.</param>
    /// <param name="symbolAlignment">Al, the symbol alignment in octets.</param>
    /// <exception cref="ArgumentOutOfRangeException">A value is outside the range RFC 6330 allows.</exception>
    /// <exception cref="ArgumentException">The values are not valid together.</exception>
    public ObjectTransmissionInformation(long transferLength, int symbolSize, int sourceBlockCount = 1, int subBlockCount = 1, int symbolAlignment = 1)
    {
        if (transferLength < 0 || transferLength > MaxTransferLength)
        {
            throw new ArgumentOutOfRangeException(nameof(transferLength), transferLength, "The transfer length must be between 0 and 942574504275 octets.");
        }

        if (symbolSize < 1 || symbolSize > MaxSymbolSize)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolSize), symbolSize, "The symbol size must be between 1 and 65535 octets.");
        }

        if (sourceBlockCount < 1 || sourceBlockCount > MaxSourceBlockCount)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceBlockCount), sourceBlockCount, "The number of source blocks must be between 1 and 255.");
        }

        if (symbolAlignment < 1 || symbolAlignment > 255)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolAlignment), symbolAlignment, "The symbol alignment must be between 1 and 255.");
        }

        if (symbolSize % symbolAlignment != 0)
        {
            throw new ArgumentException("The symbol size must be a multiple of the symbol alignment.", nameof(symbolSize));
        }

        if (subBlockCount < 1 || subBlockCount > symbolSize / symbolAlignment)
        {
            throw new ArgumentOutOfRangeException(nameof(subBlockCount), subBlockCount, "The number of sub-blocks must be between 1 and the symbol size divided by the symbol alignment.");
        }

        long totalSymbols = (transferLength + symbolSize - 1) / symbolSize;
        if ((totalSymbols + sourceBlockCount - 1) / sourceBlockCount > MaxSourceSymbolsPerBlock)
        {
            throw new ArgumentException("The object needs more than 56403 source symbols per source block. Use more source blocks or a larger symbol size.", nameof(sourceBlockCount));
        }

        _transferLength = transferLength;
        _symbolSize = (ushort)symbolSize;
        _sourceBlockCount = (byte)sourceBlockCount;
        _subBlockCount = (ushort)subBlockCount;
        _symbolAlignment = (byte)symbolAlignment;
    }

    /// <summary>F, the transfer length of the object in octets.</summary>
    public long TransferLength => _transferLength;

    /// <summary>T, the size of a symbol in octets.</summary>
    public int SymbolSize => _symbolSize;

    /// <summary>Z, the number of source blocks the object is divided into.</summary>
    public int SourceBlockCount => _sourceBlockCount;

    /// <summary>N, the number of sub-blocks in each source block.</summary>
    public int SubBlockCount => _subBlockCount;

    /// <summary>Al, the symbol alignment in octets. Symbol and sub-symbol sizes are multiples of it.</summary>
    public int SymbolAlignment => _symbolAlignment;

    /// <summary>
    /// Chooses transmission information for an object of the given length and symbol size, with the
    /// fewest source blocks and no sub-blocks.
    /// </summary>
    /// <param name="transferLength">F, the length of the object in octets.</param>
    /// <param name="symbolSize">T, the size of a symbol in octets.</param>
    /// <remarks>
    /// The symbol alignment is 4, as RFC 6330 recommends, when the symbol size is a multiple of 4;
    /// otherwise it is 2 or 1.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">A value is outside the range RFC 6330 allows.</exception>
    /// <exception cref="ArgumentException">The object would need more than 255 source blocks at this symbol size.</exception>
    public static ObjectTransmissionInformation Create(long transferLength, int symbolSize)
    {
        if (symbolSize < 1 || symbolSize > MaxSymbolSize)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolSize), symbolSize, "The symbol size must be between 1 and 65535 octets.");
        }

        if (transferLength < 0 || transferLength > MaxTransferLength)
        {
            throw new ArgumentOutOfRangeException(nameof(transferLength), transferLength, "The transfer length must be between 0 and 942574504275 octets.");
        }

        long totalSymbols = (transferLength + symbolSize - 1) / symbolSize;
        long sourceBlocks = Math.Max(1, (totalSymbols + MaxSourceSymbolsPerBlock - 1) / MaxSourceSymbolsPerBlock);
        if (sourceBlocks > MaxSourceBlockCount)
        {
            throw new ArgumentException("The object is too large for this symbol size: it would need more than 255 source blocks. Use a larger symbol size.", nameof(symbolSize));
        }

        int alignment = symbolSize % 4 == 0 ? 4 : (symbolSize % 2 == 0 ? 2 : 1);
        return new ObjectTransmissionInformation(transferLength, symbolSize, (int)sourceBlocks, 1, alignment);
    }

    /// <summary>
    /// Derives the transport parameters T, Z and N with the algorithm of RFC 6330 section 4.3.
    /// </summary>
    /// <param name="transferLength">F, the length of the object in octets.</param>
    /// <param name="maxPayloadSize">P', the largest payload in octets. It becomes the symbol size and must be a multiple of <paramref name="symbolAlignment"/>.</param>
    /// <param name="workingMemory">WS, the largest block, in octets, that the receiver can decode in working memory.</param>
    /// <param name="symbolAlignment">Al, the symbol alignment in octets. RFC 6330 recommends 4.</param>
    /// <param name="subSymbolSizeFactor">SS. The lower bound on the sub-symbol size is SS times Al octets.</param>
    /// <exception cref="ArgumentException">No valid parameters exist for these inputs.</exception>
    public static ObjectTransmissionInformation Derive(long transferLength, int maxPayloadSize, long workingMemory, int symbolAlignment = 4, int subSymbolSizeFactor = 8)
    {
        if (transferLength < 0 || transferLength > MaxTransferLength)
        {
            throw new ArgumentOutOfRangeException(nameof(transferLength), transferLength, "The transfer length must be between 0 and 942574504275 octets.");
        }

        if (maxPayloadSize < 1 || maxPayloadSize > MaxSymbolSize)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPayloadSize), maxPayloadSize, "The payload size must be between 1 and 65535 octets.");
        }

        if (symbolAlignment < 1 || symbolAlignment > 255)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolAlignment), symbolAlignment, "The symbol alignment must be between 1 and 255.");
        }

        if (maxPayloadSize % symbolAlignment != 0)
        {
            throw new ArgumentException("The payload size must be a multiple of the symbol alignment.", nameof(maxPayloadSize));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(workingMemory, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(subSymbolSizeFactor, 1);

        int t = maxPayloadSize;
        long kt = (transferLength + t - 1) / t;
        int nMax = (int)Math.Max(1, t / ((long)subSymbolSizeFactor * symbolAlignment));

        int largestBlock = SymbolsPerBlockLimit(workingMemory, t, symbolAlignment, nMax);
        if (largestBlock == 0)
        {
            throw new ArgumentException("The working memory is too small to hold a source block of the smallest size.", nameof(workingMemory));
        }

        long z = Math.Max(1, (kt + largestBlock - 1) / largestBlock);
        if (z > MaxSourceBlockCount)
        {
            throw new ArgumentException("The object needs more than 255 source blocks with these parameters. Use a larger payload size or more working memory.", nameof(transferLength));
        }

        long symbolsPerBlock = (kt + z - 1) / z;
        int n = 1;
        while (n < nMax && symbolsPerBlock > SymbolsPerBlockLimit(workingMemory, t, symbolAlignment, n))
        {
            n++;
        }

        return new ObjectTransmissionInformation(transferLength, t, (int)z, n, symbolAlignment);
    }

    /// <summary>
    /// Writes the 12-octet encoded form of RFC 6330 section 3.3: the Common FEC Object Transmission
    /// Information followed by the Scheme-Specific FEC Object Transmission Information.
    /// </summary>
    /// <param name="destination">At least <see cref="EncodedLength"/> octets.</param>
    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < EncodedLength)
        {
            throw new ArgumentException("The destination must be at least 12 octets long.", nameof(destination));
        }

        destination[0] = (byte)(_transferLength >> 32);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(1), (uint)_transferLength);
        destination[5] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(6), _symbolSize);
        destination[8] = _sourceBlockCount;
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(9), _subBlockCount);
        destination[11] = _symbolAlignment;
    }

    /// <summary>Returns the 12-octet encoded form of RFC 6330 section 3.3.</summary>
    public byte[] ToArray()
    {
        byte[] encoded = new byte[EncodedLength];
        WriteTo(encoded);
        return encoded;
    }

    /// <summary>Reads the 12-octet encoded form of RFC 6330 section 3.3.</summary>
    /// <exception cref="FormatException">The octets do not hold valid transmission information.</exception>
    public static ObjectTransmissionInformation Parse(ReadOnlySpan<byte> source)
    {
        if (!TryParse(source, out ObjectTransmissionInformation result))
        {
            throw new FormatException("The octets do not hold valid RFC 6330 object transmission information.");
        }

        return result;
    }

    /// <summary>Reads the 12-octet encoded form of RFC 6330 section 3.3.</summary>
    /// <returns>False if the octets do not hold valid transmission information.</returns>
    public static bool TryParse(ReadOnlySpan<byte> source, out ObjectTransmissionInformation result)
    {
        result = default;
        if (source.Length < EncodedLength)
        {
            return false;
        }

        long transferLength = ((long)source[0] << 32) | BinaryPrimitives.ReadUInt32BigEndian(source.Slice(1));
        int symbolSize = BinaryPrimitives.ReadUInt16BigEndian(source.Slice(6));
        int sourceBlockCount = source[8];
        int subBlockCount = BinaryPrimitives.ReadUInt16BigEndian(source.Slice(9));
        int symbolAlignment = source[11];

        try
        {
            result = new ObjectTransmissionInformation(transferLength, symbolSize, sourceBlockCount, subBlockCount, symbolAlignment);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public bool Equals(ObjectTransmissionInformation other)
    {
        return _transferLength == other._transferLength
            && _symbolSize == other._symbolSize
            && _sourceBlockCount == other._sourceBlockCount
            && _subBlockCount == other._subBlockCount
            && _symbolAlignment == other._symbolAlignment;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ObjectTransmissionInformation other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_transferLength, _symbolSize, _sourceBlockCount, _subBlockCount, _symbolAlignment);

    /// <summary>Compares two values for equality.</summary>
    public static bool operator ==(ObjectTransmissionInformation left, ObjectTransmissionInformation right) => left.Equals(right);

    /// <summary>Compares two values for inequality.</summary>
    public static bool operator !=(ObjectTransmissionInformation left, ObjectTransmissionInformation right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => $"F={_transferLength}, T={_symbolSize}, Z={_sourceBlockCount}, N={_subBlockCount}, Al={_symbolAlignment}";

    /// <summary>
    /// KL(n) of section 4.3: the largest K' in Table 2 with K' &lt;= WS / (Al * ceil(T / (Al * n))),
    /// or 0 if there is none.
    /// </summary>
    private static int SymbolsPerBlockLimit(long workingMemory, int symbolSize, int symbolAlignment, int n)
    {
        long subSymbolUnits = (symbolSize + ((long)symbolAlignment * n) - 1) / ((long)symbolAlignment * n);
        return BlockParameters.LargestExtendedSymbolCountAtMost(workingMemory / (symbolAlignment * subSymbolUnits));
    }
}
