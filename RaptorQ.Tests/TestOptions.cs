using RaptorQ;

namespace RaptorQ.Tests;

internal static class TestOptions
{
    public static FountainOptions CreateEncoder(
        int maxObjectBytes,
        int packetSize,
        FountainHeaderLayout layout,
        bool emitOtiInBand = true,
        int otiRepeatCount = 1,
        bool deterministicSchedule = true,
        ulong randomSeed = 0x1234UL)
    {
        return new FountainOptions(
            maxObjectBytes,
            packetSize,
            layout,
            emitOtiInBand,
            otiRepeatCount,
            deterministicSchedule,
            randomSeed,
            requireOtiOutOfBand: false);
    }

    public static FountainOptions CreateDecoder(
        int maxObjectBytes,
        int packetSize,
        FountainHeaderLayout layout,
        bool requireOtiOutOfBand = false)
    {
        return new FountainOptions(
            maxObjectBytes,
            packetSize,
            layout,
            emitOtiInBand: true,
            otiRepeatCount: 1,
            deterministicSchedule: true,
            randomSeed: 0x1234UL,
            requireOtiOutOfBand: requireOtiOutOfBand);
    }
}
