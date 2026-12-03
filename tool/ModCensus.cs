// DingDongCore devcensus --mods <folder with .tmod> --out <report.csv>
//
// Stage S (simulation thread) question: which mods touch the graphics device, the input devices, the screen
// filters / skies / overlays or the tile-entity dictionaries from code that runs inside the world tick
// (Main.DoUpdateInWorld). Read-only: every .tmod is opened for reading, its main assembly is read from memory.
//
// A method counts as "reached from the tick" when it can be reached, through calls inside the mod, from an
// override of a tick hook (by name) or from a detour of a core method whose name looks like update code.
// This is a census by names and a call graph inside one assembly - a list to look at, not a proof.
using System.IO.Compression;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

static class ModCensus
{
	static readonly HashSet<string> TickHooks = new(StringComparer.Ordinal)
	{
		// ModSystem (PreUpdateEntities, UpdateUI, PostUpdateInput run before DoUpdateInWorld, on the device thread)
		"PreUpdatePlayers", "PostUpdatePlayers", "PreUpdateNPCs", "PostUpdateNPCs", "PreUpdateGores", "PostUpdateGores", "PreUpdateProjectiles", "PostUpdateProjectiles",
		"PreUpdateItems", "PostUpdateItems", "PreUpdateDusts", "PostUpdateDusts", "PreUpdateTime", "PostUpdateTime", "PreUpdateWorld", "PostUpdateWorld",
		"PreUpdateInvasions", "PostUpdateInvasions", "PostUpdateEverything",
		// creatures and projectiles
		"PreAI", "AI", "PostAI", "OnSpawn", "OnKill", "Kill", "PreKill", "CheckDead", "CheckActive", "HitEffect", "OnHitByItem", "OnHitByProjectile", "OnHitPlayer", "OnHitNPC",
		"ModifyHitNPC", "ModifyHitPlayer", "ModifyHitByItem", "ModifyHitByProjectile", "ModifyIncomingHit", "UpdateLifeRegen", "FindFrame", "SpawnNPC", "EditSpawnRate", "EditSpawnPool",
		"OnTileCollide", "ShouldUpdatePosition", "Colliding", "CanHitNPC", "CanDamage", "CutTiles", "SpecialOnKill", "ModifyNPCLoot",
		// players
		"PreUpdate", "PostUpdate", "PreUpdateMovement", "PostUpdateEquips", "PostUpdateMiscEffects", "PostUpdateBuffs", "PreUpdateBuffs", "UpdateEquips", "UpdateBadLifeRegen",
		"ResetEffects", "UpdateDead", "PostUpdateRunSpeeds", "PostItemCheck", "PreItemCheck", "ProcessTriggers", "OnHurt", "PostHurt", "SetControls", "UpdateVisibleAccessories",
		// items, buffs, tiles, biomes
		"UpdateInventory", "UpdateEquip", "UpdateAccessory", "HoldItem", "UseItem", "UseAnimation", "Shoot", "UseStyle", "HoldStyle", "Update", "MeleeEffects", "UpdateArmorSet",
		"UpdateVanity", "RandomUpdate", "NearbyEffects", "HitWire", "KillTile", "PlaceInWorld", "IsBiomeActive", "IsSceneEffectActive", "SpecialVisuals", "OnInBiome", "OnEnter",
		"OnLeave", "UpdateEffects",
	};

	static bool DrawName(string n) => n.StartsWith("Draw", StringComparison.Ordinal) || n.StartsWith("PreDraw", StringComparison.Ordinal) || n.StartsWith("PostDraw", StringComparison.Ordinal)
		|| n.StartsWith("ModifyDraw", StringComparison.Ordinal) || n.StartsWith("Render", StringComparison.Ordinal) || n is "ModifyInterfaceLayers" or "HideDrawLayers" or "ModifyScreenPosition"
		or "ModifyTransformMatrix" or "GetAlpha" or "ModifyLightingBrightness" or "ModifySunLightColor" or "UpdateUI" or "PostUpdateInput" or "PreUpdateEntities";

