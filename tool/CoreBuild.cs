using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

// Pipeline: pin check -> read (in memory, the input file is never opened for writing) -> rules -> write to the
// launch folder -> structural self-check against the input -> manifest.
public static class CoreBuild
{
	public static string Sha256(string path)
	{
		using var s = File.OpenRead(path);
		return Convert.ToHexString(SHA256.HashData(s));
	}

	internal static uint PeTimestamp(string dll)
	{
		using var s = File.OpenRead(dll);
		using var r = new BinaryReader(s);
		s.Position = 0x3C; int pe = r.ReadInt32();
		s.Position = pe + 8; return r.ReadUInt32();
	}

	public static string InformationalVersion(string dll) => FileVersionInfo.GetVersionInfo(dll).ProductVersion ?? "";

	public static int Info(string dll)
	{
		Console.WriteLine(JsonSerializer.Serialize(new
		{
			path = Path.GetFullPath(dll), bytes = new FileInfo(dll).Length, sha256 = Sha256(dll), informationalVersion = InformationalVersion(dll),
		}, new JsonSerializerOptions { WriteIndented = true }));
		return 0;
	}

	public static ReaderParameters Reader(string steamDir, bool symbols)
	{
		var resolver = new DefaultAssemblyResolver();
		if (steamDir != null)
		{
			resolver.AddSearchDirectory(steamDir);
			string libs = Path.Combine(steamDir, "Libraries");
			if (Directory.Exists(libs))
				foreach (string d in Directory.EnumerateFiles(libs, "*.dll", SearchOption.AllDirectories).Select(Path.GetDirectoryName).Distinct())
					resolver.AddSearchDirectory(d);
			string shared = Path.Combine(steamDir, "dotnet", "shared", "Microsoft.NETCore.App");
			if (Directory.Exists(shared))
				foreach (string d in Directory.GetDirectories(shared)) resolver.AddSearchDirectory(d);
		}
		var p = new ReaderParameters { AssemblyResolver = resolver, ReadingMode = ReadingMode.Immediate, InMemory = true, ReadWrite = false };
		if (symbols) { p.ReadSymbols = true; p.SymbolReaderProvider = new PortablePdbReaderProvider(); }
		return p;
	}

	static bool SamePath(string a, string b) =>
		string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

	static bool IsUnder(string child, string parent)
	{
		string c = Path.GetFullPath(child).TrimEnd('\\', '/') + "\\", p = Path.GetFullPath(parent).TrimEnd('\\', '/') + "\\";
		return c.StartsWith(p, StringComparison.OrdinalIgnoreCase);
	}

