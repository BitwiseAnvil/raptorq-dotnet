- [x] `FountainOptions` is the sole configuration: `Rent*`/`Initialize` take it, pools key by it, and encoder/decoder expose `Options`.
# IMPLEMENTATION_CHECKLIST.md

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
- [x] `Simd` helpers use **Vector512→256→128→64→32→16→8→4→2→1** walkdown (no `IsSupported` checks).
- [x] `SymbolXor`, `MultiplyAdd`, `SymbolMultiply`, solver row ops use `Simd` helpers.
- [x] **GF(256) 64 KiB** multiply table built once and reused by encoder/decoder.
- [x] nibble‑LUT shuffle path.

## D. Conformance & correctness (V1)
- [x] Unit tests: tuple generator, degree sampling, FPI read/write, LDPC/HDPC construction.
- [x] Property tests: encode → decode == original (trimmed to `F`) across representative `F` and `T`.
- [x] Systematic: first `K` ESIs map to **source** symbols.
- [x] Decoder states: `Duplicate`, `IgnoredWrongObject`, `IgnoredBadHeader`, `Accepted`, `Completed`.
- [x] **Vectors**: `RaptorQ.TestVectorVerifier` passes for all `Doc/TestVector_*.txt` using `Doc/dickens.txt`. (Validated via Release run on 2025-09-30: 5 files, 34,404 symbols.)

## E. Runner (V1 vs V2) — Required features
- [x] Argument-free, top-level single-file `Program.cs`.
- [x] Defaults baked in: (PacketSize=1280, sizes 64k..1024k, runs 5, warmup 1).
- [x] Uses `IFountain` pool; **no allocations** in DUT after `Initialize`.
- [x] Console output shows new improved and correct payload-throughput Console matrix for both Version 1 and Version 2.
- [x] Verifies **decoded bytes equal original** for each size/engine; failure aborts run.
- [x] Warm-up excluded; medians printed; CPU pinning and optional NoGC region supported.

## F. Performance & promotion
- [ ] Baseline **V1** numbers captured; **V2** ≥ **V1** on key kernels and end‑to‑end medians.
- [ ] Allocation trace proves zero allocations after `Initialize` in encode/decode.
- [ ] Disasm review shows expected vector lowering for 512/256/128/64 kernels.
- [ ] Evidence attached to PR; promotion to `RaptorQ_Version2.cs` is a **copy‑exact** of validated V1.

## G. Robustness
- [x] Fuzz malformed headers & random payload sizes; decoder returns correct `DecodeAccept` codes; no crashes. 
- [x] Dedup set sized >= 2xK'; no infinite loops in probing.
- [x] Max object sizing respected; `Initialize` throws on invalid params only. 

## H. Documentation
- [ ] `README.md` updated for public repo usage.
- [ ] `AGENTS.md` / `IMPLEMENTATION_PLAN.md` / `IMPLEMENTATION_CHECKLIST.md` at repo root reflect argument‑free tools and V1→V2 flow.
- [ ] Docstrings/comments reference **RFC 6330 + Errata 5548** as normative.

---


### Change Log
- 2025-09-28 (assistant): Refactored RaptorQ.Runner to be argument-free, emit V1 vs V2 matrix, and auto-capture CSV artifacts.
- 2025-09-28 (assistant): Strengthened decoder dedup hashing with odd-step probing and added clustering unit test.

- 2025-09-29 (assistant): Added regression tests comparing SIMD-enabled and scalar HDPC row generation and targeted multiply-in-place scenarios.

- 2025-09-29 (assistant): Added nibble-LUT SIMD multiply path with vector walkdown and long-buffer regression tests.


- 2025-09-30 (assistant): Extended SIMD multiply helpers with Vector64 stage, mirrored to V2, and reran release build/tests to confirm parity.


- 2025-09-30 (assistant): Verified unit test coverage for tuple generator, degree sampling, FPI read/write, LDPC/HDPC construction and confirmed via dotnet test Release run (52 passing).


- 2025-09-30 (assistant): Added randomized loss/shuffle property tests across multiple packet sizes and verified conformance via Release test run (55 passing).


- 2025-09-30 (assistant): Added decoder header fuzz tests covering randomized loss/mutation scenarios; Release test run now includes 58 passing cases.


- 2025-09-30 (assistant): Enforced encoder/decoder maxObjectBytes guards and added initialization guard tests covering oversize inputs.


- 2025-09-30 (assistant): Optimized solver elimination to reuse GF(256) table rows, added singleton & normalization tests, and confirmed Release test suite (64 passing).


- 2025-09-30 (assistant): Added FountainOptions pooling regression tests confirming encoder/decoder reuse keyed by options and reran Release suite (66 passing).

