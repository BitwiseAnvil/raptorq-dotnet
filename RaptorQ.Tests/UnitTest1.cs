using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using RaptorQ;

namespace RaptorQ.Tests;

public sealed class PoolingSoakTests
{
    [Fact]
    public void RentReturn_Soak_MultiThreaded()
    {
        var fountain = new RaptorQ_Version1();

        var layout = new FountainHeaderLayout(
            version: 1,
            includeObjectId: true,
            includeOtiId: true,
            includeSequence: true,
            fpiIsRfc32: true,
            otiInlineBytes: 8);

        var encoderOptions = new FountainEncoderOptions(
            packetSize: 512,
            headerLayout: layout,
            emitOtiInBand: true,
            otiRepeatCount: 1,
            deterministicSchedule: true,
            randomSeed: 0x1234UL);

        var decoderOptions = new FountainDecoderOptions(
            packetSize: 512,
            headerLayout: layout,
            requireOtiOutOfBand: false);

        const int maxObjectBytes = 4096;
        int threadCount = Math.Max(4, Math.Min(Environment.ProcessorCount * 2, 16));
        const int iterationsPerThread = 128;

        var encoderInstances = new ConcurrentDictionary<RaptorQ_Version1.FountainEncoderV1, byte>();
        var decoderInstances = new ConcurrentDictionary<RaptorQ_Version1.FountainDecoderV1, byte>();

        Parallel.For(0, threadCount, new ParallelOptions { MaxDegreeOfParallelism = threadCount }, _ =>
        {
            for (int i = 0; i < iterationsPerThread; i++)
            {
                var encoder = fountain.RentEncoder(maxObjectBytes, in encoderOptions);
                if (encoder is not RaptorQ_Version1.FountainEncoderV1 encoderImpl)
                {
                    throw new InvalidOperationException("Encoder instance was not created by this implementation.");
                }

                encoderInstances.TryAdd(encoderImpl, 0);
                fountain.ReturnEncoder(encoder);

                var decoder = fountain.RentDecoder(maxObjectBytes, in decoderOptions);
                if (decoder is not RaptorQ_Version1.FountainDecoderV1 decoderImpl)
                {
                    throw new InvalidOperationException("Decoder instance was not created by this implementation.");
                }

                decoderInstances.TryAdd(decoderImpl, 0);
                fountain.ReturnDecoder(decoder);
            }
        });

        Assert.NotEmpty(encoderInstances);
        Assert.NotEmpty(decoderInstances);
        Assert.True(encoderInstances.Count <= threadCount, $"Pool grew unexpectedly for encoders: {encoderInstances.Count} > {threadCount}.");
        Assert.True(decoderInstances.Count <= threadCount, $"Pool grew unexpectedly for decoders: {decoderInstances.Count} > {threadCount}.");

        ValidateReuse(fountain, encoderOptions, decoderOptions, maxObjectBytes, encoderInstances.Keys, decoderInstances.Keys);
    }

    private static void ValidateReuse(
        RaptorQ_Version1 fountain,
        in FountainEncoderOptions encoderOptions,
        in FountainDecoderOptions decoderOptions,
        int maxObjectBytes,
        IEnumerable<RaptorQ_Version1.FountainEncoderV1> encoderKeys,
        IEnumerable<RaptorQ_Version1.FountainDecoderV1> decoderKeys)
    {
        var expectedEncoders = new HashSet<RaptorQ_Version1.FountainEncoderV1>(encoderKeys);
        var expectedDecoders = new HashSet<RaptorQ_Version1.FountainDecoderV1>(decoderKeys);

        var drainedEncoders = new HashSet<RaptorQ_Version1.FountainEncoderV1>();
        foreach (var _ in expectedEncoders)
        {
            var encoder = fountain.RentEncoder(maxObjectBytes, in encoderOptions);
            if (encoder is not RaptorQ_Version1.FountainEncoderV1 encoderImpl)
            {
                throw new InvalidOperationException("Encoder instance was not created by this implementation during reuse validation.");
            }

            Assert.True(expectedEncoders.Contains(encoderImpl), "Pool returned an encoder that was not previously observed.");
            drainedEncoders.Add(encoderImpl);
        }

        Assert.True(drainedEncoders.SetEquals(expectedEncoders), "Encoder pool returned unexpected instances during reuse validation.");

        foreach (var encoder in drainedEncoders)
        {
            fountain.ReturnEncoder(encoder);
        }

        var drainedDecoders = new HashSet<RaptorQ_Version1.FountainDecoderV1>();
        foreach (var _ in expectedDecoders)
        {
            var decoder = fountain.RentDecoder(maxObjectBytes, in decoderOptions);
            if (decoder is not RaptorQ_Version1.FountainDecoderV1 decoderImpl)
            {
                throw new InvalidOperationException("Decoder instance was not created by this implementation during reuse validation.");
            }

            Assert.True(expectedDecoders.Contains(decoderImpl), "Pool returned a decoder that was not previously observed.");
            drainedDecoders.Add(decoderImpl);
        }

        Assert.True(drainedDecoders.SetEquals(expectedDecoders), "Decoder pool returned unexpected instances during reuse validation.");

        foreach (var decoder in drainedDecoders)
        {
            fountain.ReturnDecoder(decoder);
        }
    }
}
