using System.Buffers.Binary;
using System.Collections.Generic;

namespace RaptorQ.Tests;

public sealed class DecoderFuzzTests
{
    [Theory]
    [InlineData(0x13579BDF, 8192 + 3)]
    [InlineData(0x2468ACE0, (64 * 1024) + 7)]
    [InlineData(0x6B8B4567, (256 * 1024) + 11)]
    public void DecoderHandlesMalformedHeadersWithoutCrashing(int seed, int objectBytes)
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
            packetSize: 1280,
            layout,
            emitOtiInBand: true,
            otiRepeatCount: 1,
            deterministicSchedule: true,
            randomSeed: 0xACE11111UL);

        var decoderOptions = TestOptions.CreateDecoder(
            maxObjectBytes: objectBytes,
            packetSize: 1280,
            layout,
            requireOtiOutOfBand: false);

        const uint ObjectId = 0xAABBCCDDu;
        byte[] source = new byte[objectBytes];
        FillDeterministic(source);

        var fountain = new RaptorQ_Version1();

        IFountainEncoder encoder = fountain.RentEncoder(in encoderOptions);
        FountainDescriptor descriptor;
        int symbolSize;
        int packetCount;
        byte[] packets;

        try
        {
            descriptor = encoder.BeginObject(ObjectId, source);
            symbolSize = descriptor.SymbolSize;
            int k = Math.Max(2, (objectBytes + symbolSize - 1) / symbolSize);
            int repairs = Math.Max(8, k / 2);
            packetCount = checked(k + repairs);

            packets = new byte[checked(packetCount * encoderOptions.PacketSize)];
            for (int i = 0; i < packetCount; i++)
            {
                Span<byte> destination = packets.AsSpan(i * encoderOptions.PacketSize, encoderOptions.PacketSize);
                Assert.True(encoder.TryWriteNextPacket(destination, out _));
            }
        }
        finally
        {
            fountain.ReturnEncoder(encoder);
        }

        IFountainDecoder decoder = fountain.RentDecoder(in decoderOptions);
        try
        {
            decoder.BeginObject(ObjectId, descriptor);

            var random = new Random(seed);
            var acceptedIndices = new List<int>(capacity: packetCount);
            var statesObserved = new HashSet<DecodeAccept>();
            bool sawCompleted = false;
            int nextFreshIndex = 0;
            int objectIdOffset = 2; // version + flags occupy the first two bytes
            byte[] scratch = new byte[encoderOptions.PacketSize];

            // Prime decoder with an initial valid packet to unlock Duplicate checks.
            SendFreshPacket();

            // Deterministic coverage of each expected failure mode before fuzzing.
            ExpectWrongObject(acceptedIndices[0]);
            ExpectBadHeader(acceptedIndices[0]);

            const int FuzzIterations = 128;

            for (int iteration = 0; iteration < FuzzIterations; iteration++)
            {
                int action = random.Next(4);

                if (action == 0 && nextFreshIndex >= packetCount)
                {
                    action = random.Next(1, 4);
                }

                if (action == 1 && acceptedIndices.Count == 0)
                {
                    action = nextFreshIndex < packetCount ? 0 : random.Next(2, 4);
                }

                switch (action)
                {
                    case 0:
                        SendFreshPacket();
                        break;
                    case 1:
                        ExpectDuplicate(acceptedIndices[random.Next(acceptedIndices.Count)]);
                        break;
                    case 2:
                        ExpectWrongObject(random.Next(nextFreshIndex));
                        break;
                    case 3:
                        ExpectBadHeader(random.Next(nextFreshIndex));
                        break;
                }
            }

            // Drain any remaining fresh packets to ensure completion when possible.
            while (!decoder.IsComplete && nextFreshIndex < packetCount)
            {
                SendFreshPacket();
            }

            if (decoder.IsComplete)
            {
                sawCompleted = true;
                ReadOnlySpan<byte> recovered = decoder.GetObjectSpan();
                int objectLength = checked((int)descriptor.ObjectLength);
                Assert.True(recovered.Slice(0, objectLength).SequenceEqual(source.AsSpan(0, objectLength)));
            }

            bool expectsDuplicate = descriptor.ObjectLength > descriptor.SymbolSize;

            Assert.Contains(DecodeAccept.Accepted, statesObserved);
            Assert.Contains(DecodeAccept.IgnoredWrongObject, statesObserved);
            Assert.Contains(DecodeAccept.IgnoredBadHeader, statesObserved);
            if (expectsDuplicate)
            {
                Assert.Contains(DecodeAccept.Duplicate, statesObserved);
            }
            else
            {
                Assert.Contains(DecodeAccept.Completed, statesObserved);
            }
            Assert.True(sawCompleted, "Decoder did not reach a completed state during fuzz sequence.");

            void SendFreshPacket()
            {
                if (nextFreshIndex >= packetCount)
                {
                    return;
                }

                ReadOnlySpan<byte> packet = new ReadOnlySpan<byte>(packets, nextFreshIndex * encoderOptions.PacketSize, encoderOptions.PacketSize);
                DecodeAccept accept = decoder.Ingest(packet, out _);
                Assert.True(accept == DecodeAccept.Accepted || accept == DecodeAccept.Completed);
                statesObserved.Add(accept);
                if (accept == DecodeAccept.Completed)
                {
                    sawCompleted = true;
                }
                else if (!statesObserved.Contains(DecodeAccept.Duplicate))
                {
                    DecodeAccept duplicate = decoder.Ingest(packet, out _);
                    if (duplicate == DecodeAccept.Duplicate)
                    {
                        statesObserved.Add(duplicate);
                    }
                    else
                    {
                        Assert.Equal(DecodeAccept.Completed, duplicate);
                        sawCompleted = true;
                        statesObserved.Add(duplicate);
                    }
                }

                acceptedIndices.Add(nextFreshIndex);
                nextFreshIndex++;
            }

            void ExpectDuplicate(int baseIndex)
            {
                ReadOnlySpan<byte> packet = new ReadOnlySpan<byte>(packets, baseIndex * encoderOptions.PacketSize, encoderOptions.PacketSize);
                DecodeAccept accept = decoder.Ingest(packet, out _);
                if (accept == DecodeAccept.Duplicate)
                {
                    statesObserved.Add(accept);
                }
                else
                {
                    Assert.Equal(DecodeAccept.Completed, accept);
                    statesObserved.Add(accept);
                    sawCompleted = true;
                }
            }

            void ExpectWrongObject(int baseIndex)
            {
                ReadOnlySpan<byte> packet = new ReadOnlySpan<byte>(packets, baseIndex * encoderOptions.PacketSize, encoderOptions.PacketSize);
                Span<byte> scratchSpan = scratch.AsSpan();
                packet.CopyTo(scratchSpan);
                BinaryPrimitives.WriteUInt32BigEndian(scratchSpan.Slice(objectIdOffset, 4), 0xDEADBEEFu);
                DecodeAccept accept = decoder.Ingest(scratchSpan, out _);
                Assert.Equal(DecodeAccept.IgnoredWrongObject, accept);
                statesObserved.Add(accept);
            }

            void ExpectBadHeader(int baseIndex)
            {
                ReadOnlySpan<byte> packet = new ReadOnlySpan<byte>(packets, baseIndex * encoderOptions.PacketSize, encoderOptions.PacketSize);
                Span<byte> scratchSpan = scratch.AsSpan();
                packet.CopyTo(scratchSpan);
                scratchSpan[0] = (byte)(layout.Version + 1);
                DecodeAccept accept = decoder.Ingest(scratchSpan, out _);
                Assert.Equal(DecodeAccept.IgnoredBadHeader, accept);
                statesObserved.Add(accept);
            }
        }
        finally
        {
            fountain.ReturnDecoder(decoder);
        }
    }

    private static void FillDeterministic(Span<byte> buffer)
    {
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] = unchecked((byte)((i * 1664525) + 1013904223));
        }
    }
}

