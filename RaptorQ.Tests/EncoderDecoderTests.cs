namespace RaptorQ.Tests;

/// <summary>Whole objects through the public encoder and decoder.</summary>
public sealed class EncoderDecoderTests
{
    [Theory]
    // length, T, Z, N, Al
    [InlineData(1, 4, 1, 1, 1)]                 // a single octet: K = 1
    [InlineData(64, 64, 1, 1, 4)]               // exactly one symbol
    [InlineData(1000, 64, 1, 1, 4)]             // last symbol padded
    [InlineData(100_000, 64, 3, 1, 4)]          // several source blocks
    [InlineData(100_001, 64, 7, 1, 4)]          // blocks of two different sizes, padded
    [InlineData(100_000, 64, 1, 4, 4)]          // sub-blocks
    [InlineData(99_999, 60, 5, 7, 2)]           // blocks and sub-blocks of two different sizes each
    [InlineData(50_000, 30, 2, 30, 1)]          // one octet per sub-symbol
    [InlineData(200_000, 65535, 1, 1, 1)]       // the largest symbol size
    [InlineData(300, 4, 255, 1, 1)]             // the largest number of blocks
    public void ObjectSurvivesALossyChannel(int length, int symbolSize, int blocks, int subBlocks, int alignment)
    {
        byte[] data = TestData.Random(length, length);
        var information = new ObjectTransmissionInformation(length, symbolSize, blocks, subBlocks, alignment);
        var encoder = new RaptorQEncoder(data, information);
        var decoder = new RaptorQDecoder(ObjectTransmissionInformation.Parse(information.ToArray()));

        int delivered = TestData.Transmit(encoder, decoder, lossRate: 0.2, seed: length);

        Assert.True(decoder.IsComplete);
        Assert.Equal(data, decoder.ToArray());

        long totalSymbols = (length + symbolSize - 1) / symbolSize;
        Assert.True(delivered <= totalSymbols + (3 * blocks), $"{delivered} symbols were needed for {totalSymbols} source symbols");
    }

    [Fact]
    public void BlocksAreEncodedIndependentlyInObjectOrder()
    {
        // 10 symbols in 3 blocks: 4, 3 and 3 symbols (section 4.4.1.2).
        const int T = 16;
        byte[] data = TestData.Random(10 * T, 5);
        var encoder = new RaptorQEncoder(data, new ObjectTransmissionInformation(data.Length, T, sourceBlockCount: 3));

        Assert.Equal(3, encoder.SourceBlockCount);
        int[] sizes = { 4, 3, 3 };
        int offset = 0;
        byte[] expected = new byte[T];
        byte[] actual = new byte[T];

        for (int sbn = 0; sbn < 3; sbn++)
        {
            Assert.Equal(sizes[sbn], encoder.GetSourceSymbolCount(sbn));

            // Each block must equal a single-block object made of that block's octets alone.
            byte[] slice = data.AsSpan(offset, sizes[sbn] * T).ToArray();
            var alone = new RaptorQEncoder(slice, new ObjectTransmissionInformation(slice.Length, T));
            for (int esi = 0; esi < sizes[sbn] + 20; esi++)
            {
                alone.WriteSymbol(0, esi, expected);
                encoder.WriteSymbol(sbn, esi, actual);
                Assert.Equal(expected, actual);
            }

            offset += sizes[sbn] * T;
        }
    }

