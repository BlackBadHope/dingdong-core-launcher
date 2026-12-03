// DingDongCore limitaudit --dll <assembly> --rules <rules.json> --out <report.csv> [--mods <folder with .tmod>]
//
// Check behind the limits rule (r8.limits), written 12.11 after the owner's "the swing deals no damage": the arrays
// indexed by the creature slot were widened 200 -> 600, five loops over them were not, because the census that picks
// the places only called a number "the creature limit" when the same method walked Main.npc. This check does not
// trust that census. It reads every integer literal equal to an old limit (200, 201, 1000, 1001) that the rule does
// NOT change and says what the number is used for:
//     compare      the number is compared with a local or an argument; the report lists every array that this
//                  local or argument indexes in the method. If one of them is a widened array, the place is MISSED.
//     init         the number is stored into a local (a "nothing found" value); same list, same verdict.
//     arraysize    an array of the old size is created and the rule leaves it; the report says where it is stored.
//                  It is SLOTINDEXED when some method indexes it with a variable that also indexes a widened array.
//     other        argument of a call, arithmetic, a field value...: listed with the next instruction.
// With --mods the same reading is done for every mod assembly (nothing there is ever changed by the rule), against
// the widened arrays of the core.
using System.Text;
using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

static class LimitAudit
{
	static readonly HashSet<int> Old = new() { 200, 201, 1000, 1001 };

	static bool IsCompare(Code c) => c is Code.Blt or Code.Blt_S or Code.Bge or Code.Bge_S or Code.Ble or Code.Ble_S or Code.Bgt or Code.Bgt_S or Code.Beq or Code.Beq_S or Code.Bne_Un or Code.Bne_Un_S
		or Code.Blt_Un or Code.Blt_Un_S or Code.Bge_Un or Code.Bge_Un_S or Code.Ble_Un or Code.Ble_Un_S or Code.Bgt_Un or Code.Bgt_Un_S or Code.Clt or Code.Cgt or Code.Ceq or Code.Clt_Un or Code.Cgt_Un;

	// "L3" for a local, "A1" for an argument, null for anything else
	static string Var(Instruction i, MethodDefinition m)
	{
		switch (i.OpCode.Code)
		{
			case Code.Ldloc_0: return "L0"; case Code.Ldloc_1: return "L1"; case Code.Ldloc_2: return "L2"; case Code.Ldloc_3: return "L3";
			case Code.Ldloc: case Code.Ldloc_S: return "L" + ((VariableDefinition)i.Operand).Index;
			case Code.Stloc_0: return "L0"; case Code.Stloc_1: return "L1"; case Code.Stloc_2: return "L2"; case Code.Stloc_3: return "L3";
			case Code.Stloc: case Code.Stloc_S: return "L" + ((VariableDefinition)i.Operand).Index;
			case Code.Ldarg_0: return "A0"; case Code.Ldarg_1: return "A1"; case Code.Ldarg_2: return "A2"; case Code.Ldarg_3: return "A3";
			case Code.Ldarg: case Code.Ldarg_S: return "A" + ((ParameterDefinition)i.Operand).Sequence;
		}
		return null;
	}

	// the element access may come after the value expression of a store; a load right behind the literal means "arr[200] = x"
	static bool IsLoadish(Instruction i) => false;

	static string Short(Instruction i)
	{
		if (i == null) return "";
		string op = i.OpCode.Name;
		if (i.Operand is MethodReference r) return op + " " + r.DeclaringType.Name + "." + r.Name;
		if (i.Operand is FieldReference f) return op + " " + f.DeclaringType.Name + "." + f.Name;
		if (i.Operand is TypeReference t) return op + " " + t.Name;
		return op;
	}

	// big methods carry "nop" padding between instructions; neighbours are taken without it
	static int Back(IList<Instruction> ins, int i) { do i--; while (i >= 0 && ins[i].OpCode.Code == Code.Nop); return i; }
	static int Fwd(IList<Instruction> ins, int i) { do i++; while (i < ins.Count && ins[i].OpCode.Code == Code.Nop); return i; }
	static Instruction At(IList<Instruction> ins, int i) => i >= 0 && i < ins.Count ? ins[i] : null;

