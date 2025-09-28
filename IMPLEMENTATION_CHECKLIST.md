# IMPLEMENTATION_CHECKLIST.md

> **Merge only when every box is ticked. Attach evidence (perf CSVs, allocation traces, disasm diffs) to the PR.**  
> **Updated**: 2025-09-28 03:54 UTC

## A. Guard rails
- [ ] `RaptorQ/PublicAPI.cs` untouched (diff check).
- [ ] `Doc/` (or `Docs/`) contents untouched (diff check) — **immutable** inputs.
- [ ] `RaptorQ_Version1.cs` remains a **single file** (no multi‑file split).
- [ ] Encoder/Decoder hot paths allocate **nothing** after `Initialize` (EventPipe/GC/ETW verification).
- [ ] Internals remain **lock‑less**; pooling is outside hot paths.

## B. Pooling
- [ ] Encoder/Decoder pools exist and may grow.
- [ ] `Rent*` initializes; `Return*` scrubs/queues; decoder calls `Reset()`.
- [ ] Multi‑thread soak test shows no leaks/races; pool size behaves as expected.

## C. SIMD & hot paths
- [ ] `Simd` helpers use **Vector512→256→128→64→32→16→8→4→2→1** walkdown (no `IsSupported` checks).
- [ ] `SymbolXor`, `MultiplyAdd`, `SymbolMultiply`, solver row ops use `Simd` helpers.
- [ ] **GF(256) 64 KiB** multiply table built once and reused by encoder/decoder.
- [ ] Optional nibble‑LUT shuffle path implemented behind a guarded switch in **V1** (to be promoted to **V2** after validation).

## D. Conformance & correctness (V1)
- [ ] Unit tests: tuple generator, degree sampling, FPI read/write, LDPC/HDPC construction.
- [ ] Property tests: encode → decode == original (trimmed to `F`) across representative `F` and `T`.
- [ ] Systematic: first `K` ESIs map to **source** symbols.
- [ ] Decoder states: `Duplicate`, `IgnoredWrongObject`, `IgnoredBadHeader`, `Accepted`, `Completed`.
- [ ] **Vectors**: `RaptorQ.TestVectorVerifier` passes for all `Doc/TestVector_*.txt` using `Doc/dickens.txt`.

## E. Runner (V1 vs V2) — Required features
- [ ] Argument‑free, top‑level single‑file `Program.cs`.
- [ ] Defaults baked in: `--none--` (PacketSize=1280, sizes 64k..1024k, runs 5, warmup 1).  
      *(Optional: environment variables to override for lab runs.)*
- [ ] Uses `IFountain` pool; **no allocations** in DUT after `Initialize`.
- [ ] Console output shows payload‑throughput matrix (Encode Source, Decode Source, Encode Repair, Decode Repair).
- [ ] CSV output with per‑phase medians (packets, bytes, Payload/Packet Mbps, median ns/packet) under `./artifacts/`.
- [ ] Verifies **decoded bytes equal original** for each size/engine; failure aborts run.
- [ ] Warm‑up excluded; medians printed; CPU pinning and optional NoGC region supported.

## F. Performance & promotion
- [ ] Baseline **V1** numbers captured; **V2** ≥ **V1** on key kernels and end‑to‑end medians.
- [ ] Allocation trace proves zero allocations after `Initialize` in encode/decode.
- [ ] Disasm review shows expected vector lowering for 512/256/128/64 kernels.
- [ ] Evidence attached to PR; promotion to `RaptorQ_Version2.cs` is a **copy‑exact** of validated V1.

## G. Robustness
- [ ] Fuzz malformed headers & random payload sizes; decoder returns correct `DecodeAccept` codes; no crashes.
- [ ] Dedup set sized ≥ 2×K′; no infinite loops in probing.
- [ ] Max object sizing respected; `Initialize` throws on invalid params only.

## H. Documentation
- [ ] `README.md` updated for public repo usage.
- [ ] `AGENTS.md` / `IMPLEMENTATION_PLAN.md` / `IMPLEMENTATION_CHECKLIST.md` at repo root reflect argument‑free tools and V1→V2 flow.
- [ ] Docstrings/comments reference **RFC 6330 + Errata 5548** as normative.

---

## Notes on throughput calculations

- **Payload Mbps** = `(payloadBytes / seconds) * 8 / 1_000_000`.  
- **Packet Mbps**  = `((payloadBytes + headerBytesPerPacket * packetCount) / seconds) * 8 / 1_000_000`.  
- Report **medians** over the measured runs; exclude warm‑ups.  
- Print both; **Payload Mbps** is the primary metric.

---

## Environment variable overrides (optional)

Even though the tools are argument‑free, you may optionally configure lab runs via environment variables:

- `RAPTORQ_SIZES` — e.g., `64k,128k,256k,512k,1024k,2048k`  
- `RAPTORQ_PACKET_SIZE` — e.g., `1280`  
- `RAPTORQ_RUNS` / `RAPTORQ_WARMUP` — e.g., `5` / `1`
