using System;
using System.IO;
using System.IO.Compression;
using System.Runtime;
using System.Security.Cryptography;
using System.Threading;
using Terraria;
using Terraria.IO;
using Terraria.Localization;
using Terraria.Map;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Terraria.Social;
using Terraria.Utilities;

namespace DingDongCore;

// Engine-level RAM optimization runtime merged into tModLoader.dll (DingDong S75, own11-ram).
// Every optimization has an independent env-var killswitch (=0 disables it at runtime) and exposes
// a clean reflection API on DingDongCore.CoreRam so mod-side systems can coordinate without clashes.
public static class CoreRam
{
	// ---- Killswitches (all ON by default; set env var to "0" to revert to vanilla behavior) ----
	public static readonly bool SparseWorldMapEnabled = EnvEnabled("DINGDONG_CORE_SPARSEMAP");
	public static readonly bool TagIoStreamingEnabled = EnvEnabled("DINGDONG_CORE_TAGIO_STREAM");
	public static readonly bool TagIoWriteStreamingEnabled = EnvEnabled("DINGDONG_CORE_TAGIO_WRITE");
	public static readonly bool WorldSaveStreamingEnabled = EnvEnabled("DINGDONG_CORE_WORLDSAVE_STREAM");
	public static readonly bool MapIoStreamingEnabled = EnvEnabled("DINGDONG_CORE_MAPIO_STREAM");
	public static readonly bool LazyNetBuffersEnabled = EnvEnabled("DINGDONG_CORE_LAZY_NETBUF");
	public static readonly bool TileDataReuseEnabled = EnvEnabled("DINGDONG_CORE_TILEDATA_REUSE");
	public static readonly bool GcSafePointsEnabled = EnvEnabled("DINGDONG_CORE_GC_SAFEPOINTS");

	public static int SparseWorldMapChunkSize => SparseWorldMapStorage.ChunkSize;

	private static bool EnvEnabled(string name)
	{
		string v = Environment.GetEnvironmentVariable(name);
		return v == null || v.Trim() != "0";
	}

	// ---- 1. Sparse WorldMap API (rule r9.sparsemap fills GetSparseStorage body with direct ldfld) ----

	// Replaced by r9.sparsemap to read WorldMap._ddSparse directly with zero reflection overhead.
	public static SparseWorldMapStorage GetSparseStorage(WorldMap map) => null;

	public static bool IsSparseWorldMap(WorldMap map) => GetSparseStorage(map) != null;

	public static int GetAllocatedChunkCount(WorldMap map)
	{
		SparseWorldMapStorage s = GetSparseStorage(map);
		return s != null ? s.AllocatedChunkCount : 0;
	}

	public static int GetTotalChunkCount(WorldMap map)
	{
		SparseWorldMapStorage s = GetSparseStorage(map);
		return s != null ? s.TotalChunkCount : 0;
	}

	public static long GetAllocatedBytes(WorldMap map)
	{
		SparseWorldMapStorage s = GetSparseStorage(map);
		return s != null ? s.AllocatedBytes : 0L;
	}

	public static bool IsRegionBlank(WorldMap map, int startX, int startY, int width, int height)
	{
		SparseWorldMapStorage s = GetSparseStorage(map);
		if (s != null)
			return s.IsRegionBlank(startX, startY, width, height);
		if (map == null || width <= 0 || height <= 0)
			return true;
		int x0 = startX < 0 ? 0 : startX;
		int y0 = startY < 0 ? 0 : startY;
		int x1 = startX + width;
		int y1 = startY + height;
		if (x1 > map.MaxWidth) x1 = map.MaxWidth;
		if (y1 > map.MaxHeight) y1 = map.MaxHeight;
		for (int x = x0; x < x1; x++)
		{
			for (int y = y0; y < y1; y++)
			{
				MapTile tile = map[x, y];
				if (tile.Type != 0 || tile.Color != 0)
					return false;
			}
		}
		return true;
	}

	public static bool HasRevealedInRect(WorldMap map, int startX, int startY, int width, int height)
	{
		SparseWorldMapStorage s = GetSparseStorage(map);
		if (s != null)
			return s.HasRevealedInRect(startX, startY, width, height);
		if (map == null || width <= 0 || height <= 0)
			return false;
		int x0 = startX < 0 ? 0 : startX;
		int y0 = startY < 0 ? 0 : startY;
		int x1 = startX + width;
		int y1 = startY + height;
		if (x1 > map.MaxWidth) x1 = map.MaxWidth;
		if (y1 > map.MaxHeight) y1 = map.MaxHeight;
		for (int x = x0; x < x1; x++)
		{
			for (int y = y0; y < y1; y++)
			{
				if (map.IsRevealed(x, y))
					return true;
			}
		}
		return false;
	}

