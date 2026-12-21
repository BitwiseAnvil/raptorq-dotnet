namespace RaptorQ.Tests;

internal static class TestData
{
    public static byte[] Random(int length, int seed)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>
    /// Sends every source block through a channel that drops packets at random, until the decoder has
    /// the object. Returns the number of symbols the decoder was given.
    /// </summary>
    public static int Transmit(RaptorQEncoder encoder, RaptorQDecoder decoder, double lossRate, int seed)
    {
        var random = new Random(seed);
        byte[] symbol = new byte[encoder.SymbolSize];
        int delivered = 0;

        for (int esi = 0; !decoder.IsComplete; esi++)
        {
            for (int sbn = 0; sbn < encoder.SourceBlockCount; sbn++)
            {
                if (encoder.GetSourceSymbolCount(sbn) == 0 || decoder.IsSourceBlockComplete(sbn) || random.NextDouble() < lossRate)
                {
                    continue;
                }

                encoder.WriteSymbol(sbn, esi, symbol);
                decoder.AddSymbol(sbn, esi, symbol);
                delivered++;
            }
        }

        return delivered;
    }

    /// <summary>The K source symbols of a block, as an array source for the block-level classes.</summary>
    public sealed class ArraySymbols : SymbolSource
    {
        private readonly byte[] _data;
        private readonly int _symbolSize;

        public ArraySymbols(byte[] data, int symbolSize)
        {
            _data = data;
            _symbolSize = symbolSize;
        }

        public override ReadOnlySpan<byte> GetSymbol(int index) => new ReadOnlySpan<byte>(_data, index * _symbolSize, _symbolSize);
    }
}
