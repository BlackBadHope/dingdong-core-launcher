using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

// Stage A2: creatures on many threads. The per-tick path of an ordinary creature must take no lock and write no
// shared field.

// r5.nearby - NPC.CheckActive runs for every creature on every tick and does
//     Main.player[i].nearbyActiveNPCs += <weight of this creature>;
// (two places). The statement becomes CorePhases.AddNearbyNpcs(Main.player[i], <weight>): outside islands the same
// addition, inside an island the amount is collected per thread and added by the main thread after the islands.
// In IL:   <player> dup ldfld nearbyActiveNPCs <weight...> add stfld nearbyActiveNPCs
// becomes  <player> nop nop                    <weight...> call AddNearbyNpcs nop
// (same number of instructions, nothing moves).
sealed class NearbyRule : IRule
{
	public bool Handles(string id) => id == "r5.nearby";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		MethodDefinition add = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CorePhases").Methods.First(x => x.Name == "AddNearbyNpcs");
		const string field = "System.Single Terraria.Player::nearbyActiveNPCs";
		var ins = m.Body.Instructions; int done = 0;
		for (int s = 0; s < ins.Count; s++)
		{
			if (ins[s].OpCode.Code != Code.Stfld || ((FieldReference)ins[s].Operand).FullName != field) continue;
			if (ins[s - 1].OpCode.Code != Code.Add) throw new CoreException("nearby: unexpected shape before the store at " + s);
			int l = s - 2;
			while (l > 0 && !(ins[l].OpCode.Code == Code.Ldfld && ((FieldReference)ins[l].Operand).FullName == field)) l--;
			if (l <= 0 || s - l > 8 || ins[l - 1].OpCode.Code != Code.Dup) throw new CoreException("nearby: no matching load before the store at " + s);
			ins[l - 1].OpCode = OpCodes.Nop; ins[l - 1].Operand = null;
			ins[l].OpCode = OpCodes.Nop; ins[l].Operand = null;
			ins[s - 1].OpCode = OpCodes.Call; ins[s - 1].Operand = add;
			ins[s].OpCode = OpCodes.Nop; ins[s].Operand = null;
			done++;
		}
		if (done != (int)config["sites"]) throw new CoreException($"nearby: expected {(int)config["sites"]} additions in {m.FullName}, found {done}");
		report.Changed += done;
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}

// r5.slotguard.npc - NPC.GetAvailableNPCSlot hands out a slot in two loops:
//     if (!Main.npc[i].active) return i;                    (free)
//     if (Main.npc[i].CanBeReplacedByOtherNPCs) return i;   (may be replaced)
// During the creature phase a slot whose creature is still being updated is not handed out:
//     ... if (<test> && CorePhases.NpcSlotFree(i)) return i;
sealed class NpcSlotGuardRule : IRule
{
	public bool Handles(string id) => id == "r5.slotguard.npc";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		MethodDefinition free = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CorePhases").Methods.First(x => x.Name == "NpcSlotFree");
		var body = m.Body; var ins = body.Instructions;
		IlUtil.WidenBranches(body);
		var spots = new List<int>();
		for (int i = 0; i + 6 < ins.Count; i++)
		{
			if (ins[i].OpCode.Code != Code.Ldsfld || ((FieldReference)ins[i].Operand).FullName != "Terraria.NPC[] Terraria.Main::npc") continue;
			if (!ins[i + 1].OpCode.Name.StartsWith("ldloc", StringComparison.Ordinal) || ins[i + 2].OpCode.Code != Code.Ldelem_Ref || ins[i + 3].OpCode.Code != Code.Ldfld) continue;
			if (ins[i + 4].OpCode.Code != Code.Brtrue && ins[i + 4].OpCode.Code != Code.Brfalse) continue;
			if (ins[i + 5].OpCode != ins[i + 1].OpCode || ins[i + 5].Operand != ins[i + 1].Operand || ins[i + 6].OpCode.Code != Code.Ret) continue;
			spots.Add(i);
		}
		if (spots.Count != (int)config["loops"]) throw new CoreException($"creature slot guard: expected {(int)config["loops"]} slot tests in {m.FullName}, found {spots.Count}");
		for (int k = spots.Count - 1; k >= 0; k--)   // from the end, so earlier positions stay valid
		{
			int i = spots[k];
			Instruction skip = (Instruction)ins[i + 4].Operand, take = ins[i + 5];
			if (ins.Any(x => x.Operand == take)) throw new CoreException("creature slot guard: unexpected jump to the 'take this slot' point");
			Instruction load = take.Operand is VariableDefinition v ? Instruction.Create(take.OpCode, v) : Instruction.Create(take.OpCode);
			int pos = i + 5;
			ins.Insert(pos++, load);
			ins.Insert(pos++, Instruction.Create(OpCodes.Call, free));
			ins.Insert(pos, Instruction.Create(OpCodes.Brfalse, skip));
			report.Changed++;
		}
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}

