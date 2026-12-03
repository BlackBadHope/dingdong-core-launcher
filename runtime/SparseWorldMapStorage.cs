using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Terraria.Map;

namespace DingDongCore;

// Chunked sparse backing store for Terraria.Map.WorldMap (rule r9.sparsemap).
//
// Each chunk is 128 x 128 MapTiles = 16,384 * 4 B = 65,536 B (64 KiB), strictly below the .NET 85,000 B
// Large Object Heap threshold so chunks live on the compacting Small Object Heap with zero LOH fragmentation.
// Unallocated chunks read as default(MapTile) (Type=0, Light=0, Color=0, IsChanged=false).
// Chunks are allocated lazily on first non-zero write via lock-free Interlocked.CompareExchange so concurrent
// writers (e.g. LightingEngine.ExportToMiniMap Parallel.For) are race-free.
public sealed class SparseWorldMapStorage
{
	public const int ChunkShift = 7;
	public const int ChunkSize = 1 << ChunkShift;   // 128
	public const int ChunkMask = ChunkSize - 1;     // 127
	public const int ChunkArea = ChunkSize * ChunkSize; // 16384 (65,536 B < 85,000 B LOH)

	public readonly int MaxWidth;
	public readonly int MaxHeight;
	public readonly int ChunksX;
	public readonly int ChunksY;
	private readonly MapTile[][] _chunks;
	private int _allocatedChunks;

	public SparseWorldMapStorage(int maxWidth, int maxHeight)
	{
		if (maxWidth < 0 || maxHeight < 0)
			throw new OverflowException();
		MaxWidth = maxWidth;
		MaxHeight = maxHeight;
		ChunksX = (maxWidth + ChunkMask) >> ChunkShift;
		ChunksY = (maxHeight + ChunkMask) >> ChunkShift;
		_chunks = new MapTile[ChunksX * ChunksY][];
	}

