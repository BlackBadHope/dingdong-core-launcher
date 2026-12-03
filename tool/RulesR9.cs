using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

// Stage R9 (DingDong S75, own11-ram): engine-level RAM optimization rules.
// Every rule has an independent "enabled" switch in rules.json, a runtime env-var killswitch (=0),
// and registers exact Expected/ExpectedPrefixes lines so CoreBuild verifies every IL delta.

static class R9Util
{
	public static TypeDefinition CoreRam =>
		(RuleContext.Runtime ?? throw new CoreException("rule r2.runtime must be enabled before r9 rules")).Type("DingDongCore.CoreRam");

	public static TypeDefinition SparseStorage =>
		(RuleContext.Runtime ?? throw new CoreException("rule r2.runtime must be enabled before r9 rules")).Type("DingDongCore.SparseWorldMapStorage");

	public static MethodDefinition MethodOf(TypeDefinition type, string name, int paramCount = -1)
	{
		var matches = type.Methods.Where(m => m.Name == name && (paramCount < 0 || m.Parameters.Count == paramCount)).ToList();
		if (matches.Count != 1)
			throw new CoreException($"expected 1 method {type.FullName}::{name}/{paramCount}, found {matches.Count}");
		return matches[0];
	}

	public static FieldDefinition FieldOf(TypeDefinition type, string name) =>
		type.Fields.FirstOrDefault(f => f.Name == name)
		?? throw new CoreException($"type {type.FullName} has no field {name}");

	// Prepends instructions before `anchor`, re-aiming any branch/handler that targeted `anchor` to `fresh[0]`.
	public static void InsertSequenceBefore(MethodBody body, Instruction anchor, IReadOnlyList<Instruction> fresh)
	{
		if (fresh.Count == 0) return;
		IlUtil.InsertBefore(body, anchor, fresh[0]);
		int idx = body.Instructions.IndexOf(anchor);
		for (int i = 1; i < fresh.Count; i++)
			body.Instructions.Insert(idx++, fresh[i]);
	}
}

// r9.sparsemap: chunked sparse backing store (128x128 SOH chunks = 64 KiB each) for Terraria.Map.WorldMap.
// Adds internal field `_ddSparse` on WorldMap, keeps private `_tiles` intact (null when sparse), and
// falls back to untouched vanilla `_tiles` code when DINGDONG_CORE_SPARSEMAP=0.
sealed class SparseWorldMapRule : IRule
{
	public bool Handles(string id) => id == "r9.sparsemap";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		TypeDefinition worldMap = module.GetType("Terraria.Map.WorldMap") ?? throw new CoreException("no Terraria.Map.WorldMap");
		TypeDefinition storage = R9Util.SparseStorage;
		TypeDefinition coreRam = R9Util.CoreRam;

		// 1. Add internal field `_ddSparse` on Terraria.Map.WorldMap
		var ddSparseField = new FieldDefinition("_ddSparse", FieldAttributes.Assembly, storage);
		worldMap.Fields.Add(ddSparseField);
		report.Expected.Add("field added: " + ddSparseField.FullName);
		report.Changed++;

		// 2. Fill CoreRam.GetSparseStorage(WorldMap map) with direct ldfld (zero reflection)
		MethodDefinition getStorage = R9Util.MethodOf(coreRam, "GetSparseStorage", 1);
		{
			var ins = getStorage.Body.Instructions;
			ins.Clear();
			Instruction retNull = Instruction.Create(OpCodes.Ldnull);
			ins.Add(Instruction.Create(OpCodes.Ldarg_0));
			ins.Add(Instruction.Create(OpCodes.Brfalse_S, retNull));
			ins.Add(Instruction.Create(OpCodes.Ldarg_0));
			ins.Add(Instruction.Create(OpCodes.Ldfld, ddSparseField));
			ins.Add(Instruction.Create(OpCodes.Ret));
			ins.Add(retNull);
			ins.Add(Instruction.Create(OpCodes.Ret));
		}