// r5.npcs.builtin - marks the copy as one that carries the stage A2 changes: CorePhases.NpcPhaseBuiltIn() returns
// true, so the creature phase is on by default in this copy (and only in such a copy).
sealed class NpcBuiltInRule : IRule
{
	public bool Handles(string id) => id == "r5.npcs.builtin";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CorePhases").Methods.First(x => x.Name == "NpcPhaseBuiltIn");
		var il = m.Body.GetILProcessor();
		m.Body.Instructions.Clear();
		il.Append(il.Create(OpCodes.Ldc_I4_1));
		il.Append(il.Create(OpCodes.Ret));
		report.Changed++;
	}
}

// r6.marks - where the time of a tick goes: CorePhases.Mark(n) in front of and behind every SystemLoader hook of
// Main.DoUpdateInWorld (the hooks are the borders of the phases of a tick). The hook calls must be exactly the
// ones listed in the rule, in that order; mark numbers follow that order (2k in front of hook k, 2k + 1 behind it).
sealed class MarksRule : IRule
{
	public bool Handles(string id) => id == "r6.marks";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		MethodDefinition mark = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CorePhases").Methods.First(x => x.Name == "Mark");
		string[] expected = RuleUtil.Names(config, "hooks").ToArray();
		var body = m.Body; var ins = body.Instructions;
		IlUtil.WidenBranches(body);
		var calls = ins.Where(i => i.OpCode.Code == Code.Call && i.Operand is MethodReference r && r.DeclaringType.FullName == "Terraria.ModLoader.SystemLoader" && r.Parameters.Count == 0).ToList();
		string found = string.Join(",", calls.Select(c => ((MethodReference)c.Operand).Name));
		if (found != string.Join(",", expected)) throw new CoreException("marks: the hooks of " + m.FullName + " are not the expected ones: " + found);
		for (int k = 0; k < calls.Count; k++)
		{
			Instruction call = calls[k];
			// in front: everything that used to arrive at the call arrives at the mark
			Instruction number = Instruction.Create(OpCodes.Ldc_I4, 2 * k);
			IlUtil.InsertBefore(body, call, number);
			ins.Insert(ins.IndexOf(call), Instruction.Create(OpCodes.Call, mark));
			// behind
			int at = ins.IndexOf(call) + 1;
			ins.Insert(at, Instruction.Create(OpCodes.Ldc_I4, 2 * k + 1));
			ins.Insert(at + 1, Instruction.Create(OpCodes.Call, mark));
			report.Changed += 2;
		}
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}

// r6.mark.after* - a call of a CorePhases method right behind every call of one named method inside another method
// (the mark behind the game's own draw: Main.Draw calls Draw_Inner once).
sealed class AfterCallRule : IRule
{
	public bool Handles(string id) => id.StartsWith("r6.mark.after");

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		string after = (string)config["after"], callName = (string)config["call"];
		MethodDefinition mark = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CorePhases").Methods.First(x => x.Name == callName && x.Parameters.Count == 0);
		var ins = m.Body.Instructions;
		var calls = ins.Where(i => (i.OpCode.Code == Code.Call || i.OpCode.Code == Code.Callvirt) && i.Operand is MethodReference r && r.Name == after && r.DeclaringType.FullName == m.DeclaringType.FullName).ToList();
		if (calls.Count != (int)config["expect"]) throw new CoreException("after-call: " + m.FullName + " calls " + after + " " + calls.Count + " times, expected " + (int)config["expect"]);
		IlUtil.WidenBranches(m.Body);
		foreach (Instruction call in calls) { ins.Insert(ins.IndexOf(call) + 1, Instruction.Create(OpCodes.Call, mark)); report.Changed++; }
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}

