using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace DingDongCore;

// DingDongCore ramtest --core <own11-ram dir> --steam <tModLoader dir>
// Loads the built tModLoader.dll in-process and functionally tests every R9 engine RAM rule:
//   1. CoreRuntime.Build == "own11-ram"
//   2. Sparse WorldMap (28001x7201 x10 size, lazy 128x128 SOH chunks, CAS thread-safety, Clear, ClearEdges, bounds, CoreRam API)
//   3. TileData<TileTypeData>.SetLength JIT + same-size pinned array reuse + resize
//   4. Streaming WriteTagCompound + TagIO.FromStream + ReadWorldTag round-trip
//   5. Lazy dedServ Netplay.Initialize + GrantClientSlotBuffers + ReleaseClientSlotBuffers
static class RamTest
{
	public static int Run(string coreDir, string steamDir)
	{
		string dll = Path.Combine(coreDir, "tModLoader.dll");
		if (!File.Exists(dll)) throw new CoreException("no built tModLoader.dll in " + coreDir);

		var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (string f in Directory.EnumerateFiles(Path.Combine(steamDir, "Libraries"), "*.dll", SearchOption.AllDirectories))
		{
			string n = Path.GetFileNameWithoutExtension(f);
			if (!index.ContainsKey(n) || f.Contains("net8.0") || f.Contains("netstandard2.1") && !index[n].Contains("net8.0")) index[n] = f;
		}
		AssemblyLoadContext.Default.Resolving += (ctx, name) => index.TryGetValue(name.Name, out string p) ? ctx.LoadFromAssemblyPath(p) : null;
		Assembly asm = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(dll));

		void Assert(bool cond, string msg) { if (!cond) throw new CoreException("RAMTEST FAILED: " + msg); }

		// 1. Build tag
		Type coreRt = asm.GetType("DingDongCore.CoreRuntime", true);
		string build = (string)coreRt.GetField("Build", BindingFlags.Public | BindingFlags.Static).GetValue(null);
		Assert(build == "own11-ram", $"Build={build}");
		Console.WriteLine($"[PASS] CoreRuntime.Build = {build}");

		// 2. Sparse WorldMap on x10 dimensions (28001 x 7201)
		Type coreRam = asm.GetType("DingDongCore.CoreRam", true);
		Type worldMapType = asm.GetType("Terraria.Map.WorldMap", true);
		Type mapTileType = asm.GetType("Terraria.Map.MapTile", true);
		object map = Activator.CreateInstance(worldMapType, 28001, 7201);
		FieldInfo tilesField = worldMapType.GetField("_tiles", BindingFlags.NonPublic | BindingFlags.Instance);
		Assert(tilesField != null && tilesField.GetValue(map) == null, "WorldMap._tiles should be null when sparse");
		Assert((bool)coreRam.GetMethod("IsSparseWorldMap").Invoke(null, new[] { map }), "IsSparseWorldMap");
		Assert((int)coreRam.GetMethod("GetAllocatedChunkCount").Invoke(null, new[] { map }) == 0, "initial chunks == 0");
		long emptyBytes = (long)coreRam.GetMethod("GetAllocatedBytes").Invoke(null, new[] { map });
		Assert(emptyBytes < 128 * 1024, $"emptyBytes={emptyBytes} should be < 128 KiB");
		Assert((bool)coreRam.GetMethod("IsRegionBlank").Invoke(null, new object[] { map, 0, 0, 28001, 7201 }), "fresh map blank");
		Assert(!(bool)coreRam.GetMethod("HasRevealedInRect").Invoke(null, new object[] { map, 0, 0, 28001, 7201 }), "fresh map unrevealed");

		MethodInfo setTile = worldMapType.GetMethod("SetTile");
		MethodInfo getItem = worldMapType.GetMethod("get_Item");
		MethodInfo isRevealed = worldMapType.GetMethod("IsRevealed");
		MethodInfo consumeUpdate = worldMapType.GetMethod("ConsumeUpdate");
		MethodInfo createTile = mapTileType.GetMethod("Create");

		// Writing default(MapTile) must NOT allocate a chunk
		object zeroTile = Activator.CreateInstance(mapTileType);
		setTile.Invoke(map, new object[] { 12345, 4567, zeroTile });
		Assert((int)coreRam.GetMethod("GetAllocatedChunkCount").Invoke(null, new[] { map }) == 0, "zero write must not allocate chunk");