		// 3. Patch WorldMap..ctor(int maxWidth, int maxHeight):
		//    after `MaxHeight = maxHeight;`, if CoreRam.SparseWorldMapEnabled, allocate _ddSparse and return.
		MethodDefinition ctor = RuleUtil.Method(module, "Terraria.Map.WorldMap::.ctor(System.Int32,System.Int32)");
		{
			var body = ctor.Body;
			IlUtil.WidenBranches(body);
			var ins = body.Instructions;
			int maxHeightStore = -1;
			for (int i = 0; i < ins.Count; i++)
			{
				if (ins[i].OpCode.Code == Code.Stfld && ins[i].Operand is FieldReference fr && fr.Name == "MaxHeight")
				{
					maxHeightStore = i;
					break;
				}
			}
			if (maxHeightStore < 0 || maxHeightStore + 1 >= ins.Count)
				throw new CoreException("r9.sparsemap: cannot locate MaxHeight store in WorldMap..ctor");
			Instruction anchor = ins[maxHeightStore + 1];
			FieldDefinition enabledField = R9Util.FieldOf(coreRam, "SparseWorldMapEnabled");
			MethodDefinition storageCtor = R9Util.MethodOf(storage, ".ctor", 2);
			R9Util.InsertSequenceBefore(body, anchor, new[]
			{
				Instruction.Create(OpCodes.Ldsfld, enabledField),
				Instruction.Create(OpCodes.Brfalse, anchor),
				Instruction.Create(OpCodes.Ldarg_0),
				Instruction.Create(OpCodes.Ldarg_1),
				Instruction.Create(OpCodes.Ldarg_2),
				Instruction.Create(OpCodes.Newobj, storageCtor),
				Instruction.Create(OpCodes.Stfld, ddSparseField),
				Instruction.Create(OpCodes.Ret),
			});
			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(ctor) + ":");
			report.Changed++;
		}

		// 4. Patch the 9 WorldMap tile-access methods with fast-path dispatch to _ddSparse
		(string worldMapSpec, string storageMethod, int paramCount)[] methods =
		{
			("Terraria.Map.WorldMap::get_Item(System.Int32,System.Int32)", "Get", 2),
			("Terraria.Map.WorldMap::ConsumeUpdate(System.Int32,System.Int32)", "ConsumeUpdate", 2),
			("Terraria.Map.WorldMap::Update(System.Int32,System.Int32,System.Byte)", "Update", 3),
			("Terraria.Map.WorldMap::SetTile(System.Int32,System.Int32,Terraria.Map.MapTile&)", "SetTile", 3),
			("Terraria.Map.WorldMap::IsRevealed(System.Int32,System.Int32)", "IsRevealed", 2),
			("Terraria.Map.WorldMap::UpdateLighting(System.Int32,System.Int32,System.Byte)", "UpdateLighting", 3),
			("Terraria.Map.WorldMap::UpdateType(System.Int32,System.Int32)", "UpdateType", 2),
			("Terraria.Map.WorldMap::Clear/0", "Clear", 0),
			("Terraria.Map.WorldMap::ClearEdges/0", "ClearEdges", 0),
		};

		foreach (var (spec, targetName, pCount) in methods)
		{
			MethodDefinition m = RuleUtil.Method(module, spec);
			MethodDefinition target = R9Util.MethodOf(storage, targetName, pCount);
			var body = m.Body;
			IlUtil.WidenBranches(body);
			Instruction origStart = body.Instructions[0];
			Instruction popFallback = Instruction.Create(OpCodes.Pop);
			var pre = new List<Instruction>
			{
				Instruction.Create(OpCodes.Ldarg_0),
				Instruction.Create(OpCodes.Ldfld, ddSparseField),
				Instruction.Create(OpCodes.Dup),
				Instruction.Create(OpCodes.Brfalse, popFallback),
			};
			for (int i = 0; i < m.Parameters.Count; i++)
				pre.Add(Instruction.Create(OpCodes.Ldarg, m.Parameters[i]));
			pre.Add(Instruction.Create(OpCodes.Callvirt, target));
			pre.Add(Instruction.Create(OpCodes.Ret));
			pre.Add(popFallback);

			R9Util.InsertSequenceBefore(body, origStart, pre);
			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
			report.Changed++;
		}

		report.Note("WorldMap backed by 128x128 SOH chunks (64 KiB/chunk); fallback preserved for DINGDONG_CORE_SPARSEMAP=0");
	}
}

