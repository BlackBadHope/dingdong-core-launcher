using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

// State shared by the rules of one build.
static class RuleContext
{
	public static string RulesDir;
	public static RuntimeInjector Runtime;
	public static void Reset(string rulesDir) { RulesDir = rulesDir; Runtime = null; }
	public static TypeDefinition CoreRuntime => (Runtime ?? throw new CoreException("rule r2.runtime must be enabled before the rules that use the support code")).Type("DingDongCore.CoreRuntime");
}

// R2: merge the support assembly into the copy.
sealed class RuntimeRule : IRule
{
	public bool Handles(string id) => id == "r2.runtime";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		string dll = Path.GetFullPath(Path.Combine(RuleContext.RulesDir, (string)config["assembly"] ?? throw new CoreException("r2.runtime needs \"assembly\"")));
		if (!File.Exists(dll)) throw new CoreException("support assembly not found: " + dll);
		RuleContext.Runtime = RuntimeInjector.Inject(module, dll);
		report.Changed = RuleContext.Runtime.Added.Count;
		report.Note("support assembly sha256=" + CoreBuild.Sha256(dll));
		foreach (string t in RuleContext.Runtime.Added) report.Expected.Add("type added: " + t);
		foreach (string k in RuleContext.Runtime.Widened) report.Expected.Add("method attributes: " + k);
	}
}

// R2: the whole body of a method runs under a lock of the support code:
//     try { CoreRuntime.Enter(lock, ref taken); <body> } finally { if (taken) Monitor.Exit(lock); }
// The original instructions stay in place and in order; only `ret` becomes `leave` (the method returns from one
// place after the lock is released) and short branches become long ones. New locals are appended, so the indices of
// the existing locals do not move. This keeps the IL edits and detours of the mods of the pack working.
sealed class LockRule : IRule
{
	public bool Handles(string id) => id.StartsWith("r2.lock", StringComparison.Ordinal) || id.StartsWith("r3.lock", StringComparison.Ordinal) || id.StartsWith("r4.lock", StringComparison.Ordinal);

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		string lockName = (string)config["lock"] ?? throw new CoreException(report.Id + " needs \"lock\"");
		FieldDefinition lockField = RuleContext.CoreRuntime.Fields.FirstOrDefault(f => f.Name == lockName) ?? throw new CoreException("the support code has no lock " + lockName);
		// the lock is taken through CoreRuntime.Enter (same signature as Monitor.Enter(object, ref bool));
		// Monitor.Exit(object) is a reference the core already has
		MethodReference enter = RuleContext.CoreRuntime.Methods.First(x => x.Name == ((string)config["enter"] ?? "Enter")), exit = null;
		foreach (var t in module.GetTypes())
			foreach (var m in t.Methods)
			{
				if (!m.HasBody || exit != null) continue;
				foreach (var ins in m.Body.Instructions)
					if (ins.Operand is MethodReference mr && mr.DeclaringType.FullName == "System.Threading.Monitor")
					{
						if (mr.Name == "Exit" && mr.Parameters.Count == 1) exit ??= mr;
					}
			}
		if (exit == null) throw new CoreException("the core has no Monitor.Exit reference to reuse");
		foreach (string spec in RuleUtil.Names(config, "methods"))
		{
			MethodDefinition m = RuleUtil.Method(module, spec);
			Wrap(module, m, lockField, enter, exit);
			report.Changed++;
			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
		}
	}

	static OpCode Long(OpCode op) => op.Code switch
	{
		Code.Br_S => OpCodes.Br, Code.Brfalse_S => OpCodes.Brfalse, Code.Brtrue_S => OpCodes.Brtrue, Code.Beq_S => OpCodes.Beq, Code.Bge_S => OpCodes.Bge,
		Code.Bgt_S => OpCodes.Bgt, Code.Ble_S => OpCodes.Ble, Code.Blt_S => OpCodes.Blt, Code.Bne_Un_S => OpCodes.Bne_Un, Code.Bge_Un_S => OpCodes.Bge_Un,
		Code.Bgt_Un_S => OpCodes.Bgt_Un, Code.Ble_Un_S => OpCodes.Ble_Un, Code.Blt_Un_S => OpCodes.Blt_Un, Code.Leave_S => OpCodes.Leave, _ => op,
	};

	public static void Wrap(ModuleDefinition module, MethodDefinition m, FieldReference lockField, MethodReference enter, MethodReference exit)
	{
		if (!m.HasBody || m.Body.Instructions.Count == 0) throw new CoreException("no body to lock: " + m.FullName);
		MethodBody body = m.Body;
		var ins = body.Instructions;
		bool returns = m.ReturnType.FullName != "System.Void";
		foreach (var i in ins) i.OpCode = Long(i.OpCode);
		var taken = new VariableDefinition(module.TypeSystem.Boolean); body.Variables.Add(taken);
		VariableDefinition result = null;
		if (returns) { result = new VariableDefinition(m.ReturnType); body.Variables.Add(result); }
		body.InitLocals = true;

		var rets = ins.Where(i => i.OpCode.Code == Code.Ret).ToList();
		Instruction first = ins[0];

		// epilogue
		Instruction finallyStart = Instruction.Create(OpCodes.Ldloc, taken);
		Instruction endFinally = Instruction.Create(OpCodes.Endfinally);
		Instruction after = returns ? Instruction.Create(OpCodes.Ldloc, result) : Instruction.Create(OpCodes.Ret);
		foreach (var h in body.ExceptionHandlers) h.HandlerEnd ??= finallyStart; // a handler that ran to the end of the method ends before the new code
		ins.Add(finallyStart);
		ins.Add(Instruction.Create(OpCodes.Brfalse, endFinally));
		ins.Add(Instruction.Create(OpCodes.Ldsfld, lockField));
		ins.Add(Instruction.Create(OpCodes.Call, exit));
		ins.Add(endFinally);
		ins.Add(after);
		if (returns) ins.Add(Instruction.Create(OpCodes.Ret));

		// every return leaves the protected region instead
		foreach (Instruction r in rets)
		{
			if (returns)
			{
				r.OpCode = OpCodes.Stloc; r.Operand = result;
				ins.Insert(ins.IndexOf(r) + 1, Instruction.Create(OpCodes.Leave, after));
			}
			else { r.OpCode = OpCodes.Leave; r.Operand = after; }
		}

		// prologue: the first instruction of the method is now the lock, and it is inside the protected region
		Instruction tryStart = Instruction.Create(OpCodes.Ldsfld, lockField);
		ins.Insert(0, tryStart);
		ins.Insert(1, Instruction.Create(OpCodes.Ldloca, taken));
		ins.Insert(2, Instruction.Create(OpCodes.Call, enter));
		_ = first;

		body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally) { TryStart = tryStart, TryEnd = finallyStart, HandlerStart = finallyStart, HandlerEnd = after });
	}
}

