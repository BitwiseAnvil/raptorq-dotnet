# IMPLEMENTATION_PLAN.md

> **Scope**: Wire up `RaptorQ_Version1` as the `IFountain` implementation with a growable pool, keep internals lock‑less & allocation‑free after `Initialize`, and deliver a **portable, Vector512‑first** optimization plan for hot paths. All changes are confined to `RaptorQ_Version1.cs` (single file). `PublicAPI.cs` and `Rfc6330Tables.cs` remain unmodified.

---

## 0) Ground Rules & Target Runtime

- Target: .NET 8/9.  
- **Do not** touch `PublicAPI.cs`.  
- Keep `RaptorQ_Version1.cs` as one file (partial allowed internally but remains one compiled file).  
- The pool is allowed to allocate (growth). **All other allocations happen only in `Initialize` of enc/dec.**  
- **RFC 6330 + Errata conformance** is required; keep the Z=1 profile for now.
- **SIMD policy**: Use `System.Runtime.Intrinsics` with **Vector512-first** loops and *no* reliance on `Vector512<T>.IsSupported` or `Avx512F.IsSupported`. The JIT will lower to the best ISA available. When <512 bytes remain, fall back to 256→128→64→32→16→8, then finish with 4/2/1 scalar ops.

---

## 1) Public API & Pooling (no changes to `PublicAPI.cs`)

### 1.1 Class layout
- `public partial class RaptorQ_Version1 : IFountain` (already present). Add **two lock‑free pools**:
  - `_encPool`, `_decPool`: growable, multi‑producer/multi‑consumer.
  - Backing structure: **ConcurrentQueue<T>** (lock‑free for Enqueue/Dequeue) or custom ring using `Interlocked`. We choose `ConcurrentQueue<T>` for simplicity and portability; growth allocations in the pool are **allowed**.
  - Optional cap hints via constructor; pool can grow without bound but can trim via `Return*` heuristics (not required initially).

### 1.2 Rent/Return semantics
- `RentEncoder(int maxObjectBytes, in FountainEncoderOptions options)`:
  1) `if (!_encPool.TryDequeue(out e)) e = new FountainEncoderV1();`
  2) `e.Initialize(maxObjectBytes, options);`   ← **only stage where enc allocates**
  3) return `e`.
- `ReturnEncoder(IFountainEncoder encoder)`:
  - (No allocations). Simply `_encPool.Enqueue(encoder);`.
- `RentDecoder` mirrors encoder:
  1) Dequeue or `new FountainDecoderV1()`
  2) `d.Initialize(maxObjectBytes, options);`
  3) return `d`.
- `ReturnDecoder`:
  - Call `d.Reset()` and enqueue.

> Rationale: Pooling provides reuse of objects while preserving the rule that **all per‑object arrays are allocated once inside `Initialize`**. The queue nodes are internal to `ConcurrentQueue` and count as “pool growth” which is explicitly permitted.

### 1.3 Thread safety
- `ConcurrentQueue<T>` is **lock‑free** for primary ops and safe for multi‑threaded rent/return.  
- Encode/decode instances are **not** shared across threads during operation. The API surface already implies ownership transfer on rent/return.

---

## 2) Wiring Encoder/Decoder

This repo already implements nearly all RFC mechanics. The remaining work is to ensure the *public pool* exists and to keep encode/decode operations allocation‑free:

- **Encoder**:
  - `Initialize` preallocates: `_matrix`, `_rhs`, `_intermediate`, `_workspace`, `_sourceStaging`.  
  - `BeginObject` stages the source block (zero‑pad in preallocated buffer) and computes intermediates.  
  - `TryWriteNextPacket` writes headers/payload with zero allocations, increments ESI/sequence.

- **Decoder**:
  - `Initialize` preallocates solver buffers, receive buffers, dedup set, and max decoded object buffer.  
  - `BeginObject` sets up parameters from descriptor; `Ingest` parses header, dedups and collects `K'` symbols, runs `TryDecode()` once K' reached.

🟢 **Action**: Implement pool methods in `RaptorQ_Version1` and verify that no other code path does heap allocation post‑`Initialize`.