// r9.tagio.stream: streaming GZip decompression in TagIO.FromStream + streaming FileStream in WorldIO.Load.
sealed class TagIoStreamRule : IRule
{
	public bool Handles(string id) => id == "r9.tagio.stream";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		TypeDefinition coreRam = R9Util.CoreRam;

		// 1. TagIO.FromStream(Stream, bool): prepend streaming GZip+BufferedStream fast path
		MethodDefinition fromStream = RuleUtil.Method(module, "Terraria.ModLoader.IO.TagIO::FromStream(System.IO.Stream,System.Boolean)");
		{
			var body = fromStream.Body;
			IlUtil.WidenBranches(body);
			var tagLocal = new VariableDefinition(fromStream.ReturnType);
			body.Variables.Add(tagLocal);
			body.InitLocals = true;
			Instruction origStart = body.Instructions[0];
			MethodDefinition helper = R9Util.MethodOf(coreRam, "TryTagFromStream", 3);
			R9Util.InsertSequenceBefore(body, origStart, new[]
			{
				Instruction.Create(OpCodes.Ldarg_0),
				Instruction.Create(OpCodes.Ldarg_1),
				Instruction.Create(OpCodes.Ldloca, tagLocal),
				Instruction.Create(OpCodes.Call, helper),
				Instruction.Create(OpCodes.Brfalse, origStart),
				Instruction.Create(OpCodes.Ldloc, tagLocal),
				Instruction.Create(OpCodes.Ret),
			});
			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(fromStream) + ":");
			report.Changed++;
		}

		// 2. WorldIO.Load(string, bool): replace `ReadAllBytes` + magic check + `ToMemoryStream` + `FromStream`
		//    with `CoreRam.ReadWorldTag(path, isCloudSave)`.
		MethodDefinition worldIoLoad = RuleUtil.Method(module, "Terraria.ModLoader.IO.WorldIO::Load(System.String,System.Boolean)");
		{
			var body = worldIoLoad.Body;
			IlUtil.WidenBranches(body);
			var ins = body.Instructions;
			int readIdx = -1, fromIdx = -1;
			for (int i = 2; i < ins.Count; i++)
			{
				if (ins[i].OpCode.Code == Code.Call && ins[i].Operand is MethodReference mr
					&& mr.DeclaringType.FullName == "Terraria.Utilities.FileUtilities" && mr.Name == "ReadAllBytes"
					&& ins[i - 2].OpCode.Code == Code.Ldarg_0 && ins[i - 1].OpCode.Code == Code.Ldarg_1)
				{
					readIdx = i - 2;
					break;
				}
			}
			for (int i = Math.Max(0, readIdx); i < ins.Count; i++)
			{
				if (ins[i].OpCode.Code == Code.Call && ins[i].Operand is MethodReference mr
					&& mr.DeclaringType.FullName == "Terraria.ModLoader.IO.TagIO" && mr.Name == "FromStream")
				{
					fromIdx = i;
					break;
				}
			}
			if (readIdx < 0 || fromIdx <= readIdx || fromIdx + 1 >= ins.Count)
				throw new CoreException("r9.tagio.stream: cannot locate ReadAllBytes..TagIO.FromStream range in WorldIO.Load");

			// Verify loc0 (the removed byte[] buf) is never referenced after fromIdx
			for (int i = fromIdx + 1; i < ins.Count; i++)
			{
				if (ins[i].OpCode.Code == Code.Ldloc_0 || (ins[i].Operand is VariableDefinition v && v.Index == 0))
					throw new CoreException("r9.tagio.stream: unexpected reference to loc0 after TagIO.FromStream in WorldIO.Load");
			}

			Instruction startAnchor = ins[readIdx];
			Instruction afterRange = ins[fromIdx + 1];
			MethodDefinition readWorldTag = R9Util.MethodOf(coreRam, "ReadWorldTag", 2);
			Instruction load0 = Instruction.Create(OpCodes.Ldarg_0);
			Instruction load1 = Instruction.Create(OpCodes.Ldarg_1);
			Instruction callRead = Instruction.Create(OpCodes.Call, readWorldTag);

			// Re-aim any branch pointing to startAnchor -> load0
			foreach (var x in ins)
				if (x.Operand == startAnchor) x.Operand = load0;
			foreach (var h in body.ExceptionHandlers)
			{
				if (h.TryStart == startAnchor) h.TryStart = load0;
				if (h.TryEnd == startAnchor) h.TryEnd = load0;
				if (h.HandlerStart == startAnchor) h.HandlerStart = load0;
				if (h.HandlerEnd == startAnchor) h.HandlerEnd = load0;
			}

			int removeCount = fromIdx - readIdx + 1;
			for (int k = 0; k < removeCount; k++)
				ins.RemoveAt(readIdx);
			int at = ins.IndexOf(afterRange);
			ins.Insert(at, load0);
			ins.Insert(at + 1, load1);
			ins.Insert(at + 2, callRead);

			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(worldIoLoad) + ":");
			report.Changed++;
		}

		report.Note("TagIO.FromStream uses 64 KiB BufferedStream over GZipStream; WorldIO.Load streams local .twld via FileStream");
	}
}

