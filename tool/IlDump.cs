using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

// Developer aid: print the members of a type or the IL of a method. Read-only.
static class IlDump
{
	static TypeDefinition Find(ModuleDefinition m, string name)
	{
		foreach (var t in m.Types)
		{
			if (t.FullName == name) return t;
			foreach (var n in Nested(t)) if (n.FullName == name) return n;
		}
		return null;
	}

	static IEnumerable<TypeDefinition> Nested(TypeDefinition t)
	{
		foreach (var n in t.NestedTypes) { yield return n; foreach (var x in Nested(n)) yield return x; }
	}

	public static int Members(string dll, string typeName)
	{
		using var a = AssemblyDefinition.ReadAssembly(dll, new ReaderParameters { InMemory = true });
		TypeDefinition t = Find(a.MainModule, typeName);
		if (t == null) { Console.Error.WriteLine("no type " + typeName); return 1; }
		Console.WriteLine($"{t.Attributes} {t.FullName} : {t.BaseType?.FullName}");
		foreach (var i in t.Interfaces) Console.WriteLine("  implements " + i.InterfaceType.FullName);
		foreach (var f in t.Fields) Console.WriteLine($"  F {(f.IsPublic ? "public" : f.IsPrivate ? "private" : "internal")}{(f.IsStatic ? " static" : "")}{(f.IsInitOnly ? " readonly" : "")}{(f.IsLiteral ? " const" : "")} {f.FieldType.FullName} {f.Name}{(f.CustomAttributes.Any(c => c.AttributeType.Name == "ThreadStaticAttribute") ? " [ThreadStatic]" : "")}");
		foreach (var p in t.Properties) Console.WriteLine($"  P {p.PropertyType.FullName} {p.Name} {(p.GetMethod != null ? "get" : "")} {(p.SetMethod != null ? "set" : "")}");
		foreach (var m in t.Methods) Console.WriteLine($"  M {(m.IsPublic ? "public" : m.IsPrivate ? "private" : "internal")}{(m.IsStatic ? " static" : "")} {m.ReturnType.FullName} {m.Name}({string.Join(", ", m.Parameters.Select(p => p.ParameterType.FullName + " " + p.Name))}) il={(m.HasBody ? m.Body.Instructions.Count : 0)}");
		return 0;
	}

	public static int Method(string dll, string spec, int paramCount)
	{
		// with a .pdb next to the file every instruction that starts a source line is printed with that line number
		bool symbols = File.Exists(Path.ChangeExtension(dll, ".pdb"));
		var rp = new ReaderParameters { InMemory = true };
		if (symbols) { rp.ReadSymbols = true; rp.SymbolReaderProvider = new Mono.Cecil.Cil.PortablePdbReaderProvider(); }
		using var a = AssemblyDefinition.ReadAssembly(dll, rp);
		int k = spec.LastIndexOf("::");
		TypeDefinition t = Find(a.MainModule, spec[..k]);
		if (t == null) { Console.Error.WriteLine("no type " + spec[..k]); return 1; }
		string name = spec[(k + 2)..];
		foreach (var m in t.Methods.Where(m => m.Name == name && (paramCount < 0 || m.Parameters.Count == paramCount)))
		{
			Console.WriteLine("== " + m.FullName);
			if (!m.HasBody) continue;
			var pos = new Dictionary<Instruction, int>();
			for (int i = 0; i < m.Body.Instructions.Count; i++) pos[m.Body.Instructions[i]] = i;
			for (int i = 0; i < m.Body.Variables.Count; i++) Console.WriteLine($"   loc{i}: {m.Body.Variables[i].VariableType.FullName}");
			for (int i = 0; i < m.Body.Instructions.Count; i++)
			{
				Instruction ins = m.Body.Instructions[i];
				var sp = symbols ? m.DebugInformation.GetSequencePoint(ins) : null;
				Console.WriteLine($"{i,6}  {ins.OpCode.Name,-12} {IlDiff.Operand(ins.Operand, pos)}" + (sp != null && !sp.IsHidden ? "    // line " + sp.StartLine : ""));
			}
			foreach (var h in m.Body.ExceptionHandlers)
				Console.WriteLine($"   {h.HandlerType} try {pos[h.TryStart]}..{(h.TryEnd == null ? -1 : pos[h.TryEnd])} handler {pos[h.HandlerStart]}..{(h.HandlerEnd == null ? -1 : pos[h.HandlerEnd])} {h.CatchType?.FullName}");
		}
		return 0;
	}

