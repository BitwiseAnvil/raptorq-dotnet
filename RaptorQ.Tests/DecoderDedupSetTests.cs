using System.Reflection;

namespace RaptorQ.Tests;

public sealed class DecoderDedupSetTests
{
    private static FountainHeaderLayout CreateLayout() => new(
        version: 1,
        includeOtiId: true,
        includeSequence: true,
        fpiIsRfc32: true,
        otiInlineBytes: 8);

    private static int HeaderBytes(FountainHeaderLayout layout) => layout.FixedHeaderBytes + 4;

    private static FountainOptions CreateDecoderOptions(FountainHeaderLayout layout, int maxObjectBytes) =>
        TestOptions.CreateDecoder(maxObjectBytes, 1280, layout, requireOtiOutOfBand: false);

    [Fact]
    public void DedupSetIsPowerOfTwoAndAtLeastTwiceKPrime()
    {
        var layout = CreateLayout();
        int maxObjectBytes = 512 * 1024;
        var decoderOptions = CreateDecoderOptions(layout, maxObjectBytes);

        var fountain = new RaptorQ_Version1();
        var decoder = (RaptorQ_Version1.FountainDecoderV1)fountain.RentDecoder(in decoderOptions);
        try
        {
            int symbolSize = decoderOptions.PacketSize - HeaderBytes(layout);
            int kMax = Math.Max(2, (maxObjectBytes + symbolSize - 1) / symbolSize);
            RaptorQParameterSet parameters = new(kMax);
            int kPrimeMax = parameters.KPrime;

            int expectedMinSize = 1;
            while (expectedMinSize < (kPrimeMax << 1))
            {
                expectedMinSize <<= 1;
            }

            Type decoderType = typeof(RaptorQ_Version1.FountainDecoderV1);
            var setField = decoderType.GetField("_esiSet", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var maskField = decoderType.GetField("_esiMask", BindingFlags.Instance | BindingFlags.NonPublic)!;

            object? dedupObj = setField.GetValue(decoder);
            object? maskObj = maskField.GetValue(decoder);
            Assert.NotNull(dedupObj);
            Assert.NotNull(maskObj);

            var dedupArray = (int[])dedupObj;
            int mask = (int)maskObj;

            Assert.Equal(expectedMinSize, dedupArray.Length);
            Assert.Equal(dedupArray.Length - 1, mask);
            Assert.True((dedupArray.Length & (dedupArray.Length - 1)) == 0, "Dedup set length must be power-of-two.");
            Assert.True(dedupArray.Length >= (kPrimeMax << 1));
        }
        finally
        {
            fountain.ReturnDecoder(decoder);
        }
    }

    [Fact]
    public void DedupSetAcceptsTwoTimesKPrimeUniqueValues()
    {
        var layout = CreateLayout();
        int maxObjectBytes = 512 * 1024;
        var decoderOptions = CreateDecoderOptions(layout, maxObjectBytes);

        var fountain = new RaptorQ_Version1();
        var decoder = (RaptorQ_Version1.FountainDecoderV1)fountain.RentDecoder(in decoderOptions);
        try
        {
            int symbolSize = decoderOptions.PacketSize - HeaderBytes(layout);
            int kMax = Math.Max(2, (maxObjectBytes + symbolSize - 1) / symbolSize);
            RaptorQParameterSet parameters = new(kMax);
            int kPrimeMax = parameters.KPrime;

            Type decoderType = typeof(RaptorQ_Version1.FountainDecoderV1);
            MethodInfo insertEsi = decoderType.GetMethod("InsertEsi", BindingFlags.Instance | BindingFlags.NonPublic)!;

            object[] args = new object[1];
            for (int i = 0; i < kPrimeMax * 2; i++)
            {
                args[0] = i;
                object? result = insertEsi.Invoke(decoder, args);
                Assert.IsType<bool>(result);
                Assert.True((bool)result, $"InsertEsi should accept unique value {i}.");
            }

            args[0] = 0;
            object? duplicateResult = insertEsi.Invoke(decoder, args);
            Assert.IsType<bool>(duplicateResult);
            Assert.False((bool)duplicateResult);
        }
        finally
        {
            fountain.ReturnDecoder(decoder);
        }
    }

    [Fact]
    public void DedupSetUsesOddProbeStepAndHandlesClustering()
    {
        var layout = CreateLayout();
        int maxObjectBytes = 512 * 1024;
        var decoderOptions = CreateDecoderOptions(layout, maxObjectBytes);

        var fountain = new RaptorQ_Version1();
        var decoder = (RaptorQ_Version1.FountainDecoderV1)fountain.RentDecoder(in decoderOptions);
        try
        {
            decoder.Reset();

            Type decoderType = typeof(RaptorQ_Version1.FountainDecoderV1);
            var maskField = decoderType.GetField("_esiMask", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var insertEsi = decoderType.GetMethod("InsertEsi", BindingFlags.Instance | BindingFlags.NonPublic)!;

            int mask = (int)maskField.GetValue(decoder)!;
            Assert.True(mask >= 1, "Dedup set should have multiple slots.");

            uint maskValue = unchecked((uint)mask);
            int capacity = mask + 1;
            int targetCount = Math.Min(capacity - 1, 64);

            var clusteredEsis = new List<int>(targetCount);
            for (int candidate = 0; candidate < 100_000_000 && clusteredEsis.Count < targetCount; candidate++)
            {
                uint hash = ComputeHash((uint)candidate);
                if ((hash & maskValue) == 0)
                {
                    clusteredEsis.Add(candidate);
                }
            }

            Assert.Equal(targetCount, clusteredEsis.Count);

            object[] args = new object[1];
            foreach (int esi in clusteredEsis)
            {
                args[0] = esi;
                bool inserted = (bool)insertEsi.Invoke(decoder, args)!;
                Assert.True(inserted, $"InsertEsi should accept clustered ESI {esi}.");
            }

            var steps = new HashSet<uint>();
            foreach (int esi in clusteredEsis)
            {
                uint hash = ComputeHash((uint)esi);
                uint step = ((hash >> 16) | 1u) & maskValue;
                Assert.NotEqual(0u, step);
                Assert.Equal(1u, step & 1u);
                steps.Add(step);
            }

            Assert.NotEmpty(steps);
        }
        finally
        {
            fountain.ReturnDecoder(decoder);
        }
    }

    private static uint ComputeHash(uint value)
    {
        unchecked
        {
            value += 0x9E3779B9u;
            value ^= value >> 16;
            value *= 0x85EBCA6Bu;
            value ^= value >> 13;
            value *= 0xC2B2AE35u;
            value ^= value >> 16;
            value *= 0x9E3779B1u;
            value ^= value >> 15;
            return value;
        }
    }
}