	static bool IsLoad(Instruction i) => i.OpCode.Code is Code.Ldloc_0 or Code.Ldloc_1 or Code.Ldloc_2 or Code.Ldloc_3 or Code.Ldloc or Code.Ldloc_S or Code.Ldarg_0 or Code.Ldarg_1 or Code.Ldarg_2 or Code.Ldarg_3 or Code.Ldarg or Code.Ldarg_S;
	static bool IsStore(Instruction i) => i.OpCode.Code is Code.Stloc_0 or Code.Stloc_1 or Code.Stloc_2 or Code.Stloc_3 or Code.Stloc or Code.Stloc_S;

	// the array an instruction pushes: "Type::field", "local:L3" or "row:Type::field"; null when it pushes no array
	static string ArrayPushed(Instruction i, MethodDefinition m, IList<Instruction> ins, int at)
	{
		if (i.Operand is FieldReference f && i.OpCode.Code is Code.Ldfld or Code.Ldsfld) return f.FieldType.IsArray ? f.DeclaringType.FullName + "::" + f.Name : null;
		if (IsLoad(i) && Var(i, m) is string v && v[0] == 'L')
		{
			int k = int.Parse(v.Substring(1));
			return k < m.Body.Variables.Count && m.Body.Variables[k].VariableType.IsArray ? "local:" + v : null;
		}
		if (i.OpCode.Code == Code.Ldelem_Ref)
			for (int b = at - 1; b >= 0 && b >= at - 6; b--)
				if (ins[b].Operand is FieldReference rf && rf.FieldType.IsArray && rf.FieldType.GetElementType() is TypeReference) return "row:" + rf.DeclaringType.FullName + "::" + rf.Name;
		return null;
	}

	sealed class Site
	{
		public string Assembly, Method, Context, Partner, Next, Verdict; public int Il, Literal; public List<string> Indexed = new();
	}

