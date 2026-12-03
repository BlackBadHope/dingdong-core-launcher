# Upstream tModLoader PR Specification: `SparseWorldMap` & `TileData<T>.SetLength` Reuse

**Target Repository:** `tModLoader/tModLoader` (MIT-licensed patch layer)  
**Authoring Basis:** 100% original cleanroom C# design; **zero Re-Logic proprietary code** is copied, embedded, or redistributed.  
**Goal:** Deliver two self-contained, opt-out-safe engine memory optimizations to upstream tModLoader that reduce Large Object Heap (LOH) fragmentation and eliminate transient 2× peak RAM spikes during world loading and world switching — benefiting both Vanilla Large worlds and oversized modded worlds.

---

## 1. Proposal A — Chunked Sparse Backing Store for `Terraria.Map.WorldMap` (`SparseWorldMapStorage`)

### 1.1 Problem Statement
Stock `Terraria.Map.WorldMap` allocates a single dense two-dimensional array `MapTile[maxWidth, maxHeight]` up front on world entry:
- Every `MapTile` is 4 bytes (`ushort Type`, `byte Light`, `byte _extraData`).
- Even on a newly created world where < 2% of tiles have been revealed, the full rectangular matrix is eagerly committed on the .NET Large Object Heap (> 85,000 B), causing pinned/uncompacted LOH pressure and unnecessary working-set commitment.
- Scanning blank regions during map I/O (`MapHelper.SaveMap` / `LoadMap`) touches cold pages across the entire unrevealed map.

### 1.2 Concrete Types & Data Layout
Introduce an internal storage class (e.g. `Terraria.Map.SparseWorldMapStorage`) referenced by `WorldMap`:

```csharp
internal sealed class SparseWorldMapStorage
{
    public const int ChunkShift = 7;                  // 128 tiles per axis
    public const int ChunkSize  = 1 << ChunkShift;    // 128
    public const int ChunkMask  = ChunkSize - 1;      // 127
    public const int ChunkArea  = ChunkSize * ChunkSize; // 16,384 MapTiles = 65,536 B (64 KiB)

    public readonly int MaxWidth;
    public readonly int MaxHeight;
    public readonly int ChunksX;
    public readonly int ChunksY;

    private readonly MapTile[][] _chunks; // Length = ChunksX * ChunksY
    private int _allocatedChunks;
}
```

**Why 128 × 128 chunks (64 KiB)?**
- `16,384 × 4 B = 65,536 B` (+ ~24 B array header) is strictly **below the .NET 85,000 B LOH threshold**, so every tile chunk lives on the compacting Small Object Heap (SOH) with **zero LOH fragmentation**.
- Power-of-two shift/mask indexing (`x >> 7`, `x & 127`) keeps hot-path `Get`/`Set` branch-minimal and JIT-inlinable.
- The outer pointer table `_chunks` is tiny (`ChunksX * ChunksY * 8 B`: ~10 KiB for Vanilla Large; ~102 KiB for 28,000 × 7,200).

### 1.3 API Parity & Concurrency Invariants
Every public/internal `WorldMap` operation delegates to `SparseWorldMapStorage` with identical observable semantics:

| Method | Sparse Behavior & Invariant |
|---|---|
| `.ctor(int maxWidth, int maxHeight)` | Throws `OverflowException` if `maxWidth < 0 \|\| maxHeight < 0`. Allocates only `_chunks` pointer table (zero tile chunks allocated). |
| `Get(int x, int y)` (`this[x, y]`) | Unsigned bounds check (`(uint)x >= (uint)MaxWidth \|\| (uint)y >= (uint)MaxHeight` → `IndexOutOfRangeException`). `Volatile.Read` on `_chunks[ci]`; returns `default(MapTile)` if `null`. |
| `SetTile(int x, int y, ref MapTile tile)` | If chunk is `null` and `IsZero(tile)` (`Type == 0 && Light == 0 && Color == 0 && !IsChanged`), returns without allocating. Otherwise allocates lazily via `AllocateChunk(ci)`. |
| `Update(int x, int y, byte light)` | Computes `MapHelper.CreateMapTile(x, y, light)`; skips allocation when chunk is `null` and resulting tile is zero. |
| `UpdateLighting(int x, int y, byte light)` | Fast-path returns `false` when chunk is `null` and `light == 0`; allocates only if `CreateMapTile` is non-empty. |
| `UpdateType(int x, int y)` | Skips allocation if `CreateMapTile(x, y, 0)` equals `default(MapTile)`. |
| `ConsumeUpdate(int x, int y)` | No-op if chunk is `null`; otherwise clears `IsChanged`. |
| `IsRevealed(int x, int y)` | Returns `false` if chunk is `null`; otherwise `tile.Light > 0`. |
| `Clear()` | `Array.Clear(_chunks)` and `Volatile.Write(ref _allocatedChunks, 0)` — returns all chunk memory to GC immediately. |
| `ClearEdges()` | Iterates only border chunks within `WorldMap.BlackEdgeWidth`, skipping `null` chunks in `O(1)`. |
| `IsRegionBlank` / `HasRevealedInRect` | Optional internal helpers enabling `O(1)` chunk skips during map rendering/serialization. |

