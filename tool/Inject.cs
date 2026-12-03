using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

// Merges the support assembly (S66-merge/core/runtime) into the core copy: its types are cloned into the core module
// and every reference is re-linked - to the core's own definitions where the support code names the core, to the
// clones where it names itself, and to the references the core already has for everything else. The support code
// may not bring a new assembly reference, a generic type or method of its own, or mapped initial data.
// A method marked [CoreLink("Type::Name(params)")] is a placeholder: calls of it become calls of that core method.
sealed class RuntimeInjector
{
	readonly ModuleDefinition target, source;
	readonly string coreName;
	readonly Dictionary<TypeDefinition, TypeDefinition> types = new();
	readonly Dictionary<MethodDefinition, MethodDefinition> methods = new();
	readonly Dictionary<FieldDefinition, FieldDefinition> fields = new();
	readonly Dictionary<MethodDefinition, MethodDefinition> links = new();
	public List<string> Added { get; } = new();
	public List<string> Widened { get; } = new();

	RuntimeInjector(ModuleDefinition target, ModuleDefinition source) { this.target = target; this.source = source; coreName = target.Assembly.Name.Name; }

	public static RuntimeInjector Inject(ModuleDefinition target, string runtimeDll)
	{
		var source = ModuleDefinition.ReadModule(runtimeDll, new ReaderParameters { InMemory = true });
		var inj = new RuntimeInjector(target, source);
		inj.Run();
		return inj;
	}

	public TypeDefinition Type(string fullName) => types.Values.FirstOrDefault(t => t.FullName == fullName) ?? throw new CoreException("the support code has no type " + fullName);

	static bool CompilerEmbedded(TypeDefinition t) => t.Name == "<Module>" || t.Name == "CoreLinkAttribute" || t.Namespace == "Microsoft.CodeAnalysis" || t.Namespace.StartsWith("System.Runtime.CompilerServices", StringComparison.Ordinal);
	static bool SkippedAttribute(CustomAttribute a) => a.AttributeType.Name is "CoreLinkAttribute" or "NullableAttribute" or "NullableContextAttribute" or "RefSafetyRulesAttribute" or "IsReadOnlyAttribute";
	static string LinkTarget(MethodDefinition m) => (string)m.CustomAttributes.FirstOrDefault(a => a.AttributeType.Name == "CoreLinkAttribute")?.ConstructorArguments[0].Value;

