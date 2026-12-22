# RaptorQ for .NET

[![NuGet](https://img.shields.io/nuget/vpre/RaptorQ?label=NuGet)](https://www.nuget.org/packages/RaptorQ)
[![CI](https://github.com/BitwiseAnvil/raptorq-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/BitwiseAnvil/raptorq-dotnet/actions/workflows/ci.yml)

A C# implementation of RaptorQ, the forward error correction code of
[RFC 6330](https://www.rfc-editor.org/rfc/rfc6330). No dependencies.

Built by **[Steven Cheatham](https://stevencheatham.com/)** of
**[Bitwise Anvil LLC](https://bitwiseanvil.com/)**. If you like what you see,
[let's talk](#work-with-bitwise-anvil) about what we can build for you.

RaptorQ is a fountain code. The sender turns a file into packets and can keep producing new ones
for as long as it likes. The receiver rebuilds the file from any set of them that is large enough:
it does not matter which packets were lost, only how many arrived. In almost every case the
receiver needs no more packets than the file would have filled without any coding.

This suits one-way links, multicast, and any link where asking for a retransmission is slow or
impossible.

## Install

```sh
dotnet add package RaptorQ --prerelease
```

The package is [RaptorQ on nuget.org](https://www.nuget.org/packages/RaptorQ). It targets .NET 10.

## Use

```csharp
using RaptorQ;

byte[] file = File.ReadAllBytes("input.bin");

// --- Sender ---
var encoder = new RaptorQEncoder(file, symbolSize: 1280);

// The receiver needs these 12 octets before it can decode. Send them any way you like.
byte[] transmissionInformation = encoder.TransmissionInformation.ToArray();

// A packet is a 4-octet payload ID followed by one symbol.
byte[] packet = new byte[PayloadId.EncodedLength + encoder.SymbolSize];

for (int sbn = 0; sbn < encoder.SourceBlockCount; sbn++)
{
    int sourceSymbols = encoder.GetSourceSymbolCount(sbn);

    // Symbols 0 to K-1 are the file itself. Every higher number, up to 16,777,215, is a repair
    // symbol. Send as many as the link is expected to lose, or keep going until told to stop.
    for (int esi = 0; esi < sourceSymbols + 20; esi++)
    {
        int length = encoder.WritePacket(sbn, esi, packet);
        Send(packet.AsSpan(0, length));
    }
}

// --- Receiver ---
var decoder = new RaptorQDecoder(ObjectTransmissionInformation.Parse(transmissionInformation));

while (!decoder.IsComplete)
{
    decoder.AddPacket(Receive()); // any order, duplicates are ignored
}

byte[] received = decoder.ToArray();
```

`RaptorQ.Example` in this repository is a complete program that does this over a simulated link
that loses one packet in ten.

### The terms

- **Symbol.** The unit of data: `symbolSize` octets. Choose it so that a packet fits the link, for
  example 1,280 for UDP.
- **Source block.** A file is split into source blocks of at most 56,403 symbols each, and each
  block is coded on its own. `ObjectTransmissionInformation.Create` uses as few blocks as possible.
  `ObjectTransmissionInformation.Derive` runs the algorithm of RFC 6330 section 4.3, which also
  limits the memory a receiver needs.
- **SBN and ESI.** A symbol is identified by its Source Block Number and its Encoding Symbol ID.
  Together they are the 4-octet FEC Payload ID at the start of each packet.
- **Object Transmission Information.** The file length, symbol size and partitioning: 12 octets in
  the format of RFC 6330 section 3.3.

### The API

| Type | Purpose |
| --- | --- |
| `RaptorQEncoder` | Produces the symbols and packets of one object, from memory or from a stream. |
| `RaptorQDecoder` | Rebuilds one object from symbols or packets. |
| `ObjectTransmissionInformation` | The parameters both sides must share, and their 12-octet encoding. |
| `PayloadId` | The SBN and ESI of a packet, and their 4-octet encoding. |

The encoder is safe to call from several threads. A decoder is not.

The decoder trusts what it is given. It cannot tell a corrupted symbol from a good one, and one
corrupted symbol can corrupt the whole file. Check packets, or the finished file, with a checksum
or signature of your own.

## What has been checked

Run all of it yourself:

```sh
dotnet test RaptorQ.slnx -c Release
dotnet run --project RaptorQ.TestVectorVerifier -c Release
```

**Qualcomm's test vectors.** Qualcomm, the employer of two of the RFC's five authors, published
five files of expected output in 3GPP contribution
[S4-120717](https://www.3gpp.org/ftp/tsg_sa/WG4_CODEC/TSGS4_69/Docs/S4-120717.zip): every
encoding symbol of five source blocks, with 32 to 8,192 source symbols and symbol sizes from 32 to
256 octets. The verifier downloads them, checks them against pinned SHA-256 values, and then:

- produces every listed symbol with this library. All 24,772 repair symbols match octet for
  octet. The 9,632 source symbols are printed in the files as text, and match in that form.
- decodes each of the five blocks from published symbols rather than from this library's own
  output. Four are recovered from repair symbols alone. The fifth file lists fewer repair symbols
  than source symbols, so source symbols make up the rest. All five are recovered exactly.

This shows agreement with the reference output. It is not a certification; there is no body that
certifies RFC 6330 implementations.

**Another implementation.** The same objects were encoded with this library and with the Rust
[`raptorq`](https://github.com/cberner/raptorq) crate by Christopher Berner, version 2.0.2. Across
19 configurations, from a one-symbol block to the largest block of 56,403 symbols, with up to 255
source blocks and with sub-blocks, all 763,798 packets are identical. Each decoder also rebuilds
every object from the other encoder's repair packets alone. To repeat it (needs `cargo`):

```sh
dotnet run --project RaptorQ.Interop -c Release -- export interop/data
cargo run --release --manifest-path interop/rust/Cargo.toml -- interop/data
dotnet run --project RaptorQ.Interop -c Release -- import interop/data
```

**The constant tables.** The 477 rows of systematic indices, the four random number tables, the
degree distribution and the two GF(256) tables were compared entry by entry with the text of the
RFC. The unit tests pin them by SHA-256.

**The pre-coding relationships.** A unit test builds the constraint matrix of section 5.3.3.4.2 as
a full matrix, straight from the definitions, and checks that the library's intermediate symbols
satisfy every row. The library itself never builds that matrix.

**Block sizes.** Round trips through encoder and decoder at every block size from 1 to 300
symbols, at sizes taken from across the RFC's parameter table up to the largest block of 56,403
symbols, with several source blocks, with sub-blocks, and with lost, duplicated and reordered
packets.

**Decoder failure rates.** RFC 6330 section 5.8 limits how often a decoder may fail to recover a
block of K source symbols from randomly chosen symbols. Measured with
`dotnet run --project RaptorQ.Benchmarks -c Release -- failure-rate <K> <trials>`:

| Symbols received | RFC 6330 allows | K = 10, 3,000,000 trials | K = 101, 1,000,000 trials | K = 1,002, 100,000 trials |
| --- | --- | --- | --- | --- |
| K | 1 failure in 100 | 1 in 159 | 1 in 162 | 1 in 207 |
| K + 1 | 1 in 10,000 | 1 in 31,579 | 1 in 25,000 | 1 in 100,000 |
| K + 2 | 1 in 1,000,000 | none | none | none |

The third limit is too small to confirm with this many trials; no failure was seen. The solver is
exact, so it recovers a block whenever the received symbols determine it.

## Speed

One source block, one thread, best of 5 runs, on an AMD Ryzen 9 5950X with .NET 10.0.16. Rates are
in gigabits per second of object data (1 Gbit/s is 125 MB/s). "Prepare" is the one-time work per
block before its first repair symbol; source symbols cost nothing, because they are the file.
"Decode" is with every tenth source symbol lost and replaced by a repair symbol.

| Source symbols | Symbol size | Block | Prepare | Decode | Repair symbols |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 100 | 1,280 | 0.13 MB | 0.5 ms (2.2 Gbit/s) | 0.4 ms (2.3 Gbit/s) | 19 Gbit/s |
| 1,000 | 1,280 | 1.28 MB | 2.9 ms (3.5 Gbit/s) | 2.9 ms (3.5 Gbit/s) | 18 Gbit/s |
| 10,000 | 1,280 | 12.8 MB | 21 ms (4.8 Gbit/s) | 23 ms (4.4 Gbit/s) | 30 Gbit/s |
| 56,403 | 1,280 | 72.2 MB | 228 ms (2.5 Gbit/s) | 228 ms (2.5 Gbit/s) | 13 Gbit/s |
| 10,000 | 64 | 0.64 MB | 6.7 ms (0.76 Gbit/s) | 6.9 ms (0.74 Gbit/s) | 6.5 Gbit/s |
| 56,403 | 64 | 3.61 MB | 78 ms (0.37 Gbit/s) | 76 ms (0.38 Gbit/s) | 3.3 Gbit/s |

The arithmetic on symbols uses the processor's byte-shuffle instruction directly: AVX-512 where it
exists, AVX2 otherwise, NEON on Arm. The solver is the sparse inactivation method of RFC 6330
section 5.4.2; for the largest block it reduces a system of 57,326 unknowns to a dense core of
a few hundred.

Reproduce with `dotnet run --project RaptorQ.Benchmarks -c Release`.

### Cost per packet

For small groups of packets, as in a game or a live stream, the cost in time matters more than the
rate. Packets of 1,280 octets, same machine, median of several thousand runs
(`dotnet run --project RaptorQ.Benchmarks -c Release -- packets`):

| Packets in the group | Prepare the group | Rebuild after one lost packet |
| ---: | ---: | ---: |
| 10 | about 17 microseconds | about 16 microseconds |
| 20 | about 30 microseconds | about 30 microseconds |
| 100 | about 110 microseconds | about 170 microseconds |
| 1,000 | about 1.5 ms | about 1.8 ms |

A source packet is the data itself and costs nothing to produce. A repair packet takes about a
quarter of a microsecond. A receiver that loses nothing does no decoding at all.

## Limits

- A block is held in memory while it is encoded or decoded, and solving needs working memory of
  a few times the size of the block.
- `RaptorQEncoder` over an array and `RaptorQDecoder.ToArray` handle objects up to the largest
  .NET array, about 2 GB. Larger objects, up to the RFC's limit of 942,574,504,275 octets, are
  encoded from a seekable stream. On the receiving side, write each source block out with
  `WriteSourceBlockTo` as it completes and free it with `ReleaseSourceBlock`; otherwise the
  decoder keeps every recovered block in memory.
- The decoder allocates what the transmission information describes. If that information comes
  from a network, check its transfer length and symbol size against your own limits before you
  create a decoder. A block keeps at most its number of source symbols plus a small margin of
  received symbols.
- This is a preview release. The API may change before 1.0.

## Patents

Qualcomm holds patents on RaptorQ. Its statement to the IETF,
[IPR disclosure 2554](https://datatracker.ietf.org/ipr/2554/), says it will not assert the claims
needed to implement RFC 6330 against a device that fully implements RFC 6330 and does not
implement any wireless wide-area standard. For devices that do implement a wireless wide-area
standard, such as cellular handsets and equipment, it offers licenses instead. The statement has
further conditions, among them that it does not apply to a party that asserts its own patents
against Qualcomm.

The MIT license of this code grants no patent rights from Qualcomm or anyone else. Read the
statement yourself, and ask a patent attorney if it matters to what you are building. Nothing
here is legal advice.

## How it was built

The code was written by AI coding agents working from the text of RFC 6330, directed and checked
by Steven Cheatham. The first version, from September 2025, already reproduced the test vectors.
The solver, the support for several source blocks and sub-blocks, the wire formats and the public
API were rebuilt in December 2026 to cover the whole standard. The commit history shows each step.

The longer account, with what RaptorQ is and how the library was tested and tuned, is in
[Any N pieces: a high-performance RaptorQ in C#](https://stevencheatham.com/writing/any-n/).

## Work with Bitwise Anvil

This library is built by **[Steven Cheatham](https://stevencheatham.com/)** of
**[Bitwise Anvil LLC](https://bitwiseanvil.com/)**: *Precision software, forged to last.*

It is a working example of what we do: software written with AI coding agents and then proven,
with evidence anyone can rerun, before a name goes on it. Bitwise Anvil offers systems
architecture, advisory, development and audits for companies that run on software.

- **Work with Bitwise Anvil:** [bitwiseanvil.com](https://bitwiseanvil.com/) ·
  [contact@bitwiseanvil.com](mailto:contact@bitwiseanvil.com)
- **Connect with Steven:** [LinkedIn](https://www.linkedin.com/in/stevencheatham/) ·
  [X](https://x.com/StevenCheatham) ·
  [steven@stevencheatham.com](mailto:steven@stevencheatham.com)

## License

[MIT](LICENSE)
