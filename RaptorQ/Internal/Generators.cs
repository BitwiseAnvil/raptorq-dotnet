using System.Runtime.CompilerServices;

namespace RaptorQ;

/// <summary>The tuple (d, a, b, d1, a1, b1) of RFC 6330 section 5.3.5.4.</summary>
internal readonly struct EncodingTuple
{
    public readonly int D;
    public readonly int A;
    public readonly int B;
    public readonly int D1;
    public readonly int A1;
    public readonly int B1;

    public EncodingTuple(int d, int a, int b, int d1, int a1, int b1)
    {
        D = d;
        A = a;
        B = b;
        D1 = d1;
        A1 = a1;
        B1 = b1;
    }
}

/// <summary>The generators of RFC 6330 section 5.3.5.</summary>
internal static class Generators
{
    /// <summary>
    /// The largest number of intermediate symbols that one encoding symbol is the sum of: at most
    /// 30 LT symbols and at most 3 PI symbols.
    /// </summary>
    public const int MaxEncodingRowWeight = 33;

    /// <summary>The random number generator Rand[y, i, m] of section 5.3.5.1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Rand(uint y, uint i, uint m)
    {
        byte x0 = (byte)(y + i);
        byte x1 = (byte)((y >> 8) + i);
        byte x2 = (byte)((y >> 16) + i);
        byte x3 = (byte)((y >> 24) + i);

        uint value = Rfc6330Tables.V0[x0] ^ Rfc6330Tables.V1[x1] ^ Rfc6330Tables.V2[x2] ^ Rfc6330Tables.V3[x3];
        return value % m;
    }

    /// <summary>The degree generator Deg[v] of section 5.3.5.2.</summary>
    public static int Degree(uint v, int w)
    {
        ReadOnlySpan<int> f = Rfc6330Tables.DegreeCumulative;

        int d = 1;
        while (d < f.Length - 1 && v >= (uint)f[d])
        {
            d++;
        }

        return Math.Min(d, w - 2);
    }

    /// <summary>The tuple generator Tuple[K', X] of section 5.3.5.4.</summary>
    public static EncodingTuple Tuple(in BlockParameters p, uint internalSymbolId)
    {
        uint a = (uint)(53591 + (p.J * 997));
        if ((a & 1) == 0)
        {
            a++;
        }

        uint b = (uint)(10267 * (p.J + 1));
        uint y = unchecked(b + (internalSymbolId * a));

        uint v = Rand(y, 0, 1u << 20);
        int d = Degree(v, p.W);
        int ltA = 1 + (int)Rand(y, 1, (uint)(p.W - 1));
        int ltB = (int)Rand(y, 2, (uint)p.W);

        int d1 = d < 4 ? 2 + (int)Rand(internalSymbolId, 3, 2) : 2;
        int a1 = 1 + (int)Rand(internalSymbolId, 4, (uint)(p.P1 - 1));
        int b1 = (int)Rand(internalSymbolId, 5, (uint)p.P1);

        return new EncodingTuple(d, ltA, ltB, d1, a1, b1);
    }

    /// <summary>
    /// Lists the intermediate symbols whose sum is the encoding symbol with the given Internal
    /// Symbol ID, following the encoding symbol generator Enc[] of section 5.3.5.3. The indices
    /// are distinct.
    /// </summary>
    /// <returns>The number of indices written, at most <see cref="MaxEncodingRowWeight"/>.</returns>
    public static int WriteEncodingRow(in BlockParameters p, uint internalSymbolId, Span<int> columns)
    {
        EncodingTuple t = Tuple(in p, internalSymbolId);
        int w = p.W;
        int count = 0;

        int b = t.B;
        columns[count++] = b;
        for (int j = 1; j < t.D; j++)
        {
            b += t.A;
            if (b >= w)
            {
                b -= w;
            }

            columns[count++] = b;
        }

        int b1 = t.B1;
        while (b1 >= p.P)
        {
            b1 = (b1 + t.A1) % p.P1;
        }

        columns[count++] = w + b1;
        for (int j = 1; j < t.D1; j++)
        {
            b1 = (b1 + t.A1) % p.P1;
            while (b1 >= p.P)
            {
                b1 = (b1 + t.A1) % p.P1;
            }

            columns[count++] = w + b1;
        }

        return count;
    }
}
