using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

// R8b: the creature and projectile limits as a parameter of the build.
// The limit is written into the core as numbers (200 / 201 and 1000 / 1001). This rule changes those numbers at the
// places listed by the analyzer (CoreMap caps3: value of Main.maxNPCs / Main.maxProjectiles, arrays indexed by a
// slot, loops over the entity arrays, comparisons with a slot) and nowhere else. A number is replaced by a number
// of the same size, so no instruction moves and the mods' IL edits still find what they look for.
// It must be the first rule: the list addresses instructions by their position in the original method.
// Mods read Main.maxNPCs / Main.maxProjectiles at run time and follow; mod code that has 200 written in it keeps
// seeing the first 200 slots only.
sealed class LimitsRule : IRule
{
	public bool Handles(string id) => id == "r8.limits";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		int npc = (int)config["npc"], proj = (int)config["projectile"];
		if (npc < 200 || proj < 1000 || npc > 30000 || proj > 30000) throw new CoreException("limits out of range");
		var methods = new Dictionary<string, MethodDefinition>();
		foreach (var t in module.GetTypes()) foreach (var m in t.Methods) methods.TryAdd(IlDiff.MethodKey(m), m);
		var touched = new HashSet<MethodDefinition>();
		foreach (JsonNode s in config["sites"].AsArray())
		{
			string key = (string)s[0]; int il = (int)s[1], literal = (int)s[2];
			if (!methods.TryGetValue(key, out MethodDefinition m)) throw new CoreException("limit site: no method " + key);
			Instruction ins = m.Body.Instructions[il];
			if (ins.OpCode.Code != Code.Ldc_I4 || (int)ins.Operand != literal) throw new CoreException($"limit site {key} @{il}: expected ldc.i4 {literal}, found {ins.OpCode.Name} {ins.Operand}");
			int value = literal switch { 200 => npc, 201 => npc + 1, 1000 => proj, 1001 => proj + 1, _ => throw new CoreException("unexpected literal " + literal) };
			if (value == literal) continue;   // a limit left at the game's own value: nothing changes, nothing is expected to differ
			ins.Operand = value;
			touched.Add(m); report.Changed++;
		}
		foreach (var m in touched) report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
		report.Note($"creatures {npc}, projectiles {proj}: {report.Changed} numbers in {touched.Count} methods");
	}
}