using RaptorQ;
using System.Diagnostics;

internal class Program
{
    private static int Main(string[] args)
    {
        Console.WriteLine("RaptorQ Example");

        try
        {
            string file = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Docs", "dickens.txt"));
            byte[] data2 = File.ReadAllBytes(file);
            ReadOnlySpan<byte> data = data2; //.AsSpan(0, Math.Min(data2.Length, 16 * 1024 * 1024));

            var layout = new FountainHeaderLayout(version: 1, includeOtiId: true, includeSequence: true, fpiIsRfc32: true, otiInlineBytes: 8);
            FountainOptions options = new(data.Length, 1280, layout);

            RaptorQ_Version1 fountain = new();
            IFountainEncoder? encoder = null;
            IFountainDecoder? decoder = null;

            try
            {
                encoder = fountain.RentEncoder(in options);
                decoder = fountain.RentDecoder(in options);


                Stopwatch sw = Stopwatch.StartNew();

                FountainDescriptor descriptor = encoder.BeginObject(1u, data);
                sw.Stop();
                Console.WriteLine($"Encoder initialized in {sw.Elapsed.TotalMilliseconds:0.00} ms.");

                decoder.BeginObject(1u, in descriptor);

                byte[] packet = new byte[options.PacketSize];
                int sent = 0;
                int received = 0;

                Stopwatch stopwatch = Stopwatch.StartNew();

                do
                {
                    if (!encoder.TryWriteNextPacket(packet, out _))
                        throw new InvalidOperationException("Encoder stopped unexpectedly.");
                    sent++;

                    //randomly drop 1% of packets to simulate loss
                    if (Random.Shared.NextDouble() <= 0.01)
                        continue;

                    DecodeAccept accept = decoder.Ingest(packet, out _);
                    received++;

                    if (accept == DecodeAccept.Completed)
                        break;
                    if (accept != DecodeAccept.Accepted && accept != DecodeAccept.Duplicate)
                        throw new InvalidOperationException($"Decoder rejected packet with status {accept}.");

                    if (stopwatch.Elapsed.TotalSeconds > 30)
                        throw new TimeoutException("Decoding taking too long.");
                }
                while (!decoder.IsComplete);

                stopwatch.Stop();
                Console.WriteLine($"Decoding completed in {stopwatch.Elapsed.TotalMilliseconds:0.00} ms, {received} packets received, {sent} packets sent.");
                //display results in thoughput in Mbps
                double mbps = (data.Length * 8) / (stopwatch.Elapsed.TotalSeconds * 1_000_000);
                Console.WriteLine($"Throughput: {mbps:0.00} Mbps");

                bool ok = decoder.GetObjectSpan().SequenceEqual(data);

                if (!ok)
                {
                    Console.Error.WriteLine("FAILED: Decoded data does not match original.");
                    return 1;
                }

                Console.WriteLine("Success.");
                return 0;
            }
            finally
            {
                if (encoder is not null)
                {
                    fountain.ReturnEncoder(encoder);
                }

                if (decoder is not null)
                {
                    fountain.ReturnDecoder(decoder);
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Example failed: {ex.Message}");
            return 1;
        }
    }
}