**Lock-Free Concurrent Allocation (`AllocateChunk`):**
Because `LightingEngine.ExportToMiniMap` writes map tiles concurrently via `Parallel.For`, chunk creation uses `Interlocked.CompareExchange(ref _chunks[ci], created, null)` paired with `Volatile.Read` on all readers:
- Two threads racing on the same unallocated chunk both converge on the single winning `MapTile[]` reference without locking.
- Losing transient array is immediately collectable in Gen0.
- `Interlocked.Increment(ref _allocatedChunks)` accurately tracks live chunks.

### 1.4 Mod Compatibility & Opt-Out
- Public signature of `Terraria.Map.WorldMap` is 100% unchanged.
- An optional environment killswitch or config flag (e.g., `TML_SPARSE_WORLDMAP=0`) can retain the legacy dense `MapTile[,]` allocation for diagnostic A/B testing or rare reflection-based mods accessing private `_tiles`.
- Note for mod reflection: mods using `WorldMap[x, y]` / `SetTile` / `IsRevealed` work transparently; upstream PR notes should document the deprecation of reflecting on private `WorldMap._tiles`.

---

## 2. Proposal B — `TileData<T>.SetLength` Same-Size Reuse & Peak-Overlap Elimination

### 2.1 Problem Statement
In upstream tModLoader, `Terraria.TileData<T>.SetLength(uint len)` stores per-tile unmanaged structs in a pinned array (`GCHandle.Alloc(data, GCHandleType.Pinned)`):
1. **Same-size reallocation churn:** Reloading a world of the same dimensions (e.g., returning to menu and re-entering a Large world, or re-rolling worldgen) frees the old pinned array and allocates brand-new multi-hundred-MiB pinned arrays for every registered `ITileData` struct (`TileTypeData`, `WallTypeData`, `LiquidData`, `TileWallWireStateData`, `TileWallBrightnessInvisibilityData`, plus modded `ITileData`).
2. **2× transient peak RAM overlap:** When `len` changes (or on non-reused reallocation), `GCHandle.Free()` unpins the old array, **but static field `data` still holds a live GC root to the old array while `new T[len]` executes**. During allocation, both the old array and the new array must coexist in RAM simultaneously — causing avoidable OOM crashes on 16 GB machines and dedicated servers.

### 2.2 Clean Source Change in `TileData<T>.SetLength(uint len)`
```csharp
internal static void SetLength(uint len)
{
    // 1. Reuse existing pinned array in-place when dimensions are unchanged.
    if (data != null && (uint)data.Length == len)
    {
        ClearEverything();
        return;
    }

    // 2. Release old GCHandle AND drop GC roots BEFORE allocating the replacement array
    //    so old and new multi-GiB pinned buffers never overlap in RAM.
    if (handle.IsAllocated)
        handle.Free();
    ptr = null;
    data = null;

    if (len == 0)
        return;

    data = new T[len];
    handle = GCHandle.Alloc(data, GCHandleType.Pinned);
    ptr = (T*)handle.AddrOfPinnedObject();
}
```