	public static int Build(string steamDir, string outDir, string rulesPath, bool launchable)
	{
		if (steamDir == null || outDir == null || rulesPath == null) throw new CoreException("build needs --steam, --out and --rules");
		var sw = Stopwatch.StartNew();
		steamDir = Path.GetFullPath(steamDir); outDir = Path.GetFullPath(outDir);
		string input = Path.Combine(steamDir, "tModLoader.dll");
		if (!File.Exists(input)) throw new CoreException("no tModLoader.dll in " + steamDir);
		if (SamePath(outDir, steamDir) || IsUnder(outDir, steamDir) || IsUnder(steamDir, outDir))
			throw new CoreException("the launch folder must be outside the game folder: " + outDir);

		// 1. pin: exact version and hash of the input
		JsonNode rules = JsonNode.Parse(File.ReadAllText(rulesPath), null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
		JsonNode pin = rules["pin"] ?? throw new CoreException("rules file has no pin");
		string sha = Sha256(input), ver = InformationalVersion(input);
		long bytes = new FileInfo(input).Length;
		string wantSha = (string)pin["sha256"], wantVer = (string)pin["informationalVersion"];
		if (!string.Equals(sha, wantSha, StringComparison.OrdinalIgnoreCase) || ver != wantVer || bytes != (long)pin["bytes"])
			throw new CoreException($"input tModLoader.dll is not the pinned build.\n  have: {ver} sha256={sha} bytes={bytes}\n  want: {wantVer} sha256={wantSha} bytes={pin["bytes"]}");
		DateTime inputStamp = File.GetLastWriteTimeUtc(input);

		// 2. read
		bool pdb = File.Exists(Path.ChangeExtension(input, ".pdb"));
		var asm = AssemblyDefinition.ReadAssembly(input, Reader(steamDir, pdb));
		ModuleDefinition module = asm.MainModule;

		// 3. rules
		RuleContext.Reset(Path.GetDirectoryName(Path.GetFullPath(rulesPath)));
		var applied = new List<object>();
		var log = new List<string>();
		var expected = new HashSet<string>(); var expectedPrefixes = new List<string>();
		foreach (JsonNode r in rules["rules"]?.AsArray() ?? new JsonArray())
		{
			string id = (string)r["id"];
			bool enabled = (bool?)r["enabled"] ?? false;
			IRule rule = RuleRegistry.Find(id);
			if (rule == null) throw new CoreException("rules file names an unknown rule: " + id);
			if (!enabled) { applied.Add(new { id, enabled = false }); continue; }
			var report = new RuleReport(id);
			rule.Apply(module, r, report);
			applied.Add(new { id, enabled = true, report.Changed, report.Skipped, notes = report.Notes });
			expected.UnionWith(report.Expected); expectedPrefixes.AddRange(report.ExpectedPrefixes);
			log.AddRange(report.Notes.Select(n => id + ": " + n));
		}

		// 4. write the copy (never into the game folder)
		Directory.CreateDirectory(outDir);
		string output = Path.Combine(outDir, "tModLoader.dll");
		// same input and same rules must give the same file: keep the input's PE timestamp instead of "now"
		var wp = new WriterParameters { Timestamp = PeTimestamp(input) };
		// written through streams so that the full path of the launch folder is not baked into the file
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
			if (File.Exists(Path.Combine(steamDir, n))) File.Copy(Path.Combine(steamDir, n), Path.Combine(outDir, n), true);
		if (rules["runtimeConfig"] is JsonObject rcOverrides && File.Exists(Path.Combine(outDir, "tModLoader.runtimeconfig.json")))
		{
			string rcPath = Path.Combine(outDir, "tModLoader.runtimeconfig.json");
			JsonNode rcRoot = JsonNode.Parse(File.ReadAllText(rcPath));
			JsonObject props = rcRoot["runtimeOptions"]?["configProperties"] as JsonObject;
			if (props != null)
			{
				foreach (var kv in rcOverrides)
					props[kv.Key] = kv.Value?.DeepClone();
				File.WriteAllText(rcPath, rcRoot.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
			}
		}

		// 5. the input must be untouched
		if (Sha256(input) != sha || File.GetLastWriteTimeUtc(input) != inputStamp) throw new CoreException("the input file changed during the build");

		// 6. structural self-check: the copy may differ from the input only where the enabled rules said it would
		var diff = IlDiff.Compare(input, output, steamDir);
		File.WriteAllLines(Path.Combine(outDir, "core-diff.txt"), diff.Differences);
		var unexpected = diff.Differences.Where(d => !expected.Contains(d) && !expectedPrefixes.Any(p => d.StartsWith(p, StringComparison.Ordinal))).ToList();
		var missing = expected.Where(e => !diff.Differences.Contains(e)).ToList();
		if (unexpected.Count > 0 || missing.Count > 0)
		{
			File.WriteAllLines(Path.Combine(outDir, "core-diff-unexpected.txt"), unexpected.Select(u => "unexpected: " + u).Concat(missing.Select(m => "missing: " + m)));
			File.Delete(output);
			throw new CoreException($"the copy differs from the input outside the enabled rules: {unexpected.Count} unexpected, {missing.Count} missing (core-diff-unexpected.txt); the copy was removed");
		}
		if (File.Exists(Path.Combine(outDir, "core-diff-unexpected.txt"))) File.Delete(Path.Combine(outDir, "core-diff-unexpected.txt"));

		// 7. optional: make the folder directly launchable (NTFS junctions on Windows without admin/Developer Mode; symlinks on Linux/macOS)
		var junctions = new List<string>();
		if (launchable)
		{
			foreach (string n in new[] { "Libraries", "Content", "dotnet", "LaunchUtils" })
			{
				string target = Path.Combine(steamDir, n);
				if (!Directory.Exists(target)) continue;
				string link = Path.Combine(outDir, n);
				try
				{
					string mode = NtfsJunction.CreateOrReplace(link, target, outDir);
					junctions.Add($"{n} ({mode})");
				}
				catch (Exception ex)
				{
					throw new CoreException("cannot link " + link + " -> " + target + ": " + ex.Message);
				}
			}
			File.WriteAllText(Path.Combine(outDir, "steam_appid.txt"), "1281930");
			File.WriteAllText(Path.Combine(outDir, "start-dingdong-core.bat"),
				"@echo off\r\nrem Ding Dong core: starts the rewritten copy. The ordinary game (Steam) is untouched and remains the rollback.\r\ncd /d \"%~dp0\"\r\nset DOTNET_gcServer=0\r\nset DOTNET_GCConserveMemory=5\r\nset DOTNET_GCRetainVM=0\r\nset SteamAppId=1281930\r\n\"" +
				Path.Combine(outDir, "dotnet", "dotnet.exe") + "\" tModLoader.dll %*\r\n");
		}

		var manifest = new
		{
			schema = "dingdong-core-manifest-v1",
			tool = Program.ToolVersion,
			builtUtc = DateTime.UtcNow.ToString("O"),
			input = new { path = input, sha256 = sha, bytes, informationalVersion = ver },
			output = new { path = output, sha256 = Sha256(output), bytes = new FileInfo(output).Length, pdb },
			rulesFile = new { path = Path.GetFullPath(rulesPath), sha256 = Sha256(rulesPath) },
			rules = applied,
			selfCheck = new { diff.Types, diff.Methods, diff.Instructions, diff.Fields, diff.Resources, differences = diff.Differences.Count },
			junctions,
			seconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
		};
		File.WriteAllText(Path.Combine(outDir, "core-manifest.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
		Console.WriteLine(JsonSerializer.Serialize(new
		{
			status = "BUILT", outDir, manifest.output.sha256, rulesEnabled = applied.Count(a => (bool)a.GetType().GetProperty("enabled").GetValue(a)),
			differences = diff.Differences.Count, diff.Types, diff.Methods, diff.Instructions, manifest.seconds,
		}));
		return 0;
	}
}
