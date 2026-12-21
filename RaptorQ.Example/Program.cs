using RaptorQ;

// Sends an object over a channel that loses packets, and rebuilds it at the other end.

const int SymbolSize = 1280;
const double LossRate = 0.10;

// The object to send: 4 MiB of pseudo-random octets.
byte[] data = new byte[4 * 1024 * 1024];
var random = new Random(6330);
random.NextBytes(data);

// --- Sender ---

var encoder = new RaptorQEncoder(data, SymbolSize);

// The receiver needs these 12 octets before it can decode. How they get there is up to the
// application; here they are simply handed over.
byte[] transmissionInformation = encoder.TransmissionInformation.ToArray();

// --- Receiver ---

var decoder = new RaptorQDecoder(ObjectTransmissionInformation.Parse(transmissionInformation));

// --- Channel ---

// Each packet is a 4-octet payload ID followed by one symbol. The sender sends every source block's
// source symbols first, then repair symbols until the receiver has the object. Any packet can
// replace any lost packet of the same block: the receiver needs enough packets, not particular ones.
byte[] packet = new byte[PayloadId.EncodedLength + SymbolSize];
int sent = 0;
int lost = 0;

for (int esi = 0; !decoder.IsComplete; esi++)
{
    for (int sbn = 0; sbn < encoder.SourceBlockCount && !decoder.IsComplete; sbn++)
    {
        if (decoder.IsSourceBlockComplete(sbn))
        {
            continue;
        }

        int length = encoder.WritePacket(sbn, esi, packet);
        sent++;

        if (random.NextDouble() < LossRate)
        {
            lost++;
            continue;
        }

        decoder.AddPacket(packet.AsSpan(0, length));
    }
}

byte[] received = decoder.ToArray();
bool identical = received.AsSpan().SequenceEqual(data);

int sourceSymbols = 0;
for (int sbn = 0; sbn < encoder.SourceBlockCount; sbn++)
{
    sourceSymbols += encoder.GetSourceSymbolCount(sbn);
}

Console.WriteLine($"Object:            {data.Length:N0} octets in {sourceSymbols:N0} source symbols of {SymbolSize} octets");
Console.WriteLine($"Parameters:        {encoder.TransmissionInformation}");
Console.WriteLine($"Packets sent:      {sent:N0}");
Console.WriteLine($"Packets lost:      {lost:N0}");
Console.WriteLine($"Packets received:  {sent - lost:N0} ({sent - lost - sourceSymbols} more than the number of source symbols)");
Console.WriteLine(identical ? "The received object is identical to the one sent." : "FAILED: the received object differs.");
return identical ? 0 : 1;
