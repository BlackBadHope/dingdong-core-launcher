using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

// Stage C: what a projectile does on every tick must not go through the one big lock, or the worker threads just
// queue behind each other (run stress-r5s-mp, 12.11: the dedicated server became twice slower with the phases on).

// r5.duststripes - Dust.NewDust looks for a free dust slot with "for (i = 0; i < 6000; i++)" and takes the first
// free one. Inside a parallel island thread number t of T looks at the slots t, t + T, t + 2T, ... only:
//   the loop start "0" becomes CorePhases.DustFirst(), the loop step "1" becomes CorePhases.DustStep().
// Outside islands both return 0 and 1: the ordinary loop. The lock around the method is CoreRuntime.EnterUnlessIsland.
sealed class DustStripesRule : IRule
{
	public bool Handles(string id) => id == "r5.duststripes";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		MethodDefinition first = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CorePhases").Methods.First(x => x.Name == "DustFirst");
		MethodDefinition step = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CorePhases").Methods.First(x => x.Name == "DustStep");
		var ins = m.Body.Instructions;
		// loop tail: ldloc X; ldc.i4.1; add; stloc X; ldloc X; ldc.i4 6000; blt <body>
		int tail = -1;
		for (int i = 0; i + 6 < ins.Count; i++)
		{
			if (!IsLdloc(ins[i], out int x) || ins[i + 1].OpCode.Code != Code.Ldc_I4_1 || ins[i + 2].OpCode.Code != Code.Add || !IsStloc(ins[i + 3], x)) continue;
			if (!IsLdloc(ins[i + 4], out int y) || y != x || ins[i + 5].OpCode.Code != Code.Ldc_I4 || (int)ins[i + 5].Operand != 6000) continue;
			if (ins[i + 6].OpCode.Code != Code.Blt && ins[i + 6].OpCode.Code != Code.Blt_S) continue;
			if (tail >= 0) throw new CoreException("dust stripes: two slot loops in " + m.FullName);
			tail = i;
		}
		if (tail < 0) throw new CoreException("dust stripes: no slot loop in " + m.FullName);
		IsLdloc(ins[tail], out int local);
		// loop head: ldc.i4.0; stloc X; br <condition>   (the condition is ins[tail + 4])
		int head = -1;
		for (int i = 0; i + 2 < tail; i++)
			if (ins[i].OpCode.Code == Code.Ldc_I4_0 && IsStloc(ins[i + 1], local) && (ins[i + 2].OpCode.Code == Code.Br || ins[i + 2].OpCode.Code == Code.Br_S) && ins[i + 2].Operand == ins[tail + 4])
			{
				if (head >= 0) throw new CoreException("dust stripes: two loop heads in " + m.FullName);
				head = i;
			}
		if (head < 0) throw new CoreException("dust stripes: no loop head in " + m.FullName);
		IlUtil.WidenBranches(m.Body);
		ins[head].OpCode = OpCodes.Call; ins[head].Operand = first;
		ins[tail + 1].OpCode = OpCodes.Call; ins[tail + 1].Operand = step;
		report.Changed += 2;
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
		report.Note("dust slots are per thread inside parallel islands");
	}

	static int Local(Instruction i) => i.OpCode.Code switch
	{
		Code.Ldloc_0 or Code.Stloc_0 => 0, Code.Ldloc_1 or Code.Stloc_1 => 1, Code.Ldloc_2 or Code.Stloc_2 => 2, Code.Ldloc_3 or Code.Stloc_3 => 3,
		Code.Ldloc or Code.Ldloc_S or Code.Stloc or Code.Stloc_S => ((VariableDefinition)i.Operand).Index, _ => -1,
	};
	static bool IsLdloc(Instruction i, out int index) { index = Local(i); return index >= 0 && i.OpCode.Name.StartsWith("ldloc", StringComparison.Ordinal); }
	static bool IsStloc(Instruction i, int index) => Local(i) == index && i.OpCode.Name.StartsWith("stloc", StringComparison.Ordinal);
}

