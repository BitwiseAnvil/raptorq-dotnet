namespace RaptorQ.Tests;

/// <summary>
/// Checks the intermediate symbols against the constraint matrix A of RFC 6330 section 5.3.3.4.2,
/// built here directly from the definitions in section 5.3.3.3 as a full matrix. The library never
/// builds this matrix; it solves the same system in sparse form, so this is an independent check
/// that the solution satisfies every pre-coding relationship and reproduces the source symbols.
/// </summary>
public sealed class IntermediateSymbolsTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(26)]
    [InlineData(55)]
    [InlineData(101)]
    [InlineData(257)]
    [InlineData(500)]
    public void IntermediateSymbolsSatisfyTheConstraintMatrix(int k)
    {
        const int SymbolSize = 5;
        var parameters = new BlockParameters(k);
        byte[] source = TestData.Random(k * SymbolSize, k);

        var encoder = new SourceBlockEncoder(k, SymbolSize, new TestData.ArraySymbols(source, SymbolSize));
        SymbolBuffer intermediate = encoder.IntermediateSymbols;

        byte[,] a = BuildConstraintMatrix(in parameters);
        int l = parameters.L;
        int prefix = parameters.S + parameters.H;

        for (int row = 0; row < l; row++)
        {
            byte[] sum = new byte[SymbolSize];
            for (int column = 0; column < l; column++)
            {
                byte factor = a[row, column];
                if (factor != 0)
                {
                    ReadOnlySpan<byte> symbol = intermediate[column];
                    for (int i = 0; i < SymbolSize; i++)
                    {
                        sum[i] ^= Gf256.Multiply(factor, symbol[i]);
                    }
                }
            }

            // D: S + H zero symbols, then the K source symbols, then K' - K padding symbols.
            byte[] expected = new byte[SymbolSize];
            int sourceIndex = row - prefix;
            if (sourceIndex >= 0 && sourceIndex < k)
            {
                source.AsSpan(sourceIndex * SymbolSize, SymbolSize).CopyTo(expected);
            }

            Assert.True(expected.AsSpan().SequenceEqual(sum), $"row {row} of A for K={k}");
        }
    }

    private static byte[,] BuildConstraintMatrix(in BlockParameters p)
    {
        int l = p.L;
        var a = new byte[l, l];

        // LDPC rows: G_LDPC,1 | I_S | G_LDPC,2.
        for (int i = 0; i < p.B; i++)
        {
            int step = 1 + (i / p.S);
            int row = i % p.S;
            a[row, i] ^= 1;
            row = (row + step) % p.S;
            a[row, i] ^= 1;
            row = (row + step) % p.S;
            a[row, i] ^= 1;
        }

        for (int i = 0; i < p.S; i++)
        {
            a[i, p.B + i] ^= 1;
            a[i, p.W + (i % p.P)] ^= 1;
            a[i, p.W + ((i + 1) % p.P)] ^= 1;
        }

        // HDPC rows: MT * GAMMA | I_H.
        int n = p.KPrime + p.S;
        var mt = new byte[p.H, n];
        for (int j = 0; j < n - 1; j++)
        {
            int first = (int)Generators.Rand((uint)(j + 1), 6, (uint)p.H);
            int second = (first + (int)Generators.Rand((uint)(j + 1), 7, (uint)(p.H - 1)) + 1) % p.H;
            mt[first, j] = 1;
            mt[second, j] = 1;
        }

        for (int i = 0; i < p.H; i++)
        {
            mt[i, n - 1] = Rfc6330Tables.OctExp[i];
        }

        for (int h = 0; h < p.H; h++)
        {
            for (int j = 0; j < n; j++)
            {
                byte value = 0;
                for (int i = j; i < n; i++)
                {
                    // GAMMA[i, j] = alpha^(i - j) for i >= j.
                    value ^= Gf256.Multiply(mt[h, i], Rfc6330Tables.OctExp[(i - j) % 255]);
                }

                a[p.S + h, j] = value;
            }

            a[p.S + h, n + h] = 1;
        }

        // G_ENC: one row per symbol of the extended source block, ISI 0 to K' - 1.
        for (int isi = 0; isi < p.KPrime; isi++)
        {
            EncodingTuple t = Generators.Tuple(in p, (uint)isi);
            int row = p.S + p.H + isi;

            int b = t.B;
            a[row, b] ^= 1;
            for (int j = 1; j < t.D; j++)
            {
                b = (b + t.A) % p.W;
                a[row, b] ^= 1;
            }

            int b1 = t.B1;
            while (b1 >= p.P)
            {
                b1 = (b1 + t.A1) % p.P1;
            }

            a[row, p.W + b1] ^= 1;
            for (int j = 1; j < t.D1; j++)
            {
                b1 = (b1 + t.A1) % p.P1;
                while (b1 >= p.P)
                {
                    b1 = (b1 + t.A1) % p.P1;
                }

                a[row, p.W + b1] ^= 1;
            }
        }

        return a;
    }
}
