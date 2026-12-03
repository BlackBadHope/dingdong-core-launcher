using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

// Structural comparison of two builds of the core: types, fields, methods (attributes, locals, every instruction
// with its operand, exception handlers), custom attributes, resources, references. This is the audit of what a
// rule set really changed; with no rule enabled the list must be empty.
sealed class DiffResult
{
	public int Types, Methods, Instructions, Fields, Resources;
	public List<string> Differences = new();
}

static class IlDiff
{
	public static int Run(string a, string b, string outPath)
	{
		var r = Compare(a, b, Path.GetDirectoryName(Path.GetFullPath(a)));
		if (outPath != null) File.WriteAllLines(outPath, r.Differences);
		Console.WriteLine($"types={r.Types} methods={r.Methods} instructions={r.Instructions} fields={r.Fields} resources={r.Resources} differences={r.Differences.Count}");
		foreach (string d in r.Differences.Take(60)) Console.WriteLine("  " + d);
		if (r.Differences.Count > 60) Console.WriteLine($"  ... and {r.Differences.Count - 60} more");
		return r.Differences.Count == 0 ? 0 : 1;
	}

	public static DiffResult Compare(string pathA, string pathB, string steamDir)
	{
		var res = new DiffResult();
		using var a = AssemblyDefinition.ReadAssembly(pathA, CoreBuild.Reader(steamDir, false));
		using var b = AssemblyDefinition.ReadAssembly(pathB, CoreBuild.Reader(steamDir, false));
		ModuleDefinition ma = a.MainModule, mb = b.MainModule;
		var D = res.Differences;

		if (a.Name.FullName != b.Name.FullName) D.Add($"assembly name: {a.Name.FullName} -> {b.Name.FullName}");
		if (ma.Mvid != mb.Mvid) D.Add($"module mvid: {ma.Mvid} -> {mb.Mvid}");
		if (ma.Kind != mb.Kind || ma.Architecture != mb.Architecture || ma.Attributes != mb.Attributes || ma.Runtime != mb.Runtime)
			D.Add($"module header: {ma.Kind}/{ma.Architecture}/{ma.Attributes}/{ma.Runtime} -> {mb.Kind}/{mb.Architecture}/{mb.Attributes}/{mb.Runtime}");
		SetDiff(D, "assembly reference", ma.AssemblyReferences.Select(r => r.FullName), mb.AssemblyReferences.Select(r => r.FullName));
		SetDiff(D, "module reference", ma.ModuleReferences.Select(r => r.Name), mb.ModuleReferences.Select(r => r.Name));
		Attrs(D, "assembly", a.CustomAttributes, b.CustomAttributes);
		Attrs(D, "module", ma.CustomAttributes, mb.CustomAttributes);

		var ra = ma.Resources.ToDictionary(r => r.Name, ResHash); var rb = mb.Resources.ToDictionary(r => r.Name, ResHash);
		res.Resources = ra.Count;
		foreach (var kv in ra) { if (!rb.TryGetValue(kv.Key, out string h)) D.Add("resource removed: " + kv.Key); else if (h != kv.Value) D.Add("resource changed: " + kv.Key); }
		foreach (var kv in rb) if (!ra.ContainsKey(kv.Key)) D.Add("resource added: " + kv.Key);

		var ta = Keyed(AllTypes(ma), t => t.FullName); var tb = Keyed(AllTypes(mb), t => t.FullName);
		res.Types = ta.Count;
		foreach (var t in tb.Keys) if (!ta.ContainsKey(t)) D.Add("type added: " + t);
		foreach (var kv in ta)
		{
			if (!tb.TryGetValue(kv.Key, out TypeDefinition y)) { D.Add("type removed: " + kv.Key); continue; }
			TypeDefinition x = kv.Value;
			string n = kv.Key;
			if (x.Attributes != y.Attributes) D.Add($"type attributes: {n}: {x.Attributes} -> {y.Attributes}");
			if (x.BaseType?.FullName != y.BaseType?.FullName) D.Add($"type base: {n}");
			if (x.PackingSize != y.PackingSize || x.ClassSize != y.ClassSize) D.Add($"type layout: {n}");
			SetDiff(D, "interface of " + n, x.Interfaces.Select(i => i.InterfaceType.FullName), y.Interfaces.Select(i => i.InterfaceType.FullName));
			SetDiff(D, "generic parameter of " + n, x.GenericParameters.Select(g => g.Name + ":" + g.Attributes), y.GenericParameters.Select(g => g.Name + ":" + g.Attributes));
			Attrs(D, "type " + n, x.CustomAttributes, y.CustomAttributes);
			SetDiff(D, "property of " + n, x.Properties.Select(p => p.FullName + "|" + p.Attributes + "|" + p.GetMethod?.Name + "|" + p.SetMethod?.Name), y.Properties.Select(p => p.FullName + "|" + p.Attributes + "|" + p.GetMethod?.Name + "|" + p.SetMethod?.Name));
			SetDiff(D, "event of " + n, x.Events.Select(p => p.FullName + "|" + p.Attributes), y.Events.Select(p => p.FullName + "|" + p.Attributes));

			var fa = Keyed(x.Fields, f => f.FullName); var fb = Keyed(y.Fields, f => f.FullName);
			res.Fields += fa.Count;
			foreach (var f in fb.Keys) if (!fa.ContainsKey(f)) D.Add("field added: " + f);
			foreach (var fk in fa)
			{
				if (!fb.TryGetValue(fk.Key, out FieldDefinition g)) { D.Add("field removed: " + fk.Key); continue; }
				FieldDefinition f = fk.Value;
				if (f.Attributes != g.Attributes) D.Add($"field attributes: {fk.Key}: {f.Attributes} -> {g.Attributes}");
				if (!Equals(f.Constant, g.Constant) && !(f.Constant is null && g.Constant is null)) D.Add("field constant: " + fk.Key);
				if (!(f.InitialValue ?? Array.Empty<byte>()).AsSpan().SequenceEqual(g.InitialValue ?? Array.Empty<byte>())) D.Add("field initial value: " + fk.Key);
				if (f.Offset != g.Offset) D.Add("field offset: " + fk.Key);
				Attrs(D, "field " + fk.Key, f.CustomAttributes, g.CustomAttributes);
			}
			// field order matters for layout and static initialisation order
			if (!x.Fields.Select(f => f.Name).SequenceEqual(y.Fields.Select(f => f.Name)) && fa.Count == fb.Count) D.Add("field order: " + n);

			var mda = Keyed(x.Methods, MethodKey); var mdb = Keyed(y.Methods, MethodKey);
			foreach (var m in mdb.Keys) if (!mda.ContainsKey(m)) D.Add("method added: " + m);
			foreach (var mk in mda)
			{
				res.Methods++;
				if (!mdb.TryGetValue(mk.Key, out MethodDefinition q)) { D.Add("method removed: " + mk.Key); continue; }
				MethodDefinition p = mk.Value;
				if (p.Attributes != q.Attributes || p.ImplAttributes != q.ImplAttributes || p.SemanticsAttributes != q.SemanticsAttributes)
					D.Add($"method attributes: {mk.Key}");
				Attrs(D, "method " + mk.Key, p.CustomAttributes, q.CustomAttributes);
				Attrs(D, "method return " + mk.Key, p.MethodReturnType.CustomAttributes, q.MethodReturnType.CustomAttributes);
				for (int i = 0; i < p.Parameters.Count; i++)
				{
					if (p.Parameters[i].Attributes != q.Parameters[i].Attributes || p.Parameters[i].Name != q.Parameters[i].Name) D.Add($"parameter {i} of {mk.Key}");
					Attrs(D, $"parameter {i} of {mk.Key}", p.Parameters[i].CustomAttributes, q.Parameters[i].CustomAttributes);
				}
				SetDiff(D, "override of " + mk.Key, p.Overrides.Select(o => o.FullName), q.Overrides.Select(o => o.FullName));
				if (p.HasPInvokeInfo != q.HasPInvokeInfo || p.HasPInvokeInfo && (p.PInvokeInfo.EntryPoint != q.PInvokeInfo.EntryPoint || p.PInvokeInfo.Module.Name != q.PInvokeInfo.Module.Name || p.PInvokeInfo.Attributes != q.PInvokeInfo.Attributes))
					D.Add("pinvoke: " + mk.Key);
				if (p.HasBody != q.HasBody) { D.Add("method body presence: " + mk.Key); continue; }
				if (!p.HasBody) continue;
				res.Instructions += p.Body.Instructions.Count;
				string why = BodyDiff(p.Body, q.Body);
				if (why != null) D.Add($"method body: {mk.Key}: {why}");
			}
			if (!x.Methods.Select(MethodKey).SequenceEqual(y.Methods.Select(MethodKey)) && mda.Count == mdb.Count) D.Add("method order: " + n);
		}
		return res;
	}

