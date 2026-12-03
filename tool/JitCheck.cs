using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;

namespace DingDongCore;

// Offline check of a built copy, without starting the game: every method the rules changed or added is compiled
// by the JIT in this process. Invalid IL (bad stack, bad branch, broken exception region, unresolved member) fails
// here instead of in the middle of a tick.
//   DingDongCore jitcheck --core <launch dir> --steam <tModLoader dir>
static class JitCheck
{
	public static int Run(string coreDir, string steamDir)
	{
		string dll = Path.Combine(coreDir, "tModLoader.dll"), diff = Path.Combine(coreDir, "core-diff.txt");
		if (!File.Exists(dll) || !File.Exists(diff)) throw new CoreException("no built copy in " + coreDir);
		var changedMethods = new HashSet<string>(); var addedTypes = new HashSet<string>();
		foreach (string line in File.ReadLines(diff))
		{
			if (line.StartsWith("method body: ", StringComparison.Ordinal)) { string rest = line["method body: ".Length..]; int k = rest.LastIndexOf("): ", StringComparison.Ordinal); changedMethods.Add(k > 0 ? rest[..(k + 1)] : rest); }
			else if (line.StartsWith("type added: ", StringComparison.Ordinal)) addedTypes.Add(line["type added: ".Length..]);
			else if (line.StartsWith("method added: ", StringComparison.Ordinal)) changedMethods.Add(line["method added: ".Length..]);
		}
		var tokens = new List<(int token, string name)>();
		using (var asm = AssemblyDefinition.ReadAssembly(dll, new ReaderParameters { InMemory = true }))
			foreach (var t in asm.MainModule.GetTypes())
				foreach (var m in t.Methods)
				{
					if (!m.HasBody || m.HasGenericParameters || t.HasGenericParameters) continue;
					string key = IlDiff.MethodKey(m);
					if (changedMethods.Contains(key) || addedTypes.Contains(t.FullName)) tokens.Add((m.MetadataToken.ToInt32(), key));
				}

		var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (string f in Directory.EnumerateFiles(Path.Combine(steamDir, "Libraries"), "*.dll", SearchOption.AllDirectories))
		{
			string n = Path.GetFileNameWithoutExtension(f);
			// prefer the framework flavour the game itself uses
			if (!index.ContainsKey(n) || f.Contains("net8.0") || f.Contains("netstandard2.1") && !index[n].Contains("net8.0")) index[n] = f;
		}
		AssemblyLoadContext.Default.Resolving += (ctx, name) => index.TryGetValue(name.Name, out string p) ? ctx.LoadFromAssemblyPath(p) : null;
		Assembly loaded = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(dll));
		int ok = 0; var failed = new List<string>();
		foreach (var (token, name) in tokens)
		{
			try
			{
				MethodBase mb = loaded.ManifestModule.ResolveMethod(token);
				RuntimeHelpers.PrepareMethod(mb.MethodHandle);
				ok++;
			}
			catch (Exception e) { failed.Add(name + " -> " + e.GetType().Name + ": " + e.Message.Split('\n')[0]); }
		}
		Console.WriteLine($"jitcheck: methods={tokens.Count} compiled={ok} failed={failed.Count}");
		foreach (string f in failed.Take(30)) Console.WriteLine("  FAILED " + f);
		File.WriteAllLines(Path.Combine(coreDir, "core-jitcheck.txt"), new[] { $"methods={tokens.Count} compiled={ok} failed={failed.Count}" }.Concat(failed));
		return failed.Count == 0 && tokens.Count > 0 ? 0 : 1;
	}
}