// r9.tagio.writesave: streaming FileUtilities.WriteTagCompound with incremental SHA-256 read-back verification.
sealed class TagIoWriteSaveRule : IRule
{
	public bool Handles(string id) => id == "r9.tagio.writesave";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		TypeDefinition coreRam = R9Util.CoreRam;
		MethodDefinition writeTag = RuleUtil.Method(module, "Terraria.Utilities.FileUtilities::WriteTagCompound(System.String,System.Boolean,Terraria.ModLoader.IO.TagCompound)");
		var body = writeTag.Body;
		IlUtil.WidenBranches(body);
		var okLocal = new VariableDefinition(module.TypeSystem.Boolean);
		body.Variables.Add(okLocal);
		body.InitLocals = true;
		Instruction origStart = body.Instructions[0];
		MethodDefinition helper = R9Util.MethodOf(coreRam, "TryWriteTagCompoundStreaming", 4);
		R9Util.InsertSequenceBefore(body, origStart, new[]
		{
			Instruction.Create(OpCodes.Ldarg_0),
			Instruction.Create(OpCodes.Ldarg_1),
			Instruction.Create(OpCodes.Ldarg_2),
			Instruction.Create(OpCodes.Ldloca, okLocal),
			Instruction.Create(OpCodes.Call, helper),
			Instruction.Create(OpCodes.Brfalse, origStart),
			Instruction.Create(OpCodes.Ldloc, okLocal),
			Instruction.Create(OpCodes.Ret),
		});
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(writeTag) + ":");
		report.Changed++;
		report.Note("FileUtilities.WriteTagCompound streams local .twld/.tplr with 64 KiB buffer + SHA-256 verify");
	}
}

// r9.worldsave.stream: streaming local .wld save in WorldFile.InternalSaveWorld.
// Inserted right before `new MemoryStream(7000000)` so vanilla preamble & fallback stay intact.
sealed class WorldSaveStreamRule : IRule
{
	public bool Handles(string id) => id == "r9.worldsave.stream";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		TypeDefinition coreRam = R9Util.CoreRam;
		MethodDefinition save = RuleUtil.Method(module, "Terraria.IO.WorldFile::InternalSaveWorld(System.Boolean,System.Boolean)");
		var body = save.Body;
		IlUtil.WidenBranches(body);
		var ins = body.Instructions;
		Instruction anchor = null;
		for (int i = 0; i + 1 < ins.Count; i++)
		{
			if (ins[i].OpCode.Code == Code.Ldc_I4 && ins[i].Operand is int v && v == 7000000
				&& ins[i + 1].OpCode.Code == Code.Newobj && ins[i + 1].Operand is MethodReference ctor
				&& ctor.DeclaringType.FullName == "System.IO.MemoryStream" && ctor.Parameters.Count == 1)
			{
				if (anchor != null) throw new CoreException("r9.worldsave.stream: multiple MemoryStream(7000000) sites");
				anchor = ins[i];
			}
		}
		if (anchor == null) throw new CoreException("r9.worldsave.stream: cannot find MemoryStream(7000000) in WorldFile.InternalSaveWorld");

