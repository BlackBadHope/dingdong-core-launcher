// DingDongCore patchlimits --in <core folder> --out <new folder> --steam <game folder> --rules-old <rules the copy
//                          was built with> --rules-new <rules with the added limit places>
//
// Makes "the same copy plus the limit places that were missing" (12.11: the owner's copy own3 has five loops over
// creature-indexed arrays that still stop at 200). The copy itself is the input: nothing but the operands of those
// loop bounds changes, so everything else in it - the runtime it was built with, every other rule - stays as it was
// tested. The input folder is only read.
//
// A place is given by the position of the number in the ORIGINAL method (pinned game file). In the copy the method may
// have been changed by other rules, so the place is found by rank: among the numbers of that value which the old rules
// left in the original method, the n-th one is the n-th number of that value still present in the copy's method.
using System.Text.Json;
using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

static class PatchLimits
{
	static List<(string method, int il, int literal)> Sites(string rulesPath, out int npc, out int proj)
	{
		npc = proj = 0; var list = new List<(string, int, int)>();
		foreach (JsonNode rule in JsonNode.Parse(File.ReadAllText(rulesPath))["rules"].AsArray())
			if ((string)rule["id"] == "r8.limits")
			{
				npc = (int)rule["npc"]; proj = (int)rule["projectile"];
				foreach (JsonNode s in rule["sites"].AsArray()) list.Add(((string)s[0], (int)s[1], (int)s[2]));
			}
		return list;
	}