    [Fact]
    public void SubBlocksInterleaveSubSymbolsAsInSection4412()
    {
        // T = 12, Al = 2, N = 4: sub-symbols of 4, 4, 2 and 2 octets. 57 octets make K = 5 symbols
        // with 3 octets of padding. The block, padded, is the 4 sub-blocks one after another; sub-
        // block s holds its K sub-symbols in order. Symbol m is the m-th sub-symbol of each.
        const int T = 12;
        const int K = 5;
        int[] sizes = { 4, 4, 2, 2 };
        byte[] data = TestData.Random(57, 9);
        byte[] padded = new byte[K * T];
        data.CopyTo(padded, 0);

        byte[] symbols = new byte[K * T];
        int subBlockStart = 0;
        int within = 0;
        foreach (int size in sizes)
        {
            for (int m = 0; m < K; m++)
            {
                padded.AsSpan(subBlockStart + (m * size), size).CopyTo(symbols.AsSpan((m * T) + within));
            }

            subBlockStart += K * size;
            within += size;
        }

        var withSubBlocks = new RaptorQEncoder(data, new ObjectTransmissionInformation(data.Length, T, 1, 4, 2));
        var plain = new RaptorQEncoder(symbols, new ObjectTransmissionInformation(symbols.Length, T));

        byte[] expected = new byte[T];
        byte[] actual = new byte[T];
        for (int esi = 0; esi < K + 30; esi++)
        {
            plain.WriteSymbol(0, esi, expected);
            withSubBlocks.WriteSymbol(0, esi, actual);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void LastSourceSymbolMayArriveWithoutItsPadding()
    {
        // 1000 octets in symbols of 64: 16 symbols, the last with 40 octets of data and 24 of padding.
        const int T = 64;
        byte[] data = TestData.Random(1000, 6);
        var information = new ObjectTransmissionInformation(data.Length, T);

        var decoder = new RaptorQDecoder(information);
        for (int esi = 0; esi < 15; esi++)
        {
            decoder.AddSymbol(0, esi, data.AsSpan(esi * T, T));
        }

        Assert.Throws<ArgumentException>(() => decoder.AddSymbol(0, 15, data.AsSpan(960, 39)));
        Assert.Throws<ArgumentException>(() => decoder.AddSymbol(0, 14, data.AsSpan(896, 40)));
        Assert.False(decoder.IsComplete);

        Assert.True(decoder.AddSymbol(0, 15, data.AsSpan(960, 40)));
        Assert.Equal(data, decoder.ToArray());

        // The same in a packet that carries the last two source symbols.
        decoder = new RaptorQDecoder(information);
        for (int esi = 0; esi < 14; esi++)
        {
            decoder.AddSymbol(0, esi, data.AsSpan(esi * T, T));
        }

        byte[] packet = new byte[4 + T + 40];
        new PayloadId(0, 14).WriteTo(packet);
        data.AsSpan(896).CopyTo(packet.AsSpan(4));
        Assert.True(decoder.AddPacket(packet));
        Assert.Equal(data, decoder.ToArray());
    }

    [Fact]
    public void PacketsMayCarrySeveralSymbols()
    {
        const int T = 32;
        byte[] data = TestData.Random(50 * T, 7);
        var encoder = new RaptorQEncoder(data, T);
        var decoder = new RaptorQDecoder(encoder.TransmissionInformation);

        // Source packets of 4 symbols; every third one is lost. Then repair packets of 5 symbols.
        byte[] packet = new byte[4 + (5 * T)];
        for (int esi = 0; esi < 48; esi += 4)
        {
            int length = encoder.WritePacket(0, esi, 4, packet);
            Assert.Equal(4 + (4 * T), length);
            Assert.Equal(new PayloadId(0, esi), PayloadId.Parse(packet));
            if ((esi / 4) % 3 != 0)
            {
                decoder.AddPacket(packet.AsSpan(0, length));
            }
        }

        for (int esi = 50; !decoder.IsComplete; esi += 5)
        {
            int length = encoder.WritePacket(0, esi, 5, packet);
            decoder.AddPacket(packet.AsSpan(0, length));
        }

        Assert.Equal(data, decoder.ToArray());

        // A packet holds only source symbols or only repair symbols (section 4.4.2).
        Assert.Throws<ArgumentException>(() => encoder.WritePacket(0, 48, 4, packet));
        Assert.Throws<ArgumentException>(() => encoder.WritePacket(0, 0, 5, packet.AsSpan(0, 4 + (5 * T) - 1)));
    }

    [Fact]
    public void StreamEncoderProducesTheSameSymbolsAsMemoryEncoder()
    {
        byte[] data = TestData.Random(99_999, 8);
        var information = new ObjectTransmissionInformation(data.Length, 60, 5, 7, 2);
        var fromMemory = new RaptorQEncoder(data, information);

        // The object starts 100 octets into the stream and is followed by other octets.
        var stream = new MemoryStream();
        stream.Write(new byte[100]);
        stream.Write(data);
        stream.Write(new byte[50]);
        stream.Position = 100;
        var fromStream = new RaptorQEncoder(stream, information);

        byte[] expected = new byte[60];
        byte[] actual = new byte[60];
        for (int sbn = 0; sbn < 5; sbn++)
        {
            for (int esi = 0; esi < fromMemory.GetSourceSymbolCount(sbn) + 10; esi += 7)
            {
                fromMemory.WriteSymbol(sbn, esi, expected);
                fromStream.WriteSymbol(sbn, esi, actual);
                Assert.Equal(expected, actual);
            }

            fromStream.ReleaseSourceBlock(sbn);
        }

        // A released block is prepared again when it is next used.
        fromMemory.WriteSymbol(2, 3, expected);
        fromStream.WriteSymbol(2, 3, actual);
        Assert.Equal(expected, actual);

        Assert.Throws<ArgumentException>(() => new RaptorQEncoder(new MemoryStream(new byte[10]), information));
    }

    [Fact]
    public void RecoveredObjectCanBeWrittenToAStreamOrCopied()
    {
        byte[] data = TestData.Random(99_999, 10);
        var information = new ObjectTransmissionInformation(data.Length, 60, 5, 7, 2);
        var encoder = new RaptorQEncoder(data, information);
        var decoder = new RaptorQDecoder(information);

        Assert.Throws<InvalidOperationException>(() => decoder.ToArray());
        Assert.Throws<InvalidOperationException>(() => decoder.WriteTo(new MemoryStream()));
        Assert.Throws<InvalidOperationException>(() => decoder.CopyTo(new byte[data.Length]));

        TestData.Transmit(encoder, decoder, lossRate: 0.5, seed: 10);

        var stream = new MemoryStream();
        decoder.WriteTo(stream);
        Assert.Equal(data, stream.ToArray());

        byte[] copy = new byte[data.Length + 5];
        decoder.CopyTo(copy);
        Assert.Equal(data, copy[..data.Length]);
        Assert.Throws<ArgumentException>(() => decoder.CopyTo(new byte[data.Length - 1]));
    }

    [Fact]
    public void BlocksCompleteIndependently()
    {
        const int T = 16;
        byte[] data = TestData.Random(30 * T, 12);
        var encoder = new RaptorQEncoder(data, new ObjectTransmissionInformation(data.Length, T, sourceBlockCount: 3));
        var decoder = new RaptorQDecoder(encoder.TransmissionInformation);
        byte[] symbol = new byte[T];

        // Block 1 only, from repair symbols.
        for (int esi = 10; !decoder.IsSourceBlockComplete(1); esi++)
        {
            encoder.WriteSymbol(1, esi, symbol);
            Assert.False(decoder.AddSymbol(1, esi, symbol));
        }

        Assert.False(decoder.IsSourceBlockComplete(0));
        Assert.False(decoder.IsSourceBlockComplete(2));
        Assert.False(decoder.IsComplete);

        // Further symbols of a finished block change nothing.
        encoder.WriteSymbol(1, 500, symbol);
        Assert.False(decoder.AddSymbol(1, 500, symbol));

        for (int sbn = 0; sbn < 3; sbn += 2)
        {
            for (int esi = 0; esi < 10; esi++)
            {
                encoder.WriteSymbol(sbn, esi, symbol);
                decoder.AddSymbol(sbn, esi, symbol);
            }
        }

        Assert.True(decoder.IsComplete);
        Assert.Equal(data, decoder.ToArray());
    }

    [Fact]
    public void BlocksCanBeWrittenAndReleasedAsTheyComplete()
    {
        const int T = 16;
        byte[] data = TestData.Random((30 * T) - 5, 17);
        var information = new ObjectTransmissionInformation(data.Length, T, sourceBlockCount: 3);
        var encoder = new RaptorQEncoder(data, information);
        var decoder = new RaptorQDecoder(information);
        var output = new MemoryStream();
        byte[] symbol = new byte[T];

        for (int sbn = 0; sbn < 3; sbn++)
        {
            Assert.Throws<InvalidOperationException>(() => decoder.WriteSourceBlockTo(sbn, output));
            Assert.Throws<InvalidOperationException>(() => decoder.ReleaseSourceBlock(sbn));

            for (int esi = 3; !decoder.IsSourceBlockComplete(sbn); esi++)
            {
                encoder.WriteSymbol(sbn, esi, symbol);
                decoder.AddSymbol(sbn, esi, symbol);
            }

            long before = output.Length;
            decoder.WriteSourceBlockTo(sbn, output);
            Assert.Equal(decoder.GetSourceBlockLength(sbn), output.Length - before);
            decoder.ReleaseSourceBlock(sbn);

            // A released block stays complete and ignores further symbols.
            Assert.True(decoder.IsSourceBlockComplete(sbn));
            decoder.AddSymbol(sbn, 0, symbol);
            Assert.Throws<InvalidOperationException>(() => decoder.WriteSourceBlockTo(sbn, output));
        }

        Assert.True(decoder.IsComplete);
        Assert.Equal(data, output.ToArray());
        Assert.Throws<InvalidOperationException>(() => decoder.ToArray());
        Assert.Throws<InvalidOperationException>(() => decoder.WriteTo(new MemoryStream()));
    }

    [Fact]
    public void MoreBlocksThanSymbolsLeavesTheLastBlocksEmpty()
    {
        const int T = 8;
        byte[] data = TestData.Random(3 * T, 13);
        var information = new ObjectTransmissionInformation(data.Length, T, sourceBlockCount: 5);
        var encoder = new RaptorQEncoder(data, information);
        var decoder = new RaptorQDecoder(information);

        Assert.Equal(new[] { 1, 1, 1, 0, 0 }, Enumerable.Range(0, 5).Select(encoder.GetSourceSymbolCount).ToArray());
        Assert.True(decoder.IsSourceBlockComplete(4));
        Assert.Throws<InvalidOperationException>(() => encoder.WriteSymbol(4, 0, new byte[T]));

        TestData.Transmit(encoder, decoder, lossRate: 0.3, seed: 13);
        Assert.Equal(data, decoder.ToArray());
    }

    [Fact]
    public void AnEmptyObjectIsCompleteAtOnce()
    {
        var information = ObjectTransmissionInformation.Create(0, 64);
        var decoder = new RaptorQDecoder(information);

        Assert.True(decoder.IsComplete);
        Assert.Empty(decoder.ToArray());

        var encoder = new RaptorQEncoder(ReadOnlyMemory<byte>.Empty, information);
        Assert.Equal(0, encoder.GetSourceSymbolCount(0));
        Assert.Throws<InvalidOperationException>(() => encoder.WriteSymbol(0, 0, new byte[64]));
    }

    [Fact]
    public void DerivedParametersWithLittleWorkingMemoryRoundTrip()
    {
        // 16 kB of working memory for a 1 MB object forces several blocks and many sub-blocks.
        byte[] data = TestData.Random(1_000_000, 14);
        var information = ObjectTransmissionInformation.Derive(data.Length, maxPayloadSize: 1024, workingMemory: 16_000);

        Assert.True(information.SourceBlockCount > 1);
        Assert.True(information.SubBlockCount > 1);

        var encoder = new RaptorQEncoder(data, information);
        var decoder = new RaptorQDecoder(information);
        TestData.Transmit(encoder, decoder, lossRate: 0.1, seed: 14);

        Assert.Equal(data, decoder.ToArray());
    }

    [Fact]
    public void InvalidArgumentsAreRejected()
    {
        byte[] data = TestData.Random(1000, 15);
        var information = new ObjectTransmissionInformation(data.Length, 64, 2);
        var encoder = new RaptorQEncoder(data, information);
        var decoder = new RaptorQDecoder(information);
        byte[] symbol = new byte[64];

        Assert.Throws<ArgumentException>(() => new RaptorQEncoder(data, new ObjectTransmissionInformation(999, 64)));
        Assert.Throws<ArgumentException>(() => new RaptorQEncoder(data, default(ObjectTransmissionInformation)));
        Assert.Throws<ArgumentException>(() => new RaptorQDecoder(default));

        Assert.Throws<ArgumentOutOfRangeException>(() => encoder.WriteSymbol(2, 0, symbol));
        Assert.Throws<ArgumentOutOfRangeException>(() => encoder.WriteSymbol(-1, 0, symbol));
        Assert.Throws<ArgumentOutOfRangeException>(() => encoder.WriteSymbol(0, -1, symbol));
        Assert.Throws<ArgumentOutOfRangeException>(() => encoder.WriteSymbol(0, PayloadId.MaxEncodingSymbolId + 1, symbol));
        Assert.Throws<ArgumentException>(() => encoder.WriteSymbol(0, 0, new byte[63]));
        Assert.Throws<ArgumentException>(() => encoder.WritePacket(0, 0, new byte[67]));
        Assert.Throws<ArgumentOutOfRangeException>(() => encoder.GetSourceSymbolCount(2));

        Assert.Throws<ArgumentOutOfRangeException>(() => decoder.AddSymbol(2, 0, symbol));
        Assert.Throws<ArgumentOutOfRangeException>(() => decoder.AddSymbol(0, -1, symbol));
        Assert.Throws<ArgumentException>(() => decoder.AddSymbol(0, 0, new byte[65]));
        Assert.Throws<ArgumentException>(() => decoder.AddSymbol(0, 0, new byte[63]));
        Assert.Throws<ArgumentException>(() => decoder.AddPacket(new byte[4]));
        Assert.Throws<ArgumentException>(() => decoder.AddPacket(new byte[4 + 65]));

        // A packet for a source block the object does not have.
        byte[] packet = new byte[4 + 64];
        new PayloadId(2, 0).WriteTo(packet);
        Assert.Throws<ArgumentOutOfRangeException>(() => decoder.AddPacket(packet));
    }

    [Fact]
    public void EncoderIsSafeToUseFromSeveralThreads()
    {
        byte[] data = TestData.Random(400_000, 16);
        var information = new ObjectTransmissionInformation(data.Length, 100, 8, 5, 4);
        var reference = new RaptorQEncoder(data, information);
        var shared = new RaptorQEncoder(data, information);

        Parallel.For(0, 4000, i =>
        {
            int sbn = i % 8;
            int esi = (i * 7919) % 2000;
            byte[] expected = new byte[100];
            byte[] actual = new byte[100];
            lock (reference)
            {
                reference.WriteSymbol(sbn, esi, expected);
            }

            shared.WriteSymbol(sbn, esi, actual);
            Assert.Equal(expected, actual);
        });
    }
}