		MethodDefinition helper = R9Util.MethodOf(coreRam, "TryWriteAndValidateLocalWorld", 1);
		R9Util.InsertSequenceBefore(body, anchor, new[]
		{
			Instruction.Create(OpCodes.Ldarg_0),
			Instruction.Create(OpCodes.Call, helper),
			Instruction.Create(OpCodes.Brfalse, anchor),
			Instruction.Create(OpCodes.Ret),
		});
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(save) + ":");
		report.Changed++;
		report.Note("WorldFile.InternalSaveWorld streams local .wld directly to .ddtmp + FileStream validate + OS backup swap");
	}
}

// r9.mapio.stream: streaming local .map and .tmap load/save in WorldMap.Load, MapIO.ReadModFile, MapIO.WriteModFile.
sealed class MapIoStreamRule : IRule
{
	public bool Handles(string id) => id == "r9.mapio.stream";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		TypeDefinition coreRam = R9Util.CoreRam;

		// 1. WorldMap.Load(): widen loc2 MemoryStream -> Stream and replace ReadAllBytes+ToMemoryStream with OpenMapReadStream
		MethodDefinition mapLoad = RuleUtil.Method(module, "Terraria.Map.WorldMap::Load/0");
		{
			var body = mapLoad.Body;
			IlUtil.WidenBranches(body);
			var ins = body.Instructions;
			int readIdx = -1;
			for (int i = 0; i + 2 < ins.Count; i++)
			{
				if (ins[i].OpCode.Code == Code.Call && ins[i].Operand is MethodReference r1
					&& r1.DeclaringType.FullName == "Terraria.Utilities.FileUtilities" && r1.Name == "ReadAllBytes"
					&& ins[i + 1].OpCode.Code == Code.Ldc_I4_0
					&& ins[i + 2].OpCode.Code == Code.Call && ins[i + 2].Operand is MethodReference r2
					&& r2.DeclaringType.FullName == "Terraria.ModLoader.IO.BinaryIO" && r2.Name == "ToMemoryStream")
				{
					readIdx = i;
					break;
				}
			}
			if (readIdx < 0) throw new CoreException("r9.mapio.stream: cannot locate ReadAllBytes+ToMemoryStream in WorldMap.Load");
			MethodDefinition openRead = R9Util.MethodOf(coreRam, "OpenMapReadStream", 2);
			// Widen local variable `MemoryStream input` (loc2) to `System.IO.Stream`
			VariableDefinition msVar = body.Variables.FirstOrDefault(v => v.VariableType.FullName == "System.IO.MemoryStream")
				?? throw new CoreException("r9.mapio.stream: no MemoryStream local in WorldMap.Load");
			msVar.VariableType = openRead.ReturnType;
			ins[readIdx].Operand = openRead;
			ins[readIdx + 1].OpCode = OpCodes.Nop; ins[readIdx + 1].Operand = null;
			ins[readIdx + 2].OpCode = OpCodes.Nop; ins[readIdx + 2].Operand = null;
			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(mapLoad) + ":");
			report.Changed++;
		}

		// 2. MapIO.ReadModFile(string, bool): guard before ReadAllBytes with CoreRam.TryReadModMapFile
		MethodDefinition readMod = RuleUtil.Method(module, "Terraria.ModLoader.IO.MapIO::ReadModFile(System.String,System.Boolean)");
		{
			var body = readMod.Body;
			IlUtil.WidenBranches(body);
			var ins = body.Instructions;
			int readIdx = -1;
			for (int i = 2; i < ins.Count; i++)
			{
				if (ins[i].OpCode.Code == Code.Call && ins[i].Operand is MethodReference mr
					&& mr.DeclaringType.FullName == "Terraria.Utilities.FileUtilities" && mr.Name == "ReadAllBytes"
					&& ins[i - 2].OpCode.Code == Code.Ldarg_0 && ins[i - 1].OpCode.Code == Code.Ldarg_1)
				{
					readIdx = i - 2;
					break;
				}
			}
			if (readIdx < 0) throw new CoreException("r9.mapio.stream: cannot locate ReadAllBytes in MapIO.ReadModFile");
			Instruction anchor = ins[readIdx];
			MethodDefinition helper = R9Util.MethodOf(coreRam, "TryReadModMapFile", 2);
			R9Util.InsertSequenceBefore(body, anchor, new[]
			{
				Instruction.Create(OpCodes.Ldarg_0),
				Instruction.Create(OpCodes.Ldarg_1),
				Instruction.Create(OpCodes.Call, helper),
				Instruction.Create(OpCodes.Brfalse, anchor),
				Instruction.Create(OpCodes.Ret),
			});
			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(readMod) + ":");
			report.Changed++;
		}

		// 3. MapIO.WriteModFile(string, bool): guard right before `newobj MemoryStream::.ctor()`
		MethodDefinition writeMod = RuleUtil.Method(module, "Terraria.ModLoader.IO.MapIO::WriteModFile(System.String,System.Boolean)");
		{
			var body = writeMod.Body;
			IlUtil.WidenBranches(body);
			var ins = body.Instructions;
			Instruction anchor = ins.FirstOrDefault(x => x.OpCode.Code == Code.Newobj && x.Operand is MethodReference mr && mr.DeclaringType.FullName == "System.IO.MemoryStream")
				?? throw new CoreException("r9.mapio.stream: cannot locate newobj MemoryStream in MapIO.WriteModFile");
			MethodDefinition helper = R9Util.MethodOf(coreRam, "TryWriteModMapFile", 2);
			R9Util.InsertSequenceBefore(body, anchor, new[]
			{
				Instruction.Create(OpCodes.Ldarg_0),
				Instruction.Create(OpCodes.Ldarg_1),
				Instruction.Create(OpCodes.Call, helper),
				Instruction.Create(OpCodes.Brfalse, anchor),
				Instruction.Create(OpCodes.Ret),
			});
			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(writeMod) + ":");
			report.Changed++;
		}

		report.Note("WorldMap.Load, MapIO.ReadModFile, MapIO.WriteModFile stream local map files via 64 KiB FileStream");
	}
}

