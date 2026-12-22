namespace RaptorQ.Tests;

/// <summary>Encoding and decoding of single source blocks.</summary>
public sealed class SourceBlockTests
{
    private static bool SourceRecovered(SourceBlockDecoder decoder, byte[] source, int symbolSize)
    {
        for (int i = 0; i < decoder.SourceSymbolCount; i++)
        {
            if (!decoder.GetSourceSymbol(i).SequenceEqual(source.AsSpan(i * symbolSize, symbolSize)))
            {
                return false;
            }
        }

        return true;
    }

    [Fact]
    public void EveryBlockSizeUpTo300DecodesFromRepairSymbolsAlone()
    {
        const int SymbolSize = 4;
        var solver = new InactivationSolver();
        byte[] symbol = new byte[SymbolSize];

        for (int k = 1; k <= 300; k++)
        {
            byte[] source = TestData.Random(k * SymbolSize, k);
            var encoder = new SourceBlockEncoder(k, SymbolSize, new TestData.ArraySymbols(source, SymbolSize));
            var decoder = new SourceBlockDecoder(k, SymbolSize);

            int esi = k;
            while (!decoder.IsComplete)
            {
                encoder.WriteSymbol(esi++, symbol);
                decoder.AddSymbol(esi - 1, symbol, solver);
                Assert.True(esi - k <= k + 10, $"K={k} needed more than 10 extra symbols");
            }

            Assert.True(SourceRecovered(decoder, source, SymbolSize), $"K={k}");
        }
    }

    [Fact]
    public void EveryRowOfTable2DecodesAtItsSizeAndOneAbove()
    {
        // K = K' has no padding symbols; K = K' + 1 is extended to the next row and has the most.
        const int SymbolSize = 2;
        var solver = new InactivationSolver();
        byte[] symbol = new byte[SymbolSize];
        ReadOnlySpan<int> table = Rfc6330Tables.SupportedK;

        for (int row = 0; row < table.Length; row += 9)
        {
            foreach (int k in new[] { table[row], Math.Min(table[row] + 1, 56403) })
            {
                byte[] source = TestData.Random(k * SymbolSize, k);
                var encoder = new SourceBlockEncoder(k, SymbolSize, new TestData.ArraySymbols(source, SymbolSize));
                var decoder = new SourceBlockDecoder(k, SymbolSize);
                var random = new Random(k);

                // Lose a fifth of the source symbols and make up for them with repair symbols.
                for (int esi = 0; !decoder.IsComplete; esi++)
                {
                    if (esi < k && random.Next(5) == 0)
                    {
                        continue;
                    }

                    encoder.WriteSymbol(esi, symbol);
                    decoder.AddSymbol(esi, symbol, solver);
                }

                Assert.True(SourceRecovered(decoder, source, SymbolSize), $"K={k}");
                Assert.True(decoder.ReceivedSymbolCount <= k + 3, $"K={k} needed {decoder.ReceivedSymbolCount - k} extra symbols");
            }
        }
    }

    [Theory]
    [InlineData(56403, 4)]
    [InlineData(56403, 64)]
    [InlineData(50000, 16)]
    public void TheLargestBlocksDecode(int k, int symbolSize)
    {
        byte[] source = TestData.Random(k * symbolSize, k + symbolSize);
        var encoder = new SourceBlockEncoder(k, symbolSize, new TestData.ArraySymbols(source, symbolSize));
        var decoder = new SourceBlockDecoder(k, symbolSize);
        var solver = new InactivationSolver();
        var random = new Random(k);
        byte[] symbol = new byte[symbolSize];

        for (int esi = 0; !decoder.IsComplete; esi++)
        {
            if (random.Next(10) == 0)
            {
                continue;
            }

            encoder.WriteSymbol(esi, symbol);
            decoder.AddSymbol(esi, symbol, solver);
        }

        Assert.True(SourceRecovered(decoder, source, symbolSize));
        Assert.True(decoder.ReceivedSymbolCount <= k + 3);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(1000)]
    [InlineData(20000)]
    public void SolverGrowsItsInactiveColumnsWhenThereIsNoRoom(int k)
    {
        // With no room set aside beyond the PI columns, the bit matrix has to grow during the solve.
        const int SymbolSize = 4;
        byte[] source = TestData.Random(k * SymbolSize, k);
        var encoder = new SourceBlockEncoder(k, SymbolSize, new TestData.ArraySymbols(source, SymbolSize));
        var decoder = new SourceBlockDecoder(k, SymbolSize);
        var solver = new InactivationSolver { InactiveColumnSlack = 0 };
        byte[] symbol = new byte[SymbolSize];

        for (int esi = k; !decoder.IsComplete; esi++)
        {
            encoder.WriteSymbol(esi, symbol);
            decoder.AddSymbol(esi, symbol, solver);
        }

        Assert.True(SourceRecovered(decoder, source, SymbolSize));
        Assert.True(solver.LastInactiveColumnCount > new BlockParameters(k).P);
    }

