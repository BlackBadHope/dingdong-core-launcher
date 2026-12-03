using System.Text.Json.Nodes;
using Mono.Cecil;

namespace DingDongCore;

// A rule is one checkable transformation of the core. Every rule entry of the rules file has its own switch
// ("enabled"), so it can be turned off without rebuilding this tool. A rule states exactly which differences it
// is allowed to cause; after the build the copy is compared with the input and any other difference refuses it.
interface IRule
{
	bool Handles(string id);
	void Apply(ModuleDefinition module, JsonNode config, RuleReport report);
}

sealed class RuleReport
{
	public string Id { get; }
	public int Changed { get; set; }
	public int Skipped { get; set; }
	public List<string> Notes { get; } = new();
	public List<string> Expected { get; } = new();          // exact difference lines this rule produces
	public List<string> ExpectedPrefixes { get; } = new();  // or prefixes of such lines
	public RuleReport(string id) { Id = id; }
	public void Note(string s) => Notes.Add(s);
}

static class RuleRegistry
{
	static readonly IRule[] All = { new ThreadStaticRule(), new RuntimeRule(), new LockRule(), new SoundRule(), new PhaseRule(), new PrologueRule(), new ThreadBuffersRule(), new LimitsRule(), new SaveGuardRule(), new DustStripesRule(), new GuardRule(), new SlotGuardRule(), new NearbyRule(), new NpcSlotGuardRule(), new NpcBuiltInRule(), new MarksRule(), new AfterCallRule(), new SimTickRule(), new DrawCatchRule(), new SimPostHookRule(), new SimDefaultRule(), new GateBeforeRule(), new PipeUpdateRule(), new CallSwapRule(), new ConvWorldRule(), new CallSiteLockRule(), new CallerLockRule(), new LiteralToCallRule(), new SparseWorldMapRule(), new TagIoStreamRule(), new TagIoWriteSaveRule(), new WorldSaveStreamRule(), new MapIoStreamRule(), new LazyNetBufRule(), new TileDataReuseRule(), new GcSafePointsRule() };
	public static IRule Find(string id) => All.FirstOrDefault(r => r.Handles(id));
}

static class RuleUtil
{
	public static IEnumerable<string> Names(JsonNode config, string key)
	{
		foreach (JsonNode n in config[key]?.AsArray() ?? new JsonArray())
			yield return n is JsonObject o ? (string)o["field"] ?? (string)o["method"] : (string)n;
	}

	// signature text that is the same for a definition and for a reference to it (generic parameters by position)
	public static string Sig(TypeReference t)
	{
		switch (t)
		{
			case GenericParameter gp: return (gp.Type == GenericParameterType.Method ? "!!" : "!") + gp.Position;
			case ArrayType at: return Sig(at.ElementType) + "[" + new string(',', at.Rank - 1) + "]";
			case ByReferenceType br: return Sig(br.ElementType) + "&";
			case PointerType pt: return Sig(pt.ElementType) + "*";
			case GenericInstanceType gi: return gi.ElementType.FullName + "<" + string.Join(",", gi.GenericArguments.Select(Sig)) + ">";
			case IModifierType mt: return Sig(mt.ElementType);
			case PinnedType pin: return Sig(pin.ElementType);
			default: return t.FullName;
		}
	}

	// "Type::Name(ParamType,ParamType)" with the parameter types as Cecil prints them, or "Type::Name/paramCount"
	// when that is unambiguous
	public static MethodDefinition Method(ModuleDefinition module, string spec)
	{
		int k = spec.IndexOf("::", StringComparison.Ordinal);
		if (k < 0) throw new CoreException("method must be written Type::Name(params) or Type::Name/count: " + spec);
		TypeDefinition type = module.GetType(spec[..k]) ?? throw new CoreException("the core has no type " + spec[..k]);
		string rest = spec[(k + 2)..];
		List<MethodDefinition> found;
		int slash = rest.LastIndexOf('/'), paren = rest.IndexOf('(');
		if (paren > 0)
		{
			string name = rest[..paren], sig = rest[(paren + 1)..].TrimEnd(')');
			found = type.Methods.Where(m => m.Name == name && string.Join(",", m.Parameters.Select(p => p.ParameterType.FullName)) == sig).ToList();
		}
		else if (slash > 0)
		{
			string name = rest[..slash]; int n = int.Parse(rest[(slash + 1)..]);
			found = type.Methods.Where(m => m.Name == name && m.Parameters.Count == n).ToList();
		}
		else found = type.Methods.Where(m => m.Name == rest).ToList();
		return found.Count == 1 ? found[0] : throw new CoreException($"the core has {found.Count} methods matching {spec}");
	}

	public static FieldDefinition Field(ModuleDefinition module, string spec)
	{
		int k = spec.LastIndexOf("::", StringComparison.Ordinal);
		if (k < 0) throw new CoreException("field must be written Type::Name: " + spec);
		TypeDefinition type = module.GetType(spec[..k]) ?? throw new CoreException("the core has no type " + spec[..k]);
		return type.Fields.FirstOrDefault(f => f.Name == spec[(k + 2)..]) ?? throw new CoreException("the core has no field " + spec);
	}
}

// R1: a static field that only carries a result from a method to its caller becomes [ThreadStatic].
// References to the field do not change, so mods compiled against the ordinary core keep working. The list of
// fields comes with a proof from the CoreMap analyzer (scratch.csv): every read is preceded by a write in the same
// call chain, so the initial value is never observed and worker threads need no initialisation for these fields.
sealed class ThreadStaticRule : IRule
{
	public bool Handles(string id) => id == "r1.threadstatic" || id.StartsWith("r1.threadstatic.", StringComparison.Ordinal);

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		// the attribute constructor reference already exists in the core (Main._rand is thread-static)
		MethodReference ctor = module.GetTypes().SelectMany(t => t.Fields).SelectMany(f => f.CustomAttributes)
			.FirstOrDefault(a => a.AttributeType.FullName == "System.ThreadStaticAttribute")?.Constructor
			?? throw new CoreException("the core has no [ThreadStatic] field to take the attribute reference from");
		foreach (string spec in RuleUtil.Names(config, "fields"))
		{
			FieldDefinition f = RuleUtil.Field(module, spec);
			if (!f.IsStatic || f.IsLiteral) throw new CoreException("not a mutable static field: " + spec);
			if (f.InitialValue != null && f.InitialValue.Length > 0) throw new CoreException("field with mapped initial data cannot be thread-static: " + spec);
			if (f.CustomAttributes.Any(a => a.AttributeType.FullName == "System.ThreadStaticAttribute")) { report.Skipped++; report.Note("already thread-static: " + spec); continue; }
			f.CustomAttributes.Add(new CustomAttribute(ctor));
			report.Changed++;
			report.Expected.Add("attribute on field " + f.FullName + " added: System.ThreadStaticAttribute:01000000");
		}
	}
}