	static void Scan(ModuleDefinition module, string assembly, HashSet<(string, int)> fixedSites, HashSet<string> widened, List<Site> sites, Dictionary<string, HashSet<string>> indexedTogether)
	{
		foreach (var t in module.GetTypes())
			foreach (var m in t.Methods)
			{
				if (!m.HasBody) continue;
				var ins = m.Body.Instructions; string key = IlDiff.MethodKey(m);
				// what every local / argument indexes in this method
				var indexes = new Dictionary<string, HashSet<string>>();
				for (int i = 1; i < ins.Count; i++)
				{
					if (!IsLoad(ins[i])) continue;
					int before = Back(ins, i); if (before < 0) continue;
					string arr = ArrayPushed(ins[before], m, ins, before); if (arr == null) continue;
					string v = Var(ins[i], m); if (v == null) continue;
					if (!indexes.TryGetValue(v, out var set)) indexes[v] = set = new(); set.Add(arr);
				}
				string Scoped(string a) => a.StartsWith("local:", StringComparison.Ordinal) ? key + " " + a : a;
				foreach (var set in indexes.Values)
					foreach (string a in set) { if (!indexedTogether.TryGetValue(Scoped(a), out var with)) indexedTogether[Scoped(a)] = with = new(); with.UnionWith(set.Select(Scoped)); }
				bool limitMethod = fixedSites.Any(fs => fs.Item1 == key);
				for (int i = 0; i < ins.Count; i++)
				{
					if (ins[i].OpCode.Code != Code.Ldc_I4 || ins[i].Operand is not int lit || !Old.Contains(lit)) continue;
					bool changed = fixedSites.Contains((key, i));
					int pi = Back(ins, i), ni = Fwd(ins, i), n2i = Fwd(ins, ni);
					Instruction next = At(ins, ni), prev = At(ins, pi), next2 = At(ins, n2i);
					// widened arrays: an array created at a place the rule changes
					if (next != null && next.OpCode.Code == Code.Newarr)
					{
						string stored = null;
						for (int a = Fwd(ins, ni), steps = 0; a < ins.Count && steps < 2 && stored == null; a = Fwd(ins, a), steps++)
						{
							if (steps == 1 && ins[a].OpCode.Code != Code.Stelem_Ref) break;      // only "new T[n]" stored at once, or a row of a jagged array
							if (ins[a].Operand is FieldReference sf && ins[a].OpCode.Code is Code.Stfld or Code.Stsfld) stored = sf.DeclaringType.FullName + "::" + sf.Name;
							else if (IsStore(ins[a])) stored = key + " local:" + Var(ins[a], m);
							else if (ins[a].OpCode.Code == Code.Stelem_Ref)
								for (int b = i - 1; b >= 0 && b >= i - 8 && stored == null; b--) if (ins[b].Operand is FieldReference rf && rf.FieldType.IsArray) stored = "row:" + rf.DeclaringType.FullName + "::" + rf.Name;
						}
						if (changed) { if (stored != null) { widened.Add(stored); if (stored.StartsWith("row:")) widened.Add(stored.Substring(4)); } continue; }
						sites.Add(new Site { Assembly = assembly, Method = key, Il = i, Literal = lit, Context = "arraysize", Partner = stored ?? "?", Next = next.Operand?.ToString(), Verdict = limitMethod ? "INLIMITMETHOD" : null });
						continue;
					}
					if (changed) continue;
					var s = new Site { Assembly = assembly, Method = key, Il = i, Literal = lit, Next = next == null ? "" : next.OpCode.Name };
					string partner = null;
					if (next != null && IsCompare(next.OpCode.Code) && prev != null) partner = Var(prev, m);                    // x < 200
					else if (next != null && next2 != null && IsCompare(next2.OpCode.Code) && IsLoad(next)) partner = Var(next, m);   // 200 > x
					if (partner != null) s.Context = "compare";
					else if (next != null && IsCompare(next.OpCode.Code)) { s.Context = "compare-expression"; s.Next = Short(prev) + " " + next.OpCode.Name; }
					else if (next != null && next2 != null && IsCompare(next2.OpCode.Code)) { s.Context = "compare-expression"; s.Next = Short(next) + " " + next2.OpCode.Name; }
					else if (prev != null && next != null && ArrayPushed(prev, m, ins, pi) is string literalIndexed
						&& (next.OpCode.Code.ToString().StartsWith("Ldelem", StringComparison.Ordinal) || next.OpCode.Code.ToString().StartsWith("Stelem", StringComparison.Ordinal) || IsLoadish(next)))
					{ s.Context = "index-literal"; s.Indexed.Add(literalIndexed); }
					else if (next != null && IsStore(next)) { s.Context = "init"; partner = Var(next, m); }
					else
					{
						// where the number goes: a store right behind it, or the first call that follows (approximate - the
						// number is one of that call's arguments in the usual code shape)
						s.Context = "other"; s.Next = Short(next);
						if (next != null && !(next.OpCode.Code is Code.Stfld or Code.Stsfld or Code.Call or Code.Callvirt or Code.Newobj))
							for (int a = ni, steps = 0; a < ins.Count && steps < 16; a++, steps++)
								if (ins[a].OpCode.Code is Code.Call or Code.Callvirt or Code.Newobj or Code.Stfld or Code.Stsfld) { s.Next = "... " + Short(ins[a]); break; }
					}
					s.Partner = partner ?? "";
					if (partner != null && indexes.TryGetValue(partner, out var idx)) s.Indexed.AddRange(idx.OrderBy(x => x, StringComparer.Ordinal));
					sites.Add(s);
				}
			}
	}

