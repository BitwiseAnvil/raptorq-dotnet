namespace RaptorQ.Tests;

/// <summary>RFC 6330 sections 3.2, 3.3, 4.3 and 4.4.1.2.</summary>
public sealed class ObjectTransmissionInformationTests
{
    [Fact]
    public void EncodedFormFollowsFigures2And3()
    {
        var information = new ObjectTransmissionInformation(transferLength: 10_000_000, symbolSize: 1284, sourceBlockCount: 3, subBlockCount: 258, symbolAlignment: 4);

        byte[] expected =
        {
            0x00, 0x00, 0x98, 0x96, 0x80, // F = 10,000,000 in 40 bits
            0x00,                         // reserved
            0x05, 0x04,                   // T = 1284
            0x03,                         // Z = 3
            0x01, 0x02,                   // N = 258
            0x04,                         // Al = 4
        };

        Assert.Equal(expected, information.ToArray());
        Assert.Equal(information, ObjectTransmissionInformation.Parse(expected));
        Assert.Equal(12, ObjectTransmissionInformation.EncodedLength);
    }

    [Fact]
    public void TheLargestObjectRoundTrips()
    {
        // 942574504275 = 56403 symbols per block * 255 blocks * 65535 octets per symbol.
        var information = new ObjectTransmissionInformation(ObjectTransmissionInformation.MaxTransferLength, 65535, 255);

        Assert.Equal(56403L * 255 * 65535, information.TransferLength);
        Assert.Equal(information, ObjectTransmissionInformation.Parse(information.ToArray()));
    }

    [Fact]
    public void ValuesOutsideTheRfcRangesAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectTransmissionInformation(-1, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectTransmissionInformation(ObjectTransmissionInformation.MaxTransferLength + 1, 65535, 255));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectTransmissionInformation(100, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectTransmissionInformation(100, 65536));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectTransmissionInformation(100, 64, sourceBlockCount: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectTransmissionInformation(100, 64, sourceBlockCount: 256));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectTransmissionInformation(100, 64, subBlockCount: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectTransmissionInformation(100, 64, symbolAlignment: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectTransmissionInformation(100, 64, symbolAlignment: 256));

        // T must be a multiple of Al (section 4.2).
        Assert.Throws<ArgumentException>(() => new ObjectTransmissionInformation(100, 62, symbolAlignment: 4));

        // A sub-symbol is at least Al octets, so there are at most T / Al sub-blocks.
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectTransmissionInformation(100, 64, subBlockCount: 17, symbolAlignment: 4));

