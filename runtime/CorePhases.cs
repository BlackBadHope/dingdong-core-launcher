using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace DingDongCore;

// Parallel phases of the world tick (stages R3 and R5).
//
// How a phase is wired into Main.DoUpdateInWorld without moving its code: a call of Run<Phase>() is inserted in
// front of the ordinary loop, and the loop's own call (Gore.Update, Projectile.Update, NPC.UpdateNPC) is replaced by
// a call of <Phase>Update here, which does nothing when the phase has already been handled this tick. When a phase
// is switched off, rolled back or not worth starting, Run<Phase>() returns at once and the ordinary loop does all
// the work exactly as before.
//
// Projectiles and creatures run in "islands": entities that can touch the same target this tick form one island
// and are updated on one thread in slot order, as the ordinary loop does; different islands run at the same time.
// Types the census marks dirty, town creatures and bosses stay on the main thread, after the islands.
//
// Switches (environment, "0" = off): DINGDONG_CORE_GORES, DINGDONG_CORE_PROJECTILES, DINGDONG_CORE_NPCS.
public static class CorePhases
{
	public static readonly bool GoresOn = Flag("DINGDONG_CORE_GORES"), ProjectilesOn = Flag("DINGDONG_CORE_PROJECTILES"), NpcsOn = NpcDefault();
	private static bool Flag(string name) => Environment.GetEnvironmentVariable(name) != "0";
	// The creature phase needs the stage A2 changes of the core (rule r5.npcs.builtin rewrites this method to return
	// true); in a copy without them it stays off unless DINGDONG_CORE_NPCS=1 asks for it.
	public static bool NpcPhaseBuiltIn() => false;
	private static bool NpcDefault()
	{
		string v = Environment.GetEnvironmentVariable("DINGDONG_CORE_NPCS");
		return v == "1" || v != "0" && NpcPhaseBuiltIn();
	}

	private const int MinParallel = 24;      // fewer entities than this: the ordinary loop is faster
	private const int CellShift = 8;         // 256 px cells for the broad phase
	private const int MaxGore = 600;
	// the limits of this build of the core (stage R8b changes them); read once, after Main is initialised
	private static readonly int MaxProj = Main.maxProjectiles, MaxNpc = Main.maxNPCs;

	private static bool goresHandled, projectilesHandled, npcsHandled;
	private static readonly Action<int> goreItem = GoreItem, projIslandItem = ProjIslandItem, npcIslandItem = NpcIslandItem;

	// statistics for the log line
	private static long ticks, projTicks, projParallel, projSequential, projIslands, projBiggest, npcTicks, npcParallel, npcSequential, npcIslands, goreTicks;

	// ---- gores (R3) ---------------------------------------------------------------------------------------------
	public static void RunGores()
	{
		goresHandled = false;
		if (!GoresOn || !CoreScheduler.Active || Main.dedServ) return;
		int active = 0;
		for (int i = 0; i < MaxGore; i++) if (Main.gore[i].active) active++;
		if (active < MinParallel * 2) return;
		CoreScheduler.For(MaxGore, 40, goreItem, "gores");
		goreTicks++;
		goresHandled = true;
	}

	private static void GoreItem(int i)
	{
		if (Main.ignoreErrors)
		{
			try { Main.gore[i].Update(); }
			catch (Exception) { Main.gore[i] = new Gore(); }
		}
		else Main.gore[i].Update();
	}

	public static void GoreUpdate(Gore gore) { if (!goresHandled) gore.Update(); }

	// ---- type tables --------------------------------------------------------------------------------------------
	private static bool[] dirtyProj, dirtyNpc;

	// Allowlist of the 77 mods covered by the DirtyTypes.g.cs static/dynamic thread-safety census.
	// Any ModProjectile or ModNPC belonging to a mod NOT in this audited allowlist defaults to the
	// safe sequential lane (dirty = true) instead of running in parallel islands and risking exit=70.
	private const string AuditedModsCsv =
		"AbilityToRead;AbslbRecipe;AlchemistNPCLite;androLib;AnglerArmorBonus;AssortedCrazyThings;" +
		"Autofish;AutoHealMod;AutoTrash;BetterBossBarPlus;BetterExtractinator;BetterMultiplayer;" +
		"BetterZoom;BossChecklist;CalamityClickers;CalamityMod;CalamityModMusic;CalamityRuTranslate;" +
		"CalValEX;CheatSheet;ClickerClass;ClickerExtraAPI;ColoredDamageTypes;danmaku;" +
		"DingDongBiomeHomes;Fargowiltas;FargowiltasSouls;FishermanNPC;FishGunsPlus;FishinRodZenith;" +
		"GlobalTrinkets;GodNPC;ImproveGame;InfiniteMunitions;KokoLib;LansHouseBuilder;LansUILib;" +
		"LansUncraftItems;LootBeams;LootBonus;Luminance;MagicStorage;MaxStackExtra;" +
		"miningcracks_take_on_luiafk;MoreEndlessAmmo;NoFishingQuests;NothingImmune;OmniSwing;" +
		"OneStopNPCShop;OreExcavator;PackBuilder;PackWorldgenFix;PlayerSwapper;PrettyRarities;" +
		"RandomLoot;RecipeBrowser;SerousCommonLib;SeveralfoldProjectiles;SignatureEquipment;" +
		"SilkyUIFramework;SOTS;SpiritMusic;SpiritReforged;StartWithBase;StructureHelper;" +
		"SubworldLibrary;SummonersAssociation;SuperSeedSearch;ThoriumMod;TitanWorlds;" +
		"UnlimitedBuffSlots;UnuBattleRods;VacuumOreBag;WeaponEnchantments;WeaponOutLite;" +
		"WingSlotExtra;WMITF";