---

## 3) Invariants: Allocation‑free & Lock‑less internals

- **Allocation‑free after `Initialize`** for all encode/decode methods:
  - Replace any accidental `new` or linq/boxing with stackalloc (`stackalloc byte[<=256]`) for small fixed temporaries only (e.g., HDPC local arrays; current code already does this).  
  - Avoid `Span<T>.ToArray()`, `string` formatting, exceptions on hot paths (only throw on programmer error in initialization).  

- **Lock‑less** encode/decode:
  - No `lock`, `Monitor`, `Semaphore`, `Concurrent*` usage inside encoder/decoder. The *pool* may use `ConcurrentQueue<T>`; that is **outside** the hot paths.

- **Bounds checks**: Use `Unsafe` where appropriate in SIMD helpers to eliminate redundant bounds checks inside tight loops.

---

## 4) Hot Path Optimization (portable SIMD)

### 4.1 SIMD Layer (Vector512‑first walkdown)
Create an internal static class `Simd` inside `RaptorQ_Version1` with helpers that operate on spans without allocations and without `IsSupported` checks. Each helper processes as much as possible using 512‑bit vectors, then 256, 128, 64, and finishes with native sized scalars:

- `static void Xor(Span<byte> dst, ReadOnlySpan<byte> src)`  
- `static void Copy(Span<byte> dst, ReadOnlySpan<byte> src)`  
- `static void Clear(Span<byte> dst)`  
- `static void MulAddByConst(Span<byte> dst, ReadOnlySpan<byte> src, byte factor)`  
- `static void MulInPlace(Span<byte> dst, byte factor)`

**Pattern** (illustrative, not exhaustive):

```csharp
// Pseudocode shape – no IsSupported branches; the JIT maps Vector512 ops to best ISA.
int i = 0, n = dst.Length;
for (; i + 64 <= n; i += 64)
{
    var vdst = Vector512.LoadUnsafe(ref dst[i]);
    var vsrc = Vector512.LoadUnsafe(ref src[i]);
    Vector512.BitwiseXor(vdst, vsrc).StoreUnsafe(ref dst[i]);
}
for (; i + 32 <= n; i += 32)
{
    var vdst = Vector256.LoadUnsafe(ref dst[i]);
    var vsrc = Vector256.LoadUnsafe(ref src[i]);
    Vector256.BitwiseXor(vdst, vsrc).StoreUnsafe(ref dst[i]);
}
for (; i + 16 <= n; i += 16) { /* Vector128<byte> */ }
for (; i + 8  <= n; i += 8)  { Unsafe.WriteUnaligned(ref dst[i], Unsafe.ReadUnaligned<long>(ref src[i]) ^ Unsafe.ReadUnaligned<long>(ref dst[i])); }
for (; i + 4  <= n; i += 4)  { /* uint */ }
for (; i + 2  <= n; i += 2)  { /* ushort */ }
for (; i < n; i++)          { dst[i] ^= src[i]; }
```

> **Why**: The user’s environment benefits from `Vector512` even when `IsSupported` reports false. Relying on JIT lowering yields the fastest portable path.

### 4.2 GF(256) multiply/add

- **Fast constants**:  
  - `factor==0`: clear / early return.  
  - `factor==1`: XOR path only.  

- **Portable multiply**: Precompute a **64 KiB** `byte[256*256]` **GF Mul table** once (either static or created in `Initialize` the first time) using existing `OctLog/OctExp`. This turns multiply‑by‑constant into **one indexed load per byte**: `dst[i] ^= Mul[factor<<8 | src[i]]`.  
  - This avoids per‑element log/exp math in hot loops.
  - Allocate this table **once per process** (static) or once per encoder/decoder in `Initialize` (allowed).

- **SIMD idea (future B‑variant)**: Build **two 16‑entry nibble LUTs** for the chosen `factor` (`lo[16]`, `hi[16]`) and use byte‑wise `Shuffle` with Vector128/256/512 to compute `f*x` for vectors: `prod = Shuffle(lo, x & 0x0F) ^ Shuffle(hi, x >> 4)`. This needs SSSE3/AVX2/AVX512BW for fast shuffle but remains portable by keeping the **Mul‑table** path as default.

