namespace RaptorQ.Tests;

public sealed class HeaderConformanceTests
{
    private const int MaxObjectBytes = 4096;

    [Fact]
    public void EncoderHeader_ContainsExpectedMetadata()
    {
        var layout = new FountainHeaderLayout(version: 3, includeObjectId: true, includeOtiId: true, includeSequence: true, fpiIsRfc32: true, otiInlineBytes: 8);
        var encoderOptions = new FountainOptions(
            maxObjectBytes: MaxObjectBytes,
            packetSize: 256,
            headerLayout: layout,
            emitOtiInBand: true,
            otiRepeatCount: 1,
            deterministicSchedule: true,
            randomSeed: 0x1UL,
            requireOtiOutOfBand: false);
        var fountain = new RaptorQ_Version1();
        IFountainEncoder encoder = fountain.RentEncoder(in encoderOptions);

        uint objectId = 0x0A0B0C0Du;
        int symbolSize = encoderOptions.PacketSize - layout.FixedHeaderBytes;
        byte[] payload = CreateSequentialBytes(symbolSize * 10);
        FountainDescriptor descriptor = encoder.BeginObject(objectId, payload);

        byte[] packet = new byte[encoderOptions.PacketSize];
        bool wrote = encoder.TryWriteNextPacket(packet, out FountainPacketInfo info);
        Assert.True(wrote);

        ReadOnlySpan<byte> header = packet.AsSpan(0, layout.FixedHeaderBytes);
        int offset = 0;
        Assert.Equal(layout.Version, header[offset++]);
        Assert.Equal(FountainHeaderFlags.OtiInBand | FountainHeaderFlags.Systematic, (FountainHeaderFlags)header[offset++]);

        Assert.Equal(objectId, ReadBE32(header.Slice(offset, 4))); offset += 4;
        Assert.Equal(descriptor.OtiId, ReadBE32(header.Slice(offset, 4))); offset += 4;
        Assert.Equal(0u, ReadBE32(header.Slice(offset, 4))); offset += 4;

        RaptorQ_Version1.ReadFecPayloadId(header.Slice(offset, 4), out byte sbn, out int esi);
        Assert.Equal(0, sbn);
        Assert.Equal(0, esi);
        offset += 4;

        ReadOnlySpan<byte> inlineOti = header.Slice(offset, layout.OtiInlineBytes);
        Assert.Equal(descriptor.ObjectLength, ReadBE32(inlineOti.Slice(0, 4)));
        Assert.Equal(descriptor.SymbolSize, ReadBE16(inlineOti.Slice(4, 2)));
        Assert.Equal(descriptor.SourceBlocks, inlineOti[6]);
        Assert.Equal(descriptor.Alignment, inlineOti[7]);

        Assert.Equal(objectId, info.ObjectId);
        Assert.Equal(0u, info.Sequence);
        Assert.Equal(0u, info.Esi);
        Assert.Equal(FountainHeaderFlags.OtiInBand | FountainHeaderFlags.Systematic, info.Flags);

        fountain.ReturnEncoder(encoder);
    }

    [Fact]
    public void EncoderHeader_SubsequentPacketZeroesInlineOti()
    {
        var layout = new FountainHeaderLayout(version: 1, includeObjectId: true, includeOtiId: true, includeSequence: true, fpiIsRfc32: true, otiInlineBytes: 8);
        var encoderOptions = new FountainOptions(
            maxObjectBytes: MaxObjectBytes,
            packetSize: 256,
            headerLayout: layout,
            emitOtiInBand: true,
            otiRepeatCount: 1,
            deterministicSchedule: true,
            randomSeed: 0x42UL,
            requireOtiOutOfBand: false);
        var fountain = new RaptorQ_Version1();
        IFountainEncoder encoder = fountain.RentEncoder(in encoderOptions);

        int symbolSize = encoderOptions.PacketSize - layout.FixedHeaderBytes;
        byte[] payload = CreateSequentialBytes(symbolSize * 10);
        encoder.BeginObject(0x01020304u, payload);

        byte[] packet0 = new byte[encoderOptions.PacketSize];
        encoder.TryWriteNextPacket(packet0, out _);

        byte[] packet1 = new byte[encoderOptions.PacketSize];
        encoder.TryWriteNextPacket(packet1, out FountainPacketInfo info1);

        ReadOnlySpan<byte> header1 = packet1.AsSpan(0, layout.FixedHeaderBytes);
        Assert.Equal(FountainHeaderFlags.Systematic, (FountainHeaderFlags)header1[1]);

        int inlineOffset = layout.FixedHeaderBytes - layout.OtiInlineBytes;
        ReadOnlySpan<byte> inlineOti = header1.Slice(inlineOffset, layout.OtiInlineBytes);
        foreach (byte b in inlineOti)
        {
            Assert.Equal(0, b);
        }

        RaptorQ_Version1.ReadFecPayloadId(header1.Slice(layout.FixedHeaderBytes - layout.OtiInlineBytes - 4, 4), out byte sbn, out int esi);
        Assert.Equal(0, sbn);
        Assert.Equal(1, esi);

        Assert.Equal(1u, info1.Sequence);
        Assert.Equal(1u, info1.Esi);
        Assert.Equal(FountainHeaderFlags.Systematic, info1.Flags);

        fountain.ReturnEncoder(encoder);
    }