// r9.netbuf.lazy: lazy dedicated server MessageBuffer LOH pool (63.75 MiB saved at boot + released on disconnect).
sealed class LazyNetBufRule : IRule
{
	public bool Handles(string id) => id == "r9.netbuf.lazy";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		TypeDefinition coreRam = R9Util.CoreRam;

		// 1. MessageBuffer..ctor: route readBuffer & writeBuffer allocations through CoreRam.AllocMessageReadBuffer/WriteBuffer
		MethodDefinition mbCtor = RuleUtil.Method(module, "Terraria.MessageBuffer::.ctor/0");
		{
			var body = mbCtor.Body;
			var ins = body.Instructions;
			MethodDefinition allocRead = R9Util.MethodOf(coreRam, "AllocMessageReadBuffer", 0);
			MethodDefinition allocWrite = R9Util.MethodOf(coreRam, "AllocMessageWriteBuffer", 0);
			int replaced = 0;
			for (int i = 0; i + 2 < ins.Count; i++)
			{
				if (ins[i].OpCode.Code == Code.Ldc_I4 && ins[i].Operand is int sz && sz == 131070
					&& ins[i + 1].OpCode.Code == Code.Newarr && ins[i + 1].Operand is TypeReference tr && tr.FullName == "System.Byte"
					&& ins[i + 2].OpCode.Code == Code.Stfld && ins[i + 2].Operand is FieldReference fr)
				{
					MethodDefinition helper = fr.Name == "readBuffer" ? allocRead : fr.Name == "writeBuffer" ? allocWrite : null;
					if (helper != null)
					{
						ins[i].OpCode = OpCodes.Call;
						ins[i].Operand = helper;
						ins[i + 1].OpCode = OpCodes.Nop;
						ins[i + 1].Operand = null;
						replaced++;
					}
				}
			}
			if (replaced != 2) throw new CoreException($"r9.netbuf.lazy: expected 2 buffer allocs in MessageBuffer..ctor, replaced {replaced}");
			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(mbCtor) + ":");
			report.Changed++;
		}

		// 2. Netplay.Initialize(): prepend `if (CoreRam.TryInitializeNetplay()) return;`
		MethodDefinition netInit = RuleUtil.Method(module, "Terraria.Netplay::Initialize/0");
		{
			var body = netInit.Body;
			IlUtil.WidenBranches(body);
			Instruction origStart = body.Instructions[0];
			MethodDefinition helper = R9Util.MethodOf(coreRam, "TryInitializeNetplay", 0);
			R9Util.InsertSequenceBefore(body, origStart, new[]
			{
				Instruction.Create(OpCodes.Call, helper),
				Instruction.Create(OpCodes.Brfalse, origStart),
				Instruction.Create(OpCodes.Ret),
			});
			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(netInit) + ":");
			report.Changed++;
		}

		// 3. Netplay.OnConnectionAccepted(ISocket): grant private buffers right after `Clients[num].Socket = client`
		MethodDefinition onAccept = RuleUtil.Method(module, "Terraria.Netplay::OnConnectionAccepted(Terraria.Net.Sockets.ISocket)");
		{
			var body = onAccept.Body;
			IlUtil.WidenBranches(body);
			var ins = body.Instructions;
			int stSocket = -1;
			for (int i = 0; i + 1 < ins.Count; i++)
			{
				if (ins[i].OpCode.Code == Code.Stfld && ins[i].Operand is FieldReference fr
					&& fr.DeclaringType.FullName == "Terraria.RemoteClient" && fr.Name == "Socket")
				{
					stSocket = i;
					break;
				}
			}
			if (stSocket < 0) throw new CoreException("r9.netbuf.lazy: cannot locate Socket store in Netplay.OnConnectionAccepted");
			MethodDefinition grant = R9Util.MethodOf(coreRam, "GrantClientSlotBuffers", 1);
			ins.Insert(stSocket + 1, Instruction.Create(OpCodes.Ldloc_0));
			ins.Insert(stSocket + 2, Instruction.Create(OpCodes.Call, grant));
			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(onAccept) + ":");
			report.Changed++;
		}

		// 4. RemoteClient.Reset(): release buffers back to shared placeholder at exit when disconnected
		MethodDefinition rcReset = RuleUtil.Method(module, "Terraria.RemoteClient::Reset/0");
		{
			var body = rcReset.Body;
			IlUtil.WidenBranches(body);
			var rets = body.Instructions.Where(x => x.OpCode.Code == Code.Ret).ToList();
			if (rets.Count != 1) throw new CoreException($"r9.netbuf.lazy: expected 1 ret in RemoteClient.Reset, found {rets.Count}");
			MethodDefinition release = R9Util.MethodOf(coreRam, "ReleaseClientSlotBuffers", 1);
			R9Util.InsertSequenceBefore(body, rets[0], new[]
			{
				Instruction.Create(OpCodes.Ldarg_0),
				Instruction.Create(OpCodes.Call, release),
			});
			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(rcReset) + ":");
			report.Changed++;
		}

		report.Note("dedServ slots 0..255 share placeholder 131070-byte buffers from Netplay.Initialize; granted on accept and released on disconnect");
	}
}