	// knownPath (optional): "method;il;reason" lines for flagged places of the core that were read by hand and are
	// not creature or projectile slots. A flagged place of the core that is not in that list makes the check fail.
	public static int Run(string dll, string rulesPath, string outPath, string modsDir, string knownPath = null)
	{
		var known = new Dictionary<(string, int), string>();
		if (knownPath != null)
			foreach (string line in File.ReadAllLines(knownPath))
			{
				string[] f = line.Split(';');
				if (f.Length >= 3 && int.TryParse(f[1], out int at)) known[(f[0], at)] = f[2];
			}
		var fixedSites = new HashSet<(string, int)>();
		foreach (JsonNode rule in JsonNode.Parse(File.ReadAllText(rulesPath))["rules"].AsArray())
			if ((string)rule["id"] == "r8.limits") foreach (JsonNode s in rule["sites"].AsArray()) fixedSites.Add(((string)s[0], (int)s[1]));
		var widened = new HashSet<string>(StringComparer.Ordinal) { "Terraria.Main::npc", "Terraria.Main::projectile" };
		var sites = new List<Site>(); var together = new Dictionary<string, HashSet<string>>();
		using (var module = ModuleDefinition.ReadModule(dll)) Scan(module, "core", fixedSites, widened, sites, together);
		int coreSites = sites.Count;
		if (modsDir != null)
			foreach (string path in Directory.EnumerateFiles(modsDir, "*.tmod").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
			{
				byte[] raw; string mod;
				try { raw = ModCensus.ReadModDll(path, out mod); } catch (Exception) { continue; }
				if (raw == null) continue;
				using var module = ModuleDefinition.ReadModule(new MemoryStream(raw));
				Scan(module, mod, new HashSet<(string, int)>(), new HashSet<string>(), sites, together);
			}
		bool Wide(string a) => widened.Contains(a) || a.StartsWith("row:", StringComparison.Ordinal) && widened.Contains(a.Substring(4));
		foreach (Site s in sites)
		{
			if (s.Context == "arraysize")
				s.Verdict = together.TryGetValue(s.Partner, out var with) && with.Any(a => a != s.Partner && Wide(a)) ? "SLOTINDEXED" : s.Verdict ?? "own size";
			else if (s.Context is "compare" or "init")
				s.Verdict = s.Indexed.Any(Wide) ? "MISSED" : s.Indexed.Count > 0 ? "other arrays" : "no array";
			else if (s.Context == "index-literal") s.Verdict = s.Indexed.Any(Wide) ? "FIXEDSLOT" : "other arrays";
			else s.Verdict = "";
		}
		var csv = new StringBuilder("assembly;method;il;literal;context;partner;next;verdict;indexed\n");
		foreach (Site s in sites)
			csv.Append(s.Assembly).Append(';').Append(s.Method).Append(';').Append(s.Il).Append(';').Append(s.Literal).Append(';').Append(s.Context).Append(';').Append(s.Partner).Append(';')
				.Append(s.Next).Append(';').Append(s.Verdict).Append(';').Append(string.Join(" | ", s.Indexed)).Append('\n');
		File.WriteAllText(outPath, csv.ToString(), new UTF8Encoding(true));
		Console.WriteLine("places the rule changes: " + fixedSites.Count + "; widened arrays: " + widened.Count);
		foreach (string w in widened.OrderBy(x => x, StringComparer.Ordinal)) Console.WriteLine("  widened " + w);
		foreach (var g in sites.GroupBy(s => (s.Assembly == "core" ? "core" : "mods") + ";" + s.Literal / 100 * 100 + ";" + s.Context + ";" + s.Verdict).OrderBy(g => g.Key, StringComparer.Ordinal))
			Console.WriteLine("  " + g.Key + " = " + g.Count());
		var open = sites.Where(s => s.Assembly == "core" && s.Verdict is "MISSED" or "SLOTINDEXED" or "FIXEDSLOT" or "INLIMITMETHOD").Where(s => !known.ContainsKey((s.Method, s.Il))).ToList();
		foreach (Site s in open) Console.WriteLine("  OPEN " + s.Verdict + " " + s.Method + " @" + s.Il + " (" + s.Literal + ") " + s.Partner + " " + string.Join(" | ", s.Indexed));
		Console.WriteLine("flagged places of the core: " + sites.Count(s => s.Assembly == "core" && s.Verdict is "MISSED" or "SLOTINDEXED" or "FIXEDSLOT" or "INLIMITMETHOD") + "; read by hand and listed as known: "
			+ sites.Count(s => s.Assembly == "core" && known.ContainsKey((s.Method, s.Il))) + "; OPEN: " + open.Count);
		Console.WriteLine("core places read: " + coreSites + "; mod places read: " + (sites.Count - coreSites) + "; report: " + outPath);
		return open.Count > 0 ? 2 : 0;
	}
}