// r7.sim.tick - stage S: Main.DoUpdate hands the world tick to CoreSim.RunWorldTick(Main, Stopwatch) instead of
// calling DoUpdateInWorld itself (same values on the stack: the game object and the stopwatch).
sealed class SimTickRule : IRule
{
	public bool Handles(string id) => id == "r7.sim.tick";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		MethodDefinition run = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CoreSim").Methods.First(x => x.Name == "RunWorldTick");
		var calls = m.Body.Instructions.Where(i => i.OpCode.Code == Code.Call && i.Operand is MethodReference r && r.Name == "DoUpdateInWorld" && r.DeclaringType.FullName == "Terraria.Main").ToList();
		if (calls.Count != 1) throw new CoreException("sim: " + m.FullName + " calls DoUpdateInWorld " + calls.Count + " times, expected 1");
		MethodReference old = (MethodReference)calls[0].Operand;
		if (!old.HasThis || old.Parameters.Count != 1 || run.Parameters.Count != 2) throw new CoreException("sim: the tick hand-over does not fit");
		calls[0].Operand = run;
		report.Changed++;
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}

// r7.sim.drawcatch - the catch blocks of the game's draw code write "entity.active = false" after an exception.
// That write goes through CoreSim.DrawCatchSetActive(Entity, bool), which leaves the entity alone when the frame
// was drawn beside a running tick.
sealed class DrawCatchRule : IRule
{
	public bool Handles(string id) => id == "r7.sim.drawcatch";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition set = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CoreSim").Methods.First(x => x.Name == "DrawCatchSetActive");
		foreach (string spec in RuleUtil.Names(config, "methods"))
		{
			MethodDefinition m = RuleUtil.Method(module, spec);
			var ins = m.Body.Instructions; int changed = 0;
			foreach (var h in m.Body.ExceptionHandlers)
			{
				if (h.HandlerType != ExceptionHandlerType.Catch) continue;
				int from = ins.IndexOf(h.HandlerStart), to = h.HandlerEnd == null ? ins.Count : ins.IndexOf(h.HandlerEnd);
				for (int i = from; i < to; i++)
					if (ins[i].OpCode.Code == Code.Stfld && ins[i].Operand is FieldReference f && f.Name == "active" && f.DeclaringType.FullName == "Terraria.Entity")
					{
						ins[i].OpCode = OpCodes.Call; ins[i].Operand = set; changed++;
					}
			}
			if (changed == 0) throw new CoreException("drawcatch: no write of Entity.active in a catch block of " + m.FullName);
			report.Changed += changed;
			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
		}
	}
}

// r7.sim.posthook - stage S: the call of SystemLoader.PostUpdateEverything() at the end of the world tick goes
// through CoreSim.PostUpdateEverythingHook(), which leaves it to the main thread when the tick ran on the
// simulation thread.
sealed class SimPostHookRule : IRule
{
	public bool Handles(string id) => id == "r7.sim.posthook";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		MethodDefinition hook = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CoreSim").Methods.First(x => x.Name == "PostUpdateEverythingHook");
		var calls = m.Body.Instructions.Where(i => i.OpCode.Code == Code.Call && i.Operand is MethodReference r && r.Name == "PostUpdateEverything" && r.DeclaringType.FullName == "Terraria.ModLoader.SystemLoader").ToList();
		if (calls.Count != 1) throw new CoreException("sim: " + m.FullName + " calls PostUpdateEverything " + calls.Count + " times, expected 1");
		calls[0].Operand = hook;
		report.Changed++;
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}

// r7.sim.default - a copy in which stage S is on by default: CoreSim.BuiltInOn() returns true.
// r7.pipe.default - the same for stage 3 (the next tick starts before the interface is drawn): CoreSim.PipeBuiltInOn().
sealed class SimDefaultRule : IRule
{
	public bool Handles(string id) => id == "r7.sim.default" || id == "r7.pipe.default";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		string name = (string)config["id"] == "r7.pipe.default" ? "PipeBuiltInOn" : "BuiltInOn";
		MethodDefinition m = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CoreSim").Methods.First(x => x.Name == name);
		var ins = m.Body.Instructions;
		ins.Clear();
		ins.Add(Instruction.Create(OpCodes.Ldc_I4_1));
		ins.Add(Instruction.Create(OpCodes.Ret));
		report.Changed++;
	}
}