### 2.3 Safety Invariants
- **`ptr` & `data` nulling order:** `handle.Free()` runs first, immediately followed by `ptr = null; data = null;`, guaranteeing no dangling native pointer can be dereferenced if `new T[len]` throws `OutOfMemoryException`.
- **Zero-initialization parity:** `ClearEverything()` calls `Array.Clear(data)` (equivalent to fresh zero-initialized `new T[len]` semantics for unmanaged value types).
- **Re-pinning safety:** When reusing same-size `data`, `handle` remains pinned and `ptr` remains valid without touching `GCHandle` tables or causing LOH pinned-segment fragmentation.
- **`len == 0` cleanup:** Explicitly allows full buffer release on world unload without allocating a zero-length pinned handle.

---

## 3. Projected Memory Savings

| World Size | Tile Count | Dense `WorldMap` (LOH) | Sparse `WorldMap` (5% / 25% explored, SOH) | `TileData<T>` Peak Overlap Saved on Reload (~22–28 B/tile across vanilla+modded structs) |
|---|---|---|---|---|
| **Vanilla Large** (`8,400 × 2,400`) | 20.16 M | 80.6 MiB (LOH) | ~4.2 MiB / ~20.2 MiB (SOH) | **~440 – 560 MiB** avoided 2× spike |
| **x4 Continental** (`16,800 × 4,800`) | 80.64 M | 322.6 MiB (LOH) | ~16.2 MiB / ~80.7 MiB (SOH) | **~1.7 – 2.2 GiB** avoided 2× spike |
| **x6 Continental** (`20,580 × 5,880`) | 121.01 M | 484.0 MiB (LOH) | ~24.3 MiB / ~121.1 MiB (SOH) | **~2.6 – 3.3 GiB** avoided 2× spike |
| **x10 Continental** (`28,000 × 7,200`) | 201.60 M | 806.4 MiB (LOH) | ~40.4 MiB / ~201.7 MiB (SOH) | **~4.3 – 5.5 GiB** avoided 2× spike |

*(Estimates exclude secondary savings from eliminating LOH fragmentation pauses on GC Gen2 collections.)*

---

## 4. Verification & Test Plan for Upstream PR

1. **Unit Tests (`SparseWorldMapStorage`):**
   - Boundary checks: negative dimensions throw `OverflowException`; `(-1, 0)`, `(MaxWidth, 0)`, `(0, MaxHeight)` throw `IndexOutOfRangeException`.
   - Zero-tile write elision: writing `default(MapTile)` or `UpdateLighting(x, y, 0)` on an unallocated chunk leaves `AllocatedChunkCount == 0`.
   - Non-zero write & readback: `SetTile`, `UpdateLighting`, `ConsumeUpdate`, `IsRevealed` match dense `WorldMap` bit-for-bit.
   - `ClearEdges()` clears exact `BlackEdgeWidth` perimeter without allocating untouched chunks.
   - `Clear()` resets `AllocatedChunkCount` to `0` and releases all chunk arrays.
2. **Concurrency Stress Test:**
   - Run `Parallel.For` across 16 threads calling `UpdateLighting` and `Get` over overlapping chunk boundaries; assert zero exceptions, exact final tile values, and `AllocatedChunkCount == expectedUniqueChunks`.
3. **Map Save/Load Round-Trip:**
   - Generate and explore a Vanilla Large world, save `.map`, reload with sparse enabled vs disabled, verify SHA-256 / tile-by-tile equality.
4. **Unit & Memory Tests (`TileData<T>.SetLength`):**
   - Call `SetLength(N)` → write non-zero sentinel at index `5` → call `SetLength(N)` again → assert `ReferenceEquals(arrBefore, arrAfter)` is `true` and index `5` is zeroed (`ClearEverything`).
   - Call `SetLength(2 * N)` → assert new array allocated, old handle freed, and peak private bytes during transition does not exceed `~1.1×` target size (verified via `GC.GetTotalMemory(true)` + `Process.PrivateMemorySize64`).
   - Simulate `OutOfMemoryException` / `SetLength(0)` → assert `ptr == null`, `data == null`, `!handle.IsAllocated`.
5. **Cross-Platform CI:**
   - Execute full test suite on Windows x64, Linux x64 (Steam Deck/Proton-native .NET 8), and macOS arm64.
