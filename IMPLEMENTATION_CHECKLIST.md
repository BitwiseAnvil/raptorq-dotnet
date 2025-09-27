# IMPLEMENTATION_CHECKLIST.md

> Tick every box before merging. Keep evidence (bench numbers, allocation traces) attached to the PR.

## A. Guard Rails
- [ ] `PublicAPI.cs` untouched (diff check).
- [ ] `RaptorQ_Version1.cs` remains a single file.
- [ ] All encode/decode methods allocate **nothing** after `Initialize` (verify with GC/ETW).

## B. Pooling Implementation
- [x] Add encoder/decoder pools to `RaptorQ_Version1` (e.g., `ConcurrentQueue<T>`).
- [x] `RentEncoder` dequeues or creates `FountainEncoderV1`, then calls `Initialize(maxObjectBytes, options)`.
- [x] `ReturnEncoder` enqueues without allocations.
- [x] `RentDecoder` dequeues or creates `FountainDecoderV1`, then calls `Initialize(maxObjectBytes, options)`.
- [x] `ReturnDecoder` calls `Reset()` then enqueues.
- [x] Multi‑thread soak test: rent/return under contention shows no data races or leaks.

## C. SIMD & Hot Paths
- [x] Introduce `Simd` helpers with **Vector512->256->128->64->32->16->8->4->2->1** walkdown and **no** `IsSupported` checks.
- [x] Replace `SymbolXor` with `Simd.Xor`.
- [x] Replace `MultiplyAdd` with `Simd.MulAddByConst` (fast-path 0/1).
- [x] Replace `SymbolMultiply` with `Simd.MulInPlace` (fast-path 0/1).
- [x] Use `Simd.Xor/Copy/Clear` in solver row/column swaps and RHS updates.
- [ ] (Optional B‑mode) Implement nibble‑LUT shuffle path for multiply‑by‑constant.

## D. GF(256) Mul Table
- [x] Build a **64 KiB** `s_gfMul` table from `OctLog`/`OctExp` once (static or per-instance) in `Initialize`.
- [x] Ensure it is visible to both encoder and decoder paths without per-op allocations.

## E. Conformance & Correctness
- [x] Unit tests for tuple generator, degree sampling, `TranslateEncodingSymbolId`, LDPC/HDPC construction.
- [x] Header parse/build tests: version/flags/objectId/otiId/sequence/FPI/inline OTI.
- [ ] Property tests: encode → shuffle/loss → decode; assert equality to original bytes (trimmed to `F`).
- [ ] Systematic flag test: first `K` ESIs produce source symbols.
- [ ] Decoder states: `Duplicate`, `IgnoredWrongObject`, `IgnoredBadHeader`, `Accepted`, `Completed` validated.

## F. Performance & A/B
- [ ] Microbench kernels for XOR, MulAdd, solver, TryDecode.
- [ ] A/B harness: **B ≥ A** on median for core kernels and end‑to‑end.
- [ ] Allocation trace: zero allocations after `Initialize` (attach trace).

## G. Robustness
- [ ] Fuzz malformed headers & random payload sizes.
- [ ] Dedup set sizing (≥ 2×K′) verified; no infinite loops in probing.
- [ ] Max object sizing respected; `Initialize` throws on invalid params only.

## H. Documentation
- [ ] Update README (usage + guarantees).
- [ ] Include this checklist and `AGENTS.md`/`IMPLEMENTATION_PLAN.md` at repo root.