**Integration points**:
- Replace `SymbolXor` with `Simd.Xor`.  
- Replace `MultiplyAdd` with `Simd.MulAddByConst`.  
- Replace `SymbolMultiply` with `Simd.MulInPlace`.

### 4.3 Matrix ops
- `SwapMatrixRows/Columns`, `SwapRightHandSideRows`: operate in strides of `T` bytes – use `Simd` helpers.  
- `CountNonZeroInRange`: implement a vectorized counter: compare against zero, produce a mask, accumulate byte counts (fallback scalar is fine initially).  
- Ensure `Populate*` writers toggle bytes branch‑free.  

---

## 5) CRC32C
- Keep the current **table‑driven** CRC32C (portable and allocation‑free).  
- (Optional) A/B path using `System.Runtime.Intrinsics.X86.Sse42.Crc32` **only** if wrapped in a static helper that is invoked in a way that the JIT can elide calls when unsupported; *do not* gate on `IsSupported` for primary path per user’s note.

---

## 6) Dedup set (ESI)
- Already implemented as **power‑of‑two open addressing** with linear probing and `-1` as empty sentinel.  
- Keep size `>= 2*K'` (already done).  
- (Optional) Replace linear probing with quadratic probing to reduce clustering; keep allocation‑free.

---

## 7) A/B Performance Harness (single file, toggleable)
- Add an internal `enum PerfMode { A_Baseline, B_SimdMulTable }` with a `static PerfMode Current = PerfMode.B_SimdMulTable;`  
- Route hot helpers through `if (Current == PerfMode.B_SimdMulTable) ...`.  
- Ensure **both modes** produce identical outputs (RCA sign‑off).

---

## 8) Testing & Vectors
- **Property tests**: For various `F`, choose `T` from header layout and random seeds; encode with loss/shuffle; ensure decoder reconstructs the object.  
- **Systematic** tests: Ensure first `K` ESIs yield *source* symbols when `Systematic` flag set.  
- **Header** tests: Validate object routing, in‑band OTI semantics, dedup returns (`Duplicate`, `IgnoredBadHeader`, etc.).  
- **Future**: Ingest published RFC 6330 vectors; mark any discrepancies.

---

## 9) Bench & Perf Budget
- Bench separate kernels:
  - `Xor(T)`, `MulAdd(T, factor)`, `SolveLinearSystem(L, T)`, `TryDecode(K', T)`.  
- Record medians & percentiles. Regression budget: ≤ +5% median per PR in A‑mode; B‑mode must be ≥ A‑mode.

---

## 10) Implementation Steps (checklist summary)
1. Implement **pooling** in `RaptorQ_Version1` using `ConcurrentQueue<T>`.  
2. Add `Simd` helpers and switch `SymbolXor`, `MultiplyAdd`, `SymbolMultiply`, and row ops to use them.  
3. Add **GF Mul table** (64 KiB) creation (static or per‑instance in `Initialize`).  
4. Validate **no allocations** after `Initialize` with GC events.  
5. Verify conformance tests (unit/property).  
6. Wire **A/B mode** and microbench.  
7. Final pass: document invariants and usage in README.

---

## 11) Code Sketches (illustrative)

### 11.1 Pool
```csharp
// Inside RaptorQ_Version1
private readonly ConcurrentQueue<IFountainEncoder> _encPool = new();
private readonly ConcurrentQueue<IFountainDecoder> _decPool = new();

public IFountainEncoder RentEncoder(int maxObjectBytes, in FountainEncoderOptions options)
{
    if (!_encPool.TryDequeue(out var enc)) enc = new FountainEncoderV1();
    enc.Initialize(maxObjectBytes, in options);
    return enc;
}

public void ReturnEncoder(IFountainEncoder encoder)
{
    _encPool.Enqueue(encoder);
}

public IFountainDecoder RentDecoder(int maxObjectBytes, in FountainDecoderOptions options)
{
    if (!_decPool.TryDequeue(out var dec)) dec = new FountainDecoderV1();
    dec.Initialize(maxObjectBytes, in options);
    return dec;
}

public void ReturnDecoder(IFountainDecoder decoder)
{
    decoder.Reset();
    _decPool.Enqueue(decoder);
}
```