// R2: sound is played by the main thread. The two methods every sound goes through get a check at entry:
// on any other thread the request is handed to the main thread and "no sound" is returned.
sealed class SoundRule : IRule
{
	public bool Handles(string id) => id == "r2.sound";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		TypeDefinition rt = RuleContext.CoreRuntime;
		MethodDefinition isMain = RuleUtil.Method(module, "Terraria.Program::get_IsMainThread/0");
		Patch(module, report, "Terraria.Audio.SoundEngine::PlaySound(Terraria.Audio.SoundStyle&,System.Nullable`1<Microsoft.Xna.Framework.Vector2>,Terraria.Audio.SoundUpdateCallback)",
			rt.Methods.First(x => x.Name == "DeferSound"), isMain);
		Patch(module, report, "Terraria.Audio.SoundEngine::PlaySound(System.Int32,System.Int32,System.Int32,System.Int32,System.Single,System.Single)",
			rt.Methods.First(x => x.Name == "DeferLegacySound"), isMain);
	}

	static void Patch(ModuleDefinition module, RuleReport report, string spec, MethodDefinition defer, MethodDefinition isMain)
	{
		MethodDefinition m = RuleUtil.Method(module, spec);
		if (m.Parameters.Count != defer.Parameters.Count) throw new CoreException("sound hand-over does not fit " + spec);
		var ins = m.Body.Instructions;
		Instruction original = ins[0];
		var pre = new List<Instruction> { Instruction.Create(OpCodes.Call, isMain), Instruction.Create(OpCodes.Brtrue, original) };
		foreach (var p in m.Parameters) pre.Add(Instruction.Create(OpCodes.Ldarg, p));
		pre.Add(Instruction.Create(OpCodes.Call, defer));
		pre.Add(Instruction.Create(OpCodes.Ret));
		for (int i = 0; i < pre.Count; i++) ins.Insert(i, pre[i]);
		report.Changed++;
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}