    [Fact]
    public void DecoderHeader_ParsesInlineOtiAndFlags()
    {
        var layout = new FountainHeaderLayout(version: 1, includeObjectId: true, includeOtiId: true, includeSequence: true, fpiIsRfc32: true, otiInlineBytes: 8);
        var encoderOptions = new FountainOptions(
            maxObjectBytes: MaxObjectBytes,
            packetSize: 192,
            headerLayout: layout,
            emitOtiInBand: true,
            otiRepeatCount: 2,
            deterministicSchedule: true,
            randomSeed: 0xACUL,
            requireOtiOutOfBand: false);
        var decoderOptions = new FountainOptions(
            maxObjectBytes: MaxObjectBytes,
            packetSize: 192,
            headerLayout: layout,
            emitOtiInBand: true,
            otiRepeatCount: 1,
            deterministicSchedule: true,
            randomSeed: 0xACUL,
            requireOtiOutOfBand: false);

        var fountain = new RaptorQ_Version1();
        IFountainEncoder encoder = fountain.RentEncoder(in encoderOptions);
        IFountainDecoder decoder = fountain.RentDecoder(in decoderOptions);

        int symbolSize = encoderOptions.PacketSize - layout.FixedHeaderBytes;
        byte[] payload = CreateSequentialBytes(symbolSize * 10);
        uint objectId = 42;
        encoder.BeginObject(objectId, payload);

        byte[] packet0 = new byte[encoderOptions.PacketSize];
        encoder.TryWriteNextPacket(packet0, out FountainPacketInfo info0);
        byte[] packet1 = new byte[encoderOptions.PacketSize];
        encoder.TryWriteNextPacket(packet1, out FountainPacketInfo info1);

        DecodeAccept accept0 = decoder.Ingest(packet0, out FountainPacketInfo decoded0);
        Assert.Equal(DecodeAccept.Accepted, accept0);
        Assert.Equal(info0.ObjectId, decoded0.ObjectId);
        Assert.Equal(info0.Esi, decoded0.Esi);
        Assert.Equal(info0.Flags, decoded0.Flags);
        Assert.Equal(info0.Sequence, decoded0.Sequence);

        DecodeAccept accept1 = decoder.Ingest(packet1, out FountainPacketInfo decoded1);
        Assert.Equal(DecodeAccept.Accepted, accept1);
        Assert.Equal(info1.Esi, decoded1.Esi);
        Assert.Equal(info1.Sequence, decoded1.Sequence);
        Assert.Equal(2u, decoder.Progress.UniqueSymbolsAccepted);

        fountain.ReturnEncoder(encoder);
        fountain.ReturnDecoder(decoder);
    }

    [Fact]
    public void DecoderHeader_WrongVersionRejected()
    {
        var layout = new FountainHeaderLayout(version: 2, includeObjectId: true, includeOtiId: true, includeSequence: true, fpiIsRfc32: true, otiInlineBytes: 8);
        var encoderOptions = new FountainOptions(
            maxObjectBytes: MaxObjectBytes,
            packetSize: 160,
            headerLayout: layout,
            emitOtiInBand: true,
            otiRepeatCount: 1,
            deterministicSchedule: true,
            randomSeed: 0xEEUL,
            requireOtiOutOfBand: false);
        var decoderOptions = new FountainOptions(
            maxObjectBytes: MaxObjectBytes,
            packetSize: 160,
            headerLayout: layout,
            emitOtiInBand: true,
            otiRepeatCount: 1,
            deterministicSchedule: true,
            randomSeed: 0xEEUL,
            requireOtiOutOfBand: false);

        var fountain = new RaptorQ_Version1();
        IFountainEncoder encoder = fountain.RentEncoder(in encoderOptions);
        IFountainDecoder decoder = fountain.RentDecoder(in decoderOptions);

        int symbolSize = encoderOptions.PacketSize - layout.FixedHeaderBytes;
        encoder.BeginObject(77u, CreateSequentialBytes(symbolSize * 10));

        byte[] packet = new byte[encoderOptions.PacketSize];
        encoder.TryWriteNextPacket(packet, out _);

        byte[] corrupted = (byte[])packet.Clone();
        corrupted[0] = (byte)(layout.Version + 1);

        DecodeAccept accept = decoder.Ingest(corrupted, out FountainPacketInfo info);
        Assert.Equal(DecodeAccept.IgnoredBadHeader, accept);
        Assert.Equal(default, info);

        fountain.ReturnEncoder(encoder);
        fountain.ReturnDecoder(decoder);
    }

    private static byte[] CreateSequentialBytes(int length)
    {
        byte[] buffer = new byte[length];
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] = (byte)(i & 0xFF);
        }

        return buffer;
    }

    private static uint ReadBE32(ReadOnlySpan<byte> span)
    {
        return ((uint)span[0] << 24) | ((uint)span[1] << 16) | ((uint)span[2] << 8) | span[3];
    }

    private static ushort ReadBE16(ReadOnlySpan<byte> span)
    {
        return (ushort)((span[0] << 8) | span[1]);
    }
}




