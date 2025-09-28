# IMPLEMENTATION_CHECKLIST.md

> **Merge only when every box is ticked. Attach evidence (perf CSVs, allocation traces, disasm diffs) to the PR.**

## A. Guard Rails
- [ ] `PublicAPI.cs` untouched (diff check).
- [ ] `RaptorQ_Version1.cs` remains a **single file** (no multi‑file split).
- [ ] All encode/decode methods allocate **nothing** after `Initialize` (verify via EventPipe/GC/ETW).
- [ ] Internals remain **lock‑less**; pooling is outside hot paths.

## B. Pooling
- [ ] Encoder/Decoder pools exist in `RaptorQ_Version1` (growable).
- [ ] `Rent*` initializes instance; `Return*` scrubs (`Reset` for decoder) and enqueues.
- [ ] Multi‑thread soak test shows no leaks, no races; pool size behaves as expected.

## C. SIMD & Hot Paths
- [ ] `Simd` helpers use **Vector512→256→128→64→32→16→8→4→2→1** walkdown (no `IsSupported` checks).
- [ ] `SymbolXor`, `MultiplyAdd`, `SymbolMultiply`, row ops use `Simd` helpers.
- [ ] **GF(256) 64 KiB** multiply table built once (static or in `Initialize`), reused by both enc/dec.
- [ ] Optional **B‑mode** nibble‑LUT shuffle path implemented behind perf switch.

## D. Conformance & Correctness
- [ ] Unit tests for tuple generator, degree sampling, FPI read/write, LDPC/HDPC construction pass.
- [x] Property test: encode → decode == original bytes (trimmed to `F`) for representative `F` and `T`.
- [x] Systematic flag test: first `K` ESIs map to **source** symbols.
- [x] Decoder states validated: `Duplicate`, `IgnoredWrongObject`, `IgnoredBadHeader`, `Accepted`, `Completed`.

## E. **Runner (RaptorQ.Runner)** — Required Features
- [x] CLI: `--mode A|B`, `--packet-size 1280` (default), `--sizes 64k,128k,256k,512k,1024k`, `--runs`, `--warmup`, `--csv`.
- [x] Uses `IFountain` pool; no allocations inside DUT after `Initialize`.
- [x] **Encoding throughput** reported separately for **Systematic** (first `K`) and **Repair** (subsequent ESIs).  
- [x] **Decoding throughput** reported separately for **SystematicIngest** and **RepairIngest**; **Solve** time broken out.  
- [x] Throughput reported in **Payload Mbps** (primary) and optionally **Packet Mbps**.
- [x] Verifies **decoded bytes equal original** for each size/mode; failure aborts run.
- [x] Warm‑up iterations excluded; medians over `--runs` printed; CSV artifact written if requested.
- [x] Optional GC no‑GC region during timed loops; CPU pinning supported.

## F. Performance & A/B
- [ ] Baseline **A** numbers captured; **B** meets or beats **A** on key kernels and end‑to‑end medians.
- [ ] Allocation trace proves zero allocations after `Initialize` in encode/decode.
- [ ] Disasm review shows expected vector lowering for 512/256/128/64.

## G. Robustness
- [ ] Fuzz malformed headers & random payload sizes; decoder does not crash; returns correct `DecodeAccept` codes.
- [ ] Dedup set sized ≥ 2×K′; no infinite loops in probing.
- [ ] Max object sizing respected; `Initialize` throws on invalid params only.

## H. Documentation
- [ ] `README` updated with usage and guarantees.
- [ ] This checklist and `AGENTS.md` / `IMPLEMENTATION_PLAN.md` included at repo root.

---

## Notes on Throughput Calculation

- **Payload Mbps** = `(payloadBytes / seconds) * 8 / 1_000_000`.  
- **Packet Mbps**  = `((payloadBytes + headerBytesPerPacket * packetCount) / seconds) * 8 / 1_000_000`.  
- Report medians over `--runs`. Warm‑ups (`--warmup`) are not included in statistics.


