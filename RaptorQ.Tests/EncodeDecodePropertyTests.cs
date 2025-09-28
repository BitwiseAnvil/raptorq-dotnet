using System;
using RaptorQ;
using Xunit;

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

        var encoderOptions = new FountainEncoderOptions(
            packetSize: packetSize,
            headerLayout: layout,
            emitOtiInBand: true,
            otiRepeatCount: 1,
            deterministicSchedule: true,
            randomSeed: 0x1234UL);

        var decoderOptions = new FountainDecoderOptions(
            packetSize: packetSize,
            headerLayout: layout,
            requireOtiOutOfBand: false);

        var fountain = new RaptorQ_Version1();

        byte[] source = new byte[objectBytes];
        FillDeterministic(source);

        var encoder = fountain.RentEncoder(objectBytes, encoderOptions);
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

            var decoder = fountain.RentDecoder(objectBytes, decoderOptions);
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

    private static void FillDeterministic(Span<byte> buffer)
    {
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] = unchecked((byte)(i * 1315423911 + 0x5A));
        }
    }
}

