using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace RaptorQ;

/// <summary>
/// Arithmetic over GF(256) as defined in RFC 6330 section 5.7, on single octets and on whole symbols.
/// Symbol operations use vector instructions when the processor has them.
/// </summary>
internal static class Gf256
{
    // 64 KiB multiply table (256 rows x 256 entries).
    private static byte[]? s_galoisMultiplyTable;

    // Nibble lookup tables for all 256 factors: for each factor, 16 bytes for the low nibble
    // followed by 16 bytes for the high nibble.
    private static byte[]? s_galoisNibbleLut;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte[] GetGaloisMultiplyTable()
    {
        return Volatile.Read(ref s_galoisMultiplyTable) ?? EnsureGaloisFieldMultiplyTable();
    }

    // getter for nibble LUTs (build-once).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte[] GetGaloisNibbleLut()
    {
        return Volatile.Read(ref s_galoisNibbleLut) ?? EnsureGaloisNibbleTables();
    }

    /// <summary>
    /// Ensures both the 64 KiB multiply table and the nibble LUTs exist.
    /// Called before any symbol operation; the hot paths then allocate nothing.
    /// </summary>
    internal static void EnsureTables()
    {
        EnsureGaloisFieldMultiplyTable();
        EnsureGaloisNibbleTables();
    }

    private static byte[] EnsureGaloisFieldMultiplyTable()
    {
        var existing = Volatile.Read(ref s_galoisMultiplyTable);
        if (existing is not null)
        {
            return existing;
        }

        byte[] created = CreateGaloisFieldMultiplyTable();
        byte[]? prior = Interlocked.CompareExchange(ref s_galoisMultiplyTable, created, null);
        return prior ?? created;
    }

