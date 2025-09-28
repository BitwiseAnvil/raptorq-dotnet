using System.Runtime.CompilerServices;

namespace RaptorQ;

public enum DecodeAccept
{
    Accepted,
    Duplicate,
    IgnoredWrongObject,
    IgnoredBadHeader,
    Completed
}

public interface IFountain
{
    IFountainEncoder RentEncoder(int maxObjectBytes, in FountainEncoderOptions options);
    void ReturnEncoder(IFountainEncoder encoder);

    IFountainDecoder RentDecoder(int maxObjectBytes, in FountainDecoderOptions options);
    void ReturnDecoder(IFountainDecoder decoder);
}

public interface IFountainEncoder
{
    void Initialize(int maxObjectBytes, in FountainEncoderOptions options);
    FountainDescriptor BeginObject(uint objectId, ReadOnlySpan<byte> objectBytes, FountainDescriptor? requested = null);
    bool TryWriteNextPacket(Span<byte> destination, out FountainPacketInfo info);
    int MaxObjectBytes { get; }
}

public interface IFountainDecoder
{
    void Initialize(int maxObjectBytes, in FountainDecoderOptions options);
    void BeginObject(uint objectId, in FountainDescriptor descriptor);
    DecodeAccept Ingest(ReadOnlySpan<byte> packet, out FountainPacketInfo info);
    ReadOnlySpan<byte> GetObjectSpan();
    int CopyObject(Span<byte> destination);
    void Reset();
    DecodeProgress Progress { get; }
    int MaxObjectBytes { get; }
    bool IsComplete { get; }
}

// =========================
// Fountain API (Public)
// =========================

/// <summary>Describes OTI-equivalent parameters for a single object/session.</summary>
public readonly struct FountainDescriptor
{
    public readonly uint ObjectLength; // F
    public readonly ushort SymbolSize; // T
    public readonly byte SourceBlocks; // Z (this implementation currently uses Z=1)
    public readonly byte Alignment;    // Al
    public readonly bool Systematic;   // Emit source first

    public readonly uint OtiId;        // 32-bit fingerprint of (F,T,Z,Al)

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public FountainDescriptor(uint objectLength, ushort symbolSize, byte sourceBlocks, byte alignment, bool systematic, uint otiId)
    {
        ObjectLength = objectLength;
        SymbolSize = symbolSize;
        SourceBlocks = sourceBlocks;
        Alignment = alignment;
        Systematic = systematic;
        OtiId = otiId;
    }
}

[Flags]
public enum FountainHeaderFlags : byte
{
    None = 0,
    OtiInBand = 1 << 0,
    Systematic = 1 << 1,
}

/// <summary>Per-packet info exposed for telemetry, debugging, and dedup.</summary>
public readonly struct FountainPacketInfo
{
    public readonly uint ObjectId;
    public readonly byte SourceBlockNumber;
    public readonly uint Esi;
    public readonly FountainHeaderFlags Flags;
    public readonly uint Sequence;

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public FountainPacketInfo(uint objectId, byte sbn, uint esi, FountainHeaderFlags flags, uint sequence)
    {
        ObjectId = objectId;
        SourceBlockNumber = sbn;
        Esi = esi;
        Flags = flags;
        Sequence = sequence;
    }
}

/// <summary>Defines the fixed binary layout of the transport header prepended to every packet.</summary>
public readonly struct FountainHeaderLayout
{
    public readonly byte Version;
    public readonly bool IncludeObjectId;     // +4 bytes
    public readonly bool IncludeOtiId;        // +4 bytes
    public readonly bool IncludeSequence;     // +4 bytes
    public readonly bool FpiIsRfc32;          // If true, include 4-byte FEC Payload ID (SBN:8, ESI:24)
    public readonly int OtiInlineBytes;       // Reserved OTI area replicated on all packets (0, 8, 12, ...)

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public FountainHeaderLayout(byte version = 1, bool includeObjectId = true, bool includeOtiId = true, bool includeSequence = true, bool fpiIsRfc32 = true, int otiInlineBytes = 0)
    {
        Version = version;
        IncludeObjectId = includeObjectId;
        IncludeOtiId = includeOtiId;
        IncludeSequence = includeSequence;
        FpiIsRfc32 = fpiIsRfc32;
        OtiInlineBytes = otiInlineBytes;
    }

    public int FixedHeaderBytes
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        get
        {
            int n = 0;
            n += 1; // Version
            n += 1; // Flags
            if (IncludeObjectId) n += 4;
            if (IncludeOtiId) n += 4;
            if (IncludeSequence) n += 4;
            if (FpiIsRfc32) n += 4; // FEC Payload ID
            n += OtiInlineBytes;    // reserved OTI area (always present, may be zeroed)
            return n;
        }
    }
}

public readonly struct FountainEncoderOptions
{
    public readonly int PacketSize;
    public readonly FountainHeaderLayout HeaderLayout;
    public readonly bool EmitOtiInBand;
    public readonly int OtiRepeatCount;
    public readonly bool DeterministicSchedule;
    public readonly ulong RandomSeed; // currently not used beyond deterministic ESI progression

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public FountainEncoderOptions(int packetSize, FountainHeaderLayout headerLayout, bool emitOtiInBand = true, int otiRepeatCount = 4, bool deterministicSchedule = true, ulong randomSeed = 0xDEADBEEFCAFEBABEUL)
    {
        PacketSize = packetSize;
        HeaderLayout = headerLayout;
        EmitOtiInBand = emitOtiInBand;
        OtiRepeatCount = otiRepeatCount < 0 ? 0 : otiRepeatCount;
        DeterministicSchedule = deterministicSchedule;
        RandomSeed = randomSeed;
    }
}

public readonly struct FountainDecoderOptions
{
    public readonly int PacketSize;
    public readonly FountainHeaderLayout HeaderLayout;
    public readonly bool RequireOtiOutOfBand; // if true, ignore inline OTI and require BeginObject(descriptor)

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public FountainDecoderOptions(int packetSize, FountainHeaderLayout headerLayout, bool requireOtiOutOfBand = false)
    {
        PacketSize = packetSize;
        HeaderLayout = headerLayout;
        RequireOtiOutOfBand = requireOtiOutOfBand;
    }
}

public readonly ref struct DecodeProgress
{
    public readonly uint UniqueSymbolsAccepted;
    public readonly uint SymbolsRequired;

    public DecodeProgress(uint unique, uint required)
    {
        UniqueSymbolsAccepted = unique;
        SymbolsRequired = required;
    }

    public double Fraction => SymbolsRequired == 0 ? 0 : (double)UniqueSymbolsAccepted / SymbolsRequired;
}