### 11.2 GF(256) mul table (portable)
```csharp
// Inside RaptorQ_Version1
private static volatile byte[]? s_gfMul; // 64 KiB
[MethodImpl(MethodImplOptions.AggressiveInlining)]
private static byte GfMul(byte a, byte b)
{
    var t = s_gfMul!; // assume initialized
    return t[(a << 8) | b];
}
private static void EnsureGfMulTableInitialized()
{
    if (s_gfMul != null) return;
    var t = new byte[256 * 256];
    for (int a = 0; a < 256; a++)
    for (int b = 0; b < 256; b++)
    {
        t[(a << 8) | b] = (a == 0 || b == 0) ? (byte)0 :
            Rfc6330Tables.OctExp[(Rfc6330Tables.OctLog[a] + Rfc6330Tables.OctLog[b]) % 255];
    }
    Volatile.Write(ref s_gfMul, t);
}
// Call EnsureGfMulTableInitialized() inside Initialize() of encoder/decoder.
```

### 11.3 MultiplyAdd using table + SIMD walkdown
```csharp
[MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
private static void MulAddByConst(Span<byte> dst, ReadOnlySpan<byte> src, byte factor)
{
    if (factor == 0) return;
    if (factor == 1) { Simd.Xor(dst, src); return; }

    ref byte d0 = ref MemoryMarshal.GetReference(dst);
    ref byte s0 = ref MemoryMarshal.GetReference(src);
    var mul = s_gfMul!;
    nint i = 0, n = (nint)dst.Length;

    // 64B → 32B → 16B vectorized XOR of looked-up products is not trivial;
    // we perform tight scalar on each byte but maintain streaming memory order and no bounds checks.
    for (; i + 8 <= n; i += 8)
    {
        Unsafe.Add(ref d0, i + 0) ^= mul[(factor << 8) | Unsafe.Add(ref s0, i + 0)];
        Unsafe.Add(ref d0, i + 1) ^= mul[(factor << 8) | Unsafe.Add(ref s0, i + 1)];
        Unsafe.Add(ref d0, i + 2) ^= mul[(factor << 8) | Unsafe.Add(ref s0, i + 2)];
        Unsafe.Add(ref d0, i + 3) ^= mul[(factor << 8) | Unsafe.Add(ref s0, i + 3)];
        Unsafe.Add(ref d0, i + 4) ^= mul[(factor << 8) | Unsafe.Add(ref s0, i + 4)];
        Unsafe.Add(ref d0, i + 5) ^= mul[(factor << 8) | Unsafe.Add(ref s0, i + 5)];
        Unsafe.Add(ref d0, i + 6) ^= mul[(factor << 8) | Unsafe.Add(ref s0, i + 6)];
        Unsafe.Add(ref d0, i + 7) ^= mul[(factor << 8) | Unsafe.Add(ref s0, i + 7)];
    }
    for (; i < n; i++) Unsafe.Add(ref d0, i) ^= mul[(factor << 8) | Unsafe.Add(ref s0, i)];
}
```

> This is allocation‑free, branch‑free inside the loops and benefits from CPU prefetchers. The A/B path can later add nibble‑shuffle SIMD.

---

## 12) Risks & Mitigations
- **JIT de‑vectorization**: Keep helpers `static` + `AggressiveInlining`; avoid complex flow inside loops.
- **Pool contention**: If `ConcurrentQueue<T>` becomes a bottleneck at extreme rates, switch to a custom `LocklessRing<T>` using `Interlocked` indices (still growable by swapping rings).
- **SIMD correctness**: Cross‑validate SIMD helpers with scalar reference implementations in debug builds (assertions behind `#if DEBUG`).

---

## 13) Deliverables
- Pool implemented in `RaptorQ_Version1`.  
- SIMD helpers integrated.  
- GF Mul table created in `Initialize`.  
- A/B switch + benchmarks.  
- Tests for conformance and regression.  
- This plan and agent doc shipped at repo root.