	public int AllocatedChunkCount => Volatile.Read(ref _allocatedChunks);
	public int TotalChunkCount => _chunks.Length;
	public long AllocatedBytes => (long)_chunks.Length * IntPtr.Size + (long)Volatile.Read(ref _allocatedChunks) * (ChunkArea * 4L);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool IsZero(MapTile tile)
	{
		return tile.Type == 0 && tile.Light == 0 && tile.Color == 0 && !tile.IsChanged;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private MapTile[] AllocateChunk(int ci)
	{
		MapTile[] created = new MapTile[ChunkArea];
		MapTile[] existing = Interlocked.CompareExchange(ref _chunks[ci], created, null);
		if (existing != null)
			return existing;
		Interlocked.Increment(ref _allocatedChunks);
		return created;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public MapTile Get(int x, int y)
	{
		if ((uint)x >= (uint)MaxWidth || (uint)y >= (uint)MaxHeight)
			throw new IndexOutOfRangeException();
		MapTile[] chunk = Volatile.Read(ref _chunks[(x >> ChunkShift) * ChunksY + (y >> ChunkShift)]);
		if (chunk == null)
			return default(MapTile);
		return chunk[((x & ChunkMask) << ChunkShift) | (y & ChunkMask)];
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void ConsumeUpdate(int x, int y)
	{
		if ((uint)x >= (uint)MaxWidth || (uint)y >= (uint)MaxHeight)
			throw new IndexOutOfRangeException();
		MapTile[] chunk = Volatile.Read(ref _chunks[(x >> ChunkShift) * ChunksY + (y >> ChunkShift)]);
		if (chunk == null)
			return;
		chunk[((x & ChunkMask) << ChunkShift) | (y & ChunkMask)].IsChanged = false;
	}

	public void Update(int x, int y, byte light)
	{
		if ((uint)x >= (uint)MaxWidth || (uint)y >= (uint)MaxHeight)
			throw new IndexOutOfRangeException();
		MapTile tile = MapHelper.CreateMapTile(x, y, light);
		int ci = (x >> ChunkShift) * ChunksY + (y >> ChunkShift);
		MapTile[] chunk = Volatile.Read(ref _chunks[ci]);
		if (chunk == null)
		{
			if (IsZero(tile))
				return;
			chunk = AllocateChunk(ci);
		}
		chunk[((x & ChunkMask) << ChunkShift) | (y & ChunkMask)] = tile;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetTile(int x, int y, ref MapTile tile)
	{
		if ((uint)x >= (uint)MaxWidth || (uint)y >= (uint)MaxHeight)
			throw new IndexOutOfRangeException();
		int ci = (x >> ChunkShift) * ChunksY + (y >> ChunkShift);
		MapTile[] chunk = Volatile.Read(ref _chunks[ci]);
		if (chunk == null)
		{
			if (IsZero(tile))
				return;
			chunk = AllocateChunk(ci);
		}
		chunk[((x & ChunkMask) << ChunkShift) | (y & ChunkMask)] = tile;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool IsRevealed(int x, int y)
	{
		if ((uint)x >= (uint)MaxWidth || (uint)y >= (uint)MaxHeight)
			throw new IndexOutOfRangeException();
		MapTile[] chunk = Volatile.Read(ref _chunks[(x >> ChunkShift) * ChunksY + (y >> ChunkShift)]);
		if (chunk == null)
			return false;
		return chunk[((x & ChunkMask) << ChunkShift) | (y & ChunkMask)].Light > 0;
	}

	public bool UpdateLighting(int x, int y, byte light)
	{
		if ((uint)x >= (uint)MaxWidth || (uint)y >= (uint)MaxHeight)
			throw new IndexOutOfRangeException();
		int ci = (x >> ChunkShift) * ChunksY + (y >> ChunkShift);
		MapTile[] chunk = Volatile.Read(ref _chunks[ci]);
		if (chunk == null)
		{
			if (light == 0)
				return false;
			MapTile created = MapHelper.CreateMapTile(x, y, light);
			MapTile empty = default(MapTile);
			if (created.Equals(ref empty))
				return false;
			chunk = AllocateChunk(ci);
			chunk[((x & ChunkMask) << ChunkShift) | (y & ChunkMask)] = created;
			return true;
		}
		int li = ((x & ChunkMask) << ChunkShift) | (y & ChunkMask);
		MapTile other = chunk[li];
		if (light == 0 && other.Light == 0)
			return false;
		MapTile mapTile = MapHelper.CreateMapTile(x, y, light > other.Light ? light : other.Light);
		if (mapTile.Equals(ref other))
			return false;
		chunk[li] = mapTile;
		return true;
	}

	public bool UpdateType(int x, int y)
	{
		if ((uint)x >= (uint)MaxWidth || (uint)y >= (uint)MaxHeight)
			throw new IndexOutOfRangeException();
		int ci = (x >> ChunkShift) * ChunksY + (y >> ChunkShift);
		MapTile[] chunk = Volatile.Read(ref _chunks[ci]);
		if (chunk == null)
		{
			MapTile created = MapHelper.CreateMapTile(x, y, 0);
			MapTile empty = default(MapTile);
			if (created.Equals(ref empty))
				return false;
			chunk = AllocateChunk(ci);
			chunk[((x & ChunkMask) << ChunkShift) | (y & ChunkMask)] = created;
			return true;
		}
		int li = ((x & ChunkMask) << ChunkShift) | (y & ChunkMask);
		MapTile mapTile = MapHelper.CreateMapTile(x, y, chunk[li].Light);
		if (mapTile.Equals(ref chunk[li]))
			return false;
		chunk[li] = mapTile;
		return true;
	}

	public void Clear()
	{
		Array.Clear(_chunks, 0, _chunks.Length);
		Volatile.Write(ref _allocatedChunks, 0);
	}

	public void ClearEdges()
	{
		int edge = WorldMap.BlackEdgeWidth;
		if (MaxWidth <= 0 || MaxHeight <= 0)
			return;
		int topEnd = edge < MaxHeight ? edge : MaxHeight;
		ClearRect(0, 0, MaxWidth, topEnd);
		int botStart = MaxHeight - edge;
		if (botStart < 0) botStart = 0;
		ClearRect(0, botStart, MaxWidth, MaxHeight);
		int midStartY = edge;
		int midEndY = MaxHeight - edge;
		if (midEndY > midStartY)
		{
			int leftEnd = edge < MaxWidth ? edge : MaxWidth;
			ClearRect(0, midStartY, leftEnd, midEndY);
			int rightStart = MaxWidth - edge;
			if (rightStart < 0) rightStart = 0;
			ClearRect(rightStart, midStartY, MaxWidth, midEndY);
		}
	}

	private void ClearRect(int x0, int y0, int x1, int y1)
	{
		if (x0 >= x1 || y0 >= y1)
			return;
		int cx0 = x0 >> ChunkShift;
		int cx1 = (x1 - 1) >> ChunkShift;
		int cy0 = y0 >> ChunkShift;
		int cy1 = (y1 - 1) >> ChunkShift;
		for (int cx = cx0; cx <= cx1; cx++)
		{
			int bx = cx << ChunkShift;
			int sx = x0 > bx ? x0 - bx : 0;
			int ex = x1 < bx + ChunkSize ? x1 - bx : ChunkSize;
			int rowBase = cx * ChunksY;
			for (int cy = cy0; cy <= cy1; cy++)
			{
				MapTile[] chunk = Volatile.Read(ref _chunks[rowBase + cy]);
				if (chunk == null)
					continue;
				int by = cy << ChunkShift;
				int sy = y0 > by ? y0 - by : 0;
				int ey = y1 < by + ChunkSize ? y1 - by : ChunkSize;
				for (int lx = sx; lx < ex; lx++)
				{
					int colBase = lx << ChunkShift;
					for (int ly = sy; ly < ey; ly++)
						chunk[colBase | ly].Clear();
				}
			}
		}
	}

	// Returns true when every tile in [startX, startX+width) x [startY, startY+height) has Type == 0 && Color == 0.
	// Skips unallocated chunks in O(1), making blank-section detection nearly free on sparse x10 worlds.
	public bool IsRegionBlank(int startX, int startY, int width, int height)
	{
		if (width <= 0 || height <= 0)
			return true;
		int x0 = startX < 0 ? 0 : startX;
		int y0 = startY < 0 ? 0 : startY;
		int x1 = startX + width;
		int y1 = startY + height;
		if (x1 > MaxWidth) x1 = MaxWidth;
		if (y1 > MaxHeight) y1 = MaxHeight;
		if (x0 >= x1 || y0 >= y1)
			return true;

		int cx0 = x0 >> ChunkShift;
		int cx1 = (x1 - 1) >> ChunkShift;
		int cy0 = y0 >> ChunkShift;
		int cy1 = (y1 - 1) >> ChunkShift;
		for (int cx = cx0; cx <= cx1; cx++)
		{
			int bx = cx << ChunkShift;
			int sx = x0 > bx ? x0 - bx : 0;
			int ex = x1 < bx + ChunkSize ? x1 - bx : ChunkSize;
			int rowBase = cx * ChunksY;
			for (int cy = cy0; cy <= cy1; cy++)
			{
				MapTile[] chunk = Volatile.Read(ref _chunks[rowBase + cy]);
				if (chunk == null)
					continue;
				int by = cy << ChunkShift;
				int sy = y0 > by ? y0 - by : 0;
				int ey = y1 < by + ChunkSize ? y1 - by : ChunkSize;
				for (int lx = sx; lx < ex; lx++)
				{
					int colBase = lx << ChunkShift;
					for (int ly = sy; ly < ey; ly++)
					{
						MapTile tile = chunk[colBase | ly];
						if (tile.Type != 0 || tile.Color != 0)
							return false;
					}
				}
			}
		}
		return true;
	}

	// Returns true when any tile in [startX, startX+width) x [startY, startY+height) has Light > 0.
	public bool HasRevealedInRect(int startX, int startY, int width, int height)
	{
		if (width <= 0 || height <= 0)
			return false;
		int x0 = startX < 0 ? 0 : startX;
		int y0 = startY < 0 ? 0 : startY;
		int x1 = startX + width;
		int y1 = startY + height;
		if (x1 > MaxWidth) x1 = MaxWidth;
		if (y1 > MaxHeight) y1 = MaxHeight;
		if (x0 >= x1 || y0 >= y1)
			return false;

		int cx0 = x0 >> ChunkShift;
		int cx1 = (x1 - 1) >> ChunkShift;
		int cy0 = y0 >> ChunkShift;
		int cy1 = (y1 - 1) >> ChunkShift;
		for (int cx = cx0; cx <= cx1; cx++)
		{
			int bx = cx << ChunkShift;
			int sx = x0 > bx ? x0 - bx : 0;
			int ex = x1 < bx + ChunkSize ? x1 - bx : ChunkSize;
			int rowBase = cx * ChunksY;
			for (int cy = cy0; cy <= cy1; cy++)
			{
				MapTile[] chunk = Volatile.Read(ref _chunks[rowBase + cy]);
				if (chunk == null)
					continue;
				int by = cy << ChunkShift;
				int sy = y0 > by ? y0 - by : 0;
				int ey = y1 < by + ChunkSize ? y1 - by : ChunkSize;
				for (int lx = sx; lx < ex; lx++)
				{
					int colBase = lx << ChunkShift;
					for (int ly = sy; ly < ey; ly++)
					{
						if (chunk[colBase | ly].Light > 0)
							return true;
					}
				}
			}
		}
		return false;
	}
}
