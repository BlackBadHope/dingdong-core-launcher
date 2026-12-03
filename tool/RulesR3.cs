using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

static class IlUtil
{
	public static OpCode Long(OpCode op) => op.Code switch
	{
		Code.Br_S => OpCodes.Br, Code.Brfalse_S => OpCodes.Brfalse, Code.Brtrue_S => OpCodes.Brtrue, Code.Beq_S => OpCodes.Beq, Code.Bge_S => OpCodes.Bge,
		Code.Bgt_S => OpCodes.Bgt, Code.Ble_S => OpCodes.Ble, Code.Blt_S => OpCodes.Blt, Code.Bne_Un_S => OpCodes.Bne_Un, Code.Bge_Un_S => OpCodes.Bge_Un,
		Code.Bgt_Un_S => OpCodes.Bgt_Un, Code.Ble_Un_S => OpCodes.Ble_Un, Code.Blt_Un_S => OpCodes.Blt_Un, Code.Leave_S => OpCodes.Leave, _ => op,
	};

	public static void WidenBranches(MethodBody body) { foreach (var i in body.Instructions) i.OpCode = Long(i.OpCode); }

	// Inserts `fresh` in front of `anchor` so that everything that used to arrive at `anchor` now arrives at `fresh`:
	// branches are re-aimed, and protected regions that ended at `anchor` now end at `fresh`.
	public static void InsertBefore(MethodBody body, Instruction anchor, Instruction fresh)
	{
		var ins = body.Instructions;
		foreach (var i in ins)
		{
			if (i.Operand == anchor) i.Operand = fresh;
			else if (i.Operand is Instruction[] targets) for (int k = 0; k < targets.Length; k++) if (targets[k] == anchor) targets[k] = fresh;
		}
		foreach (var h in body.ExceptionHandlers)
		{
			if (h.TryEnd == anchor) h.TryEnd = fresh;
			if (h.HandlerEnd == anchor) h.HandlerEnd = fresh;
		}
		ins.Insert(ins.IndexOf(anchor), fresh);
	}
}

// R3 / R5: a parallel phase in front of an ordinary loop of the tick.
// For each phase: the loop that contains the calls of `call` gets a call of CorePhases.<run>() in front of it, and
// every such call in the method becomes a call of CorePhases.<with> (same arguments), which does nothing when the
// phase was handled. The loop itself and everything around it stays where it is.
sealed class PhaseRule : IRule
{
	public bool Handles(string id) => id.StartsWith("r3.phase", StringComparison.Ordinal) || id.StartsWith("r5.phase", StringComparison.Ordinal);

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		TypeDefinition phases = RuleContext.Runtime.Type("DingDongCore.CorePhases");
		MethodBody body = m.Body;
		IlUtil.WidenBranches(body);
		foreach (JsonNode p in config["phases"].AsArray())
		{
			MethodDefinition target = RuleUtil.Method(module, (string)p["call"]);
			MethodDefinition run = phases.Methods.First(x => x.Name == (string)p["run"]);
			MethodDefinition with = phases.Methods.First(x => x.Name == (string)p["with"]);
			if (with.Parameters.Count != target.Parameters.Count + (target.HasThis ? 1 : 0)) throw new CoreException("replacement does not fit " + target.FullName);
			var ins = body.Instructions;
			var calls = ins.Where(i => (i.OpCode.Code == Code.Call || i.OpCode.Code == Code.Callvirt) && i.Operand == target).ToList();
			if (calls.Count == 0) throw new CoreException($"{m.Name} has no call of {target.FullName}");
			// the loop: the last unconditional branch before the first call that jumps past it (to the loop condition);
			// the two instructions before that branch initialise the counter
			int first = ins.IndexOf(calls[0]), head = -1;
			for (int i = first - 1; i >= 0; i--)
				if (ins[i].OpCode.Code == Code.Br && ins[i].Operand is Instruction t && ins.IndexOf(t) > first) { head = i; break; }
			if (head < 2 || ins[head - 2].OpCode.Code != Code.Ldc_I4_0 || !ins[head - 1].OpCode.Name.StartsWith("stloc", StringComparison.Ordinal))
				throw new CoreException($"cannot find the loop around {target.Name} in {m.Name}");
			IlUtil.InsertBefore(body, ins[head - 2], Instruction.Create(OpCodes.Call, run));
			foreach (Instruction c in calls) { c.OpCode = OpCodes.Call; c.Operand = with; }
			report.Changed += calls.Count + 1;
			report.Note($"{(string)p["run"]}: 1 call inserted, {calls.Count} loop calls redirected");
		}
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}