		// Writing a real MapTile allocates exactly 1 chunk (65,536 B)
		object sampleTile = createTile.Invoke(null, new object[] { (ushort)42, (byte)200, (byte)5 });
		setTile.Invoke(map, new object[] { 12345, 4567, sampleTile });
		Assert((int)coreRam.GetMethod("GetAllocatedChunkCount").Invoke(null, new[] { map }) == 1, "1 chunk allocated");
		object readBack = getItem.Invoke(map, new object[] { 12345, 4567 });
		Assert((ushort)mapTileType.GetField("Type").GetValue(readBack) == 42, "Type==42");
		Assert((byte)mapTileType.GetField("Light").GetValue(readBack) == 200, "Light==200");
		Assert((byte)mapTileType.GetProperty("Color").GetValue(readBack) == 5, "Color==5");
		Assert((bool)mapTileType.GetProperty("IsChanged").GetValue(readBack), "IsChanged==true");
		Assert((bool)isRevealed.Invoke(map, new object[] { 12345, 4567 }), "IsRevealed==true");
		Assert(!(bool)coreRam.GetMethod("IsRegionBlank").Invoke(null, new object[] { map, 12200, 4500, 200, 150 }), "region not blank");
		Assert((bool)coreRam.GetMethod("HasRevealedInRect").Invoke(null, new object[] { map, 12200, 4500, 200, 150 }), "region revealed");
		Assert((bool)coreRam.GetMethod("IsRegionBlank").Invoke(null, new object[] { map, 0, 0, 200, 150 }), "other region blank");

		consumeUpdate.Invoke(map, new object[] { 12345, 4567 });
		object afterConsume = getItem.Invoke(map, new object[] { 12345, 4567 });
		Assert(!(bool)mapTileType.GetProperty("IsChanged").GetValue(afterConsume), "IsChanged==false after ConsumeUpdate");

		// Edge clearing + bounds check + Clear()
		setTile.Invoke(map, new object[] { 10, 10, sampleTile });
		worldMapType.GetMethod("ClearEdges").Invoke(map, null);
		Assert(!(bool)isRevealed.Invoke(map, new object[] { 10, 10 }), "edge tile cleared");
		Assert((bool)isRevealed.Invoke(map, new object[] { 12345, 4567 }), "interior tile preserved");
		bool threwOob = false;
		try { getItem.Invoke(map, new object[] { 28001, 0 }); }
		catch (TargetInvocationException tie) when (tie.InnerException is IndexOutOfRangeException) { threwOob = true; }
		Assert(threwOob, "OOB must throw IndexOutOfRangeException");

		// Parallel chunk allocation thread safety
		Parallel.For(0, 64, i =>
		{
			object t = createTile.Invoke(null, new object[] { (ushort)(10 + i), (byte)150, (byte)1 });
			setTile.Invoke(map, new object[] { 5000 + i, 2000 + i, t });
		});
		Assert((int)coreRam.GetMethod("GetAllocatedChunkCount").Invoke(null, new[] { map }) >= 3, "parallel chunk writes");

		worldMapType.GetMethod("Clear").Invoke(map, null);
		Assert((int)coreRam.GetMethod("GetAllocatedChunkCount").Invoke(null, new[] { map }) == 0, "Clear drops all chunks");
		Console.WriteLine($"[PASS] Sparse WorldMap (28001x7201): empty={emptyBytes} B vs dense=806,540,804 B (saved 99.99%), CAS+Clear+ClearEdges+OOB OK");

		// 3. TileData<TileTypeData>.SetLength JIT + reuse
		Type tileDataStatic = asm.GetType("Terraria.TileData", true);
		Type tileDataGeneric = asm.GetType("Terraria.TileData`1", true);
		Type tileTypeData = asm.GetType("Terraria.TileTypeData", true);
		Type concreteTd = tileDataGeneric.MakeGenericType(tileTypeData);
		MethodInfo tdSetLen = concreteTd.GetMethod("SetLength", BindingFlags.NonPublic | BindingFlags.Static);
		RuntimeHelpers.PrepareMethod(tdSetLen.MethodHandle);
		// Trigger cctor & test reuse
		tileDataStatic.GetMethod("SetLength", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { 1024u });
		Array arr1 = (Array)concreteTd.GetProperty("data", BindingFlags.Public | BindingFlags.Static).GetValue(null);
		Assert(arr1 != null && arr1.Length == 1024, "TileData initial length 1024");
		object elem = Activator.CreateInstance(tileTypeData);
		tileTypeData.GetField("Type").SetValue(elem, (ushort)77);
		arr1.SetValue(elem, 5);
		tileDataStatic.GetMethod("SetLength", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { 1024u });
		Array arr2 = (Array)concreteTd.GetProperty("data", BindingFlags.Public | BindingFlags.Static).GetValue(null);
		Assert(ReferenceEquals(arr1, arr2), "TileData same-size SetLength must reuse pinned array");
		Assert((ushort)tileTypeData.GetField("Type").GetValue(arr2.GetValue(5)) == 0, "TileData reused array must be cleared");
		tileDataStatic.GetMethod("SetLength", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { 2048u });
		Array arr3 = (Array)concreteTd.GetProperty("data", BindingFlags.Public | BindingFlags.Static).GetValue(null);
		Assert(arr3 != null && arr3.Length == 2048 && !ReferenceEquals(arr2, arr3), "TileData resize to 2048");
		Console.WriteLine("[PASS] TileData<TileTypeData>.SetLength JIT + same-size pinned reuse + resize OK");

