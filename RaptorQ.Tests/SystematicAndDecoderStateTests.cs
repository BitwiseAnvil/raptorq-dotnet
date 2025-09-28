using System;
using RaptorQ;
using Xunit;

namespace RaptorQ.Tests;

public sealed class SystematicAndDecoderStateTests
{
    [Fact]
    public void SystematicPacketsMirrorSourceSymbols()
    {
        var layout = new FountainHeaderLayout(
            version: 1,
            includeObjectId: true,
            includeOtiId: true,
            includeSequence: true,
            fpiIsRfc32: true,
            otiInlineBytes: 8);

        var encoderOptions = new FountainEncoderOptions(
            packetSize: 1280,
            headerLayout: layout,
            emitOtiInBand: true,
            otiRepeatCount: 2,
            deterministicSchedule: true,
            randomSeed: 0xABCDEFUL);

        // Choose an object length that forces the last symbol to be partially filled.
        int objectBytes = (64 * 1024) + 37;
        byte[] source = new byte[objectBytes];
        FillDeterministic(source);

        var fountain = new RaptorQ_Version1();
        const uint objectId = 0x101u;

        IFountainEncoder encoder = fountain.RentEncoder(objectBytes, encoderOptions);
        try
        {
            FountainDescriptor descriptor = encoder.BeginObject(objectId, source);
            int symbolSize = descriptor.SymbolSize;
            int headerBytes = encoderOptions.PacketSize - symbolSize;
            int k = Math.Max(2, (objectBytes + symbolSize - 1) / symbolSize);

            byte[] packetBuffer = new byte[encoderOptions.PacketSize];
            for (int esi = 0; esi < k; esi++)
            {
                Span<byte> packet = packetBuffer;
                Assert.True(encoder.TryWriteNextPacket(packet, out FountainPacketInfo info));
                Assert.Equal(objectId, info.ObjectId);
                Assert.True((info.Flags & FountainHeaderFlags.Systematic) != 0, "Systematic flag must be set for source symbols.");
                Assert.Equal((uint)esi, info.Esi);

                ReadOnlySpan<byte> payload = packet.Slice(headerBytes, symbolSize);
                int sourceOffset = esi * symbolSize;
                int expectedBytes = Math.Min(symbolSize, objectBytes - sourceOffset);

                Assert.True(payload.Slice(0, expectedBytes).SequenceEqual(source.AsSpan(sourceOffset, expectedBytes)),
                    $"Payload mismatch for ESI {esi}.");

                if (expectedBytes < symbolSize)
                {
                    foreach (byte value in payload.Slice(expectedBytes))
                    {
                        Assert.Equal(0, value);
                    }
                }
            }
        }
        finally
        {
            fountain.ReturnEncoder(encoder);
        }
    }

    [Fact]
    public void DecoderReportsAllDecodeAcceptStates()
    {
        var layout = new FountainHeaderLayout(
            version: 1,
            includeObjectId: true,
            includeOtiId: true,
            includeSequence: true,
            fpiIsRfc32: true,
            otiInlineBytes: 8);

        var encoderOptions = new FountainEncoderOptions(
            packetSize: 1280,
            headerLayout: layout,
            emitOtiInBand: true,
            otiRepeatCount: 1,
            deterministicSchedule: true,
            randomSeed: 0x12345678UL);

        var decoderOptions = new FountainDecoderOptions(
            packetSize: 1280,
            headerLayout: layout,
            requireOtiOutOfBand: false);

        int objectBytes = 96 * 1024;
        byte[] source = new byte[objectBytes];
        FillDeterministic(source);

        const uint objectId = 0x222u;
        const uint wrongObjectId = 0x333u;

        var fountain = new RaptorQ_Version1();

        FountainDescriptor descriptor;
        int packetSize = encoderOptions.PacketSize;
        byte[] packets;
        int packetCount;

        IFountainEncoder encoder = fountain.RentEncoder(objectBytes, encoderOptions);
        try
        {
            descriptor = encoder.BeginObject(objectId, source);
            int symbolSize = descriptor.SymbolSize;
            int k = Math.Max(2, (objectBytes + symbolSize - 1) / symbolSize);
            packetCount = checked(k * 2);
            packets = new byte[packetCount * packetSize];

            for (int i = 0; i < packetCount; i++)
            {
                Span<byte> destination = packets.AsSpan(i * packetSize, packetSize);
                Assert.True(encoder.TryWriteNextPacket(destination, out _));
            }
        }
        finally
        {
            fountain.ReturnEncoder(encoder);
        }

        byte[] wrongPacket = new byte[packetSize];
        IFountainEncoder wrongEncoder = fountain.RentEncoder(objectBytes, encoderOptions);
        try
        {
            wrongEncoder.BeginObject(wrongObjectId, source);
            Assert.True(wrongEncoder.TryWriteNextPacket(wrongPacket, out _));
        }
        finally
        {
            fountain.ReturnEncoder(wrongEncoder);
        }

        IFountainDecoder decoder = fountain.RentDecoder(objectBytes, decoderOptions);
        try
        {
            decoder.BeginObject(objectId, descriptor);

            ReadOnlySpan<byte> firstPacket = new ReadOnlySpan<byte>(packets, 0, packetSize);
            DecodeAccept firstAccept = decoder.Ingest(firstPacket, out _);
            Assert.Equal(DecodeAccept.Accepted, firstAccept);

            DecodeAccept duplicate = decoder.Ingest(firstPacket, out _);
            Assert.Equal(DecodeAccept.Duplicate, duplicate);

            byte[] corrupted = new byte[packetSize];
            firstPacket.CopyTo(corrupted);
            corrupted[0] ^= 0xFF; // Flip the version byte.
            DecodeAccept badHeader = decoder.Ingest(corrupted, out _);
            Assert.Equal(DecodeAccept.IgnoredBadHeader, badHeader);

            DecodeAccept wrongObject = decoder.Ingest(wrongPacket, out _);
            Assert.Equal(DecodeAccept.IgnoredWrongObject, wrongObject);

            bool completed = decoder.IsComplete;
            DecodeAccept lastAccept = duplicate;
            for (int i = 1; i < packetCount && !completed; i++)
            {
                ReadOnlySpan<byte> packet = new ReadOnlySpan<byte>(packets, i * packetSize, packetSize);
                lastAccept = decoder.Ingest(packet, out _);
                if (lastAccept == DecodeAccept.Completed)
                {
                    completed = true;
                }
            }

            DecodeProgress progress = decoder.Progress;
            Assert.True(completed, $"Decoder did not complete after ingesting {progress.UniqueSymbolsAccepted} symbols (require {progress.SymbolsRequired}).");
            Assert.Equal(DecodeAccept.Completed, lastAccept);
            Assert.True(decoder.IsComplete);
        }
        finally
        {
            fountain.ReturnDecoder(decoder);
        }
    }

