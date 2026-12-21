namespace RaptorQ.Tests;

/// <summary>
/// The recovery properties that RFC 6330 section 5.8 requires of a compliant decoder. For a source
/// block with K' source symbols, given encoding symbols with Encoding Symbol IDs chosen uniformly at
/// random from all possible IDs, the decoder may fail to recover the block
/// at most 1 time in 100 with K' symbols,
/// at most 1 time in 10,000 with K' + 1 symbols, and
/// at most 1 time in 1,000,000 with K' + 2 symbols.
/// </summary>
public sealed class DecoderRecoveryTests
{
    // The random choices are seeded, so these tests give the same counts on every run.
    //
    // The third bound cannot be confirmed with this many trials; the test checks that no failure
    // with K' + 2 symbols occurs at all. The benchmark program can run as many trials as wanted.
    [Theory]
    [InlineData(10, 200_000)]
    [InlineData(26, 100_000)]
    [InlineData(101, 40_000)]
    public void FailureRatesAreWithinTheRequiredBounds(int k, int trials)
    {
        // K is a row of Table 2, so K' = K and there are no padding symbols.
        Assert.Equal(k, new BlockParameters(k).KPrime);

        const int SymbolSize = 1;
        byte[] source = TestData.Random(k * SymbolSize, k);
        var encoder = new SourceBlockEncoder(k, SymbolSize, new TestData.ArraySymbols(source, SymbolSize));
        var solver = new InactivationSolver();
        var random = new Random(k);
        var chosen = new HashSet<int>();
        byte[] symbol = new byte[SymbolSize];

        // failures[i] counts the trials that had not recovered the block after K' + i symbols.
        int[] failures = new int[3];

        for (int trial = 0; trial < trials; trial++)
        {
            var decoder = new SourceBlockDecoder(k, SymbolSize);
            chosen.Clear();
            int received = 0;

            while (!decoder.IsComplete && received < k + 2)
            {
                int esi = random.Next(PayloadId.MaxEncodingSymbolId + 1);
                if (!chosen.Add(esi))
                {
                    continue;
                }

                encoder.WriteSymbol(esi, symbol);
                decoder.AddSymbol(esi, symbol, solver);
                received++;

                if (received >= k && !decoder.IsComplete)
                {
                    failures[received - k]++;
                }
            }

            if (decoder.IsComplete)
            {
                for (int i = 0; i < k; i++)
                {
                    Assert.Equal(source[i], decoder.GetSourceSymbol(i)[0]);
                }
            }
        }

        Assert.True(failures[0] <= trials / 100, $"{failures[0]} of {trials} trials failed with K' symbols");
        Assert.True(failures[1] <= trials / 10_000, $"{failures[1]} of {trials} trials failed with K' + 1 symbols");
        Assert.Equal(0, failures[2]);
    }

    [Fact]
    public void ASolveIsAttemptedWithEverySymbolFromKOnward()
    {
        // Section 5.8 counts the K' - K padding symbols as received. K = 11 is extended to K' = 12,
        // so the block is usually recovered from 11 symbols, and the decoder must not wait for 12.
        const int K = 11;
        const int SymbolSize = 4;
        byte[] source = TestData.Random(K * SymbolSize, 21);
        var encoder = new SourceBlockEncoder(K, SymbolSize, new TestData.ArraySymbols(source, SymbolSize));
        var solver = new InactivationSolver();
        byte[] symbol = new byte[SymbolSize];

        int recoveredFromK = 0;
        const int Trials = 2000;
        for (int trial = 0; trial < Trials; trial++)
        {
            var decoder = new SourceBlockDecoder(K, SymbolSize);
            for (int i = 0; i < K; i++)
            {
                int esi = K + (trial * K) + i;
                encoder.WriteSymbol(esi, symbol);
                decoder.AddSymbol(esi, symbol, solver);
            }

            if (decoder.IsComplete)
            {
                recoveredFromK++;
            }
        }

        Assert.True(recoveredFromK >= Trials * 98 / 100, $"only {recoveredFromK} of {Trials} blocks were recovered from K symbols");
    }
}
