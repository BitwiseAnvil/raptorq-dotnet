# RaptorQ-CSharp

> **Status**: RFC 6330 (RaptorQ) + Errata 5548 compliant engine with SIMD-first hot paths.  
> **Updated**: 2025-09-28 03:54 UTC

RaptorQ‑CSharp is a high‑performance, single‑file C# implementation of the RaptorQ forward error correction
scheme defined in **RFC 6330** (with Errata 5548). The core engine is `RaptorQ_Version1.cs`, which exposes the
`IFountain` API and guarantees **zero allocations and no locks** on encode/decode hot paths **after `Initialize`**.

This repository also includes:
- **RaptorQ_Version2.cs** (destination of **manual promotions** of proven `RaptorQ_Version1` improvements).
- **RaptorQ.Runner** (argument‑free, top‑level console) to compare **throughput** between `RaptorQ_Version1` and `RaptorQ_Version2`.
- **RaptorQ.TestVectorVerifier** (argument‑free, top‑level console) to validate encoder symbols against **Doc/TestVector_*.txt** using **Doc/dickens.txt** as the canonical input object.

> **Docs directory is immutable**: files under `Doc/` (or `Docs/`, if present) **must never be modified** by any agent or automation.
> In particular:  
> `Doc/TestVector_Instructions.txt`, `Doc/TestVector_*.txt`, `Doc/dickens.txt`, and `Rfc6330 with errata 5548.txt` are **source‑of‑truth** inputs.

---

## Non‑negotiable guarantees

- **Public API freeze** — `RaptorQ/PublicAPI.cs` **must not be changed** by feature work.
- **Single‑file engine** — `RaptorQ_Version1.cs` remains **one file**; it is the version we iterate on and improve.
- **Promotion model** — improvements land in `RaptorQ_Version1` first; once validated they are **manually promoted** to `RaptorQ_Version2`.
- **A/B policy** — **conformance tests** always validate `RaptorQ_Version1`; **performance tests** always compare **V1 vs V2**.
- **SIMD policy** — “Vector512‑first walkdown”: 512→256→128→64→32→16→8→4→2→1 without relying on runtime `IsSupported` checks.
- **Hot‑path hygiene** — allocation‑free and lock‑less after `Initialize`. Pools may grow but are outside the data plane.
- **Docs immutability** — `Doc/` files are never mutated by code or agents.

---

## Layout

```
RaptorQ-CSharp/
├─ Doc/                          # Immutable: RFC, dickens.txt, TestVector_*.txt, TestVector_Instructions.txt
├─ RaptorQ/                      # Library: PublicAPI.cs + single-file engines (RaptorQ_Version1.cs, RaptorQ_Version2.cs)
├─ RaptorQ.Tests/                # Conformance, property, fuzz/soak tests (target V1)
├─ RaptorQ.Runner/               # Argument-free top-level console comparing V1 vs V2 throughput
├─ RaptorQ.TestVectorVerifier/   # Argument-free top-level console validating TestVector_*.txt against V1 encoder
├─ AGENTS.md
├─ IMPLEMENTATION_PLAN.md
└─ IMPLEMENTATION_CHECKLIST.md
```

---

## Build & test

```powershell
pwsh> dotnet build -c Release
pwsh> dotnet test  -c Release
```

- Tests include tuple/degree distribution, LDPC/HDPC construction, header conformance, dedup robustness,
  encode→decode round‑trip, pooling soak, and solver completion checks. All conformance tests **target V1**.

---

## Running the tools

### 1) Throughput comparison (Runner — argument‑free)

The Runner is an **argument‑free, top‑level** `Program.cs`. It pins to consistent defaults and prints a compact
payload‑throughput matrix comparing **RaptorQ_Version1** vs **RaptorQ_Version2**:

```
pwsh> dotnet run --project RaptorQ.Runner -c Release
```

**Defaults (baked‑in):** `PacketSize = 1280`, message sizes `64 KiB, 128 KiB, 256 KiB, 512 KiB, 1024 KiB`,
`Runs = 5`, `Warmup = 1`. The harness:
- measures **Encode Source**, **Encode Repair**, **Decode Source Ingest**, **Decode Repair Ingest + Solve**;
- validates `decoded == original` byte‑for‑byte for every data point;
- writes a timestamped CSV under `./artifacts/` for offline A/B analysis.

> **Note**: While the console is **argument‑free**. **environment variables** are not allowed.

### 2) Conformance against official vectors (TestVectorVerifier — argument‑free)

```
pwsh> dotnet run --project RaptorQ.TestVectorVerifier -c Release
```