// r5.guard - a static method that returns nothing gets, in front of its body:
//     if (CorePhases.<call>(same arguments)) return;
// Used for Lighting.AddLight(i, j, r, g, b): inside an island the request is written down for the main thread.
sealed class GuardRule : IRule
{
	public bool Handles(string id) => id.StartsWith("r5.guard", StringComparison.Ordinal);

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		MethodDefinition call = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CorePhases").Methods.First(x => x.Name == (string)config["call"]);
		int self = m.IsStatic ? 0 : 1;   // an instance method hands its object over as the first argument
		if (m.ReturnType.FullName != "System.Void") throw new CoreException("guard: the method must return nothing: " + m.FullName);
		if (call.ReturnType.FullName != "System.Boolean" || call.Parameters.Count != m.Parameters.Count + self) throw new CoreException("guard: the call must return bool and take the same arguments");
		if (self == 1 && call.Parameters[0].ParameterType.FullName != m.DeclaringType.FullName) throw new CoreException("guard: the first argument must be the object");
		for (int i = 0; i < m.Parameters.Count; i++)
			if (call.Parameters[i + self].ParameterType.FullName != m.Parameters[i].ParameterType.FullName) throw new CoreException("guard: argument " + i + " differs");
		var body = m.Body; IlUtil.WidenBranches(body);
		Instruction start = body.Instructions[0];
		var fresh = new List<Instruction>();
		if (self == 1) fresh.Add(Instruction.Create(OpCodes.Ldarg_0));
		for (int i = 0; i < m.Parameters.Count; i++) fresh.Add(Instruction.Create(OpCodes.Ldarg, m.Parameters[i]));
		fresh.Add(Instruction.Create(OpCodes.Call, call));
		fresh.Add(Instruction.Create(OpCodes.Brfalse, start));
		fresh.Add(Instruction.Create(OpCodes.Ret));
		// the first new instruction takes over everything that used to arrive at the old first one; the rest follow it
		IlUtil.InsertBefore(body, start, fresh[0]);
		for (int k = 1; k < fresh.Count; k++) body.Instructions.Insert(body.Instructions.IndexOf(start), fresh[k]);
		// the new "brfalse" must reach the old first instruction, not the new one
		fresh[fresh.Count - 2].Operand = start;
		report.Changed++;
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}

// r5.slotguard - Projectile.NewProjectile looks for a free slot with
//     for (i = 0; i < limit; i++) if (!Main.projectile[i].active) { slot = i; break; }
//     if (slot == limit) slot = Projectile.FindOldestProjectile();
// During the parallel phase a slot whose projectile is still being updated must not be taken, even when that
// projectile has already died inside its update:
//     ... if (!Main.projectile[i].active && CorePhases.ProjectileSlotFree(i)) ...
//     ... slot = CorePhases.FindOldestProjectile();
sealed class SlotGuardRule : IRule
{
	public bool Handles(string id) => id == "r5.slotguard";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		TypeDefinition phases = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CorePhases");
		MethodDefinition free = phases.Methods.First(x => x.Name == "ProjectileSlotFree"), oldest = phases.Methods.First(x => x.Name == "FindOldestProjectile");
		var body = m.Body; var ins = body.Instructions;
		IlUtil.WidenBranches(body);
		int at = -1;
		for (int i = 0; i + 4 < ins.Count && i < 60; i++)
		{
			if (ins[i].OpCode.Code != Code.Ldsfld || ((FieldReference)ins[i].Operand).FullName != "Terraria.Projectile[] Terraria.Main::projectile") continue;
			if (!ins[i + 1].OpCode.Name.StartsWith("ldloc", StringComparison.Ordinal) || ins[i + 2].OpCode.Code != Code.Ldelem_Ref) continue;
			if (ins[i + 3].OpCode.Code != Code.Ldfld || ((FieldReference)ins[i + 3].Operand).FullName != "System.Boolean Terraria.Entity::active" || ins[i + 4].OpCode.Code != Code.Brtrue) continue;
			at = i; break;
		}
		if (at < 0) throw new CoreException("slot guard: no free-slot test at the start of " + m.FullName);
		Instruction next = (Instruction)ins[at + 4].Operand, after = ins[at + 5];
		// plain inserts: nothing jumps to the instruction after the test, it is reached by falling through
		if (ins.Any(x => x.Operand == after)) throw new CoreException("slot guard: unexpected jump into the slot loop of " + m.FullName);
		int pos = at + 5;
		Instruction load = ins[at + 1].Operand is VariableDefinition v ? Instruction.Create(ins[at + 1].OpCode, v) : Instruction.Create(ins[at + 1].OpCode);
		ins.Insert(pos++, load);
		ins.Insert(pos++, Instruction.Create(OpCodes.Call, free));
		ins.Insert(pos, Instruction.Create(OpCodes.Brfalse, next));
		int calls = 0;
		foreach (var i in ins)
			if (i.OpCode.Code == Code.Call && i.Operand is MethodReference mr && mr.Name == "FindOldestProjectile" && mr.DeclaringType.FullName == "Terraria.Projectile") { i.Operand = oldest; calls++; }
		if (calls != 1) throw new CoreException("slot guard: expected one FindOldestProjectile call, found " + calls);
		report.Changed += 2;
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}