// R3: one call at the very start of a method.
sealed class PrologueRule : IRule
{
	public bool Handles(string id) => id.StartsWith("r3.prologue", StringComparison.Ordinal);

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodDefinition m = RuleUtil.Method(module, (string)config["method"]);
		MethodDefinition call = RuleContext.CoreRuntime.Methods.FirstOrDefault(x => x.Name == (string)config["call"])
			?? RuleContext.CoreRuntime.Module.GetType("DingDongCore.CorePhases").Methods.FirstOrDefault(x => x.Name == (string)config["call"])
			?? RuleContext.CoreRuntime.Module.GetType("DingDongCore.CoreSim").Methods.First(x => x.Name == (string)config["call"]);
		if (call.Parameters.Count != 0 || call.ReturnType.FullName != "System.Void") throw new CoreException("prologue call must take nothing and return nothing");
		IlUtil.WidenBranches(m.Body);
		IlUtil.InsertBefore(m.Body, m.Body.Instructions[0], Instruction.Create(OpCodes.Call, call));
		report.Changed++;
		report.ExpectedPrefixes.Add("method body: " + IlDiff.MethodKey(m) + ":");
	}
}

// R5: scratch buffers (lists, arrays) that are created once in a static constructor and reused by every call.
// The field becomes [ThreadStatic]; the expression that creates the buffer is copied from the static constructor
// into a new method <Type>::DingDongCore_InitThread(), and CoreRuntime.InitThreadBuffers() calls these methods, so
// every thread that runs game code gets buffers of its own.
sealed class ThreadBuffersRule : IRule
{
	public const string InitName = "DingDongCore_InitThread";
	public bool Handles(string id) => id == "r5.threadbuffers";

	public void Apply(ModuleDefinition module, JsonNode config, RuleReport report)
	{
		MethodReference attr = module.GetTypes().SelectMany(t => t.Fields).SelectMany(f => f.CustomAttributes)
			.First(a => a.AttributeType.FullName == "System.ThreadStaticAttribute").Constructor;
		MethodDefinition fill = RuleContext.CoreRuntime.Methods.First(x => x.Name == "InitThreadBuffers");
		var inits = new Dictionary<TypeDefinition, MethodDefinition>();
		foreach (string spec in RuleUtil.Names(config, "fields"))
		{
			FieldDefinition f = RuleUtil.Field(module, spec);
			TypeDefinition t = f.DeclaringType;
			MethodDefinition cctor = t.Methods.FirstOrDefault(x => x.IsConstructor && x.IsStatic) ?? throw new CoreException("no static constructor for " + spec);
			var ins = cctor.Body.Instructions;
			var stores = ins.Where(i => i.OpCode.Code == Code.Stsfld && i.Operand == f).ToList();
			if (stores.Count != 1) throw new CoreException($"{spec} is assigned {stores.Count} times in the static constructor");
			// walk back to where the expression starts: the evaluation stack is empty there
			int end = ins.IndexOf(stores[0]), start = end, need = 1;
			while (need > 0)
			{
				start--;
				if (start < 0) throw new CoreException("cannot find the initialiser of " + spec);
				Instruction i = ins[start];
				var fc = i.OpCode.FlowControl;
				if (fc == FlowControl.Branch || fc == FlowControl.Cond_Branch || fc == FlowControl.Return || fc == FlowControl.Throw || i.Operand is VariableDefinition)
					throw new CoreException("the initialiser of " + spec + " is not a plain expression");
				StackDelta(i, out int pop, out int push);
				need = need - push + pop;
			}
			if (!inits.TryGetValue(t, out MethodDefinition init))
			{
				init = new MethodDefinition(InitName, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
				init.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
				t.Methods.Add(init); inits[t] = init;
				fill.Body.Instructions.Insert(fill.Body.Instructions.Count - 1, Instruction.Create(OpCodes.Call, init));
				report.Expected.Add("method added: " + IlDiff.MethodKey(init));
			}
			var body = init.Body.Instructions;
			for (int k = start; k <= end; k++)
			{
				var copy = Instruction.Create(OpCodes.Nop);
				copy.OpCode = ins[k].OpCode; copy.Operand = ins[k].Operand;
				body.Insert(body.Count - 1, copy);
			}
			f.CustomAttributes.Add(new CustomAttribute(attr));
			report.Changed++;
			report.Expected.Add("attribute on field " + f.FullName + " added: System.ThreadStaticAttribute:01000000");
			report.Note($"{spec}: {end - start + 1} instructions of the initialiser copied");
		}
	}

	static void StackDelta(Instruction ins, out int pop, out int push)
	{
		var oc = ins.OpCode;
		pop = oc.StackBehaviourPop switch
		{
			StackBehaviour.Pop0 => 0,
			StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
			StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4
				or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
			StackBehaviour.Varpop when ins.Operand is MethodReference mr => mr.Parameters.Count + (mr.HasThis && oc.Code != Code.Newobj ? 1 : 0),
			StackBehaviour.Varpop => throw new CoreException("unsupported instruction in an initialiser: " + oc.Name),
			_ => 3,
		};
		push = oc.StackBehaviourPush switch
		{
			StackBehaviour.Push0 => 0,
			StackBehaviour.Push1_push1 => 2,
			StackBehaviour.Varpush => ins.Operand is MethodReference mr2 && (oc.Code == Code.Newobj || mr2.ReturnType.FullName != "System.Void") ? 1 : 0,
			_ => 1,
		};
	}
}
