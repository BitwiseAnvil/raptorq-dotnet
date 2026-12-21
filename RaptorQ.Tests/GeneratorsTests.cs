namespace RaptorQ.Tests;

/// <summary>The generators of RFC 6330 section 5.3.5.</summary>
public sealed class GeneratorsTests
{
    [Theory]
    [InlineData(0u, 1)]
    [InlineData(5242u, 1)]
    [InlineData(5243u, 2)]
    [InlineData(529530u, 2)]
    [InlineData(529531u, 3)]
    [InlineData(1017661u, 29)]
    [InlineData(1017662u, 30)]
    [InlineData(1048575u, 30)]
    public void DegreeFollowsTheDistributionTable(uint v, int expected)
    {
        // W is large enough here that the cap of W - 2 does not apply.
        Assert.Equal(expected, Generators.Degree(v, 1000));
    }

    [Fact]
    public void DegreeIsCappedAtWMinusTwo()
    {
        Assert.Equal(15, Generators.Degree(1048575u, 17));
    }

    [Fact]
    public void RandCombinesTheFourTables()
    {
        // Rand[y, i, m] = (V0[x0] ^ V1[x1] ^ V2[x2] ^ V3[x3]) % m, where xj is octet j of y plus i,
        // modulo 256 (section 5.3.5.1).
        uint y = 0x12FE80FFu;
        uint i = 3;
        uint expected = Rfc6330Tables.V0[(0xFF + 3) & 0xFF]
            ^ Rfc6330Tables.V1[0x80 + 3]
            ^ Rfc6330Tables.V2[(0xFE + 3) & 0xFF]
            ^ Rfc6330Tables.V3[0x12 + 3];

        Assert.Equal(expected % 1000u, Generators.Rand(y, i, 1000));
        Assert.Equal(expected % 2u, Generators.Rand(y, i, 2));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(101)]
    [InlineData(1000)]
    [InlineData(56403)]
    public void TuplesAreWithinTheirRanges(int k)
    {
        var parameters = new BlockParameters(k);

        for (uint isi = 0; isi < 5000; isi++)
        {
            EncodingTuple tuple = Generators.Tuple(in parameters, isi);

            Assert.InRange(tuple.D, 1, Math.Min(30, parameters.W - 2));
            Assert.InRange(tuple.A, 1, parameters.W - 1);
            Assert.InRange(tuple.B, 0, parameters.W - 1);
            Assert.InRange(tuple.D1, 2, 3);
            Assert.True(tuple.D >= 4 ? tuple.D1 == 2 : true);
            Assert.InRange(tuple.A1, 1, parameters.P1 - 1);
            Assert.InRange(tuple.B1, 0, parameters.P1 - 1);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(101)]
    [InlineData(1000)]
    [InlineData(56403)]
    public void EncodingRowsListDistinctLtAndPiSymbols(int k)
    {
        var parameters = new BlockParameters(k);
        Span<int> columns = stackalloc int[Generators.MaxEncodingRowWeight];
        var seen = new HashSet<int>();

        for (uint isi = 0; isi < 5000; isi++)
        {
            EncodingTuple tuple = Generators.Tuple(in parameters, isi);
            int count = Generators.WriteEncodingRow(in parameters, isi, columns);

            Assert.Equal(tuple.D + tuple.D1, count);

            seen.Clear();
            for (int i = 0; i < count; i++)
            {
                Assert.True(seen.Add(columns[i]), "an intermediate symbol is listed once");
                if (i < tuple.D)
                {
                    Assert.InRange(columns[i], 0, parameters.W - 1);
                }
                else
                {
                    Assert.InRange(columns[i], parameters.W, parameters.L - 1);
                }
            }
        }
    }

    [Fact]
    public void RepairSymbolsFollowThePaddingSymbols()
    {
        // K = 11 is extended to K' = 12, so there is one padding symbol with ISI 11. Source symbols
        // keep their ESI as ISI; the first repair symbol, ESI 11, has ISI 12 (section 5.3.1).
        var parameters = new BlockParameters(11);

        Assert.Equal(0, parameters.ToInternalSymbolId(0));
        Assert.Equal(10, parameters.ToInternalSymbolId(10));
        Assert.Equal(12, parameters.ToInternalSymbolId(11));
        Assert.Equal(13, parameters.ToInternalSymbolId(12));
    }
}