	// DingDongCore sitelines <dll with pdb> <rules json> : every creature-limit site of rule r8.limits (literal 200 / 201)
	// mapped to the source line of the nearest sequence point at or before it, as TSV:
	// document, start line, start column, end line, end column, literal, method, instruction index (13.11: PR to tModLoader)
	public static int SiteLines(string dll, string rulesFile)
	{
		var rp = new ReaderParameters { InMemory = true, ReadSymbols = true, SymbolReaderProvider = new Mono.Cecil.Cil.PortablePdbReaderProvider() };
		using var a = AssemblyDefinition.ReadAssembly(dll, rp);
		var methods = new Dictionary<string, MethodDefinition>();
		foreach (var t in a.MainModule.GetTypes()) foreach (var m in t.Methods) methods.TryAdd(IlDiff.MethodKey(m), m);
		var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rulesFile));
		int missing = 0;
		foreach (var rule in root["rules"].AsArray())
		{
			if ((string)rule["id"] != "r8.limits") continue;
			foreach (var s in rule["sites"].AsArray())
			{
				string key = (string)s[0]; int il = (int)s[1], literal = (int)s[2];
				if (literal != 200 && literal != 201) continue;
				var m = methods[key];
				Mono.Cecil.Cil.SequencePoint sp = null;
				for (int i = il; i >= 0 && sp == null; i--)
				{
					var p = m.DebugInformation.GetSequencePoint(m.Body.Instructions[i]);
					if (p != null && !p.IsHidden) sp = p;
				}
				if (sp == null) { missing++; Console.WriteLine($"?	0	0	0	0	{literal}	{key}	{il}"); continue; }
				Console.WriteLine($"{sp.Document.Url}	{sp.StartLine}	{sp.StartColumn}	{sp.EndLine}	{sp.EndColumn}	{literal}	{key}	{il}");
			}
		}
		Console.Error.WriteLine("sites without a source line: " + missing);
		return 0;
	}

	// DingDongCore callers <dll> <name fragment> : every method that calls (or takes the address of) a method whose
	// "Type::Name" contains the fragment, with the number of such sites
	public static int Callers(string dll, string fragment)
	{
		using var module = Mono.Cecil.ModuleDefinition.ReadModule(dll);
		foreach (var t in module.GetTypes())
			foreach (var m in t.Methods)
			{
				if (!m.HasBody) continue;
				var hits = new System.Collections.Generic.Dictionary<string, int>();
				foreach (var i in m.Body.Instructions)
					if (i.Operand is Mono.Cecil.MethodReference r)
					{
						string name = r.DeclaringType.Name + "::" + r.Name;
						if (name.Contains(fragment, System.StringComparison.Ordinal)) hits[name] = hits.GetValueOrDefault(name) + 1;
					}
				foreach (var h in hits) System.Console.WriteLine(t.FullName + "::" + m.Name + "/" + m.Parameters.Count + "  ->  " + h.Key + " x" + h.Value);
			}
		return 0;
	}

	// DingDongCore fielduse <dll> <Type::field> : every method that reads or writes the field, with the number of such
	// sites and the integer literals of the method that look like entity limits (200, 201, 600, 601, 1000, 1001, 3000)
	public static int FieldUse(string dll, string field)
	{
		using var module = Mono.Cecil.ModuleDefinition.ReadModule(dll);
		foreach (var t in module.GetTypes())
			foreach (var m in t.Methods)
			{
				if (!m.HasBody) continue;
				int uses = 0; var literals = new System.Collections.Generic.SortedDictionary<int, int>();
				foreach (var i in m.Body.Instructions)
				{
					if (i.Operand is Mono.Cecil.FieldReference f && (f.DeclaringType.Name + "::" + f.Name) == field) uses++;
					if (i.OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4 && i.Operand is int v && (v is 200 or 201 or 600 or 601 or 1000 or 1001 or 3000)) literals[v] = literals.GetValueOrDefault(v) + 1;
				}
				if (uses > 0) System.Console.WriteLine(t.FullName + "::" + m.Name + "/" + m.Parameters.Count + "  uses=" + uses + "  literals=" + string.Join(",", System.Linq.Enumerable.Select(literals, kv => kv.Key + "x" + kv.Value)));
			}
		return 0;
	}
}
