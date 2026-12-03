using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

// R8 rollback guard: a world saved by the core with a raised creature limit must still open in the ordinary game.
// The ordinary WorldFile.LoadNPCs reads creature records into Main.npc[0], [1], ... with no bound check, so a file
// with more records than the ordinary array holds cannot be loaded there. WorldFile.SaveNPCs therefore gets:
//   - CoreRuntime.BeginNpcSave() at the start;
//   - in front of every record ("writer.Write(npc.active)" after the loop's own filter):
//         if (!CoreRuntime.AllowSavedNpc()) goto <the loop's "skip this creature" target>;
// The records and their order are unchanged for the first 200; the rest are not written.
// tModLoader's own part of the save (.twld, WorldIO.LoadNPCs) is bounded by Main.maxNPCs already.
sealed class SaveGuardRule : IRule
{
	public bool Handles(string id) => id == "r8.saveguard";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		MethodDefinition begin = RuleContext.CoreRuntime.Methods.First(x => x.Name == "BeginNpcSave");
		MethodDefinition allow = RuleContext.CoreRuntime.Methods.First(x => x.Name == "AllowSavedNpc");
		var body = m.Body; var ins = body.Instructions;
		IlUtil.WidenBranches(body);
		var starts = new List<Instruction>();
		for (int i = 0; i + 3 < ins.Count; i++)
		{
			if (ins[i].OpCode.Code != Code.Ldarg_0 || !ins[i + 1].OpCode.Name.StartsWith("ldloc", StringComparison.Ordinal)) continue;
			if (ins[i + 2].OpCode.Code != Code.Ldfld || ((FieldReference)ins[i + 2].Operand).FullName != "System.Boolean Terraria.Entity::active") continue;
			if (ins[i + 3].Operand is not MethodReference w || w.DeclaringType.FullName != "System.IO.BinaryWriter" || w.Name != "Write" || w.Parameters[0].ParameterType.FullName != "System.Boolean") continue;
			starts.Add(ins[i]);
		}
		int expected = (int)config["records"];
		if (starts.Count != expected) throw new CoreException($"save guard: expected {expected} record writers in {m.FullName}, found {starts.Count}");
		foreach (Instruction start in starts)
		{
			// the loop's own filter sits right in front of the record; its last conditional branch jumps over the record
			int at = ins.IndexOf(start); Instruction skip = null;
			for (int k = at - 1; k >= 0 && k >= at - 6; k--)
				if (ins[k].OpCode.FlowControl == FlowControl.Cond_Branch && ins[k].Operand is Instruction t && ins.IndexOf(t) > at) { skip = t; break; }
			if (skip == null) throw new CoreException("save guard: no filter branch in front of the record at " + at);
			IlUtil.InsertBefore(body, start, Instruction.Create(OpCodes.Call, allow));
			ins.Insert(ins.IndexOf(start), Instruction.Create(OpCodes.Brfalse, skip));
			report.Changed++;
		}
		IlUtil.InsertBefore(body, ins[0], Instruction.Create(OpCodes.Call, begin));
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
		report.Note($"world save writes at most 200 creature records ({starts.Count} record writers guarded)");
	}
}
