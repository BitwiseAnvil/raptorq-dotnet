using RaptorQ;
using System.Diagnostics;

internal class Program
{
    private static int Main(string[] args)
    {
        Console.WriteLine("RaptorQ Example");

        string file = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Docs", "dickens.txt"));
        byte[] data2 = File.ReadAllBytes(file);

        ReadOnlySpan<byte> data = data2.AsSpan(0, Math.Min(data2.Length, 32 * 1024));

        FountainOptions options = new(data.Length, 1280, new FountainHeaderLayout());

        RaptorQ_Version1 fountain = new();
        IFountainEncoder encoder = fountain.RentEncoder(in options);
        IFountainDecoder decoder = fountain.RentDecoder(in options);

        FountainDescriptor descriptor = encoder.BeginObject(1u, data);

        decoder.BeginObject(1u, in descriptor);

        byte[] packet = new byte[options.PacketSize];
        int sent = 0;
        int received = 0;

        Stopwatch stopwatch = Stopwatch.StartNew();

        do
        {
            if (!encoder.TryWriteNextPacket(packet, out _))
                throw new InvalidOperationException("Encoder stopped.");
            sent++;
            //if (Random.Shared.Next(10) != 0)
            //    continue;
            received++;
            DecodeAccept a = decoder.Ingest(packet, out _);
            if (a == DecodeAccept.Completed)
                break;

            if (stopwatch.Elapsed.TotalSeconds > 30)
                throw new TimeoutException("Decoding taking too long.");
        }
        while (!decoder.IsComplete);

        //Some how the program never reaches here...

        var ok = decoder.GetObjectSpan().SequenceEqual(data);

        fountain.ReturnEncoder(encoder);
        fountain.ReturnDecoder(decoder);

        Console.WriteLine($"Decoded after {sent} sends with {received} receives.");

        if (!ok)
        {
            Console.WriteLine("FAILED: Decoded data does not match original.");
            return 1;
        }
            
        Console.WriteLine("Success.");
        return 0;
    }
}