	static bool UpdateLike(string n) => n.Contains("Update", StringComparison.Ordinal) || n.Contains("AI", StringComparison.Ordinal) || n.Contains("Kill", StringComparison.Ordinal)
		|| n.Contains("NewProjectile", StringComparison.Ordinal) || n.Contains("NewNPC", StringComparison.Ordinal) || n.Contains("Spawn", StringComparison.Ordinal)
		|| n.Contains("ItemCheck", StringComparison.Ordinal) || n.Contains("Damage", StringComparison.Ordinal) || n.Contains("Strike", StringComparison.Ordinal) || n.Contains("Hurt", StringComparison.Ordinal)
		|| n.Contains("CheckDead", StringComparison.Ordinal) || n.Contains("Collision", StringComparison.Ordinal);

	// what a call site touches: "device", "sprites", "input", "filters", "tileEntities" or null
	static string Touch(Instruction ins, Instruction next)
	{
		if (ins.Operand is not MethodReference r) return null;
		string type = r.DeclaringType.Name, ns = r.DeclaringType.Namespace ?? "", name = r.Name;
		if (ns == "Microsoft.Xna.Framework.Graphics")
		{
			if (type == "GraphicsDevice") return name.StartsWith("get_", StringComparison.Ordinal) ? null : "device";
			if (name == ".ctor" && (type.StartsWith("RenderTarget", StringComparison.Ordinal) || type.StartsWith("Texture", StringComparison.Ordinal) || type.EndsWith("Buffer", StringComparison.Ordinal)
				|| type is "SpriteBatch" or "BasicEffect")) return "device";
			if ((type.StartsWith("Texture", StringComparison.Ordinal) || type.StartsWith("RenderTarget", StringComparison.Ordinal)) && name is "SetData" or "GetData" or "FromStream" or "SaveAsPng") return "device";
			if (type == "EffectPass" && name == "Apply") return "device";
			if (type == "SpriteBatch" && name is "Begin" or "End" or "Draw" or "DrawString") return "sprites";
			return null;
		}
		if (ns == "Microsoft.Xna.Framework.Input" && name == "GetState") return "input";
		if (ns == "Terraria.Graphics.Effects" && (type.StartsWith("EffectManager", StringComparison.Ordinal) || type is "FilterManager" or "SkyManager" or "OverlayManager") && name is "Activate" or "Deactivate") return "filters";
		if (ns == "Terraria" && type == "Main" && name == "EntitySpriteDraw") return "sprites";
		if (ns.StartsWith("System.Collections.Generic", StringComparison.Ordinal) && name is "Add" or "Remove" or "set_Item" or "Clear" && r.DeclaringType is GenericInstanceType g
			&& g.GenericArguments.Count == 2 && g.GenericArguments[1].Name == "TileEntity") return "tileEntities";
		return null;
	}