	void Run()
	{
		var before = target.AssemblyReferences.Select(r => r.FullName).ToHashSet();
		foreach (var t in source.Types)
		{
			if (CompilerEmbedded(t)) continue;
			if (t.FullName.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal)) throw new CoreException("the support code uses mapped initial data (array initialisers)");
			if (target.GetType(t.FullName) != null) throw new CoreException("the core already has a type named " + t.FullName);
			Shell(t, null);
		}
		foreach (var kv in types.ToList()) Members(kv.Key, kv.Value);
		foreach (var kv in types.ToList()) Properties(kv.Key, kv.Value);
		foreach (var kv in methods.ToList()) Body(kv.Key, kv.Value);
		var grown = target.AssemblyReferences.Select(r => r.FullName).Where(r => !before.Contains(r)).ToList();
		if (grown.Count > 0) throw new CoreException("the support code needs assemblies the core does not reference: " + string.Join("; ", grown));
	}

	void Shell(TypeDefinition t, TypeDefinition parent)
	{
		if (t.HasGenericParameters) throw new CoreException("generic type in the support code: " + t.FullName);
		var n = new TypeDefinition(t.Namespace, t.Name, t.Attributes);
		types[t] = n;
		if (parent == null) target.Types.Add(n); else parent.NestedTypes.Add(n);
		Added.Add(n.FullName);
		foreach (var nested in t.NestedTypes) Shell(nested, n);
	}

	void Members(TypeDefinition t, TypeDefinition n)
	{
		n.BaseType = t.BaseType == null ? null : MapType(t.BaseType, null);
		foreach (var i in t.Interfaces) n.Interfaces.Add(new InterfaceImplementation(MapType(i.InterfaceType, null)));
		Attributes(t.CustomAttributes, n.CustomAttributes);
		foreach (var f in t.Fields)
		{
			if (f.InitialValue != null && f.InitialValue.Length > 0) throw new CoreException("field with mapped initial data in the support code: " + f.FullName);
			var nf = new FieldDefinition(f.Name, f.Attributes, MapType(f.FieldType, null));
			if (f.HasConstant) nf.Constant = f.Constant;
			Attributes(f.CustomAttributes, nf.CustomAttributes);
			n.Fields.Add(nf); fields[f] = nf;
		}
		foreach (var m in t.Methods)
		{
			string link = LinkTarget(m);
			if (link != null)
			{
				MethodDefinition to = RuleUtil.Method(target, link);
				// The support code lives in the same assembly but in another type: a private or protected core method
				// cannot be called from it (MethodAccessException at the first call). Such a link target becomes
				// assembly-visible; nothing outside the core can see the difference.
				if (to.IsPrivate || to.IsFamily || to.IsFamilyAndAssembly) { to.IsAssembly = true; Widened.Add(IlDiff.MethodKey(to)); }
				links[m] = to; continue;
			}
			if (m.HasGenericParameters) throw new CoreException("generic method in the support code: " + m.FullName);
			var nm = new MethodDefinition(m.Name, m.Attributes, target.TypeSystem.Void) { ImplAttributes = m.ImplAttributes, CallingConvention = m.CallingConvention, ExplicitThis = m.ExplicitThis };
			n.Methods.Add(nm); methods[m] = nm;
			nm.ReturnType = MapType(m.ReturnType, null);
			foreach (var p in m.Parameters) nm.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, MapType(p.ParameterType, null)));
			Attributes(m.CustomAttributes, nm.CustomAttributes);
			if (m.HasPInvokeInfo)
			{
				// a native call of the support code: only into a library the core itself already calls
				ModuleReference library = target.ModuleReferences.FirstOrDefault(r => string.Equals(r.Name, m.PInvokeInfo.Module.Name, StringComparison.OrdinalIgnoreCase))
					?? throw new CoreException("the support code calls a native library the core does not use: " + m.PInvokeInfo.Module.Name);
				nm.PInvokeInfo = new PInvokeInfo(m.PInvokeInfo.Attributes, m.PInvokeInfo.EntryPoint, library);
			}
		}
	}

	// Properties of the support types: the accessor methods are merged as methods; the property entry itself is what
	// reflection (Type.GetProperty) finds. Called when all methods have their clones.
	void Properties(TypeDefinition t, TypeDefinition n)
	{
		foreach (var p in t.Properties)
		{
			if (p.HasParameters) continue;
			var np = new PropertyDefinition(p.Name, p.Attributes, MapType(p.PropertyType, null));
			if (p.GetMethod != null && methods.TryGetValue(p.GetMethod, out var g)) np.GetMethod = g;
			if (p.SetMethod != null && methods.TryGetValue(p.SetMethod, out var st)) np.SetMethod = st;
			if (np.GetMethod == null && np.SetMethod == null) continue;
			n.Properties.Add(np);
		}
	}

	void Attributes(IEnumerable<CustomAttribute> from, Mono.Collections.Generic.Collection<CustomAttribute> to)
	{
		foreach (var a in from)
			if (!SkippedAttribute(a)) to.Add(new CustomAttribute(MapMethod(a.Constructor), a.GetBlob()));
	}

	void Body(MethodDefinition m, MethodDefinition nm)
	{
		if (!m.HasBody) return;
		MethodBody b = m.Body, nb = nm.Body;
		nb.InitLocals = b.InitLocals;
		foreach (var v in b.Variables) nb.Variables.Add(new VariableDefinition(MapType(v.VariableType, null)));
		var map = new Dictionary<Instruction, Instruction>();
		foreach (var ins in b.Instructions)
		{
			var ni = Instruction.Create(OpCodes.Nop);
			ni.OpCode = ins.OpCode;
			ni.Operand = ins.Operand switch
			{
				TypeReference t => MapType(t, null),
				MethodReference mr => MapMethod(mr),
				FieldReference fr => MapField(fr),
				VariableDefinition v => nb.Variables[v.Index],
				ParameterDefinition p => p.Index < 0 ? nb.ThisParameter : nm.Parameters[p.Index],
				CallSite => throw new CoreException("indirect call in the support code: " + m.FullName),
				_ => ins.Operand, // primitives, strings, branch targets (fixed below)
			};
			map[ins] = ni; nb.Instructions.Add(ni);
		}
		foreach (var ni in nb.Instructions)
		{
			if (ni.Operand is Instruction t) ni.Operand = map[t];
			else if (ni.Operand is Instruction[] ts) ni.Operand = ts.Select(x => map[x]).ToArray();
		}
		foreach (var h in b.ExceptionHandlers)
			nb.ExceptionHandlers.Add(new ExceptionHandler(h.HandlerType)
			{
				CatchType = h.CatchType == null ? null : MapType(h.CatchType, null),
				TryStart = map[h.TryStart], TryEnd = h.TryEnd == null ? null : map[h.TryEnd],
				HandlerStart = map[h.HandlerStart], HandlerEnd = h.HandlerEnd == null ? null : map[h.HandlerEnd],
				FilterStart = h.FilterStart == null ? null : map[h.FilterStart],
			});
	}

	static string ScopeName(TypeReference t) { var s = t.GetElementType().Scope; return s is ModuleDefinition md ? md.Assembly?.Name.Name ?? md.Name : s.Name; }

	// `owner` is the method reference being rebuilt: generic parameters of a signature are taken from it
	TypeReference MapType(TypeReference t, MethodReference owner)
	{
		switch (t)
		{
			case GenericParameter gp:
				if (owner == null) throw new CoreException("generic parameter outside a member signature in the support code");
				if (gp.Type == GenericParameterType.Method) return owner.GenericParameters[gp.Position];
				return owner.DeclaringType.GetElementType().GenericParameters[gp.Position];
			case ArrayType at: return new ArrayType(MapType(at.ElementType, owner), at.Rank);
			case ByReferenceType br: return new ByReferenceType(MapType(br.ElementType, owner));
			case PointerType pt: return new PointerType(MapType(pt.ElementType, owner));
			case PinnedType pin: return new PinnedType(MapType(pin.ElementType, owner));
			case RequiredModifierType rm: return new RequiredModifierType(MapType(rm.ModifierType, owner), MapType(rm.ElementType, owner));
			case OptionalModifierType om: return new OptionalModifierType(MapType(om.ModifierType, owner), MapType(om.ElementType, owner));
			case GenericInstanceType gi:
				var r = new GenericInstanceType(MapType(gi.ElementType, owner));
				foreach (var a in gi.GenericArguments) r.GenericArguments.Add(MapType(a, owner));
				return r;
			case TypeDefinition td when types.TryGetValue(td, out var clone): return clone;
			case TypeDefinition td: throw new CoreException("support type was not merged: " + td.FullName);
			default:
				if (ScopeName(t) == coreName) return target.GetType(t.FullName) ?? throw new CoreException("the core has no type " + t.FullName);
				return target.ImportReference(t);
		}
	}

	MethodReference MapMethod(MethodReference m)
	{
		if (m is GenericInstanceMethod gim)
		{
			var e = new GenericInstanceMethod(MapMethod(gim.ElementMethod));
			foreach (var a in gim.GenericArguments) e.GenericArguments.Add(MapType(a, null));
			return e;
		}
		if (m is MethodDefinition md)
		{
			if (links.TryGetValue(md, out var linked)) return linked;
			return methods.TryGetValue(md, out var clone) ? clone : throw new CoreException("support method was not merged: " + md.FullName);
		}
		if (m.DeclaringType is not GenericInstanceType && ScopeName(m.DeclaringType) == coreName)
		{
			TypeDefinition td = target.GetType(m.DeclaringType.FullName) ?? throw new CoreException("the core has no type " + m.DeclaringType.FullName);
			var found = td.Methods.Where(x => x.Name == m.Name && x.HasThis == m.HasThis && x.Parameters.Count == m.Parameters.Count && x.GenericParameters.Count == m.GenericParameters.Count
				&& RuleUtil.Sig(x.ReturnType) == RuleUtil.Sig(m.ReturnType) && x.Parameters.Select(p => RuleUtil.Sig(p.ParameterType)).SequenceEqual(m.Parameters.Select(p => RuleUtil.Sig(p.ParameterType)))).ToList();
			return found.Count == 1 ? found[0] : throw new CoreException($"the core has {found.Count} methods matching {m.FullName}");
		}
		// a member of a type outside the core, or of a generic instance: rebuild the reference
		var r = new MethodReference(m.Name, target.TypeSystem.Void, MapType(m.DeclaringType, null)) { HasThis = m.HasThis, ExplicitThis = m.ExplicitThis, CallingConvention = m.CallingConvention };
		foreach (var gp in m.GenericParameters) r.GenericParameters.Add(new GenericParameter(gp.Name, r));
		r.ReturnType = MapType(m.ReturnType, r);
		foreach (var p in m.Parameters) r.Parameters.Add(new ParameterDefinition(MapType(p.ParameterType, r)));
		return r;
	}

	FieldReference MapField(FieldReference f)
	{
		if (f is FieldDefinition fd) return fields.TryGetValue(fd, out var clone) ? clone : throw new CoreException("support field was not merged: " + fd.FullName);
		if (f.DeclaringType is not GenericInstanceType && ScopeName(f.DeclaringType) == coreName)
		{
			TypeDefinition td = target.GetType(f.DeclaringType.FullName) ?? throw new CoreException("the core has no type " + f.DeclaringType.FullName);
			return td.Fields.FirstOrDefault(x => x.Name == f.Name) ?? throw new CoreException("the core has no field " + f.FullName);
		}
		TypeReference decl = MapType(f.DeclaringType, null);
		var holder = new MethodReference("_", target.TypeSystem.Void, decl); // only to resolve the type's generic parameters
		return new FieldReference(f.Name, MapType(f.FieldType, holder), decl);
	}
}
