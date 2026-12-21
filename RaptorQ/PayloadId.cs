namespace RaptorQ;

/// <summary>
/// The FEC Payload ID of RFC 6330 section 3.2. It identifies the encoding symbols carried in a
/// packet: the source block they belong to and the Encoding Symbol ID of the first of them.
/// </summary>
public readonly struct PayloadId : IEquatable<PayloadId>
{
    /// <summary>The length in octets of the encoded form written by <see cref="WriteTo"/>.</summary>
    public const int EncodedLength = 4;

    /// <summary>The largest Encoding Symbol ID, 2^24 - 1.</summary>
    public const int MaxEncodingSymbolId = 0xFFFFFF;

    private readonly uint _value;

    /// <summary>Creates a payload ID.</summary>
    /// <param name="sourceBlockNumber">SBN, from 0 to 255.</param>
    /// <param name="encodingSymbolId">ESI, from 0 to 2^24 - 1.</param>
    public PayloadId(int sourceBlockNumber, int encodingSymbolId)
    {
        if (sourceBlockNumber < 0 || sourceBlockNumber > 255)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceBlockNumber), sourceBlockNumber, "The source block number must be between 0 and 255.");
        }

        if (encodingSymbolId < 0 || encodingSymbolId > MaxEncodingSymbolId)
        {
            throw new ArgumentOutOfRangeException(nameof(encodingSymbolId), encodingSymbolId, "The encoding symbol ID must be between 0 and 16777215.");
        }

        _value = ((uint)sourceBlockNumber << 24) | (uint)encodingSymbolId;
    }

    /// <summary>SBN, the number of the source block the symbols belong to.</summary>
    public int SourceBlockNumber => (int)(_value >> 24);

    /// <summary>
    /// ESI, the Encoding Symbol ID of the first symbol in the packet. IDs below the number of source
    /// symbols in the block identify source symbols; higher IDs identify repair symbols.
    /// </summary>
    public int EncodingSymbolId => (int)(_value & MaxEncodingSymbolId);

    /// <summary>Writes the 4-octet encoded form: SBN, then the ESI in network byte order.</summary>
    /// <param name="destination">At least <see cref="EncodedLength"/> octets.</param>
    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < EncodedLength)
        {
            throw new ArgumentException("The destination must be at least 4 octets long.", nameof(destination));
        }

        destination[0] = (byte)(_value >> 24);
        destination[1] = (byte)(_value >> 16);
        destination[2] = (byte)(_value >> 8);
        destination[3] = (byte)_value;
    }

    /// <summary>Reads the 4-octet encoded form.</summary>
    /// <param name="source">At least <see cref="EncodedLength"/> octets.</param>
    public static PayloadId Parse(ReadOnlySpan<byte> source)
    {
        if (source.Length < EncodedLength)
        {
            throw new ArgumentException("A payload ID is 4 octets long.", nameof(source));
        }

        return new PayloadId(source[0], (source[1] << 16) | (source[2] << 8) | source[3]);
    }

    /// <inheritdoc />
    public bool Equals(PayloadId other) => _value == other._value;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is PayloadId other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => (int)_value;

    /// <summary>Compares two values for equality.</summary>
    public static bool operator ==(PayloadId left, PayloadId right) => left.Equals(right);

    /// <summary>Compares two values for inequality.</summary>
    public static bool operator !=(PayloadId left, PayloadId right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => $"SBN={SourceBlockNumber}, ESI={EncodingSymbolId}";
}