The verifier is an **argument‑free, top‑level** `Program.cs` that:
- reads **Doc/TestVector_Instructions.txt** to determine which `Doc/TestVector_*.txt` files to validate;
- uses **Doc/dickens.txt** as the input object to the V1 encoder (Z=1 profile);
- reproduces **systematic** (`ESI ∈ [0, K)`) and **repair** symbols as required by each test vector;
- checks each symbol’s bytes and the **FEC Payload ID** layout (**SBN:8, ESI:24**) and **OTI** (`F, T, Z, Al`);
- prints progress, first‑error context (offset/ESI/diff), and a **summary** (files, vectors, symbols, mismatches);
- exits **0** on success, **≠0** on the first failure.

> The format of the test vector files is defined by the instruction file in `Doc/`. The verifier follows that
> spec verbatim and does **not** modify any input under `Doc/`.

---

## Public API (stable)

- `IFountain` manages pools of `IFountainEncoder`/`IFountainDecoder` instances. Pools may grow; hot paths remain allocation‑free.
- `FountainDescriptor` carries OTI‑equivalent fields `{F,T,Z,Al}` with a CRC32C fingerprint for easy sanity checks.
- `FountainOptions` carries `MaxObjectBytes`, packet sizing, header layout, emission schedule, and decoder requirements. Both `Rent*` and `Initialize` operate on `FountainOptions`, and encoders/decoders expose their current options via `Options`.
- `FountainHeaderLayout` defines a fixed transport header. Common profile:
  - `Version:1`, `Flags:{OtiInBand,Systematic}`, optional `ObjectId`/`OtiId`/`Sequence` (each 4 bytes),
  - **FEC Payload ID**: 4‑byte **RFC 6330** layout **(SBN:8, ESI:24)**,
  - optional 8‑byte **inline OTI**: `F(4), T(2), Z(1), Al(1)` (zeroed on non‑repeated packets).
- Encoders emit **systematic** packets first (ESI=0..K‑1) followed by **repair**. Decoders ingest in any order and dedup by ESI.

See `RaptorQ/PublicAPI.cs` for the canonical interfaces.

---

## RFC 6330 compliance notes (essentials)

- **Parameter derivation**: For a requested `K`, compute `K'` as the smallest supported value ≥ `K`,
  then derive `(J,S,H,W,K',P,P1,B,U)` from the RFC tables; `P1` is the next prime ≥ `P`.
- **Degree distribution**: Sample from the RFC’s cumulative distribution (20‑bit precision), clamped to `maxDegree = max(1, W‑2)`.
- **Tuple generation**: For a given ESI, compute `{A,B,deg}` over `W`, and `{A',B',deg'}` over `P1`, with the RFC’s bijective
  `Rand(y,i,mod)` (V0..V3 tables) and the “two‑ones” MT construction for HDPC.
- **Matrix**: Rows are **LDPC**, **HDPC**, then `K'` **encoding** rows for the selected internal IDs.
- **Solve**: Eliminate over **GF(256)** using log/exp or a table (this repo uses a 64 KiB table), with a lightweight pivot
  heuristic (prefer minimum row weight; avoid HDPC on ties). Solutions are mapped back via the stored column permutation.
- **Symbols**: Source symbols are padded with zeros to `K*T`; the object is trimmed to `F` bytes on decode.

---

## Why `PacketSize = 1280`?

1280 bytes is the IPv6 minimum path MTU. With a fixed transport header, this keeps `T` constant and packetization simple
and realistic for deployment.

---

## Performance and proposed improvements

The plan (see `IMPLEMENTATION_PLAN.md`) pursues these upgrades on **RaptorQ_Version1** before promoting to **V2**:

- **SIMD walkdown** kernels for XOR/copy/mul/add with explicit 512→…→64 lanes and scalar tails.
- **Nibble‑LUT shuffle** for multiply‑by‑constant to reduce L1 pressure vs 64 KiB tables on some CPUs.
- **Row‑op unroll** and small‑matrix specializations for solver hot paths; fast‑path factor==1 XOR.
- **Pivot policy tuning** (min weight, prefer non‑HDPC on ties) with improved cache locality.
- **Dedup set**: power‑of‑two open addressing (≥2×K′) with better hash mixing and fewer probes.
- **NoGC regions** during timed encode/decode and CPU pinning for stable medians.
- **CSV artifacts** from Runner for longitudinal A/B tracking (V1 vs V2).

Promotion to **RaptorQ_Version2** occurs only after: vectors green, tests green, no post‑`Initialize` allocations,
and **V2 ≥ V1** on median throughput for at least one hot path with no unacceptable regressions elsewhere.

---

## Contributing

- Start with **AGENTS.md** to understand roles and gates.
- All merges must satisfy **IMPLEMENTATION_CHECKLIST.md** and attach evidence (perf CSVs, allocation traces, disassembly diffs).
- **Never modify `Doc/` files.**

---

## License

This project includes material derived from RFC 6330 tables and errata. See repository root for licensing details.