// r9.tiledata.reuse: TileData<T>.SetLength reuses same-size pinned array (Array.Clear) and clears
// ptr/data before allocating a new array so old and new 3 GiB arrays do not overlap in RAM.
sealed class TileDataReuseRule : IRule
{
	public bool Handles(string id) => id == "r9.tiledata.reuse";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		TypeDefinition coreRam = R9Util.CoreRam;
		MethodDefinition setLen = RuleUtil.Method(module, "Terraria.TileData`1::SetLength(System.UInt32)");
		var body = setLen.Body;
		IlUtil.WidenBranches(body);
		var ins = body.Instructions;

		// Reuse existing closed generic MethodReferences from SetLength itself
		MethodReference getDataRef = null, setDataRef = null, setPtrRef = null;
		int freeIdx = -1;
		for (int i = 0; i < ins.Count; i++)
		{
			if (ins[i].Operand is MethodReference mr)
			{
				if (mr.Name == "get_data" && getDataRef == null) getDataRef = mr;
				else if (mr.Name == "set_data" && setDataRef == null) setDataRef = mr;
				else if (mr.Name == "set_ptr" && setPtrRef == null) setPtrRef = mr;
				else if (mr.DeclaringType.FullName == "System.Runtime.InteropServices.GCHandle" && mr.Name == "Free") freeIdx = i;
			}
		}
		if (getDataRef == null || setDataRef == null || setPtrRef == null || freeIdx < 0)
			throw new CoreException("r9.tiledata.reuse: unexpected TileData`1::SetLength IL shape");

