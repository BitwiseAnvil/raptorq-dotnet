using System;
using System.Reflection;
using RaptorQ;
using Xunit;

namespace RaptorQ.Tests;

public sealed class DecoderDedupSetTests
{
    private static FountainHeaderLayout CreateLayout() => new(
        version: 1,
        includeObjectId: true,
        includeOtiId: true,
        includeSequence: true,
        fpiIsRfc32: true,
        otiInlineBytes: 8);

    private static FountainDecoderOptions CreateDecoderOptions(FountainHeaderLayout layout) => new(
        packetSize: 1280,
        headerLayout: layout,
        requireOtiOutOfBand: false);

    [Fact]
    public void DedupSetIsPowerOfTwoAndAtLeastTwiceKPrime()
    {
        var layout = CreateLayout();
        var decoderOptions = CreateDecoderOptions(layout);
        int maxObjectBytes = 512 * 1024;

        var fountain = new RaptorQ_Version1();
        var decoder = (RaptorQ_Version1.FountainDecoderV1)fountain.RentDecoder(maxObjectBytes, decoderOptions);
        try
        {
            int symbolSize = decoderOptions.PacketSize - layout.FixedHeaderBytes;
            int kMax = Math.Max(2, (maxObjectBytes + symbolSize - 1) / symbolSize);
            var parameters = RaptorQ_Version1.CreateParameterSet(kMax);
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
        var decoderOptions = CreateDecoderOptions(layout);
        int maxObjectBytes = 512 * 1024;

        var fountain = new RaptorQ_Version1();
        var decoder = (RaptorQ_Version1.FountainDecoderV1)fountain.RentDecoder(maxObjectBytes, decoderOptions);
        try
        {
            int symbolSize = decoderOptions.PacketSize - layout.FixedHeaderBytes;
            int kMax = Math.Max(2, (maxObjectBytes + symbolSize - 1) / symbolSize);
            var parameters = RaptorQ_Version1.CreateParameterSet(kMax);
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
}