    [Fact]
    public void DecoderCompletesWithAdditionalRepairs()
    {
        var layout = new FountainHeaderLayout(
            version: 1,
            includeObjectId: true,
            includeOtiId: true,
            includeSequence: true,
            fpiIsRfc32: true,
            otiInlineBytes: 8);

        var encoderOptions = new FountainEncoderOptions(
            packetSize: 1280,
            headerLayout: layout,
            emitOtiInBand: true,
            otiRepeatCount: 1,
            deterministicSchedule: true,
            randomSeed: 0xBEEFCAFEUL);

        var decoderOptions = new FountainDecoderOptions(
            packetSize: 1280,
            headerLayout: layout,
            requireOtiOutOfBand: false);

        int objectBytes = 64 * 1024;
        byte[] source = new byte[objectBytes];
        FillDeterministic(source);

        var fountain = new RaptorQ_Version1();
        const uint objectId = 0x44556677U;

        IFountainEncoder encoder = fountain.RentEncoder(objectBytes, encoderOptions);
        try
        {
            FountainDescriptor descriptor = encoder.BeginObject(objectId, source);
            int packetSize = encoderOptions.PacketSize;
            int symbolSize = descriptor.SymbolSize;
            int k = Math.Max(2, (objectBytes + symbolSize - 1) / symbolSize);
            int repairBudget = checked(k * 2);

            byte[] systematicPackets = new byte[checked(k * packetSize)];
            byte[] repairPackets = new byte[checked(repairBudget * packetSize)];

            for (int i = 0; i < k; i++)
            {
                Span<byte> destination = systematicPackets.AsSpan(i * packetSize, packetSize);
                Assert.True(encoder.TryWriteNextPacket(destination, out _));
            }

            for (int i = 0; i < repairBudget; i++)
            {
                Span<byte> destination = repairPackets.AsSpan(i * packetSize, packetSize);
                Assert.True(encoder.TryWriteNextPacket(destination, out _));
            }

            IFountainDecoder decoder = fountain.RentDecoder(objectBytes, decoderOptions);
            try
            {
                decoder.BeginObject(objectId, descriptor);

                for (int i = 0; i < k; i++)
                {
                    ReadOnlySpan<byte> packet = new ReadOnlySpan<byte>(systematicPackets, i * packetSize, packetSize);
                    DecodeAccept accept = decoder.Ingest(packet, out _);
                    Assert.True(accept == DecodeAccept.Accepted || accept == DecodeAccept.Completed);
                }

                bool completed = decoder.IsComplete;
                DecodeAccept lastAccept = DecodeAccept.Accepted;
                int repairsConsumed = 0;

                for (int i = 0; i < repairBudget && !completed; i++)
                {
                    ReadOnlySpan<byte> packet = new ReadOnlySpan<byte>(repairPackets, i * packetSize, packetSize);
                    lastAccept = decoder.Ingest(packet, out _);
                    repairsConsumed = i + 1;
                    if (lastAccept == DecodeAccept.Completed)
                    {
                        completed = true;
                    }
                }

                Assert.True(completed, $"Decoder did not complete after {repairsConsumed} repair packets.");
                Assert.Equal(DecodeAccept.Completed, lastAccept);

                ReadOnlySpan<byte> recovered = decoder.GetObjectSpan();
                int objectLength = checked((int)descriptor.ObjectLength);
                Assert.True(recovered.Length >= objectLength);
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
            buffer[i] = unchecked((byte)(i * 1664525 + 1013904223));
        }
    }
}


