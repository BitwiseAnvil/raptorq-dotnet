namespace RaptorQ.Tests;

public sealed class EncodeDecodePropertyTests
{
    [Theory]
    [InlineData(64 * 1024, 1280)]
    [InlineData(128 * 1024, 1280)]
    [InlineData(256 * 1024, 1280)]
    public void DecoderCompletesAndMatchesSource(int objectBytes, int packetSize)
    {
        var layout = new FountainHeaderLayout(
            version: 1,
            includeObjectId: true,
            includeOtiId: true,
            includeSequence: true,
            fpiIsRfc32: true,
            otiInlineBytes: 8);

        var encoderOptions = TestOptions.CreateEncoder(
            maxObjectBytes: objectBytes,
            packetSize: packetSize,
            layout,
            emitOtiInBand: true,
            otiRepeatCount: 1,
            deterministicSchedule: true,
            randomSeed: 0x1234UL);

        var decoderOptions = TestOptions.CreateDecoder(
            maxObjectBytes: objectBytes,
            packetSize: packetSize,
            layout,
            requireOtiOutOfBand: false);

        var fountain = new RaptorQ_Version1();

        byte[] source = new byte[objectBytes];
        FillDeterministic(source);

        var encoder = fountain.RentEncoder(in encoderOptions);
        try
        {
            var descriptor = encoder.BeginObject(objectId: 42u, source);
            int symbolSize = descriptor.SymbolSize;
            int systematicSymbols = Math.Max(2, (objectBytes + symbolSize - 1) / symbolSize);
            int packetCount = checked(systematicSymbols * 2);
            int packetSizeBytes = packetCount * packetSize;
            byte[] packets = new byte[packetSizeBytes];

            for (int i = 0; i < packetCount; i++)
            {
                Span<byte> destination = packets.AsSpan(i * packetSize, packetSize);
                Assert.True(encoder.TryWriteNextPacket(destination, out _));
            }

            var decoder = fountain.RentDecoder(in decoderOptions);
            try
            {
                decoder.BeginObject(42u, in descriptor);

                bool completed = false;
                for (int i = 0; i < packetCount; i++)
                {
                    ReadOnlySpan<byte> packet = new ReadOnlySpan<byte>(packets, i * packetSize, packetSize);
                    DecodeAccept accept = decoder.Ingest(packet, out _);
                    if (accept == DecodeAccept.Completed)
                    {
                        completed = true;
                        break;
                    }
                }

                DecodeProgress progress = decoder.Progress;
                Assert.True(decoder.IsComplete, $"Decoder should report completion after ingesting systematic and repair packets (progress={progress.UniqueSymbolsAccepted}/{progress.SymbolsRequired}).");
                Assert.True(completed, $"Decoder should emit DecodeAccept.Completed once completion criteria is satisfied (progress={decoder.Progress.UniqueSymbolsAccepted}/{decoder.Progress.SymbolsRequired}).");

                ReadOnlySpan<byte> recovered = decoder.GetObjectSpan();
                ReadOnlySpan<byte> expected = source.AsSpan(0, (int)descriptor.ObjectLength);
                Assert.True(expected.SequenceEqual(recovered.Slice(0, expected.Length)), "Recovered payload mismatch.");
            }
            finally
            {
                fountain.ReturnDecoder(decoder);
            }
        }
        finally
        {
            fountain.ReturnEncoder(encoder);
        }
    }