	public static void ReleaseWorldMapChunks(WorldMap map)
	{
		SparseWorldMapStorage s = GetSparseStorage(map);
		if (s != null)
			s.Clear();
	}

	// ---- 2. Streaming TagIO.FromStream + WorldIO.Load (rule r9.tagio.stream) ----

	// Replaces TagIO.FromStream's giant undisposed MemoryStream(1<<20) + CopyTo() buffer with a
	// 64 KiB BufferedStream over GZipStream. Eliminates up to ~1 GiB LOH spike during x10 .twld load.
	public static bool TryTagFromStream(Stream stream, bool compressed, out TagCompound tag)
	{
		if (!TagIoStreamingEnabled || !compressed)
		{
			tag = null;
			return false;
		}
		using (GZipStream gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true))
		using (BufferedStream buffered = new BufferedStream(gzip, 65536))
		using (BigEndianReader reader = new BigEndianReader(buffered))
		{
			tag = TagIO.Read(reader);
			return true;
		}
	}

	// Replaces WorldIO.Load's ReadAllBytes + ToMemoryStream with direct FileStream streaming for local saves.
	public static TagCompound ReadWorldTag(string path, bool isCloudSave)
	{
		if (!TagIoStreamingEnabled || isCloudSave)
		{
			byte[] buf = FileUtilities.ReadAllBytes(path, isCloudSave);
			if (buf.Length < 2 || buf[0] != 0x1F || buf[1] != 0x8B)
				throw new IOException(Path.GetFileName(path) + ":: File Corrupted during Last Save Step. Aborting... ERROR: Missing NBT Header");
			return TagIO.FromStream(buf.ToMemoryStream(), compressed: true);
		}
		using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan))
		{
			int b0 = fs.ReadByte();
			int b1 = fs.ReadByte();
			if (b0 != 0x1F || b1 != 0x8B)
				throw new IOException(Path.GetFileName(path) + ":: File Corrupted during Last Save Step. Aborting... ERROR: Missing NBT Header");
			fs.Position = 0;
			return TagIO.FromStream(fs, compressed: true);
		}
	}

	// ---- 3. Streaming FileUtilities.WriteTagCompound (rule r9.tagio.writesave) ----

	private sealed class HashingWriteStream : Stream
	{
		private readonly Stream _inner;
		private readonly IncrementalHash _hash;
		public byte FirstByte;
		public byte SecondByte;
		public long BytesWritten;

		public HashingWriteStream(Stream inner, IncrementalHash hash)
		{
			_inner = inner;
			_hash = hash;
		}

		public override bool CanRead => false;
		public override bool CanSeek => false;
		public override bool CanWrite => true;
		public override long Length => BytesWritten;
		public override long Position { get => BytesWritten; set => throw new NotSupportedException(); }
		public override void Flush() => _inner.Flush();
		public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();

		public override void Write(byte[] buffer, int offset, int count)
		{
			if (count <= 0)
				return;
			if (BytesWritten == 0)
			{
				FirstByte = buffer[offset];
				if (count > 1)
					SecondByte = buffer[offset + 1];
			}
			else if (BytesWritten == 1)
			{
				SecondByte = buffer[offset];
			}
			BytesWritten += count;
			_hash.AppendData(buffer, offset, count);
			_inner.Write(buffer, offset, count);
		}

		public override void WriteByte(byte value)
		{
			if (BytesWritten == 0) FirstByte = value;
			else if (BytesWritten == 1) SecondByte = value;
			BytesWritten++;
			byte[] single = new byte[1];
			single[0] = value;
			_hash.AppendData(single, 0, 1);
			_inner.WriteByte(value);
		}
	}

	private static bool VerifyFileSha256(string path, byte[] expectedHash, long expectedLength)
	{
		try
		{
			using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan))
			{
				if (fs.Length != expectedLength)
					return false;
				using (IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
				{
					byte[] buf = new byte[65536];
					int n;
					while ((n = fs.Read(buf, 0, buf.Length)) > 0)
						hasher.AppendData(buf, 0, n);
					byte[] actual = hasher.GetHashAndReset();
					if (actual.Length != expectedHash.Length)
						return false;
					for (int i = 0; i < actual.Length; i++)
						if (actual[i] != expectedHash[i])
							return false;
					return true;
				}
			}
		}
		catch
		{
			return false;
		}
	}

	private static void WriteTagToLocalFile(string path, TagCompound tag, out byte b0, out byte b1, out long length, out byte[] sha256)
	{
		string parent = FileUtilities.GetParentFolderPath(path);
		if (parent != "")
			Utils.TryCreatingDirectory(parent);
		FileUtilities.RemoveReadOnlyAttribute(path);
		using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
		using (IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
		using (HashingWriteStream hws = new HashingWriteStream(fs, hasher))
		{
			TagIO.ToStream(tag, hws, compress: true);
			hws.Flush();
			b0 = hws.FirstByte;
			b1 = hws.SecondByte;
			length = hws.BytesWritten;
			sha256 = hasher.GetHashAndReset();
		}
	}

	public static bool TryWriteTagCompoundStreaming(string path, bool isCloud, TagCompound tag, out bool result)
	{
		if (!TagIoWriteStreamingEnabled || isCloud)
		{
			result = false;
			return false;
		}
		string fileName = Path.GetFileName(path);
		string tmpPath = path + ".ddtmp";
		try
		{
			WriteTagToLocalFile(tmpPath, tag, out byte b0, out byte b1, out long len, out byte[] hash);
			if (len < 2 || b0 != 0x1F || b1 != 0x8B)
			{
				SafeReplaceFile(tmpPath, path + ".corr");
				throw new IOException("Detected Corrupted Save Stream attempt.\nAborting to avoid " + fileName + " corruption.\nYour last successful save will be kept. ERROR: Stream Missing NBT Header.");
			}
			// Attempt 1
			SafeReplaceFile(tmpPath, path);
			if (VerifyFileSha256(path, hash, len))
			{
				result = true;
				return true;
			}
			// Attempt 2 (matches vanilla FileUtilities.WriteTagCompound retry semantics)
			Logging.PublicLogger.Warn("Detected failed save for " + fileName + ". Re-attempting after 2 seconds");
			Thread.Sleep(2000);
			WriteTagToLocalFile(path, tag, out b0, out b1, out len, out hash);
			if (!VerifyFileSha256(path, hash, len))
				throw new IOException("Unable to save current progress.\nAborting to avoid " + fileName + " corruption.\nYour last successful save will be kept. ERROR: Stream Missing NBT Header.");
			result = true;
			return true;
		}
		finally
		{
			TryDeleteFile(tmpPath);
		}
	}

	// ---- 4. Streaming WorldFile.InternalSaveWorld (rule r9.worldsave.stream) ----

	[CoreLink("Terraria.IO.WorldFile::DoRollingBackups(System.String)")]
	private static void DoRollingBackupsLink(string backupWorldWritePath) => throw new NotSupportedException();

	[CoreLink("Terraria.ModLoader.IO.WorldIO::Save(System.String,System.Boolean)")]
	private static void WorldIoSaveLink(string path, bool isCloudSave) => throw new NotSupportedException();

	// Runs inside WorldFile.InternalSaveWorld right before `new MemoryStream(7000000)`.
	// Streams local .wld directly to .ddtmp -> validates via FileStream -> OS backup + atomic replace.
	// Eliminates ~350-460 MiB of LOH allocations on x10 world saves.
	public static bool TryWriteAndValidateLocalWorld(bool useCloudSaving)
	{
		if (!WorldSaveStreamingEnabled || useCloudSaving)
			return false;
		string worldPath = Main.worldPathName;
		if (string.IsNullOrEmpty(worldPath))
			return false;

		string tmpPath = worldPath + ".ddtmp";
		try
		{
			string parent = FileUtilities.GetParentFolderPath(worldPath);
			if (parent != "")
				Utils.TryCreatingDirectory(parent);

			using (FileStream writeFs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144))
			using (BinaryWriter writer = new BinaryWriter(writeFs))
			{
				WorldFile.SaveWorld_Version2(writer);
				writer.Flush();
			}

			bool validated = true;
			if (Main.validateSaves)
			{
				using (FileStream readFs = new FileStream(tmpPath, FileMode.Open, FileAccess.Read, FileShare.Read, 262144, FileOptions.SequentialScan))
				using (BinaryReader fileIO = new BinaryReader(readFs))
				{
					if (!WorldFile.ValidateWorld(fileIO))
					{
						Logging.PublicLogger.Error("ValidateWorld failed. A bug in WorldFile.Save has produced an invalid file. Step through with a debugger to find out where ValidateWorld returns false.");
						validated = false;
					}
				}
			}

			if (validated)
			{
				bool hadOld = File.Exists(worldPath);
				string bakPath = null;
				if (hadOld)
				{
					bakPath = worldPath + ".bak";
					Main.statusText = Lang.gen[50].Value;
				}
				DoRollingBackupsLink(bakPath);
				if (hadOld && bakPath != null)
					SafeCopyOrMoveForBackup(worldPath, bakPath);
				SafeReplaceFile(tmpPath, worldPath);

				Main.statusText = Language.GetTextValue("tModLoader.SavingModdedWorldData");
				WorldIoSaveLink(worldPath, false);
			}
			else
			{
				TryDeleteFile(tmpPath);
			}
			return true;
		}
		catch
		{
			TryDeleteFile(tmpPath);
			throw;
		}
	}

	// ---- 5. Streaming WorldMap.Load, MapIO.ReadModFile, MapIO.WriteModFile (rule r9.mapio.stream) ----

	[CoreLink("Terraria.ModLoader.IO.MapIO::ReadModMap(System.IO.BinaryReader)")]
	private static void ReadModMapLink(BinaryReader reader) => throw new NotSupportedException();

	[CoreLink("Terraria.ModLoader.IO.MapIO::WriteModMap(System.IO.BinaryWriter)")]
	private static bool WriteModMapLink(BinaryWriter writer) => throw new NotSupportedException();

	public static Stream OpenMapReadStream(string path, bool isCloudSave)
	{
		if (!MapIoStreamingEnabled || isCloudSave)
			return FileUtilities.ReadAllBytes(path, isCloudSave).ToMemoryStream();
		return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
	}

	public static bool TryReadModMapFile(string path, bool isCloudSave)
	{
		if (!MapIoStreamingEnabled || isCloudSave)
			return false;
		using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan))
		using (BinaryReader reader = new BinaryReader(fs))
		{
			ReadModMapLink(reader);
		}
		return true;
	}

	public static bool TryWriteModMapFile(string path, bool isCloudSave)
	{
		if (!MapIoStreamingEnabled || isCloudSave)
			return false;
		string tmpPath = path + ".ddtmp";
		bool hasModData;
		try
		{
			string parent = FileUtilities.GetParentFolderPath(path);
			if (parent != "")
				Utils.TryCreatingDirectory(parent);
			using (FileStream fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
			using (BinaryWriter writer = new BinaryWriter(fs))
			{
				hasModData = WriteModMapLink(writer);
				writer.Flush();
			}
			if (hasModData)
			{
				SafeReplaceFile(tmpPath, path);
			}
			else
			{
				TryDeleteFile(tmpPath);
				if (File.Exists(path))
					File.Delete(path);
			}
			return true;
		}
		catch
		{
			TryDeleteFile(tmpPath);
			throw;
		}
	}

	// ---- 6. Lazy Dedicated Server MessageBuffer Pool (rule r9.netbuf.lazy) ----

	private static byte[] _sharedReadBuffer;
	private static byte[] _sharedWriteBuffer;
	private static bool _useSharedCtorBuffers;

	private static bool IsSubworldProcess()
	{
		return Program.LaunchParameters != null && Program.LaunchParameters.ContainsKey("-subworld");
	}

	public static byte[] AllocMessageReadBuffer()
	{
		if (_useSharedCtorBuffers && _sharedReadBuffer != null)
			return _sharedReadBuffer;
		return new byte[MessageBuffer.readBufferMax];
	}

	public static byte[] AllocMessageWriteBuffer()
	{
		if (_useSharedCtorBuffers && _sharedWriteBuffer != null)
			return _sharedWriteBuffer;
		return new byte[MessageBuffer.writeBufferMax];
	}

	// Runs at entry of Netplay.Initialize(). On dedServ (non-subworld), avoids allocating 512 LOH byte[]
	// arrays (~64 MiB) for unconnected slots 0..255 by sharing one 131070-byte placeholder pair.
	public static bool TryInitializeNetplay()
	{
		if (!LazyNetBuffersEnabled || !Main.dedServ || IsSubworldProcess())
			return false;
		if (_sharedReadBuffer == null)
			_sharedReadBuffer = new byte[MessageBuffer.readBufferMax];
		if (_sharedWriteBuffer == null)
			_sharedWriteBuffer = new byte[MessageBuffer.writeBufferMax];

		_useSharedCtorBuffers = true;
		try
		{
			for (int i = 0; i < 256; i++)
			{
				Netplay.Clients[i] = new RemoteClient();
				MessageBuffer mb = new MessageBuffer();
				mb.whoAmI = i;
				NetMessage.buffer[i] = mb;
			}
		}
		finally
		{
			_useSharedCtorBuffers = false;
		}

		// Slot 256 (broadcast writer) always gets its own private buffers.
		MessageBuffer broadcast = new MessageBuffer();
		broadcast.whoAmI = 256;
		NetMessage.buffer[256] = broadcast;
		return true;
	}

	// Called in Netplay.OnConnectionAccepted right after Clients[slot].Socket = client.
	public static void GrantClientSlotBuffers(int slot)
	{
		if (!LazyNetBuffersEnabled || !Main.dedServ || _sharedReadBuffer == null)
			return;
		if ((uint)slot >= 256u)
			return;
		MessageBuffer mb = NetMessage.buffer[slot];
		if (mb == null)
			return;
		lock (mb)
		{
			if (!ReferenceEquals(mb.readBuffer, _sharedReadBuffer) && !ReferenceEquals(mb.writeBuffer, _sharedWriteBuffer))
				return;
			mb.readBuffer = new byte[MessageBuffer.readBufferMax];
			mb.writeBuffer = new byte[MessageBuffer.writeBufferMax];
			mb.totalData = 0;
			mb.checkBytes = false;
			mb.ResetReader();
			mb.ResetWriter();
		}
	}

	// Called at the end of RemoteClient.Reset() after Socket.Close().
	// Returns disconnected slot's 256 KiB LOH arrays back to the shared placeholder.
	public static void ReleaseClientSlotBuffers(RemoteClient client)
	{
		if (!LazyNetBuffersEnabled || !Main.dedServ || _sharedReadBuffer == null || client == null)
			return;
		int slot = client.Id;
		if ((uint)slot >= 256u)
			return;
		if (client.IsConnected())
			return;
		MessageBuffer mb = NetMessage.buffer[slot];
		if (mb == null)
			return;
		lock (mb)
		{
			if (ReferenceEquals(mb.readBuffer, _sharedReadBuffer) && ReferenceEquals(mb.writeBuffer, _sharedWriteBuffer))
				return;
			mb.readBuffer = _sharedReadBuffer;
			mb.writeBuffer = _sharedWriteBuffer;
			mb.totalData = 0;
			mb.checkBytes = false;
			mb.ResetReader();
			mb.ResetWriter();
		}
	}

	// ---- 7. Engine GC Safe-Points (rule r9.gc.safepoints) ----

	private static long _lastCompactTick;
	private const long CompactCooldownMs = 5000;

	public static void CompactLoh(string reason)
	{
		if (!GcSafePointsEnabled || !Environment.Is64BitProcess)
			return;
		long now = Environment.TickCount64;
		long prev = Volatile.Read(ref _lastCompactTick);
		if (prev != 0 && now - prev < CompactCooldownMs)
			return;
		if (Interlocked.CompareExchange(ref _lastCompactTick, now, prev) != prev)
			return;

		try
		{
			long before = GC.GetTotalMemory(forceFullCollection: false);
			GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
			GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
			long after = GC.GetTotalMemory(forceFullCollection: false);
			long freed = before > after ? before - after : 0L;
			Logging.PublicLogger.Info("DINGDONG_CORE_GC|reason=" + (reason ?? "manual") + "|before=" + before + "|after=" + after + "|freed=" + freed);
		}
		catch (Exception)
		{
		}
	}

	public static void OnPostModLoad()
	{
		CompactLoh("post-mod-load");
	}

	public static void OnPostWorldLoad()
	{
		if (WorldGen.loadSuccess && !WorldGen.loadFailed)
			CompactLoh(Main.dedServ ? "server-post-load" : "client-post-load");
	}

	public static void OnSaveAndQuit()
	{
		CompactLoh("save-and-quit");
	}

	// ---- File helpers ----

	private static void SafeReplaceFile(string src, string dst)
	{
		FileUtilities.RemoveReadOnlyAttribute(dst);
		try
		{
			File.Move(src, dst, overwrite: true);
		}
		catch (IOException)
		{
			File.Copy(src, dst, overwrite: true);
			TryDeleteFile(src);
		}
	}

	private static void SafeCopyOrMoveForBackup(string src, string bak)
	{
		FileUtilities.RemoveReadOnlyAttribute(bak);
		try
		{
			File.Move(src, bak, overwrite: true);
		}
		catch (IOException)
		{
			File.Copy(src, bak, overwrite: true);
		}
	}

	private static void TryDeleteFile(string path)
	{
		try
		{
			if (File.Exists(path))
				File.Delete(path);
		}
		catch (Exception)
		{
		}
	}
}