// r7.gate.before* - a CoreSim gate in front of every call of one method of the game inside another one. The gates
// at the start of the draw methods themselves come too late for mods that detour those methods: the detour's own
// code runs before the method's first instruction (run stress-s-b3: SOTS reads the creatures in its detour of
// Main.DrawNPCs). Only calls of instance methods without arguments (the object is loaded right before the call).
sealed class GateBeforeRule : IRule
{
	public bool Handles(string id) => id.StartsWith("r7.gate.before");

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		TypeDefinition sim = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CoreSim");
		IlUtil.WidenBranches(m.Body);
		var ins = m.Body.Instructions;
		foreach (JsonNode g in config["gates"].AsArray())
		{
			string callee = (string)g["callee"]; int expect = (int)g["expect"];
			MethodDefinition gate = sim.Methods.First(x => x.Name == (string)g["call"] && x.Parameters.Count == 0);
			int args = g["args"] == null ? 0 : (int)g["args"];
			var calls = ins.Where(i => (i.OpCode.Code == Code.Call || i.OpCode.Code == Code.Callvirt) && i.Operand is MethodReference r && r.Name == callee
				&& r.Parameters.Count == args && r.HasThis && r.DeclaringType.FullName == m.DeclaringType.FullName).ToList();
			if (calls.Count != expect) throw new CoreException("gate: " + m.Name + " calls " + callee + " " + calls.Count + " times, expected " + expect);
			foreach (Instruction call in calls)
			{
				Instruction load = ins[ins.IndexOf(call) - 1 - args];
				if (load.OpCode.Code != Code.Ldarg_0) throw new CoreException("gate: the object of " + callee + " is not loaded right before the call in " + m.Name);
				IlUtil.InsertBefore(m.Body, load, Instruction.Create(OpCodes.Call, gate));
				report.Changed++;
			}
		}
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}

// r7.pipe.update - stage 3: Main.Update calls CoreSim.UpdateFromGame(Main, ref GameTime) instead of DoUpdate (same
// values on the stack), so that an update CoreSim has already run ahead of its turn is not run twice.
sealed class PipeUpdateRule : IRule
{
	public bool Handles(string id) => id == "r7.pipe.update";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		MethodDefinition run = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CoreSim").Methods.First(x => x.Name == "UpdateFromGame");
		var calls = m.Body.Instructions.Where(i => i.OpCode.Code == Code.Call && i.Operand is MethodReference r && r.Name == "DoUpdate" && r.DeclaringType.FullName == "Terraria.Main").ToList();
		if (calls.Count != 1) throw new CoreException("pipe: " + m.FullName + " calls DoUpdate " + calls.Count + " times, expected 1");
		calls[0].Operand = run;
		report.Changed++;
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}

// r7.swap.* - a call of one method of Main inside another method goes to a static CoreSim method that takes the same
// values (the game object first).
sealed class CallSwapRule : IRule
{
	public bool Handles(string id) => id.StartsWith("r7.swap");

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition to = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CoreSim").Methods.First(x => x.Name == (string)config["call"]);
		string callee = (string)config["callee"];
		foreach (JsonNode site in config["sites"].AsArray())
		{
			MethodDefinition m = RuleUtil.Method(module, (string)site["method"]);
			var calls = m.Body.Instructions.Where(i => (i.OpCode.Code == Code.Call || i.OpCode.Code == Code.Callvirt) && i.Operand is MethodReference r && r.Name == callee
				&& r.HasThis && r.Parameters.Count == to.Parameters.Count - 1 && r.DeclaringType.FullName == "Terraria.Main").ToList();
			if (calls.Count != (int)site["expect"]) throw new CoreException("swap: " + m.Name + " calls " + callee + " " + calls.Count + " times, expected " + (int)site["expect"]);
			foreach (Instruction c in calls) { c.OpCode = OpCodes.Call; c.Operand = to; report.Changed++; }
			report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
		}
	}
}

// r7.conv.world - conveyor 4: the WorldGen.UpdateWorld() calls of the world tick become CoreConveyors.WorldSite(),
// which joins the conveyor that has been doing this work since the players' phase, or does the work itself.
sealed class ConvWorldRule : IRule
{
	public bool Handles(string id) => id == "r7.conv.world";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		MethodDefinition site = RuleContext.CoreRuntime.Module.GetType("DingDongCore.CoreConveyors").Methods.First(x => x.Name == "WorldSite");
		var calls = m.Body.Instructions.Where(i => i.OpCode.Code == Code.Call && i.Operand is MethodReference r && r.Name == "UpdateWorld" && r.Parameters.Count == 0
			&& r.DeclaringType.FullName == "Terraria.WorldGen").ToList();
		if (calls.Count != (int)config["expect"]) throw new CoreException("conveyor: " + m.Name + " calls UpdateWorld " + calls.Count + " times, expected " + (int)config["expect"]);
		foreach (Instruction c in calls) { c.Operand = site; report.Changed++; }
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}