    [Theory]
    [InlineData(48 * 1024, 1152, 0x1A2B3C4D, 5, 6)]
    [InlineData(96 * 1024, 1280, 0x5EEDFACE, 9, 8)]
    [InlineData(256 * 1024, 1408, 0x0C0FFEE1, 12, 10)]
    public void DecoderRecoversAfterRandomLossAndShuffle(int objectBytes, int packetSize, int seed, int systematicDrops, int extraRepairBudget)
    {
        var layout = new FountainHeaderLayout(
            version: 1,
            includeObjectId: true,
            includeOtiId: true,
            includeSequence: true,
            fpiIsRfc32: true,
            otiInlineBytes: 8);

        var encoderOptions = TestOptions.CreateEncoder(
            maxObjectBytes: objectBytes,
            packetSize: packetSize,
            layout,
            emitOtiInBand: true,
            otiRepeatCount: 1,
            deterministicSchedule: true,
            randomSeed: 0x543210UL);

        var decoderOptions = TestOptions.CreateDecoder(
            maxObjectBytes: objectBytes,
            packetSize: packetSize,
            layout,
            requireOtiOutOfBand: false);

        byte[] source = new byte[objectBytes];
        FillDeterministic(source);

        var fountain = new RaptorQ_Version1();
        const uint ObjectId = 0xF00DBAA1u;

        IFountainEncoder encoder = fountain.RentEncoder(in encoderOptions);
        try
        {
            FountainDescriptor descriptor = encoder.BeginObject(ObjectId, source);
            int symbolSize = descriptor.SymbolSize;
            int k = Math.Max(2, (objectBytes + symbolSize - 1) / symbolSize);
            int repairsToGenerate = Math.Max(systematicDrops + extraRepairBudget, systematicDrops + 4);
            int totalPackets = checked(k + repairsToGenerate);

            byte[] packets = new byte[checked(totalPackets * packetSize)];
            for (int i = 0; i < totalPackets; i++)
            {
                Span<byte> destination = packets.AsSpan(i * packetSize, packetSize);
                Assert.True(encoder.TryWriteNextPacket(destination, out _));
            }

            var random = new Random(seed);
            Span<int> order = stackalloc int[totalPackets];
            for (int i = 0; i < totalPackets; i++)
            {
                order[i] = i;
            }

            // Remove a deterministic number of systematic packets to simulate loss.
            var systematicIndices = new List<int>(capacity: k);
            for (int i = 0; i < k; i++)
            {
                systematicIndices.Add(i);
            }

            int dropsToApply = Math.Min(systematicDrops, systematicIndices.Count);
            for (int i = 0; i < dropsToApply; i++)
            {
                int choice = random.Next(systematicIndices.Count);
                int removeIndex = systematicIndices[choice];
                order[removeIndex] = -1;
                systematicIndices.RemoveAt(choice);
            }

            int compactCount = 0;
            for (int i = 0; i < totalPackets; i++)
            {
                if (order[i] >= 0)
                {
                    order[compactCount++] = order[i];
                }
            }

            // Fisher-Yates shuffle of the surviving packets.
            for (int i = compactCount - 1; i > 0; i--)
            {
                int swapIndex = random.Next(i + 1);
                (order[i], order[swapIndex]) = (order[swapIndex], order[i]);
            }

            IFountainDecoder decoder = fountain.RentDecoder(in decoderOptions);
            try
            {
                decoder.BeginObject(ObjectId, descriptor);

                DecodeAccept lastAccept = DecodeAccept.Accepted;
                bool sawCompleted = false;
                for (int i = 0; i < compactCount; i++)
                {
                    ReadOnlySpan<byte> packet = new ReadOnlySpan<byte>(packets, order[i] * packetSize, packetSize);
                    lastAccept = decoder.Ingest(packet, out _);
                    if (lastAccept == DecodeAccept.Completed)
                    {
                        sawCompleted = true;
                        break;
                    }
                }

                Assert.True(decoder.IsComplete && sawCompleted, "Decoder failed to complete after randomized loss+shuffle ingest.");
                Assert.Equal(DecodeAccept.Completed, lastAccept);

                ReadOnlySpan<byte> recovered = decoder.GetObjectSpan();
                int objectLength = checked((int)descriptor.ObjectLength);
                Assert.True(recovered.Slice(0, objectLength).SequenceEqual(source.AsSpan(0, objectLength)));
            }
            finally
            {
                fountain.ReturnDecoder(decoder);
            }
        }
        finally
        {
            fountain.ReturnEncoder(encoder);
        }
    }

    private static void FillDeterministic(Span<byte> buffer)
    {
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] = unchecked((byte)(i * 1315423911 + 0x5A));
        }
    }
}