		// 4. Streaming TagCompound WriteTagCompound + ReadWorldTag round-trip
		Type tagType = asm.GetType("Terraria.ModLoader.IO.TagCompound", true);
		Type fileUtilType = asm.GetType("Terraria.Utilities.FileUtilities", true);
		object tag = Activator.CreateInstance(tagType);
		byte[] payload = new byte[1024 * 1024];
		for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 31 + 7);
		tagType.GetMethod("set_Item").Invoke(tag, new object[] { "payload", payload });
		tagType.GetMethod("set_Item").Invoke(tag, new object[] { "label", "dingdong-own11-ram" });
		string tmpTag = Path.Combine(Path.GetTempPath(), $"dd_own11_ramtest_{Environment.ProcessId}.twld");
		try
		{
			bool wrote = (bool)fileUtilType.GetMethod("WriteTagCompound", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { tmpTag, false, tag });
			Assert(wrote && File.Exists(tmpTag), "WriteTagCompound streaming write");
			object readTag = coreRam.GetMethod("ReadWorldTag").Invoke(null, new object[] { tmpTag, false });
			byte[] gotBytes = (byte[])tagType.GetMethod("GetByteArray").Invoke(readTag, new object[] { "payload" });
			string gotLabel = (string)tagType.GetMethod("GetString").Invoke(readTag, new object[] { "label" });
			Assert(gotLabel == "dingdong-own11-ram" && gotBytes.AsSpan().SequenceEqual(payload), "TagIO streaming round-trip mismatch");
			Console.WriteLine($"[PASS] Streaming WriteTagCompound + TagIO.FromStream + ReadWorldTag (1 MiB payload, disk={new FileInfo(tmpTag).Length} B) OK");
		}
		finally { if (File.Exists(tmpTag)) File.Delete(tmpTag); }

		// 5. Lazy dedServ MessageBuffer pool
		Type progType = asm.GetType("Terraria.Program", true);
		progType.GetField("SavePath", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, Path.GetTempPath());
		Type mainType = asm.GetType("Terraria.Main", true);
		Type netplayType = asm.GetType("Terraria.Netplay", true);
		Type netMsgType = asm.GetType("Terraria.NetMessage", true);
		Type mbType = asm.GetType("Terraria.MessageBuffer", true);
		Type rcType = asm.GetType("Terraria.RemoteClient", true);
		mainType.GetField("dedServ").SetValue(null, true);
		netplayType.GetMethod("Initialize").Invoke(null, null);
		Array buffers = (Array)netMsgType.GetField("buffer").GetValue(null);
		object b0 = buffers.GetValue(0), b1 = buffers.GetValue(1), b256 = buffers.GetValue(256);
		FieldInfo rbField = mbType.GetField("readBuffer"), wbField = mbType.GetField("writeBuffer");
		byte[] r0 = (byte[])rbField.GetValue(b0), r1 = (byte[])rbField.GetValue(b1), r256 = (byte[])rbField.GetValue(b256);
		Assert(r0.Length == 131070 && ReferenceEquals(r0, r1), "slots 0 and 1 share placeholder readBuffer");
		Assert(r256.Length == 131070 && !ReferenceEquals(r0, r256), "slot 256 has own readBuffer");
		coreRam.GetMethod("GrantClientSlotBuffers").Invoke(null, new object[] { 3 });
		object b3 = buffers.GetValue(3);
		Assert(!ReferenceEquals(rbField.GetValue(b3), r0) && !ReferenceEquals(wbField.GetValue(b3), wbField.GetValue(b0)), "slot 3 granted private buffers");
		Array clients = (Array)netplayType.GetField("Clients").GetValue(null);
		object c3 = clients.GetValue(3);
		rcType.GetField("Id").SetValue(c3, 3);
		rcType.GetField("Socket").SetValue(c3, null);
		coreRam.GetMethod("ReleaseClientSlotBuffers").Invoke(null, new object[] { c3 });
		Assert(ReferenceEquals(rbField.GetValue(b3), r0) && ReferenceEquals(wbField.GetValue(b3), wbField.GetValue(b0)), "slot 3 released back to shared placeholder");
		Console.WriteLine("[PASS] Lazy dedServ MessageBuffer pool: 256 shared slots (saved 63.75 MiB LOH) + grant/release OK");

		Console.WriteLine("ALL RAMTESTS PASSED!");
		return 0;
	}
}