    [Fact]
    public void SymbolsThatNeverCompleteABlockAreNotStoredWithoutLimit()
    {
        // Thousands of repair symbols for a block the decoder cannot finish must not all be kept.
        // Here they cannot finish it because every one is the same symbol under a different ID,
        // which no encoder would send.
        const int K = 20;
        const int SymbolSize = 4;
        var decoder = new SourceBlockDecoder(K, SymbolSize);
        var solver = new InactivationSolver();
        byte[] symbol = new byte[SymbolSize];

        for (int esi = K; esi < K + 5000 && !decoder.IsComplete; esi++)
        {
            decoder.AddSymbol(esi, symbol, solver);
        }

        Assert.True(decoder.ReceivedSymbolCount <= K + 64 + (K >> 4));
    }

    [Fact]
    public void AllSourceSymbolsCompleteTheBlockWithoutSolving()
    {
        const int K = 100;
        const int SymbolSize = 8;
        byte[] source = TestData.Random(K * SymbolSize, 1);
        var decoder = new SourceBlockDecoder(K, SymbolSize);
        var solver = new InactivationSolver();

        // In reverse order, with a duplicate of each.
        for (int esi = K - 1; esi >= 0; esi--)
        {
            Assert.False(decoder.IsComplete);
            decoder.AddSymbol(esi, source.AsSpan(esi * SymbolSize, SymbolSize), solver);
            decoder.AddSymbol(esi, source.AsSpan(esi * SymbolSize, SymbolSize), solver);
        }

        Assert.True(decoder.IsComplete);
        Assert.Equal(K, decoder.ReceivedSymbolCount);
        Assert.Equal(0, solver.LastInactiveColumnCount);
        Assert.True(SourceRecovered(decoder, source, SymbolSize));
    }

    [Fact]
    public void DuplicateSymbolsDoNotCountTowardDecoding()
    {
        const int K = 50;
        const int SymbolSize = 8;
        byte[] source = TestData.Random(K * SymbolSize, 2);
        var encoder = new SourceBlockEncoder(K, SymbolSize, new TestData.ArraySymbols(source, SymbolSize));
        var decoder = new SourceBlockDecoder(K, SymbolSize);
        var solver = new InactivationSolver();
        byte[] symbol = new byte[SymbolSize];

        encoder.WriteSymbol(K + 7, symbol);
        for (int i = 0; i < 3 * K; i++)
        {
            decoder.AddSymbol(K + 7, symbol, solver);
        }

        Assert.False(decoder.IsComplete);
        Assert.Equal(1, decoder.ReceivedSymbolCount);
    }

    [Fact]
    public void RepairSymbolsWithTheHighestIdsWork()
    {
        const int K = 64;
        const int SymbolSize = 16;
        byte[] source = TestData.Random(K * SymbolSize, 3);
        var encoder = new SourceBlockEncoder(K, SymbolSize, new TestData.ArraySymbols(source, SymbolSize));
        var decoder = new SourceBlockDecoder(K, SymbolSize);
        var solver = new InactivationSolver();
        byte[] symbol = new byte[SymbolSize];

        for (int esi = PayloadId.MaxEncodingSymbolId; !decoder.IsComplete; esi--)
        {
            encoder.WriteSymbol(esi, symbol);
            decoder.AddSymbol(esi, symbol, solver);
        }

        Assert.True(SourceRecovered(decoder, source, SymbolSize));
    }

    [Fact]
    public void EncoderGivesTheSameSymbolsFromSeveralThreads()
    {
        const int K = 2000;
        const int SymbolSize = 32;
        byte[] source = TestData.Random(K * SymbolSize, 4);

        var reference = new SourceBlockEncoder(K, SymbolSize, new TestData.ArraySymbols(source, SymbolSize));
        byte[][] expected = new byte[K + 500][];
        for (int esi = 0; esi < expected.Length; esi++)
        {
            expected[esi] = new byte[SymbolSize];
            reference.WriteSymbol(esi, expected[esi]);
        }

        // A fresh encoder, so the threads race to compute the intermediate symbols.
        var encoder = new SourceBlockEncoder(K, SymbolSize, new TestData.ArraySymbols(source, SymbolSize));
        Parallel.For(0, expected.Length, esi =>
        {
            byte[] symbol = new byte[SymbolSize];
            encoder.WriteSymbol(esi, symbol);
            Assert.Equal(expected[esi], symbol);
        });
    }
}