		// Build closed MethodReference to Terraria.TileData`1<T>::ClearEverything() on same DeclaringType
		var clearRef = new MethodReference("ClearEverything", module.TypeSystem.Void, getDataRef.DeclaringType) { HasThis = false };

		// 1. Right after GCHandle.Free(), clear ptr = null and data = null before newarr T
		Instruction afterFree = ins[freeIdx + 1];
		ins.Insert(freeIdx + 1, Instruction.Create(OpCodes.Ldc_I4_0));
		ins.Insert(freeIdx + 2, Instruction.Create(OpCodes.Conv_U));
		ins.Insert(freeIdx + 3, Instruction.Create(OpCodes.Call, setPtrRef));
		ins.Insert(freeIdx + 4, Instruction.Create(OpCodes.Ldnull));
		ins.Insert(freeIdx + 5, Instruction.Create(OpCodes.Call, setDataRef));
		_ = afterFree;

		// 2. At method entry, if TileDataReuseEnabled && data != null && (uint)data.Length == len -> ClearEverything(); return;
		Instruction origStart = ins[0];
		Instruction popOrig = Instruction.Create(OpCodes.Pop);
		FieldDefinition enabledField = R9Util.FieldOf(coreRam, "TileDataReuseEnabled");
		R9Util.InsertSequenceBefore(body, origStart, new[]
		{
			Instruction.Create(OpCodes.Ldsfld, enabledField),
			Instruction.Create(OpCodes.Brfalse, origStart),
			Instruction.Create(OpCodes.Call, getDataRef),
			Instruction.Create(OpCodes.Dup),
			Instruction.Create(OpCodes.Brfalse, popOrig),
			Instruction.Create(OpCodes.Ldlen),
			Instruction.Create(OpCodes.Conv_U4),
			Instruction.Create(OpCodes.Ldarg_0),
			Instruction.Create(OpCodes.Bne_Un, origStart),
			Instruction.Create(OpCodes.Call, clearRef),
			Instruction.Create(OpCodes.Ret),
			popOrig,
		});

		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(setLen) + ":");
		report.Changed++;
		report.Note("TileData<T>.SetLength reuses same-size pinned array and releases old reference before reallocating");
	}
}

// r9.gc.safepoints: injects CoreRam LOH compaction calls at exit of loading/menu-transition methods.
sealed class GcSafePointsRule : IRule
{
	public bool Handles(string id) => id == "r9.gc.safepoints";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		TypeDefinition coreRam = R9Util.CoreRam;
		foreach (JsonNode site in config["sites"]?.AsArray() ?? new JsonArray())
		{
			MethodDefinition m = RuleUtil.Method(module, (string)site["method"]);
			MethodDefinition call = R9Util.MethodOf(coreRam, (string)site["call"], 0);
			if (m.ReturnType.FullName != "System.Void")
				throw new CoreException("r9.gc.safepoints: target must return void: " + m.FullName);
			var body = m.Body;
			IlUtil.WidenBranches(body);
			var rets = body.Instructions.Where(x => x.OpCode.Code == Code.Ret).ToList();
			if (rets.Count == 0)
				throw new CoreException("r9.gc.safepoints: no ret in " + m.FullName);
			foreach (Instruction r in rets)
				IlUtil.InsertBefore(body, r, Instruction.Create(OpCodes.Call, call));
			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
			report.Changed += rets.Count;
			report.Note($"{m.DeclaringType.Name}.{m.Name} -> {call.Name} ({rets.Count} exit sites)");
		}
	}
}
