using System;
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
    IFountainEncoder RentEncoder(in FountainOptions options);
    void ReturnEncoder(IFountainEncoder encoder);

    IFountainDecoder RentDecoder(in FountainOptions options);
    void ReturnDecoder(IFountainDecoder decoder);
}

public interface IFountainEncoder
{
    void Initialize(in FountainOptions options);
    FountainDescriptor BeginObject(uint objectId, ReadOnlySpan<byte> objectBytes, FountainDescriptor? requested = null);
    bool TryWriteNextPacket(Span<byte> destination, out FountainPacketInfo info);
    FountainOptions Options { get; }
    int MaxObjectBytes { get; }
}

public interface IFountainDecoder
{
    void Initialize(in FountainOptions options);
    void BeginObject(uint objectId, in FountainDescriptor descriptor);
    DecodeAccept Ingest(ReadOnlySpan<byte> packet, out FountainPacketInfo info);
    ReadOnlySpan<byte> GetObjectSpan();
    int CopyObject(Span<byte> destination);
    void Reset();
    DecodeProgress Progress { get; }
    FountainOptions Options { get; }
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

public readonly struct RaptorQParameterSet
{
    public readonly int K;
    public readonly int KPrime;
    public readonly int J;
    public readonly int S;
    public readonly int H;
    public readonly int W;
    public readonly int L;
    public readonly int P;
    public readonly int P1;
    public readonly int B;
    public readonly int U;

    public RaptorQParameterSet(int sourceSymbols)
    {
        if (sourceSymbols <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceSymbols), sourceSymbols, "Source symbol count must be positive.");
        }

        K = sourceSymbols;
        KPrime = ResolveExtendedSymbolCount(sourceSymbols);

        if (!Rfc6330Tables.TryGetKPrimeParameters(KPrime, out int tableJ, out int tableS, out int tableH, out int tableW))
        {
            throw new InvalidOperationException("Unsupported source symbol count.");
        }

        J = tableJ;
        S = tableS;
        H = tableH;
        W = tableW;

        L = KPrime + S + H;
        P = L - W;
        P1 = NextPrimeGreaterOrEqual(P);
        B = W - S;
        U = W - P;
    }

    internal static int ResolveExtendedSymbolCount(int sourceSymbols)
    {
        ReadOnlySpan<int> supported = Rfc6330Tables.SupportedK;
        int low = 0;
        int high = supported.Length - 1;
        int result = -1;

        while (low <= high)
        {
            int mid = (low + high) >> 1;
            int candidate = supported[mid];

            if (candidate >= sourceSymbols && candidate != 0)
            {
                result = candidate;
                high = mid - 1;
            }
            else
            {
                low = mid + 1;
            }
        }

        if (result <= 0)
        {
            throw new InvalidOperationException("No supported extended symbol count for the requested source symbol count.");
        }

        return result;
    }

    internal static int NextPrimeGreaterOrEqual(int value)
    {
        if (value <= 2)
        {
            return 2;
        }

        int candidate = (value % 2 == 0) ? value + 1 : value;

        while (!IsPrime(candidate))
        {
            candidate += 2;
        }

        return candidate;
    }

    internal static bool IsPrime(int value)
    {
        if (value < 2)
        {
            return false;
        }

        if ((value & 1) == 0)
        {
            return value == 2;
        }

        int limit = (int)Math.Sqrt(value);
        for (int divisor = 3; divisor <= limit; divisor += 2)
        {
            if (value % divisor == 0)
            {
                return false;
            }
        }

        return true;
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

public readonly struct FountainOptions : IEquatable<FountainOptions>
{
    public readonly int MaxObjectBytes;
    public readonly int PacketSize;
    public readonly FountainHeaderLayout HeaderLayout;
    public readonly bool EmitOtiInBand;
    public readonly int OtiRepeatCount;
    public readonly bool DeterministicSchedule;
    public readonly ulong RandomSeed;
    public readonly bool RequireOtiOutOfBand;

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public FountainOptions(
        int maxObjectBytes,
        int packetSize,
        FountainHeaderLayout headerLayout,
        bool emitOtiInBand = true,
        int otiRepeatCount = 4,
        bool deterministicSchedule = true,
        ulong randomSeed = 0xDEADBEEFCAFEBABEUL,
        bool requireOtiOutOfBand = false)
    {
        if (maxObjectBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxObjectBytes));
        if (packetSize <= 0) throw new ArgumentOutOfRangeException(nameof(packetSize));
        if (headerLayout.FixedHeaderBytes >= packetSize) throw new ArgumentException("PacketSize too small for the configured header.", nameof(packetSize));

        MaxObjectBytes = maxObjectBytes;
        PacketSize = packetSize;
        HeaderLayout = headerLayout;
        EmitOtiInBand = emitOtiInBand;
        OtiRepeatCount = otiRepeatCount < 0 ? 0 : otiRepeatCount;
        DeterministicSchedule = deterministicSchedule;
        RandomSeed = randomSeed;
        RequireOtiOutOfBand = requireOtiOutOfBand;
    }

    public bool Equals(FountainOptions other)
    {
        return MaxObjectBytes == other.MaxObjectBytes
            && PacketSize == other.PacketSize
            && HeaderLayout.Equals(other.HeaderLayout)
            && EmitOtiInBand == other.EmitOtiInBand
            && OtiRepeatCount == other.OtiRepeatCount
            && DeterministicSchedule == other.DeterministicSchedule
            && RandomSeed == other.RandomSeed
            && RequireOtiOutOfBand == other.RequireOtiOutOfBand;
    }

    public override bool Equals(object? obj) => obj is FountainOptions other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(MaxObjectBytes);
        hash.Add(PacketSize);
        hash.Add(HeaderLayout);
        hash.Add(EmitOtiInBand);
        hash.Add(OtiRepeatCount);
        hash.Add(DeterministicSchedule);
        hash.Add(RandomSeed);
        hash.Add(RequireOtiOutOfBand);
        return hash.ToHashCode();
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


