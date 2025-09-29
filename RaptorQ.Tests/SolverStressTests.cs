using System;
using System.Collections.Generic;

namespace RaptorQ.Tests;

public sealed class SolverStressTests
{
    [Fact]
    public void SolverHandlesRandomizedRepairSets()
    {
        const int packetSize = 1280;
        const int maxObjectBytes = 1 << 20;
        var layout = new FountainHeaderLayout(version: 1, includeOtiId: true, includeSequence: true, fpiIsRfc32: true, otiInlineBytes: 8);

        var random = new Random(unchecked((int)0xC0DEC0DE));
        var fountain = new RaptorQ_Version1();

        for (int iteration = 0; iteration < 12; iteration++)
        {
            int objectLength = random.Next(64 * 1024, 512 * 1024);
            var source = new byte[objectLength];
            random.NextBytes(source);

            var encoderOptions = TestOptions.CreateEncoder(maxObjectBytes, packetSize, layout);
            var decoderOptions = TestOptions.CreateDecoder(maxObjectBytes, packetSize, layout);

            var encoder = (RaptorQ_Version1.FountainEncoderV1)fountain.RentEncoder(in encoderOptions);
            var descriptor = encoder.BeginObject((uint)iteration, source);

            int symbolSize = descriptor.SymbolSize;
            int k = (int)((descriptor.ObjectLength + symbolSize - 1) / symbolSize);
            var parameterSet = new RaptorQParameterSet(k);
            int kPrime = parameterSet.KPrime;

            var packets = new List<byte[]>(capacity: kPrime + 16);
            for (int i = 0; i < kPrime + 16; i++)
            {
                var buffer = new byte[packetSize];
                Assert.True(encoder.TryWriteNextPacket(buffer, out _));
                packets.Add(buffer);
            }

            var decoder = (RaptorQ_Version1.FountainDecoderV1)fountain.RentDecoder(in decoderOptions);
            decoder.BeginObject((uint)iteration, descriptor);

            Shuffle(packets, random);

            int fed = 0;
            foreach (var packet in packets)
            {
                decoder.Ingest(packet, out _);
                fed++;
                if (decoder.IsComplete)
                {
                    break;
                }
            }

            Assert.True(decoder.IsComplete, "Decoder failed to complete after feeding packets.");
            Assert.True(fed <= packets.Count);

            var decoded = decoder.GetObjectSpan().ToArray();
            Assert.Equal(source, decoded);

            fountain.ReturnEncoder(encoder);
            fountain.ReturnDecoder(decoder);
        }
    }

    private static void Shuffle<T>(IList<T> values, Random random)
    {
        for (int i = values.Count - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (values[i], values[j]) = (values[j], values[i]);
        }
    }
}
