using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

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
            for (; offset <= length - Vector512<byte>.Count; offset += Vector512<byte>.Count)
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

    // ==============================================
    // MulAdd optimized: precomputed nibble LUTs
    // ==============================================
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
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

        ref byte dstRef = ref MemoryMarshal.GetReference(destination);
        ref byte srcRef = ref MemoryMarshal.GetReference(source);

        // Load factor-specific nibble LUTs once (precomputed during Initialize)
        ref byte lowRef = ref GetNibbleLowRef(factor);
        ref byte highRef = ref GetNibbleHighRef(factor);

        int offset = 0;

        if (SimdEnabled)
        {
            // Create register-replicated LUT vectors (no temp buffers)
            var low128 = Vector128.LoadUnsafe(ref lowRef);
            var high128 = Vector128.LoadUnsafe(ref highRef);

            var low256 = Vector256.Create(low128, low128);
            var high256 = Vector256.Create(high128, high128);

            var low512 = Vector512.Create(low256, low256);
            var high512 = Vector512.Create(high256, high256);

            var mask128 = Vector128.Create((byte)0x0F);
            var mask256 = Vector256.Create(mask128, mask128);
            var mask512 = Vector512.Create(mask256, mask256);

            for (; offset <= length - Vector512<byte>.Count; offset += Vector512<byte>.Count)
            {
                var s = Vector512.LoadUnsafe(ref srcRef, (nuint)offset);
                var d = Vector512.LoadUnsafe(ref dstRef, (nuint)offset);
                var m = MultiplyVector(s, low512, high512, mask512);
                Vector512.StoreUnsafe(d ^ m, ref dstRef, (nuint)offset);
            }

            for (; offset <= length - Vector256<byte>.Count; offset += Vector256<byte>.Count)
            {
                var s = Vector256.LoadUnsafe(ref srcRef, (nuint)offset);
                var d = Vector256.LoadUnsafe(ref dstRef, (nuint)offset);
                var m = MultiplyVector(s, low256, high256, mask256);
                Vector256.StoreUnsafe(d ^ m, ref dstRef, (nuint)offset);
            }

            for (; offset <= length - Vector128<byte>.Count; offset += Vector128<byte>.Count)
            {
                var s = Vector128.LoadUnsafe(ref srcRef, (nuint)offset);
                var d = Vector128.LoadUnsafe(ref dstRef, (nuint)offset);
                var m = MultiplyVector(s, low128, high128, mask128);
                Vector128.StoreUnsafe(d ^ m, ref dstRef, (nuint)offset);
            }

            for (; offset <= length - Vector64<byte>.Count; offset += Vector64<byte>.Count)
            {
                var s = Vector64.LoadUnsafe(ref srcRef, (nuint)offset);
                var d = Vector64.LoadUnsafe(ref dstRef, (nuint)offset);
                var m = MultiplyVector(s, low128, high128, mask128);
                Vector64.StoreUnsafe(d ^ m, ref dstRef, (nuint)offset);
            }
        }

        // Scalar tail: unrolled 16/8/4/2/1
        for (; offset <= length - 16; offset += 16)
        {
            Unsafe.Add(ref dstRef, (nint)(offset + 0)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 0)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 1)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 1)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 2)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 2)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 3)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 3)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 4)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 4)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 5)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 5)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 6)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 6)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 7)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 7)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 8)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 8)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 9)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 9)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 10)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 10)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 11)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 11)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 12)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 12)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 13)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 13)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 14)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 14)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 15)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 15)), ref lowRef, ref highRef);
        }

        for (; offset <= length - 8; offset += 8)
        {
            Unsafe.Add(ref dstRef, (nint)(offset + 0)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 0)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 1)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 1)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 2)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 2)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 3)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 3)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 4)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 4)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 5)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 5)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 6)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 6)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 7)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 7)), ref lowRef, ref highRef);
        }

        for (; offset <= length - 4; offset += 4)
        {
            Unsafe.Add(ref dstRef, (nint)(offset + 0)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 0)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 1)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 1)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 2)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 2)), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 3)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 3)), ref lowRef, ref highRef);
        }

        if (offset <= length - 2)
        {
            Unsafe.Add(ref dstRef, (nint)offset) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)offset), ref lowRef, ref highRef);
            Unsafe.Add(ref dstRef, (nint)(offset + 1)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 1)), ref lowRef, ref highRef);
            offset += 2;
        }

        for (; offset < length; offset++)
        {
            Unsafe.Add(ref dstRef, (nint)offset) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)offset), ref lowRef, ref highRef);
        }
    }

    // ==============================================
    // Mul optimized: precomputed nibble LUTs
    // ==============================================
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void Mul(Span<byte> destination, byte factor)
    {
        if (destination.IsEmpty)
        {
            return;
        }

        if (factor == 0)
        {
            destination.Clear();
            return;
        }

        if (factor == 1)
        {
            return;
        }

        ref byte dstRef = ref MemoryMarshal.GetReference(destination);
        int length = destination.Length;
        int offset = 0;

        // Load factor-specific nibble LUTs once
        ref byte lowRef = ref GetNibbleLowRef(factor);
        ref byte highRef = ref GetNibbleHighRef(factor);

        if (SimdEnabled)
        {
            var low128 = Vector128.LoadUnsafe(ref lowRef);
            var high128 = Vector128.LoadUnsafe(ref highRef);

            var low256 = Vector256.Create(low128, low128);
            var high256 = Vector256.Create(high128, high128);

            var low512 = Vector512.Create(low256, low256);
            var high512 = Vector512.Create(high256, high256);

            var mask128 = Vector128.Create((byte)0x0F);
            var mask256 = Vector256.Create(mask128, mask128);
            var mask512 = Vector512.Create(mask256, mask256);

            for (; offset <= length - Vector512<byte>.Count; offset += Vector512<byte>.Count)
            {
                var d = Vector512.LoadUnsafe(ref dstRef, (nuint)offset);
                var m = MultiplyVector(d, low512, high512, mask512);
                Vector512.StoreUnsafe(m, ref dstRef, (nuint)offset);
            }

            for (; offset <= length - Vector256<byte>.Count; offset += Vector256<byte>.Count)
            {
                var d = Vector256.LoadUnsafe(ref dstRef, (nuint)offset);
                var m = MultiplyVector(d, low256, high256, mask256);
                Vector256.StoreUnsafe(m, ref dstRef, (nuint)offset);
            }

            for (; offset <= length - Vector128<byte>.Count; offset += Vector128<byte>.Count)
            {
                var d = Vector128.LoadUnsafe(ref dstRef, (nuint)offset);
                var m = MultiplyVector(d, low128, high128, mask128);
                Vector128.StoreUnsafe(m, ref dstRef, (nuint)offset);
            }

            for (; offset <= length - Vector64<byte>.Count; offset += Vector64<byte>.Count)
            {
                var d = Vector64.LoadUnsafe(ref dstRef, (nuint)offset);
                var m = MultiplyVector(d, low128, high128, mask128);
                Vector64.StoreUnsafe(m, ref dstRef, (nuint)offset);
            }
        }

        // Scalar tail: unrolled 16/8/4/2/1
        for (; offset <= length - 16; offset += 16)
        {
            ref byte d0 = ref Unsafe.Add(ref dstRef, (nint)(offset + 0)); d0 = MultiplyScalar(d0, ref lowRef, ref highRef);
            ref byte d1 = ref Unsafe.Add(ref dstRef, (nint)(offset + 1)); d1 = MultiplyScalar(d1, ref lowRef, ref highRef);
            ref byte d2 = ref Unsafe.Add(ref dstRef, (nint)(offset + 2)); d2 = MultiplyScalar(d2, ref lowRef, ref highRef);
            ref byte d3 = ref Unsafe.Add(ref dstRef, (nint)(offset + 3)); d3 = MultiplyScalar(d3, ref lowRef, ref highRef);
            ref byte d4 = ref Unsafe.Add(ref dstRef, (nint)(offset + 4)); d4 = MultiplyScalar(d4, ref lowRef, ref highRef);
            ref byte d5 = ref Unsafe.Add(ref dstRef, (nint)(offset + 5)); d5 = MultiplyScalar(d5, ref lowRef, ref highRef);
            ref byte d6 = ref Unsafe.Add(ref dstRef, (nint)(offset + 6)); d6 = MultiplyScalar(d6, ref lowRef, ref highRef);
            ref byte d7 = ref Unsafe.Add(ref dstRef, (nint)(offset + 7)); d7 = MultiplyScalar(d7, ref lowRef, ref highRef);
            ref byte d8 = ref Unsafe.Add(ref dstRef, (nint)(offset + 8)); d8 = MultiplyScalar(d8, ref lowRef, ref highRef);
            ref byte d9 = ref Unsafe.Add(ref dstRef, (nint)(offset + 9)); d9 = MultiplyScalar(d9, ref lowRef, ref highRef);
            ref byte dA = ref Unsafe.Add(ref dstRef, (nint)(offset + 10)); dA = MultiplyScalar(dA, ref lowRef, ref highRef);
            ref byte dB = ref Unsafe.Add(ref dstRef, (nint)(offset + 11)); dB = MultiplyScalar(dB, ref lowRef, ref highRef);
            ref byte dC = ref Unsafe.Add(ref dstRef, (nint)(offset + 12)); dC = MultiplyScalar(dC, ref lowRef, ref highRef);
            ref byte dD = ref Unsafe.Add(ref dstRef, (nint)(offset + 13)); dD = MultiplyScalar(dD, ref lowRef, ref highRef);
            ref byte dE = ref Unsafe.Add(ref dstRef, (nint)(offset + 14)); dE = MultiplyScalar(dE, ref lowRef, ref highRef);
            ref byte dF = ref Unsafe.Add(ref dstRef, (nint)(offset + 15)); dF = MultiplyScalar(dF, ref lowRef, ref highRef);
        }

        for (; offset <= length - 8; offset += 8)
        {
            ref byte d0 = ref Unsafe.Add(ref dstRef, (nint)(offset + 0)); d0 = MultiplyScalar(d0, ref lowRef, ref highRef);
            ref byte d1 = ref Unsafe.Add(ref dstRef, (nint)(offset + 1)); d1 = MultiplyScalar(d1, ref lowRef, ref highRef);
            ref byte d2 = ref Unsafe.Add(ref dstRef, (nint)(offset + 2)); d2 = MultiplyScalar(d2, ref lowRef, ref highRef);
            ref byte d3 = ref Unsafe.Add(ref dstRef, (nint)(offset + 3)); d3 = MultiplyScalar(d3, ref lowRef, ref highRef);
            ref byte d4 = ref Unsafe.Add(ref dstRef, (nint)(offset + 4)); d4 = MultiplyScalar(d4, ref lowRef, ref highRef);
            ref byte d5 = ref Unsafe.Add(ref dstRef, (nint)(offset + 5)); d5 = MultiplyScalar(d5, ref lowRef, ref highRef);
            ref byte d6 = ref Unsafe.Add(ref dstRef, (nint)(offset + 6)); d6 = MultiplyScalar(d6, ref lowRef, ref highRef);
            ref byte d7 = ref Unsafe.Add(ref dstRef, (nint)(offset + 7)); d7 = MultiplyScalar(d7, ref lowRef, ref highRef);
        }

        for (; offset <= length - 4; offset += 4)
        {
            ref byte d0 = ref Unsafe.Add(ref dstRef, (nint)(offset + 0)); d0 = MultiplyScalar(d0, ref lowRef, ref highRef);
            ref byte d1 = ref Unsafe.Add(ref dstRef, (nint)(offset + 1)); d1 = MultiplyScalar(d1, ref lowRef, ref highRef);
            ref byte d2 = ref Unsafe.Add(ref dstRef, (nint)(offset + 2)); d2 = MultiplyScalar(d2, ref lowRef, ref highRef);
            ref byte d3 = ref Unsafe.Add(ref dstRef, (nint)(offset + 3)); d3 = MultiplyScalar(d3, ref lowRef, ref highRef);
        }

        if (offset <= length - 2)
        {
            ref byte d0 = ref Unsafe.Add(ref dstRef, (nint)offset); d0 = MultiplyScalar(d0, ref lowRef, ref highRef);
            ref byte d1 = ref Unsafe.Add(ref dstRef, (nint)(offset + 1)); d1 = MultiplyScalar(d1, ref lowRef, ref highRef);
            offset += 2;
        }

        for (; offset < length; offset += 1)
        {
            ref byte d = ref Unsafe.Add(ref dstRef, (nint)offset);
            d = MultiplyScalar(d, ref lowRef, ref highRef);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte MultiplyScalar(byte value, ref byte lowNibbleRef, ref byte highNibbleRef)
    {
        int lowIndex = value & 0x0F;
        int highIndex = (value >> 4) & 0x0F;
        byte low = Unsafe.Add(ref lowNibbleRef, lowIndex);
        byte high = Unsafe.Add(ref highNibbleRef, highIndex);
        return (byte)(low ^ high);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> MultiplyVector(Vector512<byte> value, Vector512<byte> lowLut, Vector512<byte> highLut, Vector512<byte> mask)
    {
        var low = value & mask;
        var high = Vector512.ShiftRightLogical(value, 4);
        var lowProduct = Vector512.Shuffle(lowLut, low);
        var highProduct = Vector512.Shuffle(highLut, high);
        return lowProduct ^ highProduct;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> MultiplyVector(Vector256<byte> value, Vector256<byte> lowLut, Vector256<byte> highLut, Vector256<byte> mask)
    {
        var low = value & mask;
        var high = Vector256.ShiftRightLogical(value, 4);
        var lowProduct = Vector256.Shuffle(lowLut, low);
        var highProduct = Vector256.Shuffle(highLut, high);
        return lowProduct ^ highProduct;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> MultiplyVector(Vector128<byte> value, Vector128<byte> lowLut, Vector128<byte> highLut, Vector128<byte> mask)
    {
        var low = value & mask;
        var high = Vector128.ShiftRightLogical(value, 4);
        var lowProduct = Vector128.Shuffle(lowLut, low);
        var highProduct = Vector128.Shuffle(highLut, high);
        return lowProduct ^ highProduct;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector64<byte> MultiplyVector(Vector64<byte> value, Vector128<byte> lowLut, Vector128<byte> highLut, Vector128<byte> mask)
    {
        var widened = Vector128.Create(value, Vector64<byte>.Zero);
        var multiplied = MultiplyVector(widened, lowLut, highLut, mask);
        return multiplied.GetLower();
    }

}