	public static string MethodKey(MethodDefinition m) => m.FullName + (m.HasGenericParameters ? "`" + m.GenericParameters.Count : "");

	// Dictionary by key; a repeated key (same printed signature) gets a running number, in declaration order.
	static Dictionary<string, T> Keyed<T>(IEnumerable<T> items, Func<T, string> key)
	{
		var d = new Dictionary<string, T>();
		foreach (T item in items)
		{
			string k = key(item); int n = 1;
			while (!d.TryAdd(n == 1 ? k : k + "#" + n, item)) n++;
		}
		return d;
	}

	static IEnumerable<TypeDefinition> AllTypes(ModuleDefinition m)
	{
		var stack = new Stack<TypeDefinition>(m.Types.Reverse());
		while (stack.Count > 0)
		{
			var t = stack.Pop();
			yield return t;
			foreach (var n in t.NestedTypes.Reverse()) stack.Push(n);
		}
	}

	static string ResHash(Resource r) => r is EmbeddedResource e ? Convert.ToHexString(SHA256.HashData(e.GetResourceData())) : r.ResourceType.ToString();

	static void SetDiff(List<string> d, string what, IEnumerable<string> a, IEnumerable<string> b)
	{
		var la = a.ToList(); var lb = b.ToList();
		if (la.SequenceEqual(lb)) return;
		foreach (string s in la.Except(lb)) d.Add($"{what} removed: {s}");
		foreach (string s in lb.Except(la)) d.Add($"{what} added: {s}");
		if (la.Count == lb.Count && !la.Except(lb).Any()) d.Add($"{what}: order changed");
	}