    // build nibble LUTs once (depends on multiply table rows).
    private static byte[] EnsureGaloisNibbleTables()
    {
        var existing = Volatile.Read(ref s_galoisNibbleLut);
        if (existing is not null) return existing;

        // Ensure main table is available (row references depend on it).
        EnsureGaloisFieldMultiplyTable();

        // For factor f, layout is: [offset = f*32] -> 16 bytes (low nibble), 16 bytes (high nibble)
        byte[] nibs = new byte[256 * 32];
        ref byte baseRef = ref MemoryMarshal.GetArrayDataReference(nibs);

        for (int factor = 0; factor < 256; factor++)
        {
            ref byte rowRef = ref GetGaloisMultiplyRow((byte)factor);
            int offset = factor << 5; // *32
            for (int nib = 0; nib < 16; nib++)
            {
                // low nibble: index nib
                Unsafe.Add(ref baseRef, offset + nib) = Unsafe.Add(ref rowRef, nib);
                // high nibble: index (nib << 4)
                Unsafe.Add(ref baseRef, offset + 16 + nib) = Unsafe.Add(ref rowRef, nib << 4);
            }
        }

        byte[]? prior = Interlocked.CompareExchange(ref s_galoisNibbleLut, nibs, null);
        return prior ?? nibs;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref byte GetGaloisMultiplyRow(byte multiplier)
    {
        byte[] table = GetGaloisMultiplyTable();
        ref byte baseRef = ref MemoryMarshal.GetArrayDataReference(table);
        return ref Unsafe.Add(ref baseRef, multiplier << 8);
    }

    private static byte[] CreateGaloisFieldMultiplyTable()
    {
        byte[] table = new byte[256 * 256];
        for (int left = 1; left < 256; left += 1)
        {
            int leftIndex = left << 8;
            int leftLog = Rfc6330Tables.OctLog[left];
            for (int right = 1; right < 256; right += 1)
            {
                int logSum = leftLog + Rfc6330Tables.OctLog[right];
                if (logSum >= GeneratorOrder)
                {
                    logSum -= GeneratorOrder;
                }

                table[leftIndex | right] = Rfc6330Tables.OctExp[logSum];
            }
        }

        return table;
    }

    // Helper: nibble-LUT refs for a given factor (low/high)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref byte GetNibbleLowRef(byte factor)
    {
        byte[] lut = GetGaloisNibbleLut();
        ref byte baseRef = ref MemoryMarshal.GetArrayDataReference(lut);
        return ref Unsafe.Add(ref baseRef, factor << 5); // *32
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref byte GetNibbleHighRef(byte factor)
    {
        return ref Unsafe.Add(ref GetNibbleLowRef(factor), 16);
    }

    internal const int GeneratorOrder = 255;

    internal static byte Multiply(byte left, byte right)
    {
        if ((left | right) == 0)
        {
            return 0;
        }

        ref byte rowRef = ref GetGaloisMultiplyRow(left);
        return Unsafe.Add(ref rowRef, (int)right);
    }

    internal static byte Divide(byte numerator, byte denominator)
    {
        if (denominator == 0)
        {
            throw new DivideByZeroException("Attempted to divide by zero in GF(256).");
        }

        if (numerator == 0)
        {
            return 0;
        }

        int logDiff = Rfc6330Tables.OctLog[numerator] - Rfc6330Tables.OctLog[denominator];
        if (logDiff < 0)
        {
            logDiff += GeneratorOrder;
        }

        return Rfc6330Tables.OctExp[logDiff];
    }

    private static int s_enabled = 1;

    internal static bool SimdEnabled => Volatile.Read(ref s_enabled) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void SetSimdEnabled(bool enabled) => Volatile.Write(ref s_enabled, enabled ? 1 : 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void Xor(Span<byte> destination, ReadOnlySpan<byte> source)
    {
        if (destination.Length != source.Length)
        {
            throw new ArgumentException("Destination and source spans must have identical lengths.", nameof(source));
        }

        if (destination.IsEmpty)
        {
            return;
        }

        ref byte dstRef = ref MemoryMarshal.GetReference(destination);
        ref byte srcRef = ref MemoryMarshal.GetReference(source);
        int length = destination.Length;
        int offset = 0;

        if (SimdEnabled)
        {
            for (; Vector512.IsHardwareAccelerated && offset <= length - Vector512<byte>.Count; offset += Vector512<byte>.Count)
            {
                var dstVec = Vector512.LoadUnsafe(ref dstRef, (nuint)offset);
                var srcVec = Vector512.LoadUnsafe(ref srcRef, (nuint)offset);
                Vector512.StoreUnsafe(dstVec ^ srcVec, ref dstRef, (nuint)offset);
            }

            for (; offset <= length - Vector256<byte>.Count; offset += Vector256<byte>.Count)
            {
                var dstVec = Vector256.LoadUnsafe(ref dstRef, (nuint)offset);
                var srcVec = Vector256.LoadUnsafe(ref srcRef, (nuint)offset);
                Vector256.StoreUnsafe(dstVec ^ srcVec, ref dstRef, (nuint)offset);
            }

            for (; offset <= length - Vector128<byte>.Count; offset += Vector128<byte>.Count)
            {
                var dstVec = Vector128.LoadUnsafe(ref dstRef, (nuint)offset);
                var srcVec = Vector128.LoadUnsafe(ref srcRef, (nuint)offset);
                Vector128.StoreUnsafe(dstVec ^ srcVec, ref dstRef, (nuint)offset);
            }

            for (; offset <= length - Vector64<byte>.Count; offset += Vector64<byte>.Count)
            {
                var dstVec = Vector64.LoadUnsafe(ref dstRef, (nuint)offset);
                var srcVec = Vector64.LoadUnsafe(ref srcRef, (nuint)offset);
                Vector64.StoreUnsafe(dstVec ^ srcVec, ref dstRef, (nuint)offset);
            }
        }

        for (; offset <= length - 4; offset += 4)
        {
            uint dstValue = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dstRef, (nint)offset));
            uint srcValue = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, (nint)offset));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, (nint)offset), dstValue ^ srcValue);
        }

        if (offset <= length - 2)
        {
            ushort dstValue = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref dstRef, (nint)offset));
            ushort srcValue = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref srcRef, (nint)offset));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, (nint)offset), (ushort)(dstValue ^ srcValue));
            offset += 2;
        }

        for (; offset < length; offset += 1)
        {
            Unsafe.Add(ref dstRef, (nint)offset) ^= Unsafe.Add(ref srcRef, (nint)offset);
        }
    }

    /// <summary>Adds <paramref name="factor"/> times each octet of the source to the destination.</summary>
    internal static void MulAdd(Span<byte> destination, ReadOnlySpan<byte> source, byte factor)
    {
        if (destination.Length != source.Length)
        {
            throw new ArgumentException("Destination and source spans must have identical lengths.", nameof(source));
        }

        int length = destination.Length;
        if (factor == 0 || length == 0)
        {
            return;
        }

        if (factor == 1)
        {
            Xor(destination, source);
            return;
        }

        ref byte dst = ref MemoryMarshal.GetReference(destination);
        ref byte src = ref MemoryMarshal.GetReference(source);
        ref byte low = ref GetNibbleLowRef(factor);
        ref byte high = ref GetNibbleHighRef(factor);
        int offset = 0;

        if (SimdEnabled)
        {
            // The product of an octet and the factor is the sum of two table lookups, one for each
            // nibble of the octet. A byte shuffle does 16, 32 or 64 of those lookups in one
            // instruction. The instruction is named explicitly for each processor family: the
            // portable Vector512 and Vector256 shuffles are not accelerated on processors without
            // AVX-512, and run many times slower there.
            Vector128<byte> low128 = Vector128.LoadUnsafe(ref low);
            Vector128<byte> high128 = Vector128.LoadUnsafe(ref high);

            if (Avx512BW.IsSupported)
            {
                Vector512<byte> lowLut = Broadcast512(low128);
                Vector512<byte> highLut = Broadcast512(high128);
                for (; offset <= length - 64; offset += 64)
                {
                    Vector512<byte> product = Multiply512(Vector512.LoadUnsafe(ref src, (nuint)offset), lowLut, highLut);
                    (Vector512.LoadUnsafe(ref dst, (nuint)offset) ^ product).StoreUnsafe(ref dst, (nuint)offset);
                }
            }

            if (Avx2.IsSupported)
            {
                Vector256<byte> lowLut = Vector256.Create(low128, low128);
                Vector256<byte> highLut = Vector256.Create(high128, high128);
                for (; offset <= length - 32; offset += 32)
                {
                    Vector256<byte> product = Multiply256(Vector256.LoadUnsafe(ref src, (nuint)offset), lowLut, highLut);
                    (Vector256.LoadUnsafe(ref dst, (nuint)offset) ^ product).StoreUnsafe(ref dst, (nuint)offset);
                }
            }

            if (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported)
            {
                for (; offset <= length - 16; offset += 16)
                {
                    Vector128<byte> product = Multiply128(Vector128.LoadUnsafe(ref src, (nuint)offset), low128, high128);
                    (Vector128.LoadUnsafe(ref dst, (nuint)offset) ^ product).StoreUnsafe(ref dst, (nuint)offset);
                }
            }
        }

        for (; offset < length; offset++)
        {
            Unsafe.Add(ref dst, offset) ^= MultiplyScalar(Unsafe.Add(ref src, offset), ref low, ref high);
        }
    }

    /// <summary>Multiplies each octet of the destination by <paramref name="factor"/>.</summary>
    internal static void Mul(Span<byte> destination, byte factor)
    {
        if (destination.IsEmpty || factor == 1)
        {
            return;
        }

        if (factor == 0)
        {
            destination.Clear();
            return;
        }

        ref byte dst = ref MemoryMarshal.GetReference(destination);
        ref byte low = ref GetNibbleLowRef(factor);
        ref byte high = ref GetNibbleHighRef(factor);
        int length = destination.Length;
        int offset = 0;

        if (SimdEnabled)
        {
            Vector128<byte> low128 = Vector128.LoadUnsafe(ref low);
            Vector128<byte> high128 = Vector128.LoadUnsafe(ref high);

            if (Avx512BW.IsSupported)
            {
                Vector512<byte> lowLut = Broadcast512(low128);
                Vector512<byte> highLut = Broadcast512(high128);
                for (; offset <= length - 64; offset += 64)
                {
                    Multiply512(Vector512.LoadUnsafe(ref dst, (nuint)offset), lowLut, highLut).StoreUnsafe(ref dst, (nuint)offset);
                }
            }

            if (Avx2.IsSupported)
            {
                Vector256<byte> lowLut = Vector256.Create(low128, low128);
                Vector256<byte> highLut = Vector256.Create(high128, high128);
                for (; offset <= length - 32; offset += 32)
                {
                    Multiply256(Vector256.LoadUnsafe(ref dst, (nuint)offset), lowLut, highLut).StoreUnsafe(ref dst, (nuint)offset);
                }
            }

            if (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported)
            {
                for (; offset <= length - 16; offset += 16)
                {
                    Multiply128(Vector128.LoadUnsafe(ref dst, (nuint)offset), low128, high128).StoreUnsafe(ref dst, (nuint)offset);
                }
            }
        }

        for (; offset < length; offset++)
        {
            ref byte value = ref Unsafe.Add(ref dst, offset);
            value = MultiplyScalar(value, ref low, ref high);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte MultiplyScalar(byte value, ref byte lowNibbleRef, ref byte highNibbleRef)
    {
        return (byte)(Unsafe.Add(ref lowNibbleRef, value & 0x0F) ^ Unsafe.Add(ref highNibbleRef, value >> 4));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> Broadcast512(Vector128<byte> table)
    {
        Vector256<byte> half = Vector256.Create(table, table);
        return Vector512.Create(half, half);
    }

    // In each of these, the shuffle looks up the low nibbles and the high nibbles of the octets in
    // the two 16-entry tables. The tables are repeated in every 128-bit lane, which is how the wide
    // x86 shuffles index.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> Multiply512(Vector512<byte> value, Vector512<byte> lowLut, Vector512<byte> highLut)
    {
        Vector512<byte> mask = Vector512.Create((byte)0x0F);
        Vector512<byte> lowNibbles = value & mask;
        Vector512<byte> highNibbles = Avx512BW.ShiftRightLogical(value.AsUInt16(), 4).AsByte() & mask;
        return Avx512BW.Shuffle(lowLut, lowNibbles) ^ Avx512BW.Shuffle(highLut, highNibbles);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Multiply256(Vector256<byte> value, Vector256<byte> lowLut, Vector256<byte> highLut)
    {
        Vector256<byte> mask = Vector256.Create((byte)0x0F);
        Vector256<byte> lowNibbles = value & mask;
        Vector256<byte> highNibbles = Avx2.ShiftRightLogical(value.AsUInt16(), 4).AsByte() & mask;
        return Avx2.Shuffle(lowLut, lowNibbles) ^ Avx2.Shuffle(highLut, highNibbles);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Multiply128(Vector128<byte> value, Vector128<byte> lowLut, Vector128<byte> highLut)
    {
        Vector128<byte> mask = Vector128.Create((byte)0x0F);
        Vector128<byte> lowNibbles = value & mask;
        if (Ssse3.IsSupported)
        {
            Vector128<byte> highNibbles = Sse2.ShiftRightLogical(value.AsUInt16(), 4).AsByte() & mask;
            return Ssse3.Shuffle(lowLut, lowNibbles) ^ Ssse3.Shuffle(highLut, highNibbles);
        }

        Vector128<byte> high = AdvSimd.ShiftRightLogical(value, 4);
        return AdvSimd.Arm64.VectorTableLookup(lowLut, lowNibbles) ^ AdvSimd.Arm64.VectorTableLookup(highLut, high);
    }

}
