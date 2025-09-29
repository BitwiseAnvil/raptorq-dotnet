using RaptorQ;

namespace RaptorQ.Tests;

public sealed class FountainOptionsTests
{
    [Fact]
    public void RentEncoder_UsesOptionsAsPoolKey()
    {
        var fountain = new RaptorQ_Version1();
        var layout = new FountainHeaderLayout(
            version: 1,
            includeObjectId: true,
            includeOtiId: true,
            includeSequence: true,
            fpiIsRfc32: true,
            otiInlineBytes: 8);

        const int maxObjectBytes = 4096;
        const int packetSize = 512;

        var optionsA = TestOptions.CreateEncoder(
            maxObjectBytes,
            packetSize,
            layout,
            randomSeed: 0x1111UL);

        var optionsB = TestOptions.CreateEncoder(
            maxObjectBytes,
            packetSize,
            layout,
            randomSeed: 0x2222UL);

        var encoderA1 = Assert.IsType<RaptorQ_Version1.FountainEncoderV1>(fountain.RentEncoder(in optionsA));
        Assert.Equal(optionsA, encoderA1.Options);
        Assert.Equal(maxObjectBytes, encoderA1.Options.MaxObjectBytes);

        fountain.ReturnEncoder(encoderA1);

        var encoderA2 = Assert.IsType<RaptorQ_Version1.FountainEncoderV1>(fountain.RentEncoder(in optionsA));
        Assert.Same(encoderA1, encoderA2);
        fountain.ReturnEncoder(encoderA2);

        var encoderB = Assert.IsType<RaptorQ_Version1.FountainEncoderV1>(fountain.RentEncoder(in optionsB));
        Assert.Equal(optionsB, encoderB.Options);
        Assert.NotSame(encoderA1, encoderB);

        fountain.ReturnEncoder(encoderB);

        var encoderA3 = Assert.IsType<RaptorQ_Version1.FountainEncoderV1>(fountain.RentEncoder(in optionsA));
        Assert.Same(encoderA1, encoderA3);
        fountain.ReturnEncoder(encoderA3);
    }

    [Fact]
    public void RentDecoder_UsesOptionsAsPoolKey()
    {
        var fountain = new RaptorQ_Version1();
        var layout = new FountainHeaderLayout(
            version: 1,
            includeObjectId: true,
            includeOtiId: true,
            includeSequence: true,
            fpiIsRfc32: true,
            otiInlineBytes: 8);

        const int maxObjectBytes = 4096;
        const int packetSize = 512;

        var optionsA = TestOptions.CreateDecoder(
            maxObjectBytes,
            packetSize,
            layout,
            requireOtiOutOfBand: false);

        var optionsB = TestOptions.CreateDecoder(
            maxObjectBytes,
            packetSize,
            layout,
            requireOtiOutOfBand: true);

        var decoderA1 = Assert.IsType<RaptorQ_Version1.FountainDecoderV1>(fountain.RentDecoder(in optionsA));
        Assert.Equal(optionsA, decoderA1.Options);
        Assert.Equal(maxObjectBytes, decoderA1.Options.MaxObjectBytes);
        decoderA1.Reset();
        fountain.ReturnDecoder(decoderA1);

        var decoderA2 = Assert.IsType<RaptorQ_Version1.FountainDecoderV1>(fountain.RentDecoder(in optionsA));
        Assert.Same(decoderA1, decoderA2);
        decoderA2.Reset();
        fountain.ReturnDecoder(decoderA2);

        var decoderB = Assert.IsType<RaptorQ_Version1.FountainDecoderV1>(fountain.RentDecoder(in optionsB));
        Assert.Equal(optionsB, decoderB.Options);
        Assert.NotSame(decoderA1, decoderB);
        decoderB.Reset();
        fountain.ReturnDecoder(decoderB);

        var decoderA3 = Assert.IsType<RaptorQ_Version1.FountainDecoderV1>(fountain.RentDecoder(in optionsA));
        Assert.Same(decoderA1, decoderA3);
        decoderA3.Reset();
        fountain.ReturnDecoder(decoderA3);
    }
}