// r4.callsite - the lock of a method taken by its callers (12.11): every call of the listed methods anywhere in the
// core becomes a call of a wrapper in CoreRuntime that takes the common lock and makes the call. What the mods attach
// in front of such a method (detours) then runs inside the lock too. Only the operand of the call changes.
sealed class CallSiteLockRule : IRule
{
	public bool Handles(string id) => id.StartsWith("r4.callsite");

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		foreach (JsonNode c in config["calls"].AsArray())
		{
			string type = (string)c["type"], name = (string)c["name"]; int parameters = (int)c["params"], atLeast = (int)c["atLeast"];
			MethodDefinition to = RuleContext.CoreRuntime.Methods.First(x => x.Name == (string)c["to"]);
			int n = 0;
			foreach (TypeDefinition t in module.GetTypes())
			{
				if ((t.Namespace ?? "").StartsWith("DingDongCore", StringComparison.Ordinal)) continue;
				foreach (MethodDefinition m in t.Methods)
				{
					if (!m.HasBody) continue;
					bool touched = false;
					foreach (Instruction i in m.Body.Instructions)
					{
						if (i.OpCode.Code != Code.Call && i.OpCode.Code != Code.Callvirt) continue;
						if (i.Operand is not MethodReference r || r.Name != name || r.DeclaringType.FullName != type || r.Parameters.Count != parameters) continue;
						if (r.HasThis != !((bool?)c["static"] ?? false)) continue;
						i.OpCode = OpCodes.Call; i.Operand = to; n++; touched = true; report.Changed++;
					}
					if (touched) report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
				}
			}
			if (n < atLeast) throw new CoreException("callsite: " + type + "::" + name + " is called " + n + " times, expected at least " + atLeast);
		}
	}
}

