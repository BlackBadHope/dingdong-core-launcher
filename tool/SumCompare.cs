using System.Text.Json;

namespace DingDongCore;

// Compares two state-checksum logs written by the DingDongCoreProbe test mod (one line per 60 ticks).
// Columns npc, proj, item, player, chest, tile, world, mod must be equal on every checkpoint. The rng and scratch
// columns (generator state, scratch statics of Collision/DelegateMethods) are compared only with --strict-rng
// (single-threaded stages). net (bytes the server sent to the scene client), dust and gore are reported as information.
static class SumCompare
{
	static readonly string[] Hard = { "npc", "proj", "item", "player", "chest", "tile", "world", "mod" };
	static readonly string[] Strict = { "rng", "scratch" };
	static readonly string[] HeaderMustMatch = { "version", "scene", "sceneSha", "worldSha", "seed", "side", "period", "ticks" };

	static Dictionary<string, string> Parse(string line)
	{
		var d = new Dictionary<string, string>();
		foreach (string part in line.Split('|').Skip(1))
		{
			int k = part.IndexOf('=');
			if (k > 0) d[part[..k]] = part[(k + 1)..];
		}
		return d;
	}

	sealed class Log
	{
		public Dictionary<string, string> Header = new(), End = new();
		public SortedDictionary<int, Dictionary<string, string>> Ticks = new();
		public string Path;
	}

	static Log Read(string path)
	{
		var log = new Log { Path = path };
		foreach (string raw in File.ReadLines(path))
		{
			int at = raw.IndexOf("CORESUM", StringComparison.Ordinal);
			if (at < 0) continue;
			string line = raw[at..];
			if (line.StartsWith("CORESUM_HEADER|")) log.Header = Parse(line);
			else if (line.StartsWith("CORESUM_END|")) log.End = Parse(line);
			else if (line.StartsWith("CORESUM|")) { var d = Parse(line); log.Ticks[int.Parse(d["tick"])] = d; }
		}
		return log;
	}

	public static int Run(string pathA, string pathB, bool strictRng, string outPath)
	{
		Log a = Read(pathA), b = Read(pathB);
		var problems = new List<string>();
		var info = new List<string>();
		foreach (string k in HeaderMustMatch)
			if (a.Header.GetValueOrDefault(k) != b.Header.GetValueOrDefault(k)) problems.Add($"header {k}: {a.Header.GetValueOrDefault(k)} vs {b.Header.GetValueOrDefault(k)}");
		if (a.End.GetValueOrDefault("status") != "COMPLETE") problems.Add("A did not complete: " + a.End.GetValueOrDefault("status", "no end line"));
		if (b.End.GetValueOrDefault("status") != "COMPLETE") problems.Add("B did not complete: " + b.End.GetValueOrDefault("status", "no end line"));
		if (a.Ticks.Count == 0) problems.Add("A has no checkpoints");
		if (a.Ticks.Count != b.Ticks.Count) problems.Add($"checkpoint count: {a.Ticks.Count} vs {b.Ticks.Count}");

		int firstBad = -1, equal = 0, rngEqual = 0, cosmeticEqual = 0, netEqual = 0;
		var badColumns = new SortedSet<string>();
		foreach (var kv in a.Ticks)
		{
			if (!b.Ticks.TryGetValue(kv.Key, out var y)) { problems.Add("B has no checkpoint " + kv.Key); continue; }
			var x = kv.Value;
			var bad = Hard.Where(c => x.GetValueOrDefault(c) != y.GetValueOrDefault(c)).ToList();
			bool rng = Strict.All(c => x.GetValueOrDefault(c) == y.GetValueOrDefault(c));
			if (rng) rngEqual++;
			if (x.GetValueOrDefault("net") == y.GetValueOrDefault("net")) netEqual++;
			if (x.GetValueOrDefault("dust") == y.GetValueOrDefault("dust") && x.GetValueOrDefault("gore") == y.GetValueOrDefault("gore")) cosmeticEqual++;
			if (strictRng) bad.AddRange(Strict.Where(c => x.GetValueOrDefault(c) != y.GetValueOrDefault(c)));
			if (bad.Count == 0) { equal++; continue; }
			foreach (string c in bad) badColumns.Add(c);
			if (firstBad < 0)
			{
				firstBad = kv.Key;
				problems.Add($"first divergence at tick {kv.Key}: " + string.Join(", ", bad.Select(c => $"{c} {x.GetValueOrDefault(c)} vs {y.GetValueOrDefault(c)}")));
				problems.AddRange(Detail(a.Path, b.Path, kv.Key));
			}
		}
		bool same = problems.Count == 0;
		var result = new
		{
			verdict = same ? "IDENTICAL" : "DIFFERENT",
			strictRng,
			checkpoints = a.Ticks.Count, equal, rngAndScratchEqual = rngEqual, netEqual, cosmeticEqual,
			firstDivergentTick = firstBad, divergentColumns = badColumns,
			scene = a.Header.GetValueOrDefault("scene"), ticks = a.Header.GetValueOrDefault("ticks"), side = a.Header.GetValueOrDefault("side"),
			coreA = a.Header.GetValueOrDefault("core"), coreB = b.Header.GetValueOrDefault("core"),
			lastA = a.Ticks.Count > 0 ? a.Ticks.Last().Value : null,
			problems,
		};
		string json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
		if (outPath != null) File.WriteAllText(outPath, json);
		Console.WriteLine(json);
		return same ? 0 : 1;
	}

	// The detail file next to each log lists every entity and every changed tile section per checkpoint.
	static IEnumerable<string> Detail(string pathA, string pathB, int tick)
	{
		string da = System.IO.Path.ChangeExtension(pathA, ".detail.log"), db = System.IO.Path.ChangeExtension(pathB, ".detail.log");
		if (!File.Exists(da) || !File.Exists(db)) yield break;
		string prefix = "D|" + tick + "|";
		// entity lines: D|tick|kind|slot|type|stateHash|modHash|x|y|extra ; tile lines: D|tick|T|sx|sy|hash
		var la = File.ReadLines(da).Where(l => l.StartsWith(prefix)).ToHashSet();
		var lb = File.ReadLines(db).Where(l => l.StartsWith(prefix)).ToHashSet();
		int shown = 0;
		foreach (string l in la.Except(lb).OrderBy(s => s)) { if (shown++ >= 12) break; yield return "  only A: " + l; }
		shown = 0;
		foreach (string l in lb.Except(la).OrderBy(s => s)) { if (shown++ >= 12) break; yield return "  only B: " + l; }
	}
}