	internal static byte[] ReadModDll(string path, out string name)
	{
		using var fs = File.OpenRead(path); using var br = new BinaryReader(fs);
		if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "TMOD") throw new InvalidDataException("not TMOD");
		br.ReadString(); br.ReadBytes(20); br.ReadBytes(256); br.ReadInt32();
		name = br.ReadString(); br.ReadString(); int n = br.ReadInt32();
		var entries = new (string f, int len, int clen)[n];
		for (int i = 0; i < n; i++) entries[i] = (br.ReadString(), br.ReadInt32(), br.ReadInt32());
		foreach (var e in entries)
		{
			if (!e.f.Equals(name + ".dll", StringComparison.OrdinalIgnoreCase)) { fs.Seek(e.clen, SeekOrigin.Current); continue; }
			byte[] raw = br.ReadBytes(e.clen);
			if (e.clen == e.len) return raw;
			using var ds = new DeflateStream(new MemoryStream(raw), CompressionMode.Decompress); var ms = new MemoryStream(e.len); ds.CopyTo(ms); return ms.ToArray();
		}
		return null;
	}

	static readonly HashSet<string> EntityArrays = new(StringComparer.Ordinal) { "npc", "projectile", "item", "player", "dust", "gore" };

	// drawOut (optional): a second report, one line per mod and kind of draw root - which entity arrays of Main the
	// code reached from those roots reads (ldsfld Main.npc ... and the Main.ActiveNPCs style enumerators).
	public static int Run(string modsDir, string outPath, string drawOut = null)
	{
		var drawCsv = new StringBuilder("mod;root;roots;npc;projectile;item;player;dust;gore;methods_reading_npc_or_projectile;sample\n");
		var csv = new StringBuilder("mod;touch;reached_from;method;sites;root\n");
		var summary = new List<string>();
		foreach (string path in Directory.EnumerateFiles(modsDir, "*.tmod").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
		{
			byte[] dll; string mod;
			try { dll = ReadModDll(path, out mod); } catch (Exception e) { summary.Add(Path.GetFileName(path) + ": unreadable (" + e.Message + ")"); continue; }
			if (dll == null) { summary.Add(mod + ": no assembly"); continue; }
			using var module = ModuleDefinition.ReadModule(new MemoryStream(dll));
			var methods = module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).ToList();
			var virtualsByName = methods.Where(m => m.IsVirtual).GroupBy(m => m.Name + "/" + m.Parameters.Count).ToDictionary(g => g.Key, g => g.ToList());
			var edges = new Dictionary<MethodDefinition, List<MethodDefinition>>();
			var touches = new Dictionary<MethodDefinition, Dictionary<string, int>>();
			var tickRoots = new Dictionary<MethodDefinition, string>(); var drawRoots = new Dictionary<MethodDefinition, string>();
			var reads = new Dictionary<MethodDefinition, Dictionary<string, int>>();
			void Read(MethodDefinition m, string what) { if (!reads.TryGetValue(m, out var d)) reads[m] = d = new(); d[what] = d.GetValueOrDefault(what) + 1; }
			foreach (var m in methods)
			{
				var outs = new List<MethodDefinition>(); edges[m] = outs;
				if (m.IsVirtual && !m.IsNewSlot)
				{
					if (DrawName(m.Name)) drawRoots[m] = "hook " + m.Name;
					else if (TickHooks.Contains(m.Name)) tickRoots[m] = "hook " + m.Name;
				}
				var ins = m.Body.Instructions; MethodDefinition lastFtn = null;
				for (int i = 0; i < ins.Count; i++)
				{
					var op = ins[i].OpCode.Code;
					if ((op is Code.Ldsfld or Code.Ldsflda) && ins[i].Operand is FieldReference fr && fr.DeclaringType.FullName == "Terraria.Main" && EntityArrays.Contains(fr.Name)) Read(m, fr.Name);
					if ((op is Code.Call or Code.Callvirt) && ins[i].Operand is MethodReference ar && ar.DeclaringType.FullName == "Terraria.Main" && ar.Name.StartsWith("get_Active", StringComparison.Ordinal))
						Read(m, ar.Name == "get_ActiveNPCs" ? "npc" : ar.Name == "get_ActiveProjectiles" ? "projectile" : ar.Name == "get_ActivePlayers" ? "player" : ar.Name == "get_ActiveItems" ? "item" : "other");
					if (op is not (Code.Call or Code.Callvirt or Code.Newobj or Code.Ldftn or Code.Ldvirtftn)) continue;
					string touch = Touch(ins[i], i + 1 < ins.Count ? ins[i + 1] : null);
					if (touch != null) { if (!touches.TryGetValue(m, out var d)) touches[m] = d = new(); d[touch] = d.GetValueOrDefault(touch) + 1; }
					if (ins[i].Operand is not MethodReference r) continue;
					MethodDefinition def = null;
					if (r.DeclaringType.Scope == module || r is MethodDefinition) { try { def = r.Resolve(); } catch (Exception) { } }
					if (def != null && def.Module == module)
					{
						outs.Add(def);
						if (def.IsVirtual && virtualsByName.TryGetValue(def.Name + "/" + def.Parameters.Count, out var same)) outs.AddRange(same);
						if (op is Code.Ldftn or Code.Ldvirtftn) lastFtn = def;
					}
					else if (lastFtn != null && r.Name.StartsWith("add_", StringComparison.Ordinal) && (r.DeclaringType.Name.StartsWith("On_", StringComparison.Ordinal) || r.DeclaringType.Name.StartsWith("IL_", StringComparison.Ordinal)
						|| (r.DeclaringType.Namespace ?? "").StartsWith("On.", StringComparison.Ordinal) || (r.DeclaringType.Namespace ?? "").StartsWith("IL.", StringComparison.Ordinal)))
					{
						string target = r.DeclaringType.Name + "." + r.Name.Substring(4);
						if (DrawName(r.Name.Substring(4)) || r.DeclaringType.Name.Contains("Draw", StringComparison.Ordinal) || r.DeclaringType.Name.Contains("Render", StringComparison.Ordinal)
							|| r.DeclaringType.Name.Contains("Lighting", StringComparison.Ordinal)) drawRoots[lastFtn] = "detour " + target;
						else if (UpdateLike(r.Name.Substring(4))) tickRoots[lastFtn] = "detour " + target;
						lastFtn = null;
					}
				}
			}
			Dictionary<MethodDefinition, string> Reach(Dictionary<MethodDefinition, string> roots)
			{
				var seen = new Dictionary<MethodDefinition, string>(roots); var queue = new Queue<MethodDefinition>(roots.Keys);
				while (queue.Count > 0) { var m = queue.Dequeue(); foreach (var c in edges[m]) if (edges.ContainsKey(c) && seen.TryAdd(c, seen[m])) queue.Enqueue(c); }
				return seen;
			}
			var fromTick = Reach(tickRoots); var fromDraw = Reach(drawRoots);
			foreach (var grp in drawRoots.GroupBy(kv => kv.Value).OrderBy(g => g.Key, StringComparer.Ordinal))
			{
				var seen = new HashSet<MethodDefinition>(grp.Select(kv => kv.Key)); var queue = new Queue<MethodDefinition>(seen);
				var total = new Dictionary<string, int>(); int readers = 0; string sample = null;
				while (queue.Count > 0)
				{
					var m = queue.Dequeue();
					if (reads.TryGetValue(m, out var rd))
					{
						foreach (var (f, n) in rd) total[f] = total.GetValueOrDefault(f) + n;
						if (rd.ContainsKey("npc") || rd.ContainsKey("projectile")) { readers++; sample ??= m.DeclaringType.FullName + "::" + m.Name; }
					}
					foreach (var c in edges[m]) if (edges.ContainsKey(c) && seen.Add(c)) queue.Enqueue(c);
				}
				drawCsv.Append(mod).Append(';').Append(grp.Key).Append(';').Append(grp.Count());
				foreach (string f in new[] { "npc", "projectile", "item", "player", "dust", "gore" }) drawCsv.Append(';').Append(total.GetValueOrDefault(f));
				drawCsv.Append(';').Append(readers).Append(';').Append(sample ?? "").Append('\n');
			}
			var counts = new Dictionary<string, int>();
			foreach (var (m, d) in touches)
			{
				bool tick = fromTick.ContainsKey(m), draw = fromDraw.ContainsKey(m);
				string where = tick && draw ? "tick+draw" : tick ? "tick" : draw ? "draw" : "other";
				foreach (var (touch, n) in d)
				{
					csv.Append(mod).Append(';').Append(touch).Append(';').Append(where).Append(';').Append(m.DeclaringType.FullName).Append("::").Append(m.Name).Append(';').Append(n).Append(';')
						.Append(tick ? fromTick[m] : draw ? fromDraw[m] : "").Append('\n');
					string key = touch + ":" + where; counts[key] = counts.GetValueOrDefault(key) + 1;
				}
			}
			string line = string.Join(" ", new[] { "device", "sprites", "input", "filters", "tileEntities" }.Select(t =>
			{
				int tick = counts.GetValueOrDefault(t + ":tick"), both = counts.GetValueOrDefault(t + ":tick+draw");
				return tick + both == 0 ? null : t + "=" + tick + (both > 0 ? "+" + both : "");
			}).Where(x => x != null));
			if (line.Length > 0) summary.Add(mod + ": " + line);
		}
		File.WriteAllText(outPath, csv.ToString(), new UTF8Encoding(true));
		if (drawOut != null) { File.WriteAllText(drawOut, drawCsv.ToString(), new UTF8Encoding(true)); Console.WriteLine("draw roots report: " + drawOut); }
		Console.WriteLine("methods reached from the tick, by mod (touch=only tick+also draw):");
		foreach (string s in summary) Console.WriteLine("  " + s);
		Console.WriteLine("report: " + outPath);
		return 0;
	}
}