	static void Attrs(List<string> d, string owner, IEnumerable<CustomAttribute> a, IEnumerable<CustomAttribute> b) =>
		SetDiff(d, "attribute on " + owner, a.Select(AttrKey), b.Select(AttrKey));

	static string AttrKey(CustomAttribute c) => c.AttributeType.FullName + ":" + Convert.ToHexString(c.GetBlob());

	static string BodyDiff(MethodBody x, MethodBody y)
	{
		if (x.InitLocals != y.InitLocals) return "initlocals";
		if (x.Variables.Count != y.Variables.Count) return $"locals {x.Variables.Count} -> {y.Variables.Count}";
		for (int i = 0; i < x.Variables.Count; i++)
			if (x.Variables[i].VariableType.FullName != y.Variables[i].VariableType.FullName || x.Variables[i].IsPinned != y.Variables[i].IsPinned) return "local " + i;
		var ia = x.Instructions; var ib = y.Instructions;
		var pa = Index(ia); var pb = Index(ib);
		int n = Math.Min(ia.Count, ib.Count);
		for (int i = 0; i < n; i++)
		{
			if (ia[i].OpCode.Code != ib[i].OpCode.Code) return $"instruction {i}: {ia[i].OpCode.Name} -> {ib[i].OpCode.Name} ({ia.Count} -> {ib.Count} instructions)";
			string oa = Operand(ia[i].Operand, pa), ob = Operand(ib[i].Operand, pb);
			if (oa != ob) return $"instruction {i} {ia[i].OpCode.Name}: {oa} -> {ob} ({ia.Count} -> {ib.Count} instructions)";
		}
		if (ia.Count != ib.Count) return $"{ia.Count} -> {ib.Count} instructions";
		if (x.ExceptionHandlers.Count != y.ExceptionHandlers.Count) return "exception handler count";
		for (int i = 0; i < x.ExceptionHandlers.Count; i++)
		{
			ExceptionHandler h = x.ExceptionHandlers[i], g = y.ExceptionHandlers[i];
			if (h.HandlerType != g.HandlerType || h.CatchType?.FullName != g.CatchType?.FullName || At(h.TryStart, pa) != At(g.TryStart, pb) || At(h.TryEnd, pa) != At(g.TryEnd, pb)
				|| At(h.HandlerStart, pa) != At(g.HandlerStart, pb) || At(h.HandlerEnd, pa) != At(g.HandlerEnd, pb) || At(h.FilterStart, pa) != At(g.FilterStart, pb))
				return "exception handler " + i;
		}
		return null;
	}

	static Dictionary<Instruction, int> Index(Mono.Collections.Generic.Collection<Instruction> list)
	{
		var d = new Dictionary<Instruction, int>(list.Count);
		for (int i = 0; i < list.Count; i++) d[list[i]] = i;
		return d;
	}

	static int At(Instruction i, Dictionary<Instruction, int> pos) => i == null ? -1 : pos.TryGetValue(i, out int v) ? v : -2;

	public static string Operand(object o, Dictionary<Instruction, int> pos)
	{
		switch (o)
		{
			case null: return "";
			case Instruction i: return "@" + At(i, pos);
			case Instruction[] arr: return "@[" + string.Join(",", arr.Select(i => At(i, pos))) + "]";
			case MethodReference m: return m.FullName;
			case FieldReference f: return f.FullName;
			case TypeReference t: return t.FullName;
			case CallSite c: return c.FullName;
			case ParameterDefinition p: return "arg" + p.Sequence;
			case VariableDefinition v: return "loc" + v.Index;
			case string s: return "\"" + s + "\"";
			case float f4: return "r4:" + BitConverter.SingleToInt32Bits(f4).ToString("x8");
			case double f8: return "r8:" + BitConverter.DoubleToInt64Bits(f8).ToString("x16");
			case IFormattable fmt: return o.GetType().Name + ":" + fmt.ToString(null, CultureInfo.InvariantCulture);
			default: return o.ToString();
		}
	}
}