        // ceil(ceil(F/T)/Z) must not exceed K'_max (section 4.4.1.2).
        Assert.Throws<ArgumentException>(() => new ObjectTransmissionInformation(56404L * 64, 64, sourceBlockCount: 1));
        _ = new ObjectTransmissionInformation(56404L * 64, 64, sourceBlockCount: 2);
        _ = new ObjectTransmissionInformation(56403L * 64, 64, sourceBlockCount: 1);
    }

    [Fact]
    public void ParseRejectsInvalidOctets()
    {
        byte[] valid = new ObjectTransmissionInformation(1000, 64, 1, 1, 4).ToArray();
        Assert.True(ObjectTransmissionInformation.TryParse(valid, out _));

        Assert.False(ObjectTransmissionInformation.TryParse(valid.AsSpan(0, 11), out _));
        Assert.Throws<FormatException>(() => ObjectTransmissionInformation.Parse(valid.AsSpan(0, 11)));

        byte[] zeroSymbolSize = (byte[])valid.Clone();
        zeroSymbolSize[6] = 0;
        zeroSymbolSize[7] = 0;
        Assert.False(ObjectTransmissionInformation.TryParse(zeroSymbolSize, out _));

        byte[] zeroBlocks = (byte[])valid.Clone();
        zeroBlocks[8] = 0;
        Assert.False(ObjectTransmissionInformation.TryParse(zeroBlocks, out _));
    }

    // The derivation of section 4.3 worked by hand for T = 64, Al = 4, SS = 2 and WS = 1024.
    // N_max = floor(64 / (2 * 4)) = 8, and KL(n) is the largest K' in Table 2 with
    // K' <= 1024 / (4 * ceil(16 / n)):
    //
    //   n      1   2   3   4   5   6   7    8
    //   limit  16  32  42  64  64  85  85   128
    //   KL(n)  12  32  42  62  62  84  84   127
    //
    // Z = ceil(Kt / KL(8)), and N is the smallest n with ceil(Kt / Z) <= KL(n).
    [Theory]
    [InlineData(12, 1, 1)]
    [InlineData(13, 1, 2)]
    [InlineData(30, 1, 2)]
    [InlineData(33, 1, 3)]
    [InlineData(62, 1, 4)]
    [InlineData(63, 1, 6)]
    [InlineData(100, 1, 8)]
    [InlineData(127, 1, 8)]
    [InlineData(128, 2, 6)]
    [InlineData(250, 2, 8)]
    [InlineData(300, 3, 8)]
    public void DeriveFollowsSection43(int totalSymbols, int expectedBlocks, int expectedSubBlocks)
    {
        var information = ObjectTransmissionInformation.Derive(transferLength: totalSymbols * 64L, maxPayloadSize: 64, workingMemory: 1024, symbolAlignment: 4, subSymbolSizeFactor: 2);

        Assert.Equal(64, information.SymbolSize);
        Assert.Equal(4, information.SymbolAlignment);
        Assert.Equal(expectedBlocks, information.SourceBlockCount);
        Assert.Equal(expectedSubBlocks, information.SubBlockCount);
    }

    [Fact]
    public void DeriveRejectsInputsWithoutASolution()
    {
        // With T = 64, Al = 4 and SS = 8 there are at most 2 sub-blocks, with sub-symbols of 32
        // octets. 300 octets of working memory hold 9 of them, and the smallest block has K' = 10.
        Assert.Throws<ArgumentException>(() => ObjectTransmissionInformation.Derive(1000, 64, workingMemory: 300));

        // 640 octets hold blocks of K' = 20, so 5120 symbols would need 256 blocks.
        Assert.Throws<ArgumentException>(() => ObjectTransmissionInformation.Derive(64L * 5120, 64, workingMemory: 640));
        _ = ObjectTransmissionInformation.Derive(64L * 5100, 64, workingMemory: 640);

        Assert.Throws<ArgumentException>(() => ObjectTransmissionInformation.Derive(1000, 62, workingMemory: 1 << 20, symbolAlignment: 4));

        // A sub-symbol bound larger than the symbol leaves one sub-block, whatever its size.
        Assert.Equal(1, ObjectTransmissionInformation.Derive(1000, 1024, 1 << 20, 4, 1 << 30).SubBlockCount);
        Assert.Equal(1, ObjectTransmissionInformation.Derive(1000, 1024, 1 << 20, 4, int.MaxValue).SubBlockCount);

        // Too large for the symbol size: more than 255 blocks of 56,403 symbols.
        var tooLarge = Assert.Throws<ArgumentException>(() => ObjectTransmissionInformation.Create(20_000_000, 1));
        Assert.Equal("symbolSize", tooLarge.ParamName);
    }

    [Theory]
    [InlineData(1, 1280, 1, 4)]
    [InlineData(4_194_304, 1280, 1, 4)]
    [InlineData(56403L * 1280, 1280, 1, 4)]
    [InlineData((56403L * 1280) + 1, 1280, 2, 4)]
    [InlineData(1000, 1282, 1, 2)]
    [InlineData(1000, 1281, 1, 1)]
    [InlineData(0, 64, 1, 4)]
    public void CreateUsesTheFewestBlocksAndNoSubBlocks(long transferLength, int symbolSize, int expectedBlocks, int expectedAlignment)
    {
        var information = ObjectTransmissionInformation.Create(transferLength, symbolSize);

        Assert.Equal(transferLength, information.TransferLength);
        Assert.Equal(symbolSize, information.SymbolSize);
        Assert.Equal(expectedBlocks, information.SourceBlockCount);
        Assert.Equal(1, information.SubBlockCount);
        Assert.Equal(expectedAlignment, information.SymbolAlignment);
    }

    [Fact]
    public void PayloadIdEncodedFormFollowsFigure1()
    {
        var id = new PayloadId(sourceBlockNumber: 0xAB, encodingSymbolId: 0x123456);

        byte[] encoded = new byte[PayloadId.EncodedLength];
        id.WriteTo(encoded);

        Assert.Equal(new byte[] { 0xAB, 0x12, 0x34, 0x56 }, encoded);
        Assert.Equal(id, PayloadId.Parse(encoded));
        Assert.Equal(0xAB, id.SourceBlockNumber);
        Assert.Equal(0x123456, id.EncodingSymbolId);

        var last = new PayloadId(255, PayloadId.MaxEncodingSymbolId);
        last.WriteTo(encoded);
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, encoded);
        Assert.Equal(last, PayloadId.Parse(encoded));

        Assert.Throws<ArgumentOutOfRangeException>(() => new PayloadId(256, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PayloadId(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PayloadId(0, PayloadId.MaxEncodingSymbolId + 1));
        Assert.Throws<ArgumentException>(() => PayloadId.Parse(new byte[3]));
    }

    // Partition[I, J] of section 4.4.1.2: IL = ceil(I/J), IS = floor(I/J), JL = I - IS * J, JS = J - JL.
    [Fact]
    public void ObjectIsPartitionedAsInSection4412()
    {
        // Kt = 10 symbols in Z = 3 blocks: Partition[10, 3] = (4, 3, 1, 2), so one block of 4
        // symbols followed by two of 3. T/Al = 6 units in N = 4 sub-blocks: Partition[6, 4] =
        // (2, 1, 2, 2), so two sub-blocks with sub-symbols of 2 units, then two with 1 unit.
        var partition = new ObjectPartition(new ObjectTransmissionInformation(transferLength: (9 * 12) + 5, symbolSize: 12, sourceBlockCount: 3, subBlockCount: 4, symbolAlignment: 2));

        Assert.Equal(10, partition.TotalSymbols);
        Assert.Equal(new[] { 4, 3, 3 }, new[] { partition.GetSourceSymbolCount(0), partition.GetSourceSymbolCount(1), partition.GetSourceSymbolCount(2) });
        Assert.Equal(new long[] { 0, 48, 84 }, new[] { partition.GetBlockOffset(0), partition.GetBlockOffset(1), partition.GetBlockOffset(2) });

        // The last block holds 36 octets less the 7 octets of padding in the last symbol.
        Assert.Equal(new long[] { 48, 36, 29 }, new[] { partition.GetBlockLength(0), partition.GetBlockLength(1), partition.GetBlockLength(2) });

        Assert.Equal(new[] { 4, 4, 2, 2 }, new[] { partition.GetSubSymbolSize(0), partition.GetSubSymbolSize(1), partition.GetSubSymbolSize(2), partition.GetSubSymbolSize(3) });
        Assert.Equal(new[] { 0, 4, 8, 10 }, new[] { partition.GetSubSymbolOffset(0), partition.GetSubSymbolOffset(1), partition.GetSubSymbolOffset(2), partition.GetSubSymbolOffset(3) });
    }

    [Fact]
    public void BlocksAndSubSymbolsAlwaysCoverTheObjectAndTheSymbol()
    {
        var random = new Random(11);
        for (int trial = 0; trial < 2000; trial++)
        {
            int alignment = random.Next(1, 9);
            int symbolSize = alignment * random.Next(1, 200);
            int blocks = random.Next(1, 256);
            int subBlocks = random.Next(1, (symbolSize / alignment) + 1);
            long length = random.NextInt64(0, (long)symbolSize * blocks * 300);
            var partition = new ObjectPartition(new ObjectTransmissionInformation(length, symbolSize, blocks, subBlocks, alignment));

            long offset = 0;
            long symbols = 0;
            for (int sbn = 0; sbn < blocks; sbn++)
            {
                Assert.Equal(offset, partition.GetBlockOffset(sbn));
                Assert.True(sbn == 0 || partition.GetSourceSymbolCount(sbn) <= partition.GetSourceSymbolCount(sbn - 1), "larger blocks come first");
                offset += (long)partition.GetSourceSymbolCount(sbn) * symbolSize;
                symbols += partition.GetSourceSymbolCount(sbn);
            }

            Assert.Equal(partition.TotalSymbols, symbols);
            Assert.Equal((length + symbolSize - 1) / symbolSize, symbols);

            int within = 0;
            for (int subBlock = 0; subBlock < subBlocks; subBlock++)
            {
                Assert.Equal(within, partition.GetSubSymbolOffset(subBlock));
                Assert.Equal(0, partition.GetSubSymbolSize(subBlock) % alignment);
                Assert.True(partition.GetSubSymbolSize(subBlock) >= alignment);
                within += partition.GetSubSymbolSize(subBlock);
            }

            Assert.Equal(symbolSize, within);
        }
    }
}