	public static int Run(string inDir, string outDir, string steamDir, string oldRules, string newRules)
	{
		if (Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any()) throw new CoreException("the output folder exists and is not empty: " + outDir);
		var oldSites = Sites(oldRules, out int npcOld, out int projOld); var newSites = Sites(newRules, out int npc, out int proj);
		if (npcOld != npc) throw new CoreException($"the creature limit differs between the rule files ({npcOld} and {npc})");
		var oldSet = new HashSet<(string, int, int)>(oldSites);
		var add = newSites.Where(s => !oldSet.Contains(s)).ToList();
		if (add.Count == 0) throw new CoreException("the new rules add no limit place");
		string input = Path.Combine(inDir, "tModLoader.dll"), steamDll = Path.Combine(steamDir, "tModLoader.dll");
		string inputSha = CoreBuild.Sha256(input); DateTime inputStamp = File.GetLastWriteTimeUtc(input);
		bool pdb = File.Exists(Path.ChangeExtension(input, ".pdb"));
		var done = new List<object>();
		using var original = ModuleDefinition.ReadModule(steamDll, new ReaderParameters { InMemory = true });
		var asm = AssemblyDefinition.ReadAssembly(input, CoreBuild.Reader(steamDir, pdb));
		var originalMethods = new Dictionary<string, MethodDefinition>(); var copyMethods = new Dictionary<string, MethodDefinition>();
		foreach (var t in original.GetTypes()) foreach (var m in t.Methods) originalMethods.TryAdd(IlDiff.MethodKey(m), m);
		foreach (var t in asm.MainModule.GetTypes()) foreach (var m in t.Methods) copyMethods.TryAdd(IlDiff.MethodKey(m), m);
		foreach (var group in add.GroupBy(s => (s.method, s.literal)))
		{
			string key = group.Key.method; int literal = group.Key.literal;
			if (literal != 200 && literal != 201) throw new CoreException("only creature limit places can be patched into a copy: " + key + " has " + literal);
			if (!originalMethods.TryGetValue(key, out var om) || !copyMethods.TryGetValue(key, out var cm)) throw new CoreException("no method " + key);
			var oi = om.Body.Instructions; var ci = cm.Body.Instructions;
			bool Is(Instruction i) => i.OpCode.Code == Code.Ldc_I4 && i.Operand is int v && v == literal;
			var changedBefore = new HashSet<int>(oldSites.Where(s => s.method == key && s.literal == literal).Select(s => s.il));
			var left = Enumerable.Range(0, oi.Count).Where(i => Is(oi[i]) && !changedBefore.Contains(i)).ToList();
			var inCopy = ci.Where(Is).ToList();
			if (left.Count != inCopy.Count) throw new CoreException($"{key}: {left.Count} numbers {literal} were left by the old rules, the copy has {inCopy.Count}");
			foreach (var s in group)
			{
				int rank = left.IndexOf(s.il);
				if (rank < 0) throw new CoreException($"{key}: no number {literal} at position {s.il} of the original method");
				int to = npc + (literal - 200);
				inCopy[rank].Operand = to;
				done.Add(new { method = key, originalIl = s.il, from = literal, to });
			}
		}
		Directory.CreateDirectory(outDir);
		string output = Path.Combine(outDir, "tModLoader.dll");
		var wp = new WriterParameters { Timestamp = CoreBuild.PeTimestamp(input) };
		using (var dllStream = new MemoryStream())
		using (var pdbStream = new MemoryStream())
		{
			if (pdb) { wp.WriteSymbols = true; wp.SymbolWriterProvider = new PortablePdbWriterProvider(); wp.SymbolStream = pdbStream; }
			asm.Write(dllStream, wp);
			File.WriteAllBytes(output, dllStream.ToArray());
			if (pdb) File.WriteAllBytes(Path.ChangeExtension(output, ".pdb"), pdbStream.ToArray());
		}
		asm.Dispose();
		foreach (string n in new[] { "tModLoader.deps.json", "tModLoader.runtimeconfig.json", "tModLoader.runtimeconfig.dev.json" })
			if (File.Exists(Path.Combine(inDir, n))) File.Copy(Path.Combine(inDir, n), Path.Combine(outDir, n), true);
		if (CoreBuild.Sha256(input) != inputSha || File.GetLastWriteTimeUtc(input) != inputStamp) throw new CoreException("the input copy changed during the patch");

		// what differs from the copy it was made from: must be exactly the patched methods
		var fromCopy = IlDiff.Compare(input, output, steamDir);
		File.WriteAllLines(Path.Combine(outDir, "patch-diff.txt"), fromCopy.Differences);
		var wanted = new HashSet<string>(done.Select(d => (string)((dynamic)d).method));
		var strange = fromCopy.Differences.Where(d => !wanted.Any(w => d.Contains(w, StringComparison.Ordinal))).ToList();
		if (strange.Count > 0 || fromCopy.Differences.Count != wanted.Count)
		{
			File.Delete(output);
			throw new CoreException($"the patched copy differs from its input in {fromCopy.Differences.Count} places, expected {wanted.Count} methods; unexpected: {string.Join(" / ", strange.Take(5))}");
		}
		// against the game file, for the offline compile check
		var fromGame = IlDiff.Compare(steamDll, output, steamDir);
		File.WriteAllLines(Path.Combine(outDir, "core-diff.txt"), fromGame.Differences);
		var manifest = new
		{
			schema = "dingdong-core-patch-v1",
			tool = Program.ToolVersion,
			builtUtc = DateTime.UtcNow.ToString("O"),
			input = new { path = input, sha256 = inputSha },
			output = new { path = output, sha256 = CoreBuild.Sha256(output), bytes = new FileInfo(output).Length, pdb },
			rulesOld = new { path = Path.GetFullPath(oldRules), sha256 = CoreBuild.Sha256(oldRules) },
			rulesNew = new { path = Path.GetFullPath(newRules), sha256 = CoreBuild.Sha256(newRules) },
			patched = done,
			differencesFromInput = fromCopy.Differences.Count,
			differencesFromGame = fromGame.Differences.Count,
		};
		File.WriteAllText(Path.Combine(outDir, "core-manifest.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
		Console.WriteLine(JsonSerializer.Serialize(new { status = "PATCHED", outDir, sha256 = manifest.output.sha256, input = inputSha, patched = done.Count, differencesFromInput = fromCopy.Differences.Count }));
		return 0;
	}
}
