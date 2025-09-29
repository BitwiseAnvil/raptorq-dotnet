using System.Buffers.Binary;

namespace RaptorQ.Tests;

public sealed class InitializationGuardTests
{
    [Fact]
    public void EncoderBeginObjectThrowsWhenObjectExceedsConfiguredMaximum()
    {
        var layout = CreateDefaultLayout();
        int packetSize = 1280;
        int maxObjectBytes = 4096;
        byte[] oversized = new byte[maxObjectBytes + 1];

        var fountain = new RaptorQ_Version1();
        var encoderOptions = TestOptions.CreateEncoder(
            maxObjectBytes: maxObjectBytes,
            packetSize: packetSize,
            layout,
            emitOtiInBand: true,
            otiRepeatCount: 1,
            deterministicSchedule: true,
            randomSeed: 0x1234UL);
        IFountainEncoder encoder = fountain.RentEncoder(in encoderOptions);
        try
        {
            var exception = Assert.Throws<ArgumentOutOfRangeException>(() => encoder.BeginObject(0x42u, oversized));
            Assert.Equal("objectBytes", exception.ParamName);
        }
        finally
        {
            fountain.ReturnEncoder(encoder);
        }
    }

    [Fact]
    public void DecoderBeginObjectThrowsWhenDescriptorExceedsConfiguredMaximum()
    {
        var layout = CreateDefaultLayout();
        int packetSize = 1280;
        int maxObjectBytes = 8192;
        var fountain = new RaptorQ_Version1();
        var decoderOptions = TestOptions.CreateDecoder(
            maxObjectBytes: maxObjectBytes,
            packetSize: packetSize,
            layout,
            requireOtiOutOfBand: true);
        IFountainDecoder decoder = fountain.RentDecoder(in decoderOptions);

        try
        {
            ushort symbolSize = (ushort)(packetSize - HeaderBytes(layout));
            uint objectLength = (uint)(maxObjectBytes + 128);
            uint otiId = RaptorQ_Version1.Crc32CComputeForOti(objectLength, symbolSize, Z: 1, Al: 4);
            var descriptor = new FountainDescriptor(objectLength, symbolSize, sourceBlocks: 1, alignment: 4, systematic: true, otiId: otiId);

            var exception = Assert.Throws<ArgumentOutOfRangeException>(() => decoder.BeginObject(0x99u, in descriptor));
            Assert.Equal("descriptor", exception.ParamName);
        }
        finally
        {
            fountain.ReturnDecoder(decoder);
        }
    }

    [Fact]
    public void DecoderIngestReturnsIgnoredBadHeaderWhenInlineOtiExceedsMaximum()
    {
        var layout = CreateDefaultLayout();
        int packetSize = 1280;
        int maxObjectBytes = 4096;
        var fountain = new RaptorQ_Version1();
        var decoderOptions = TestOptions.CreateDecoder(
            maxObjectBytes: maxObjectBytes,
            packetSize: packetSize,
            layout,
            requireOtiOutOfBand: false);
        IFountainDecoder decoder = fountain.RentDecoder(in decoderOptions);

        try
        {
            ushort symbolSize = (ushort)(packetSize - HeaderBytes(layout));
            uint oversizedObject = (uint)(maxObjectBytes + 2048);
            uint otiId = RaptorQ_Version1.Crc32CComputeForOti(oversizedObject, symbolSize, Z: 1, Al: 4);

            byte[] packet = new byte[packetSize];
            int offset = 0;
            packet[offset++] = layout.Version;
            packet[offset++] = (byte)(FountainHeaderFlags.OtiInBand | FountainHeaderFlags.Systematic);

            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(offset, 4), 0x01020304u); offset += 4;
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(offset, 4), otiId); offset += 4;
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(offset, 4), 0u); offset += 4;

            // FEC Payload ID (SBN:8, ESI:24)
            packet[offset++] = 0;
            packet[offset++] = 0;
            packet[offset++] = 0;
            packet[offset++] = 0;

            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(offset, 4), oversizedObject); offset += 4;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(offset, 2), symbolSize); offset += 2;
            packet[offset++] = 1; // Z
            packet[offset++] = 4; // Al

            // Payload already zeroed by array allocation

            DecodeAccept accept = decoder.Ingest(packet, out FountainPacketInfo info);
            Assert.Equal(DecodeAccept.IgnoredBadHeader, accept);
            Assert.Equal(default, info);
        }
        finally
        {
            fountain.ReturnDecoder(decoder);
        }
    }

    private static FountainHeaderLayout CreateDefaultLayout()
    {
        return new FountainHeaderLayout(
            version: 1,
            includeOtiId: true,
            includeSequence: true,
            fpiIsRfc32: true,
            otiInlineBytes: 8);
    }

    private static int HeaderBytes(FountainHeaderLayout layout) => layout.FixedHeaderBytes + 4;
}