// r4.callers - the general form of r4.callsite (12.11): for every listed method a wrapper "<Name>_DingDongLocked" is
// added to the same type - take the lock, call the method, release - and every call of the method in the core goes
// to the wrapper. The method itself, and therefore everything the mods attach in front of it or behind it (detours),
// then runs inside the lock. Calls made by the mods' own code are not redirected. A call that is not virtual
// dispatch of a virtual method (a base call) and a call with a prefix are left alone.
sealed class CallerLockRule : IRule
{
	public bool Handles(string id) => id.StartsWith("r4.callers");

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		string lockName = (string)config["lock"] ?? throw new CoreException(report.Id + " needs \"lock\"");
		FieldDefinition lockField = RuleContext.CoreRuntime.Fields.FirstOrDefault(f => f.Name == lockName) ?? throw new CoreException("the support code has no lock " + lockName);
		MethodReference enter = RuleContext.CoreRuntime.Methods.First(x => x.Name == "Enter"), exit = null;
		foreach (var t in module.GetTypes())
			foreach (var m in t.Methods)
			{
				if (!m.HasBody || exit != null) continue;
				foreach (var ins in m.Body.Instructions)
					if (ins.Operand is MethodReference mr && mr.DeclaringType.FullName == "System.Threading.Monitor" && mr.Name == "Exit" && mr.Parameters.Count == 1) exit ??= mr;
			}
		if (exit == null) throw new CoreException("the core has no Monitor.Exit reference to reuse");
		FieldDefinition onField = RuleContext.CoreRuntime.Fields.First(f => f.Name == "CallerLocks");
		var wrappers = new Dictionary<MethodDefinition, MethodDefinition>();
		foreach (string spec in RuleUtil.Names(config, "methods"))
		{
			MethodDefinition m = RuleUtil.Method(module, spec);
			if (m.HasGenericParameters || m.DeclaringType.HasGenericParameters || m.DeclaringType.IsValueType) throw new CoreException("callers: generic or value-type method " + m.FullName);
			bool returns = m.ReturnType.FullName != "System.Void";
			var w = new MethodDefinition(m.Name + "_DingDongLocked", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, m.ReturnType);
			if (m.HasThis) w.Parameters.Add(new ParameterDefinition("self", ParameterAttributes.None, m.DeclaringType));
			foreach (ParameterDefinition p in m.Parameters) w.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes & ~(ParameterAttributes.HasDefault | ParameterAttributes.Optional), p.ParameterType));
			w.Body.InitLocals = true;
			var taken = new VariableDefinition(module.TypeSystem.Boolean); w.Body.Variables.Add(taken);
			VariableDefinition result = null;
			if (returns) { result = new VariableDefinition(m.ReturnType); w.Body.Variables.Add(result); }
			var il = w.Body.Instructions;
			Instruction first = Instruction.Create(OpCodes.Ldsfld, lockField);
			Instruction finallyStart = Instruction.Create(OpCodes.Ldloc, taken), endFinally = Instruction.Create(OpCodes.Endfinally);
			Instruction after = returns ? Instruction.Create(OpCodes.Ldloc, result) : Instruction.Create(OpCodes.Ret);
			// switch off: the plain call
			il.Add(Instruction.Create(OpCodes.Ldsfld, onField)); il.Add(Instruction.Create(OpCodes.Brtrue, first));
			foreach (ParameterDefinition p in w.Parameters) il.Add(Instruction.Create(OpCodes.Ldarg, p));
			il.Add(Instruction.Create(m.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, m)); il.Add(Instruction.Create(OpCodes.Ret));
			il.Add(first); il.Add(Instruction.Create(OpCodes.Ldloca, taken)); il.Add(Instruction.Create(OpCodes.Call, enter));
			foreach (ParameterDefinition p in w.Parameters) il.Add(Instruction.Create(OpCodes.Ldarg, p));
			il.Add(Instruction.Create(m.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, m));
			if (returns) il.Add(Instruction.Create(OpCodes.Stloc, result));
			il.Add(Instruction.Create(OpCodes.Leave, after));
			il.Add(finallyStart); il.Add(Instruction.Create(OpCodes.Brfalse, endFinally)); il.Add(Instruction.Create(OpCodes.Ldsfld, lockField)); il.Add(Instruction.Create(OpCodes.Call, exit)); il.Add(endFinally);
			il.Add(after); if (returns) il.Add(Instruction.Create(OpCodes.Ret));
			w.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally) { TryStart = first, TryEnd = finallyStart, HandlerStart = finallyStart, HandlerEnd = after });
			m.DeclaringType.Methods.Add(w);
			wrappers[m] = w;
			report.Expected.Add("method added: " + IlDiff.MethodKey(w));
		}
		var sites = wrappers.Keys.ToDictionary(m => m, m => 0);
		foreach (TypeDefinition t in module.GetTypes())
		{
			if ((t.Namespace ?? "").StartsWith("DingDongCore", StringComparison.Ordinal)) continue;
			foreach (MethodDefinition x in t.Methods)
			{
				if (!x.HasBody || wrappers.ContainsValue(x)) continue;
				bool touched = false; var ins = x.Body.Instructions;
				for (int i = 0; i < ins.Count; i++)
				{
					if (ins[i].OpCode.Code != Code.Call && ins[i].OpCode.Code != Code.Callvirt) continue;
					if (ins[i].Operand is not MethodReference r || r is GenericInstanceMethod) continue;
					MethodDefinition target = r as MethodDefinition ?? (r.DeclaringType.Scope == module ? r.Resolve() : null);
					if (target == null || !wrappers.TryGetValue(target, out MethodDefinition w)) continue;
					if (target.IsVirtual && ins[i].OpCode.Code == Code.Call) continue;                       // base call
					if (i > 0 && ins[i - 1].OpCode.OpCodeType == OpCodeType.Prefix) continue;
					ins[i].OpCode = OpCodes.Call; ins[i].Operand = w; sites[target]++; touched = true; report.Changed++;
				}
				if (touched) report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(x) + ":");
			}
		}
		foreach (var (m, n) in sites) Console.Error.WriteLine("callers: " + m.DeclaringType.Name + "::" + m.Name + "/" + m.Parameters.Count + " <- " + n + " call sites");
	}
}

// r8.netlimit - a number of a method becomes a call of the support code (13.11, first use: the end of the free creature
// slot search depends on the network mode). The method must hold exactly "count" instructions "ldc.i4 <literal>".
sealed class LiteralToCallRule : IRule
{
	public bool Handles(string id) => id.StartsWith("r8.netlimit");

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		int literal = (int)config["literal"], count = (int)config["count"];
		MethodDefinition to = RuleContext.CoreRuntime.Methods.First(x => x.Name == (string)config["call"]);
		var sites = m.Body.Instructions.Where(i => i.OpCode.Code == Code.Ldc_I4 && i.Operand is int v && v == literal).ToList();
		if (sites.Count != count) throw new CoreException("netlimit: " + m.Name + " has " + sites.Count + " numbers " + literal + ", expected " + count);
		foreach (Instruction i in sites) { i.OpCode = OpCodes.Call; i.Operand = to; report.Changed++; }
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}