	private static void EnsureTypeTables()
	{
		if (dirtyProj != null && dirtyProj.Length == ProjectileLoader.ProjectileCount && dirtyNpc.Length == NPCLoader.NPCCount) return;
		var projNames = new HashSet<string>(DirtyTypes.Projectiles.Split(';'));
		var npcNames = new HashSet<string>(DirtyTypes.Npcs.Split(';'));
		var auditedMods = new HashSet<string>(AuditedModsCsv.Split(';'), StringComparer.Ordinal);
		var unknownMods = new HashSet<string>(StringComparer.Ordinal);
		var p = new bool[ProjectileLoader.ProjectileCount]; int dp = 0, unknownProj = 0;
		for (int t = 0; t < p.Length; t++)
		{
			ModProjectile m = ProjectileLoader.GetProjectile(t);
			if (m == null) continue;
			if (projNames.Contains(m.GetType().FullName)) { p[t] = true; dp++; }
			else if (m.Mod == null || !auditedMods.Contains(m.Mod.Name))
			{
				p[t] = true; dp++; unknownProj++;
				unknownMods.Add(m.Mod != null ? m.Mod.Name : "<null>");
			}
		}
		var n = new bool[NPCLoader.NPCCount]; int dn = 0, unknownNpc = 0;
		for (int t = 0; t < n.Length; t++)
		{
			ModNPC m = NPCLoader.GetNPC(t);
			if (m == null) continue;
			if (npcNames.Contains(m.GetType().FullName)) { n[t] = true; dn++; }
			else if (m.Mod == null || !auditedMods.Contains(m.Mod.Name))
			{
				n[t] = true; dn++; unknownNpc++;
				unknownMods.Add(m.Mod != null ? m.Mod.Name : "<null>");
			}
		}
		if (unknownMods.Count > 0)
		{
			Logging.PublicLogger.Info("DINGDONG_CORE_UNAUDITED_MODS_SEQUENTIAL|count=" + unknownMods.Count + "|projTypes=" + unknownProj + "|npcTypes=" + unknownNpc + "|mods=" + string.Join(",", unknownMods));
		}
		// GlobalNPC hooks run for types of OTHER mods too. Spirit's persistence
		// dictionary is shared by its registered types; no two of these updates
		// may run on different islands. The list is filled at SetStaticDefaults.
		if (ModLoader.TryGetMod("SpiritReforged", out Mod spirit))
		{
			bool compatible = false; int protectedTypes = 0;
			try
			{
				var type = spirit.Code.GetType("SpiritReforged.Common.NPCCommon.PersistentNPCSystem", false);
				var field = type?.GetField("PersistentTypes", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
				if (field?.GetValue(null) is HashSet<int> types && types.Count > 0)
				{
					compatible = true;
					foreach (int id in types)
					{
						if (id < 0 || id >= n.Length) { compatible = false; break; }
						if (!n[id]) { n[id] = true; dn++; }
						protectedTypes++;
					}
				}
			}
			catch (Exception) { compatible = false; }
			if (!compatible) { for (int id = 0; id < n.Length; id++) n[id] = true; dn = n.Length; }
			Logging.PublicLogger.Info("DINGDONG_CORE_NPC_COMPAT|mod=SpiritReforged|policy=" + (compatible ? "persistent-types-serial" : "all-types-serial") + "|protectedTypes=" + protectedTypes + "|lane=simulation-sequential");
		}
		dirtyProj = p; dirtyNpc = n;
		Logging.PublicLogger.Info("DINGDONG_CORE|phases|projectiles=" + ProjectilesOn + "|npcs=" + NpcsOn + "|gores=" + GoresOn + "|dirtyProjectileTypes=" + dp + "|dirtyNpcTypes=" + dn);
	}

	// ---- islands ------------------------------------------------------------------------------------------------
	// union-find over the entities of the phase (and, for projectiles, the creatures they can hit)
	private static readonly int[] parent = new int[MaxProj + MaxNpc + 2];
	private static readonly int[] islandOf = new int[MaxProj + MaxNpc + 2];
	private static readonly int[] islandStart = new int[Math.Max(MaxProj, MaxNpc) + 2];
	private static readonly int[] islandItems = new int[Math.Max(MaxProj, MaxNpc) + 1];
	private static readonly int[] islandFill = new int[MaxProj + MaxNpc + 2];
	[ThreadStatic] private static bool inIsland; // this thread is running an island of a parallel job
	public static bool InIsland => inIsland;
	public static void SetIsland(bool value) => inIsland = value;   // a conveyor thread counts as island code

	// A failure inside an island switches off the phase it happened in, not the whole parallel mode.
	private static volatile bool projOff, npcOff;
	// Bench (decision benchmark, 12.11): the phases can be switched off and on again while the game runs, so that one
	// run compares both ways on the same scene. Off = the ordinary loop does the work, exactly as after a rollback.
	public static volatile bool BenchProjOff, BenchNpcOff;
	private static volatile bool benchMode;   // segments are driven from outside: no statistics line every 600 ticks
	private static int phaseOffs;
	private static void PhaseOff(ref bool flag, string phase, string what, Exception error)
	{
		if (flag) return;
		flag = true; System.Threading.Interlocked.Increment(ref phaseOffs);
		try { Logging.PublicLogger.Warn("DINGDONG_CORE_ROLLBACK|phase=" + phase + "|this phase runs sequentially on the world-tick thread until the end of the session|" + what + "|" + (error == null ? "" : error.ToString().Replace('\r', ' ').Replace('\n', ' '))); }
		catch (Exception) { }
	}

	// Where the time of the whole tick goes on the main thread (rule r6.marks): a mark in front of and behind every
	// SystemLoader hook of Main.DoUpdateInWorld, one at the start of Main.DoUpdate and one at the start of
	// Main.DoDraw. The time after a mark belongs to that mark's part until the next mark. One timestamp per mark,
	// main thread only.
	private static readonly string[] partNames =
	{
		"hook.PreUpdatePlayers", "players", "hook.PostUpdatePlayers", "gap.playersToCreatures",
		"hook.PreUpdateNPCs", "creatures", "hook.PostUpdateNPCs", "gap.creaturesToGores",
		"hook.PreUpdateGores", "gores", "hook.PostUpdateGores", "gap.goresToProjectiles",
		"hook.PreUpdateProjectiles", "projectiles", "hook.PostUpdateProjectiles", "gap.projectilesToItems",
		"hook.PreUpdateItems", "items", "hook.PostUpdateItems", "gap.itemsToDusts",
		"hook.PreUpdateDusts", "dusts", "hook.PostUpdateDusts", "gap.dustsToTime",
		"hook.PreUpdateTime", "time", "hook.PostUpdateTime", "worldInvasionNet",
		"hook.PostUpdateEverything", "updateEnd", "updateStart", "drawAndWait", "presentAndWait",
	};
	private const int PartDraw = 31, PartAfterDraw = 32, PartCount = 33;
	private static readonly long[] parts = new long[PartCount];
	private static readonly double[] partMs = new double[PartCount];   // the last window, ms per tick
	private static bool drawEndSeen;
	private static double lastUpdateMs;
	private static int partNow = 31; private static long partLast, flushTime;
	private static int simPartNow = 30; private static long simPartLast;   // the same pair for the simulation thread (stage S)
	public static void Mark(int id)
	{
		if (id == 3) CoreConveyors.StartTick();          // the players are done: the conveyors of this tick start
		long now = System.Diagnostics.Stopwatch.GetTimestamp();
		if (CoreSim.OnSimTick)
		{
			if (simPartLast != 0) parts[simPartNow] += now - simPartLast;
			simPartNow = (uint)id < PartCount ? id : 30; simPartLast = now;
			CoreSim.Passed(id);
			return;
		}
		if (partLast != 0) parts[partNow] += now - partLast;
		partNow = (uint)id < PartCount ? id : PartDraw; partLast = now;
		markSamples++; if (CoreTopology.OnSlowNow()) markOnSlow++;
	}
	private static long markSamples, markOnSlow;
	public static void MarkUpdate() { CoreSim.StampUpdate(); Mark(30); }
	private static long windowFrames;   // frames drawn in the statistics window
	public static void MarkDraw() { windowFrames++; Mark(PartDraw); CoreSim.GatePlayers(); }
	// stage S: the tick starts and ends on the simulation thread
	public static void SimTickStart() { simPartNow = 30; simPartLast = System.Diagnostics.Stopwatch.GetTimestamp(); }
	public static void SimTickEnd()
	{
		if (simPartLast != 0) parts[simPartNow] += System.Diagnostics.Stopwatch.GetTimestamp() - simPartLast;
		simPartLast = 0;
	}
	// stage S, main thread, the simulation thread stands: what the finished tick left for this moment
	public static void SyncPoint() => FlushLightsNow();
	// behind the game's own draw (rule r6.mark.afterdraw): what follows until the next update is the frame's way to the
	// screen (Present) and the wait for the next tick - not the game's drawing code
	// (stage S: a frame that never reached the interface - full-screen map, loading screens - still ends with the tick joined)
	public static void MarkDrawEnd() { CoreSim.GateTick(); CoreSim.StampDrawEnd(); drawEndSeen = true; Mark(PartAfterDraw); }
	public static void MarkInterfaceEnd() => CoreSim.StampInterfaceEnd();   // behind the game's DrawInterface call (rule r6.mark.afterinterface)
	public static void MarkDoDrawEnd() => CoreSim.FinishFrame();            // behind the game's DoDraw call in Draw_Inner (rule r6.mark.afterdodraw)
	public static bool InterfaceGuard(Main main, GameTime gameTime) => CoreSim.InterfaceGuard(main, gameTime);

	private static string Parts(long windowTicks)
	{
		var text = new System.Text.StringBuilder();
		double update = 0;
		for (int k = 0; k < PartCount; k++)
		{
			partMs[k] = parts[k] * 1000.0 / System.Diagnostics.Stopwatch.Frequency / windowTicks; parts[k] = 0;
			if (k != PartDraw && k != PartAfterDraw) update += partMs[k];
		}
		var order = new int[PartCount]; var key = new double[PartCount];
		for (int k = 0; k < PartCount; k++) { order[k] = k; key[k] = -partMs[k]; }
		Array.Sort(key, order);
		foreach (int k in order)
			if (partMs[k] >= 0.02) text.Append(text.Length > 0 ? ";" : "").Append(k == PartDraw && drawEndSeen ? "draw" : partNames[k]).Append(':').Append(partMs[k].ToString("F2"));
		lastUpdateMs = update;
		return "|updateMs=" + update.ToString("F2") + "|tickParts=" + text;
	}

	// Where the time of a phase goes (timer ticks, summed since the last statistics line):
	//   build = choosing the entities and forming the islands, job = the parallel part (wall clock),
	//   tail = main-thread entities and the entities created during the phase, busy = time spent inside islands
	//   summed over all threads. busy much larger than the ordinary loop's time means the entities slow each other
	//   down; busy small and job long means the threads wait for work or for one large island.
	private static long projBuild, projJob, projTail, npcBuild, npcJob, npcTail, statTicksProj, statTicksNpc;
	private static int windowBiggest, windowBigTicks;
	private static long projLongest;   // time of the largest projectile island of every tick, summed over the window
	private static readonly long[] busy = new long[3 * (Environment.ProcessorCount + 2) * 8];
	private static long workerBusy;   // island time of the worker threads alone (not the main thread) in the last window
	private static long Busy(int kind)
	{
		long sum = 0;
		for (int t = 0; t < Environment.ProcessorCount + 2; t++)
		{
			int k = (kind * (Environment.ProcessorCount + 2) + t) * 8;
			sum += busy[k]; if (t > 0) workerBusy += busy[k]; busy[k] = 0;
		}
		return sum;
	}
	private static double Ms(long timerTicks, long gameTicks) => gameTicks <= 0 ? 0 : timerTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / gameTicks;

	// Lock entries made by island code, per phase (1 = projectiles, 2 = creatures); one counter per thread, far apart.
	private static volatile int phaseKind;
	private static readonly long[] lockTakes = new long[3 * (Environment.ProcessorCount + 2) * 8];
	// time island code waited for a lock that somebody else held, per phase and thread
	private static readonly long[] lockWait = new long[3 * (Environment.ProcessorCount + 2) * 8];
	private static readonly long[] lockWaits = new long[3 * (Environment.ProcessorCount + 2) * 8];
	public static void AddLockWait(long timerTicks)
	{
		int k = (phaseKind * (Environment.ProcessorCount + 2) + CoreScheduler.Slot) * 8;
		lockWait[k] += timerTicks; lockWaits[k]++;
	}
	private static long Take(long[] a, int kind)
	{
		long sum = 0;
		for (int t = 0; t < Environment.ProcessorCount + 2; t++) { int k = (kind * (Environment.ProcessorCount + 2) + t) * 8; sum += a[k]; a[k] = 0; }
		return sum;
	}
	public static void CountLock() => lockTakes[(phaseKind * (Environment.ProcessorCount + 2) + CoreScheduler.Slot) * 8]++;
	private static long Locks(int kind)
	{
		long sum = 0;
		for (int t = 0; t < Environment.ProcessorCount + 2; t++) sum += lockTakes[(kind * (Environment.ProcessorCount + 2) + t) * 8];
		return sum;
	}

	// Creature slots during the creature phase: a slot whose creature is still being updated is not handed out
	// (neither as free nor as "may be replaced").
	private static volatile bool npcPhase;
	private static readonly bool[] npcWas = new bool[MaxNpc + 1], npcDone = new bool[MaxNpc + 1];
	public static bool NpcSlotFree(int i)
	{
		if (!npcPhase || i < 0 || i >= MaxNpc || !npcWas[i] || npcDone[i]) return true;
		slotsRefused++;
		return false;
	}

	// NPC.CheckActive adds every creature's weight to Player.nearbyActiveNPCs of the players it is near (the spawn
	// limit reads it). Inside an island the amounts are collected per thread and added by the main thread afterwards,
	// so nothing is lost and no lock is needed.
	private static readonly float[][] nearby = new float[Environment.ProcessorCount + 2][];
	public static void AddNearbyNpcs(Player player, float amount)
	{
		if (!inIsland) { player.nearbyActiveNPCs += amount; return; }
		float[] mine = nearby[CoreScheduler.Slot];
		if (mine == null) nearby[CoreScheduler.Slot] = mine = new float[Main.maxPlayers + 1];
		mine[player.whoAmI] += amount;
	}

	private static void FlushNearby()
	{
		for (int t = 0; t < nearby.Length; t++)
		{
			float[] a = nearby[t];
			if (a == null) continue;
			for (int k = 0; k < a.Length; k++) if (a[k] != 0f) { Main.player[k].nearbyActiveNPCs += a[k]; a[k] = 0f; }
		}
	}

	// Creature state sent to the clients (message 23) from inside a creature island is sent by the main thread after
	// the islands: the send buffers are shared, and the message carries the creature's state at the time of sending.
	private sealed class SendList { public int Count; public int[] Remote = new int[128], Ignore = new int[128], Number = new int[128]; }
	private static readonly SendList[] sends = new SendList[Environment.ProcessorCount + 2];
	private static long sendsDeferred;
	public static bool DeferSend(int msgType, int remoteClient, int ignoreClient, Terraria.Localization.NetworkText text, int number, float number2, float number3, float number4, int number5, int number6, int number7)
	{
		if (!inIsland || msgType != 23 || phaseKind != 2 || text != null || CoreConveyors.OnConveyor) return false;
		SendList l = sends[CoreScheduler.Slot];
		if (l == null) sends[CoreScheduler.Slot] = l = new SendList();
		int n = l.Count;
		if (n == l.Number.Length) { Array.Resize(ref l.Remote, n * 2); Array.Resize(ref l.Ignore, n * 2); Array.Resize(ref l.Number, n * 2); }
		l.Remote[n] = remoteClient; l.Ignore[n] = ignoreClient; l.Number[n] = number; l.Count = n + 1;
		return true;
	}

	private static void FlushSends()
	{
		for (int t = 0; t < sends.Length; t++)
		{
			SendList l = sends[t];
			if (l == null || l.Count == 0) continue;
			for (int k = 0; k < l.Count; k++) NetMessage.SendData(23, l.Remote[k], l.Ignore[k], null, l.Number[k]);
			sendsDeferred += l.Count; l.Count = 0;
		}
	}

	// Projectile slots during the parallel phase. A projectile that dies inside its own update still runs the rest
	// of that update (mod hooks after the AI). In the ordinary loop nothing can take its slot meanwhile; in the
	// parallel phase another thread could, and the dying projectile would find a stranger's data under its hands
	// (runs stress-r5, stress-r5s: IndexOutOfRange in mod hooks). So a slot that held a projectile when the phase
	// began can be reused only after that projectile's update has returned.
	private static volatile bool projPhase;
	private static readonly bool[] projWas = new bool[MaxProj + 1], projDone = new bool[MaxProj + 1];
	private static long slotsRefused, noVictim;

	public static bool ProjectileSlotFree(int i)
	{
		if (!projPhase || !projWas[i] || projDone[i]) return true;
		slotsRefused++;
		return false;
	}

	// "All slots are taken": the ordinary game overwrites the projectile with the least time left. During the
	// phase only a projectile whose update has finished may be overwritten; if there is none, the new projectile
	// goes to the spare slot at the end of the array, which the game never updates or draws (as it does itself
	// when nothing may be overwritten).
	public static int FindOldestProjectile()
	{
		if (!projPhase) return Projectile.FindOldestProjectile();
		int result = MaxProj, least = 9999999;
		for (int i = 0; i < MaxProj; i++)
		{
			Projectile p = Main.projectile[i];
			if (projWas[i] && projDone[i] && !p.netImportant && p.timeLeft < least) { result = i; least = p.timeLeft; }
		}
		if (result == MaxProj) noVictim++;
		return result;
	}

	// Dust inside an island: thread number t of T uses the slots t, t + T, t + 2T, ... so no two threads ever look
	// at the same slot and the creation needs no lock. Outside islands the whole array is scanned, as always.
	public static int DustFirst() => inIsland ? CoreScheduler.Slot : 0;
	public static int DustStep() => inIsland ? CoreScheduler.Workers + 1 + CoreConveyors.Count : 1;   // stripes: tick thread, workers, conveyors

	// Light inside an island is written down and added by the main thread when the islands are done: the light map
	// has one writer. On a dedicated server there is no light at all.
	private sealed class LightList { public int Count; public int[] X = new int[256], Y = new int[256]; public float[] R = new float[256], G = new float[256], B = new float[256]; }
	private static readonly LightList[] lights = new LightList[Environment.ProcessorCount + 2];
	private static long lightsDeferred;

	public static bool DeferLight(int i, int j, float r, float g, float b)
	{
		// stage S: the whole tick writes its light down; the main thread adds it at the sync point, so a frame gets the
		// light of one complete tick and the light engine has one writer while the frame is drawn
		if (!inIsland && !CoreSim.OnSimTick) return false;
		if (Main.dedServ) return true;
		int t = CoreScheduler.Slot;
		LightList l = lights[t];
		if (l == null) lights[t] = l = new LightList();
		int n = l.Count;
		if (n == l.X.Length)
		{
			Array.Resize(ref l.X, n * 2); Array.Resize(ref l.Y, n * 2); Array.Resize(ref l.R, n * 2); Array.Resize(ref l.G, n * 2); Array.Resize(ref l.B, n * 2);
		}
		l.X[n] = i; l.Y[n] = j; l.R[n] = r; l.G[n] = g; l.B[n] = b; l.Count = n + 1;
		return true;
	}

	private static void FlushLights() { if (!CoreSim.OnSimTick) FlushLightsNow(); }
	public static void FlushConveyorLights() => FlushLights();

	private static void FlushLightsNow()
	{
		for (int t = 0; t < lights.Length; t++)
		{
			LightList l = lights[t];
			if (l == null || l.Count == 0) continue;
			// a conveyor that is still working is still writing its list; it is flushed when the conveyor has been joined
			if (t > CoreScheduler.Workers && t <= CoreScheduler.Workers + CoreConveyors.Count && CoreConveyors.Busy(t - CoreScheduler.Workers - 1)) continue;
			for (int k = 0; k < l.Count; k++) Lighting.AddLight(l.X[k], l.Y[k], l.R[k], l.G[k], l.B[k]);
			lightsDeferred += l.Count; l.Count = 0;
		}
	}
	private static readonly int[] par = new int[Math.Max(MaxProj, MaxNpc) + 1], seq = new int[Math.Max(MaxProj, MaxNpc) + 1];
	private static readonly bool[] wasActive = new bool[MaxNpc + 1], mainLane = new bool[MaxNpc + 1];
	private static readonly Dictionary<long, int> cellHead = new Dictionary<long, int>();
	private static readonly int[] cellNext = new int[Math.Max(8192, (MaxNpc + 8) * 40)], cellNode = new int[Math.Max(8192, (MaxNpc + 8) * 40)];
	private static int cellEntries, islandCount;

	private static int Find(int x)
	{
		while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
		return x;
	}

	private static void Union(int a, int b)
	{
		a = Find(a); b = Find(b);
		if (a != b) parent[b] = a;
	}

	private static long Cell(int cx, int cy) => ((long)cx << 32) ^ (uint)cy;

	// registers a rectangle in the grid; returns false when it covers too many cells
	private static bool AddToGrid(int node, float x, float y, float w, float h)
	{
		int x0 = (int)x >> CellShift, x1 = (int)(x + w) >> CellShift, y0 = (int)y >> CellShift, y1 = (int)(y + h) >> CellShift;
		if ((x1 - x0 + 1) * (y1 - y0 + 1) > 36 || cellEntries + 36 >= cellNext.Length) return false;
		for (int cx = x0; cx <= x1; cx++)
			for (int cy = y0; cy <= y1; cy++)
			{
				long key = Cell(cx, cy);
				cellNode[cellEntries] = node;
				cellNext[cellEntries] = cellHead.TryGetValue(key, out int head) ? head : -1;
				cellHead[key] = cellEntries++;
			}
		return true;
	}

	// groups nodes 0..n-1 by their union-find root into islandItems / islandStart (islands in order of first member)
	private static void CollectIslands(int n, int[] slots)
	{
		islandCount = 0;
		for (int k = 0; k < n; k++)
		{
			int root = Find(k);
			if (islandFill[root] == 0) islandOf[root] = islandCount++;
			islandFill[root]++;
		}
		// sizes -> starts (in discovery order), then place
		for (int i = 0; i <= islandCount; i++) islandStart[i] = 0;
		for (int k = 0; k < n; k++) islandStart[islandOf[Find(k)] + 1]++;
		for (int i = 0; i < islandCount; i++) islandStart[i + 1] += islandStart[i];
		for (int k = 0; k < n; k++) { int root = Find(k); islandFill[root] = 0; }
		for (int i = 0; i < islandCount; i++) islandFill[i] = islandStart[i];
		for (int k = 0; k < n; k++) islandItems[islandFill[islandOf[Find(k)]]++] = slots[k]; // k ascends, so slots stay in slot order
		for (int i = 0; i < islandCount; i++) islandFill[i] = 0;
	}

	// ---- projectiles (R5) ---------------------------------------------------------------------------------------
	public static void RunProjectiles()
	{
		projectilesHandled = false;
		if (++ticks % 600 == 0 && !benchMode) Stats();
		if (!ProjectilesOn || projOff || BenchProjOff || !CoreScheduler.Active) return;
		EnsureTypeTables();
		long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
		int n = 0, seqN = 0;
		for (int i = 0; i < MaxProj; i++)
		{
			Projectile p = Main.projectile[i];
			projWas[i] = p.active; projDone[i] = false;
			if (!p.active) continue;
			// minions, sentries and pets keep counters and flags on their owner (slots used, pet flags): main thread
			if (p.type < 0 || p.type >= dirtyProj.Length || dirtyProj[p.type] || p.minion || p.sentry || p.minionSlots > 0f || Main.projPet[p.type]) seq[seqN++] = i; else par[n++] = i;
		}
		if (n < MinParallel) return;

		// creatures into the grid, then every projectile joins the creatures its swept box touches
		cellHead.Clear(); cellEntries = 0;
		int big = n + MaxNpc; // node for everything too large to place: one island
		for (int k = 0; k <= big; k++) parent[k] = k;
		for (int j = 0; j < MaxNpc; j++)
		{
			NPC c = Main.npc[j];
			if (!c.active) continue;
			float m = 24f + Math.Abs(c.velocity.X) + Math.Abs(c.velocity.Y);
			if (!AddToGrid(n + j, c.position.X - m, c.position.Y - m, c.width + 2 * m, c.height + 2 * m)) Union(big, n + j);
		}
		for (int k = 0; k < n; k++)
		{
			Projectile p = Main.projectile[par[k]];
			float m = 24f + (Math.Abs(p.velocity.X) + Math.Abs(p.velocity.Y)) * (1 + Math.Max(0, p.extraUpdates));
			float x = p.position.X - m, y = p.position.Y - m, w = p.width + 2 * m, h = p.height + 2 * m;
			int x0 = (int)x >> CellShift, x1 = (int)(x + w) >> CellShift, y0 = (int)y >> CellShift, y1 = (int)(y + h) >> CellShift;
			if ((x1 - x0 + 1) * (y1 - y0 + 1) > 36) { Union(big, k); continue; }
			for (int cx = x0; cx <= x1; cx++)
				for (int cy = y0; cy <= y1; cy++)
				{
					if (!cellHead.TryGetValue(Cell(cx, cy), out int e)) continue;
					for (; e >= 0; e = cellNext[e])
					{
						NPC c = Main.npc[cellNode[e] - n];
						float cm = 24f + Math.Abs(c.velocity.X) + Math.Abs(c.velocity.Y);
						if (x < c.position.X + c.width + cm && x + w > c.position.X - cm && y < c.position.Y + c.height + cm && y + h > c.position.Y - cm) Union(cellNode[e], k);
					}
				}
		}
		CollectIslands(n, par);
		int biggest = 0;
		for (int i = 0; i < islandCount; i++) biggest = Math.Max(biggest, islandStart[i + 1] - islandStart[i]);
		// A large island is one long piece of work for one thread. Started last, it is what everybody waits for;
		// so the islands of 8 and more go first, largest first, one per thread, and the small ones fill the gaps.
		int solo = 0;
		for (int i = 0; i < islandCount; i++) if (islandStart[i + 1] - islandStart[i] >= 8) { orderKey[solo] = -(islandStart[i + 1] - islandStart[i]); order[solo++] = i; }
		if (solo > 1) Array.Sort(orderKey, order, 0, solo);
		for (int i = 0, k = solo; i < islandCount; i++) if (islandStart[i + 1] - islandStart[i] < 8) order[k++] = i;

		// most islands are one projectile: hand them out in batches, not one by one
		if (biggest > windowBiggest) windowBiggest = biggest;
		if (biggest >= 64) windowBigTicks++;
		long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
		projPhase = true; phaseKind = 1;
		try { CoreScheduler.For(islandCount, Math.Max(1, Math.Min(32, (islandCount - solo) / ((CoreScheduler.ActiveWorkers + 1) * 6))), solo, projIslandItem, "projectiles"); }
		finally { projPhase = false; phaseKind = 0; }
		long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
		FlushLights();
		flushTime += System.Diagnostics.Stopwatch.GetTimestamp() - t2;

		// main thread: dirty types in slot order, then whatever was created during this phase
		for (int k = 0; k < seqN; k++) ProjectileItem(seq[k]);
		for (int i = 0; i < MaxProj; i++) if (!projWas[i] && Main.projectile[i].active) ProjectileItem(i);
		Main.ProjectileUpdateLoopIndex = -1;
		projBuild += t1 - t0; projJob += t2 - t1; projTail += System.Diagnostics.Stopwatch.GetTimestamp() - t2; statTicksProj++;
		projTicks++; projParallel += n; projSequential += seqN; projIslands += islandCount; if (biggest > projBiggest) projBiggest = biggest;
		projectilesHandled = true;
	}

	private static readonly int[] order = new int[Math.Max(MaxProj, MaxNpc) + 2], orderKey = new int[Math.Max(MaxProj, MaxNpc) + 2];

	private static void ProjIslandItem(int position)
	{
		int island = order[position];
		inIsland = true;
		long b0 = System.Diagnostics.Stopwatch.GetTimestamp();
		try { for (int k = islandStart[island]; k < islandStart[island + 1]; k++) { int i = islandItems[k]; try { ProjectileItem(i); } finally { projDone[i] = true; } } }
		finally
		{
			inIsland = false; Main.ProjectileUpdateLoopIndex = -1;
			long took = System.Diagnostics.Stopwatch.GetTimestamp() - b0;
			busy[((Environment.ProcessorCount + 2) + CoreScheduler.Slot) * 8] += took;
			if (position == 0) projLongest += took;   // the largest island of the tick (the order is largest first): the parallel part cannot be shorter than this
		}
	}

	private static void ProjectileItem(int i)
	{
		Main.ProjectileUpdateLoopIndex = i;
		if (Main.ignoreErrors)
		{
			try { Main.projectile[i].Update(i); }
			catch (Exception e)
			{
				// in the ordinary loop a failing projectile is replaced by an empty one; inside a parallel island the
				// failure may come from the parallel mode itself, so that mode ends here for the rest of the session
				if (inIsland) PhaseOff(ref projOff, "projectiles", "projectile slot " + i + " type " + Main.projectile[i].type, e);
				Main.projectile[i] = new Projectile();
			}
		}
		else Main.projectile[i].Update(i);
	}

	public static void ProjectileUpdate(Projectile projectile, int i) { if (!projectilesHandled) projectile.Update(i); }

	// ---- creatures (R5) -----------------------------------------------------------------------------------------
	public static void RunNpcs()
	{
		npcsHandled = false;
		if (!NpcsOn || npcOff || BenchNpcOff || !CoreScheduler.Active) return;
		EnsureTypeTables();
		long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
		int n = 0, seqN = 0;
		for (int i = 0; i < MaxNpc; i++)
		{
			NPC c = Main.npc[i];
			npcWas[i] = c.active; npcDone[i] = false;
			// main thread: town creatures, bosses, types the census marks dirty, and the AI styles whose ordinary code
			// keeps shared state or works through its neighbours (7 town, 6 and 37 worms, 107 and 109 Old One's Army)
			mainLane[i] = c.active && (c.townNPC || c.boss || c.type < 0 || c.type >= dirtyNpc.Length || dirtyNpc[c.type]
				|| c.aiStyle == 7 || c.aiStyle == 6 || c.aiStyle == 37 || c.aiStyle == 107 || c.aiStyle == 109);
		}
		for (int i = 0; i < MaxNpc; i++)
		{
			NPC c = Main.npc[i];
			if (!c.active) continue;
			// a part follows its owner: if the owner stays on the main thread, so does the part, in slot order
			if (mainLane[i] || c.realLife >= 0 && c.realLife < MaxNpc && c.realLife != i && mainLane[c.realLife]) seq[seqN++] = i; else par[n++] = i;
		}
		if (n < MinParallel) return;

		// One creature = one island: a creature's update changes the creature itself; what it does to the rest of the
		// world (spawning, hits, tiles, drops) goes through the locked entry points, and reading its neighbours is
		// allowed. Only the parts of one creature (shared realLife) stay together, in slot order.
		for (int k = 0; k <= n; k++) parent[k] = k;
		for (int k = 0; k < n; k++) nodeOf[par[k]] = k;
		for (int k = 0; k < n; k++)
		{
			int owner = Main.npc[par[k]].realLife;
			if (owner >= 0 && owner < MaxNpc && owner != par[k] && npcWas[owner] && !mainLane[owner] && nodeOf[owner] >= 0) Union(nodeOf[owner], k);
		}
		CollectIslands(n, par);
		for (int k = 0; k < n; k++) nodeOf[par[k]] = -1;

		long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
		npcPhase = true; phaseKind = 2;
		try { CoreScheduler.For(islandCount, Math.Max(1, Math.Min(32, islandCount / ((CoreScheduler.ActiveWorkers + 1) * 6))), npcIslandItem, "creatures"); }
		finally { npcPhase = false; phaseKind = 0; }
		long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
		FlushLights(); FlushNearby(); FlushSends();
		flushTime += System.Diagnostics.Stopwatch.GetTimestamp() - t2;

		for (int k = 0; k < seqN; k++) NpcItem(seq[k]);
		for (int i = 0; i < MaxNpc; i++) if (!npcWas[i] && Main.npc[i].active) NpcItem(i);
		npcBuild += t1 - t0; npcJob += t2 - t1; npcTail += System.Diagnostics.Stopwatch.GetTimestamp() - t2; statTicksNpc++;
		npcTicks++; npcParallel += n; npcSequential += seqN; npcIslands += islandCount;
		npcsHandled = true;
	}

	private static readonly int[] nodeOf = NewFilled(MaxNpc + 1, -1);
	private static int[] NewFilled(int length, int value) { var a = new int[length]; for (int i = 0; i < length; i++) a[i] = value; return a; }

	private static void NpcIslandItem(int island)
	{
		inIsland = true;
		long b0 = System.Diagnostics.Stopwatch.GetTimestamp();
		try { for (int k = islandStart[island]; k < islandStart[island + 1]; k++) { int i = islandItems[k]; try { NpcItem(i); } finally { npcDone[i] = true; } } }
		finally { inIsland = false; busy[(2 * (Environment.ProcessorCount + 2) + CoreScheduler.Slot) * 8] += System.Diagnostics.Stopwatch.GetTimestamp() - b0; }
	}

	private static void NpcItem(int i)
	{
		if (Main.ignoreErrors)
		{
			try { Main.npc[i].UpdateNPC(i); }
			catch (Exception e)
			{
				if (CoreSessionSafety.IsCollectionCorruption(e)) CoreSessionSafety.Abort("npc-collection-corruption", e);
				if (inIsland) PhaseOff(ref npcOff, "creatures", "creature slot " + i + " type " + Main.npc[i].type, e);
				Main.npc[i] = new NPC();
			}
		}
		else Main.npc[i].UpdateNPC(i);
	}

	public static void NpcUpdate(NPC npc, int i) { if (!npcsHandled) npc.UpdateNPC(i); }

	// ---- items ------------------------------------------------------------------------------------------------------
	// One item = one island. An item's update moves the item and runs the mods' item hooks; what it does to the rest of
	// the world goes through the locked entry points. Three steps reach into other entities and are therefore taken out
	// of the islands and done afterwards by the tick's own thread, in slot order: merging with the same items nearby
	// (writes the other item) and the two "picked up by a monster" steps (write the creature).
	public static readonly bool ItemsOn = Flag("DINGDONG_CORE_ITEMS");
	public static volatile bool BenchItemsOff;
	private static volatile bool itemOff, itemPhase;
	private static bool itemsHandled;
	private static readonly int MaxItem = Main.maxItems;
	private static readonly int[] itemList = new int[MaxItem + 1];
	private static readonly bool[] itemWas = new bool[MaxItem + 1];
	private static readonly byte[] itemLater = new byte[MaxItem + 1];
	private static readonly Action<int> itemIslandItem = ItemIslandItem;
	private static long itemJob, itemTail, statTicksItem, itemTicks, itemParallel, itemLaterSteps;

	public static void RunItems()
	{
		itemsHandled = false;
		// conveyor: the items of this tick have been running on their own thread since the players' phase
		if (CoreConveyors.Launched(CoreConveyors.Items))
		{
			long c1 = System.Diagnostics.Stopwatch.GetTimestamp();
			try { CoreConveyors.Join(CoreConveyors.Items); }
			finally { itemPhase = false; }
			long c2 = System.Diagnostics.Stopwatch.GetTimestamp();
			FlushLights();
			ItemsTail(itemConveyorN);
			itemJob += c2 - c1; itemTail += System.Diagnostics.Stopwatch.GetTimestamp() - c2; statTicksItem++;
			itemTicks++; itemParallel += itemConveyorN;
			itemsHandled = true;
			return;
		}
		if (!ItemsOn || itemOff || BenchItemsOff || !CoreScheduler.Active) return;
		int n = 0;
		for (int i = 0; i < MaxItem; i++) { bool a = Main.item[i].active; itemWas[i] = a; itemLater[i] = 0; if (a) itemList[n++] = i; }
		if (n < MinParallel * 2) return;
		long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
		itemPhase = true;
		try { CoreScheduler.For(n, Math.Max(1, Math.Min(16, n / ((CoreScheduler.ActiveWorkers + 1) * 4))), itemIslandItem, "items"); }
		finally { itemPhase = false; }
		long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
		FlushLights();
		ItemsTail(n);
		itemJob += t2 - t1; itemTail += System.Diagnostics.Stopwatch.GetTimestamp() - t2; statTicksItem++;
		itemTicks++; itemParallel += n;
		itemsHandled = true;
	}

	// the steps taken out of the islands, then the items created during the phase - on the tick's own thread
	private static void ItemsTail(int n)
	{
		for (int k = 0; k < n; k++)
		{
			int i = itemList[k]; byte later = itemLater[i];
			if (later == 0) continue;
			Item item = Main.item[i];
			try
			{
				if ((later & 1) != 0 && item.active) { ItemMoney(item, i); itemLaterSteps++; }
				if ((later & 2) != 0 && item.active) { ItemSpecial(item, i); itemLaterSteps++; }
				if ((later & 4) != 0 && item.active) { ItemCombine(item, i); itemLaterSteps++; }
			}
			catch (Exception) { if (!Main.ignoreErrors) throw; Main.item[i] = new Item(); }
		}
		for (int i = 0; i < MaxItem; i++) if (!itemWas[i] && Main.item[i].active) ItemOne(i);
	}

	// conveyor 3: prepared by the tick's thread when the players are done, worked off by the conveyor thread
	private static int itemConveyorN;
	public static bool ItemConveyorPrepare()
	{
		if (itemOff) return false;
		int n = 0;
		for (int i = 0; i < MaxItem; i++) { bool a = Main.item[i].active; itemWas[i] = a; itemLater[i] = 0; if (a) itemList[n++] = i; }
		if (n < 8) return false;
		itemConveyorN = n; itemPhase = true;
		return true;
	}
	public static void ItemConveyorWork()
	{
		int n = itemConveyorN;
		for (int k = 0; k < n; k++) ItemOne(itemList[k]);
	}

	private static void ItemIslandItem(int k)
	{
		inIsland = true;
		long b0 = System.Diagnostics.Stopwatch.GetTimestamp();
		try { ItemOne(itemList[k]); }
		finally { inIsland = false; busy[CoreScheduler.Slot * 8] += System.Diagnostics.Stopwatch.GetTimestamp() - b0; }
	}

	private static void ItemOne(int i)
	{
		if (Main.ignoreErrors)
		{
			try { Main.item[i].UpdateItem(i); }
			catch (Exception e)
			{
				if (inIsland) PhaseOff(ref itemOff, "items", "item slot " + i + " type " + Main.item[i].type, e);
				Main.item[i] = new Item();
			}
		}
		else Main.item[i].UpdateItem(i);
	}

	public static void ItemUpdate(Item item, int i) { if (!itemsHandled) item.UpdateItem(i); }

	// guards at the start of the three steps (rules r5.guard.item.*): inside an item island the step is written down
	// and skipped; everywhere else it runs as always
	public static bool ItemMoneyGuard(Item item, int i) => ItemLater(i, 1);
	public static bool ItemSpecialGuard(Item item, int i) => ItemLater(i, 2);
	public static bool ItemCombineGuard(Item item, int i) => ItemLater(i, 4);
	private static bool ItemLater(int i, byte step)
	{
		if (!inIsland || !itemPhase || (uint)i >= (uint)MaxItem) return false;
		itemLater[i] |= step;
		return true;
	}

	[CoreLink("Terraria.Item::GetPickedUpByMonsters_Money/1")]
	private static void ItemMoney(Item item, int i) => throw new NotSupportedException();
	[CoreLink("Terraria.Item::GetPickedUpByMonsters_Special/1")]
	private static void ItemSpecial(Item item, int i) => throw new NotSupportedException();
	[CoreLink("Terraria.Item::CombineWithNearbyItems/1")]
	private static void ItemCombine(Item item, int i) => throw new NotSupportedException();

	// ---- log line every 600 ticks -------------------------------------------------------------------------------
	private static long lastStats, windowStartTicks;
	private static int[] sweep; private static int sweepAt = -1;

	// Writes the statistics line of the window that ends now, starts a new window and returns the same window in the
	// form the bench engine wants (serialMs=..;parallelWallMs=..;offMainShare=..;parts=..).
	private static string Stats()
	{
		long now = System.Diagnostics.Stopwatch.GetTimestamp();
		long wt = Math.Max(1, ticks - windowStartTicks); windowStartTicks = ticks;
		double tickWall = lastStats == 0 ? 0 : (now - lastStats) * 1000.0 / System.Diagnostics.Stopwatch.Frequency / wt;
		lastStats = now;
		string bench = "serialMs=-;parallelWallMs=-;offMainShare=-;parts=-";
		int working = CoreScheduler.ActiveWorkers + 1;
		long busyProj = Busy(1), busyNpc = Busy(2), busyItem = Busy(0);
		// The time of all threads during the parallel part, split three ways (ms per tick, summed over the threads):
		//   work = inside islands and not waiting; lock = inside islands, waiting for a lock somebody else holds;
		//   idle = not inside an island: a worker asleep on its semaphore because there is no island left for it, and
		//   the main thread waiting for the workers' last islands (that part alone is mainWaitMs; the main thread spins,
		//   the workers sleep - between phases no worker spins).
		long waitProj = Take(lockWait, 1), waitNpc = Take(lockWait, 2);
		string splitProj = Ms(busyProj - waitProj, statTicksProj).ToString("F2") + "/" + Ms(waitProj, statTicksProj).ToString("F2") + "/" + Ms(Math.Max(0, projJob * working - busyProj), statTicksProj).ToString("F2");
		string splitNpc = Ms(busyNpc - waitNpc, statTicksNpc).ToString("F2") + "/" + Ms(waitNpc, statTicksNpc).ToString("F2") + "/" + Ms(Math.Max(0, npcJob * working - busyNpc), statTicksNpc).ToString("F2");
		double mainWaitMs = System.Threading.Interlocked.Exchange(ref CoreScheduler.MainWait, 0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency / wt;
		string partsText = Parts(wt);
		double toMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency / wt;
		// two separate times (stage S): the world tick itself by the clock, on whichever thread it ran, and the frame of
		// the main thread by the clock (window time / frames drawn)
		double worldTickMs = System.Threading.Interlocked.Exchange(ref CoreSim.TickTime, 0) * toMs;
		long frames = windowFrames; windowFrames = 0;
		// stage S: the standing time of the simulation thread, per tick that was measured
		string stopText = "";
		try
		{
			long n = System.Threading.Interlocked.Exchange(ref CoreSim.StopTicks, 0);
			double k = n > 0 ? 1000.0 / System.Diagnostics.Stopwatch.Frequency / n : 0;
			var c = System.Globalization.CultureInfo.InvariantCulture;
			double sw = System.Threading.Interlocked.Exchange(ref CoreSim.StopWorld, 0) * k, sh = System.Threading.Interlocked.Exchange(ref CoreSim.StopHook, 0) * k,
				si = System.Threading.Interlocked.Exchange(ref CoreSim.StopInterface, 0) * k, sd = System.Threading.Interlocked.Exchange(ref CoreSim.StopDrawTail, 0) * k,
				sp = System.Threading.Interlocked.Exchange(ref CoreSim.StopPresent, 0) * k, sf = System.Threading.Interlocked.Exchange(ref CoreSim.StopFront, 0) * k;
			if (n > 0) stopText = "/stop:" + (sw + sh + si + sd + sp + sf).ToString("F2", c) + "/stopWorld:" + sw.ToString("F2", c) + "/stopHook:" + sh.ToString("F2", c)
				+ "/stopInterface:" + si.ToString("F2", c) + "/stopDrawTail:" + sd.ToString("F2", c) + "/stopPresent:" + sp.ToString("F2", c) + "/stopFront:" + sf.ToString("F2", c);
		}
		catch (Exception) { }
		double frameMs = frames > 0 ? tickWall * wt / frames : 0;
		long simTicks = System.Threading.Interlocked.Exchange(ref CoreSim.Ticks, 0), simInline = System.Threading.Interlocked.Exchange(ref CoreSim.InlineTicks, 0);
		double gateMs = System.Threading.Interlocked.Exchange(ref CoreSim.GateWait, 0) * toMs, joinMs = System.Threading.Interlocked.Exchange(ref CoreSim.JoinWait, 0) * toMs,
			syncMs = System.Threading.Interlocked.Exchange(ref CoreSim.SyncTime, 0) * toMs;
		double parallelWall = (projJob + npcJob + itemJob) * 1000.0 / System.Diagnostics.Stopwatch.Frequency / wt;
		double idleProj = projJob <= 0 ? 0 : 1.0 - (double)busyProj / (projJob * (double)working), idleNpc = npcJob <= 0 ? 0 : 1.0 - (double)busyNpc / (npcJob * (double)working);
		try
		{
			Logging.PublicLogger.Info("DINGDONG_CORE_STATS|ticks=" + ticks + "|active=" + CoreScheduler.Active + "|workers=" + CoreScheduler.Workers
				+ "|jobs=" + CoreScheduler.ParallelJobs + "|items=" + CoreScheduler.ParallelItems + "|mainItems=" + CoreScheduler.MainItems
				+ "|projTicks=" + projTicks + "|projParallel=" + projParallel + "|projSequential=" + projSequential + "|projIslands=" + projIslands + "|projBiggestIsland=" + projBiggest
				+ "|npcTicks=" + npcTicks + "|npcParallel=" + npcParallel + "|npcSequential=" + npcSequential + "|npcIslands=" + npcIslands
				+ "|goreTicks=" + goreTicks + "|deferredSounds=" + CoreRuntime.DeferredSounds + "|deferredLights=" + lightsDeferred + "|slotsRefused=" + slotsRefused + "|noVictim=" + noVictim
				+ "|projMs=" + Ms(projBuild, statTicksProj).ToString("F2") + "/" + Ms(projJob, statTicksProj).ToString("F2") + "/" + Ms(projTail, statTicksProj).ToString("F2")
				+ "|projBusyMs=" + Ms(busyProj, statTicksProj).ToString("F2") + "|npcMs=" + Ms(npcBuild, statTicksNpc).ToString("F2") + "/" + Ms(npcJob, statTicksNpc).ToString("F2") + "/" + Ms(npcTail, statTicksNpc).ToString("F2")
				+ "|npcBusyMs=" + Ms(busyNpc, statTicksNpc).ToString("F2") + "|windowBiggestIsland=" + windowBiggest + "|ticksWithIsland64=" + windowBigTicks + "|threads=" + working
				+ "|tickWallMs=" + tickWall.ToString("F2") + "|projIdle=" + idleProj.ToString("F2") + "|npcIdle=" + idleNpc.ToString("F2") + "|tied=" + CoreScheduler.Tied
				+ "|windowTicks=" + wt + "|mainWaitMs=" + mainWaitMs.ToString("F2")
				+ "|itemMs=" + Ms(itemJob, statTicksItem).ToString("F2") + "/" + Ms(itemTail, statTicksItem).ToString("F2") + "|itemBusyMs=" + Ms(busyItem, statTicksItem).ToString("F2")
				+ "|itemTicks=" + itemTicks + "|itemParallel=" + itemParallel + "|itemLaterSteps=" + itemLaterSteps + "|itemOff=" + itemOff
				+ "|sim=" + (CoreSim.On ? "on" : CoreSim.Faulted ? "faulted" : "off") + "|simTicks=" + simTicks + "|simInline=" + simInline + "|simGateWaitMs=" + gateMs.ToString("F2")
				+ "|worldTickMs=" + worldTickMs.ToString("F2") + "|frameMs=" + frameMs.ToString("F2") + "|frames=" + frames + "|simJoinWaitMs=" + joinMs.ToString("F2") + "|simSyncMs=" + syncMs.ToString("F2") + "|simFaults=" + CoreSim.Faults + "|simBaseline=" + CoreSim.Baseline
				+ "|mainOnSlow=" + (markSamples > 0 ? (double)markOnSlow / markSamples : 0).ToString("F3") + "|" + CoreScheduler.ProcessPlan
				+ "|flushMs=" + (flushTime * 1000.0 / System.Diagnostics.Stopwatch.Frequency / wt).ToString("F2") + partsText
				+ "|projLargestIslandMs=" + Ms(projLongest, statTicksProj).ToString("F2") + "|projWorkLockIdleMs=" + splitProj + "|npcWorkLockIdleMs=" + splitNpc
				+ "|projLockWaitMs=" + Ms(waitProj, statTicksProj).ToString("F2") + "|projLockWaits=" + (statTicksProj > 0 ? (double)Take(lockWaits, 1) / statTicksProj : 0).ToString("F1")
				+ "|npcLockWaitMs=" + Ms(waitNpc, statTicksNpc).ToString("F2") + "|npcLockWaits=" + (statTicksNpc > 0 ? (double)Take(lockWaits, 2) / statTicksNpc : 0).ToString("F1")
				+ "|projOff=" + projOff + "|npcOff=" + npcOff + "|phaseOffs=" + phaseOffs + "|locksProj=" + Locks(1) + "|locksNpc=" + Locks(2) + "|deferredSends=" + sendsDeferred);
		}
		catch (Exception) { }
		// One line in plain words: how many threads worked in a tick and what share of the tick's work was done
		// outside the main thread (time of the worker threads inside islands against that time plus the main thread's
		// whole update).
		try
		{
			double workersMs = workerBusy * 1000.0 / System.Diagnostics.Stopwatch.Frequency / wt;
			double share = lastUpdateMs + workersMs <= 0 ? 0 : workersMs / (lastUpdateMs + workersMs);
			var inv = System.Globalization.CultureInfo.InvariantCulture;
			double hooks = 0, other = partMs[9] + partMs[21] + partMs[29];
			for (int k = 0; k <= 28; k += 2) hooks += partMs[k];
			for (int k = 3; k <= 23; k += 4) other += partMs[k];
			bench = "serialMs=" + Math.Max(0, lastUpdateMs - parallelWall).ToString("F2", inv) + ";parallelWallMs=" + parallelWall.ToString("F2", inv) + ";offMainShare=" + share.ToString("F2", inv)
				+ ";parts=proj:" + partMs[13].ToString("F2", inv) + "/npc:" + partMs[5].ToString("F2", inv) + "/player:" + partMs[1].ToString("F2", inv)
				+ "/world:" + (partMs[27] + partMs[25]).ToString("F2", inv) + "/items:" + partMs[17].ToString("F2", inv) + "/hooks:" + hooks.ToString("F2", inv)
				+ "/start:" + partMs[30].ToString("F2", inv) + "/other:" + other.ToString("F2", inv) + "/draw:" + partMs[PartDraw].ToString("F2", inv)
				+ "/afterDraw:" + partMs[PartAfterDraw].ToString("F2", inv) + "/lockWait:" + (Ms(waitProj, statTicksProj) + Ms(waitNpc, statTicksNpc)).ToString("F2", inv)
				+ "/mainWait:" + mainWaitMs.ToString("F2", inv) + "/largestIsland:" + Ms(projLongest, statTicksProj).ToString("F2", inv) + "/threads:" + working
				+ "/tickWall:" + tickWall.ToString("F2", inv) + "/ticks:" + wt + "/phaseOffs:" + phaseOffs + "/rolledBack:" + (CoreScheduler.RolledBack ? 1 : 0)
				+ "/simTicks:" + simTicks + "/simGateWait:" + gateMs.ToString("F2", inv) + "/simJoinWait:" + joinMs.ToString("F2", inv) + "/simFaults:" + CoreSim.Faults + "/pipeFrames:" + System.Threading.Interlocked.Exchange(ref CoreSim.PipeFrames, 0)
				+ "/pipeFallbacks:" + System.Threading.Interlocked.Exchange(ref CoreSim.PipeFallbacks, 0) + "/simHook:" + (System.Threading.Interlocked.Exchange(ref CoreSim.HookTime, 0) * toMs).ToString("F2", inv)
				+ "/worldTick:" + worldTickMs.ToString("F2", inv) + "/frame:" + frameMs.ToString("F2", inv) + "/frames:" + frames + stopText + CoreConveyors.Stats(wt);
			Logging.PublicLogger.Info("DINGDONG_CORE_OWNER|\u041f\u043e\u0442\u043e\u043a\u043e\u0432 \u0432 \u0442\u0438\u043a\u0435: " + working + " (\u0433\u043b\u0430\u0432\u043d\u044b\u0439 \u0438 " + (working - 1) + " \u0440\u0430\u0431\u043e\u0447\u0438\u0445)"
				+ "|\u0412\u043d\u0435 \u0433\u043b\u0430\u0432\u043d\u043e\u0433\u043e \u043f\u043e\u0442\u043e\u043a\u0430: " + (share * 100).ToString("F0") + " % \u0440\u0430\u0431\u043e\u0442\u044b \u0442\u0438\u043a\u0430"
				+ "|\u0413\u043b\u0430\u0432\u043d\u044b\u0439 \u043f\u043e\u0442\u043e\u043a: " + lastUpdateMs.ToString("F1") + " \u043c\u0441 \u043d\u0430 \u0442\u0438\u043a, \u0440\u0430\u0431\u043e\u0447\u0438\u0435: " + workersMs.ToString("F1") + " \u043c\u0441 \u043d\u0430 \u0442\u0438\u043a"
				+ "|threads=" + working + "|offMainShare=" + share.ToString("F2"));
		}
		catch (Exception) { }
		workerBusy = 0; markSamples = 0; markOnSlow = 0;
		projBuild = projJob = projTail = npcBuild = npcJob = npcTail = statTicksProj = statTicksNpc = 0; windowBiggest = 0; windowBigTicks = 0; flushTime = 0; projLongest = 0; itemJob = itemTail = statTicksItem = 0;
		// measurement: DINGDONG_CORE_SWEEP=a,b,c changes the number of working worker threads on every statistics line
		try
		{
			if (sweepAt < 0)
			{
				sweepAt = 0;
				string spec = Environment.GetEnvironmentVariable("DINGDONG_CORE_SWEEP");
				if (!string.IsNullOrEmpty(spec))
				{
					string[] parts = spec.Split(',');
					sweep = new int[parts.Length];
					for (int k = 0; k < parts.Length; k++) sweep[k] = int.Parse(parts[k].Trim());
				}
			}
			if (sweep != null && sweep.Length > 0) CoreScheduler.SetActive(sweep[sweepAt++ % sweep.Length]);
		}
		catch (Exception) { sweep = null; }
		return bench;
	}

	// ---- bench: segments driven by the test probe (see CoreBench) -------------------------------------------------
	public static void BenchReset() { benchMode = true; Stats(); cpuAtReset = ThreadCpu(); cpuWallAtReset = System.Diagnostics.Stopwatch.GetTimestamp(); }
	public static string BenchRead()
	{
		benchMode = true;
		string cpu = CpuReport();
		string faults = CoreSim.FaultSummary();
		if (faults.Length > 0) { try { Logging.PublicLogger.Info("DINGDONG_CORE_SIMFAULTS|" + faults); } catch (Exception) { } }
		return Stats() + cpu;
	}

	// Processor time of every thread of the process between ResetSegment and ReadSegment: how many threads were busy
	// more than half of the time, more than a fifth, and the sum in cores. The thread list is read through
	// reflection (its type lives in an assembly the core does not reference).
	private static Dictionary<int, long> cpuAtReset;
	private static long cpuWallAtReset;
	private static Dictionary<int, long> ThreadCpu()
	{
		var d = new Dictionary<int, long>();
		try
		{
			object process = System.Diagnostics.Process.GetCurrentProcess();
			object threads = process.GetType().GetProperty("Threads").GetValue(process);
			foreach (object t in (System.Collections.IEnumerable)threads)
			{
				try { d[(int)t.GetType().GetProperty("Id").GetValue(t)] = ((TimeSpan)t.GetType().GetProperty("TotalProcessorTime").GetValue(t)).Ticks; }
				catch (Exception) { }
			}
		}
		catch (Exception) { }
		return d;
	}
	private static string CpuReport()
	{
		try
		{
			if (cpuAtReset == null) return "";
			double wall = (System.Diagnostics.Stopwatch.GetTimestamp() - cpuWallAtReset) / (double)System.Diagnostics.Stopwatch.Frequency;
			if (wall <= 0.5) return "";
			int over50 = 0, over20 = 0; double sum = 0, top = 0;
			foreach (var kv in ThreadCpu())
			{
				cpuAtReset.TryGetValue(kv.Key, out long before);
				double share = (kv.Value - before) / 1e7 / wall;
				if (share <= 0) continue;
				sum += share; if (share > top) top = share;
				if (share > 0.5) over50++;
				if (share > 0.2) over20++;
			}
			var inv = System.Globalization.CultureInfo.InvariantCulture;
			return "/thr50:" + over50 + "/thr20:" + over20 + "/cpuCores:" + sum.ToString("F2", inv) + "/topThread:" + top.ToString("F2", inv);
		}
		catch (Exception) { return ""; }
	}
}
