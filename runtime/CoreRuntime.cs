using System;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using ReLogic.Utilities;
using Terraria;
using Terraria.Audio;

namespace DingDongCore;

// Marks a placeholder for a member of the core that this assembly cannot name at compile time (internal there).
// The tool replaces every call of the placeholder by the named core method when it merges this code into the core.
[AttributeUsage(AttributeTargets.Method)]
internal sealed class CoreLinkAttribute : Attribute
{
	public CoreLinkAttribute(string target) { }
}

// Support code merged into the rewritten core (stage R2).
public static class CoreRuntime
{
	// One lock for every "find a free slot and fill it" method (creatures, projectiles, items, dust, gore, texts).
	// One and not one per kind: these methods call mod hooks while they hold it, and hooks create entities of other
	// kinds, so separate locks could be taken in opposite orders by two threads.
	public static readonly object SpawnLock = new object();

	// Liquid lists (Main.liquid / Main.liquidBuffer with their counters). The same object as SpawnLock for now:
	// adding water can break tiles and drop items, creating an entity can touch liquids, so two objects could be
	// taken in opposite orders. They become separate again when world writes go through the journal (R4).
	public static readonly object LiquidLock = SpawnLock;

	// Entry points that change the world (tiles, walls, wires, doors, damage, kills, network send): stage R4.
	// The same object again: one lock for everything that changes shared game state, so no two of them can ever be
	// taken in opposite orders.
	public static readonly object WorldLock = SpawnLock;

	// Network diagnostics counters and the light map: leaf locks, nothing is called while they are held.
	public static readonly object NetDiagnosticsLock = new object();
	public static readonly object LightLock = new object();

	// Scratch buffers of the core that became per-thread (stage R5). The tool fills this method with one call per
	// core type; each call gives the calling thread its own fresh buffers.
	public static void InitThreadBuffers() { }

	private static bool mainThreadReady;

	// First thing in every Main.DoUpdate: the main thread gets its own buffers once, before any world tick.
	public static void EnsureMainThread()
	{
		// stage S: the front part of the update (input, interface, menus) never runs beside a world tick
		CoreSim.GateTick();
		if (mainThreadReady) return;
		mainThreadReady = true;
		InitThreadBuffers();
		CoreScheduler.PlaceProcess();
		// the thread everything else waits for goes first (DINGDONG_CORE_MAINPRIO=0 leaves the priority alone)
		if (Environment.GetEnvironmentVariable("DINGDONG_CORE_MAINPRIO") != "0")
		{
			try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch (Exception) { }
		}
	}

	// While the main thread waits for workers it serves what they queued for it (asset loads, deferred sound).
	// Only the game's main thread may do that: with stage S the tick's own thread waits for workers too, and the queue
	// holds work that must not run there (deferred sound would be deferred again, for ever).
	public static void PumpMainThread()
	{
		if (!Program.IsMainThread) return;
		ConsumeMainThreadActions();
		CoreSim.TransferAssets();   // a worker or the tick may wait for a texture that only this thread can finish loading
	}

	[CoreLink("Terraria.Main::ConsumeAllMainThreadActions/0")]
	private static void ConsumeMainThreadActions() => throw new NotSupportedException();

	// Taking one of the locks above. A worker thread may hold a lock while it waits for something only the main
	// thread can do (an asset that must be created there); if the main thread then simply blocked on the same lock,
	// both would wait forever. So the main thread, when it has to wait for a lock, keeps serving its queue.
	// ---- hits as their callers see them (12.11 23:25) -------------------------------------------------------------
	// A lock inside a method does not cover what a mod attached in front of that method: a detour runs before the
	// body. Run stress-own3fix-long: Fargo Souls keeps "the projectile being hit" in a static field, sets it in its
	// ModifyHitNPC and clears it in its detour of NPC.StrikeNPC; with the lock only inside StrikeNPC another island
	// cleared the field between two lines of the first one (NullReferenceException, the projectile phase went back to
	// one thread). So the callers take the lock: the rule r4.callsite sends every call of these three methods here,
	// and the mods' detours run inside the lock like the bodies do. The same object as everywhere, reentrant.
	// Switch: DINGDONG_CORE_HITLOCK=0 leaves the lock where it was (inside the bodies); bench question "h".
	public static volatile bool HitCallLock = Environment.GetEnvironmentVariable("DINGDONG_CORE_HITLOCK") != "0";
	public static readonly bool HitCallLockConfigured = HitCallLock;
	// The same for every other locked method that a mod of the pack detours (rule r4.callers; the wrappers are generated
	// by the tool and read this switch): DINGDONG_CORE_CALLERLOCKS=0, bench question "hc".
	public static volatile bool CallerLocks = Environment.GetEnvironmentVariable("DINGDONG_CORE_CALLERLOCKS") != "0";
	public static readonly bool CallerLocksConfigured = CallerLocks;

	public static int StrikeNpcLocked(NPC npc, NPC.HitInfo hit, bool fromNet, bool noPlayerInteraction)
	{
		if (!HitCallLock) return npc.StrikeNPC(hit, fromNet, noPlayerInteraction);
		bool taken = false;
		try { Enter(WorldLock, ref taken); return npc.StrikeNPC(hit, fromNet, noPlayerInteraction); }
		finally { if (taken) Monitor.Exit(WorldLock); }
	}

	public static void ModifyHitNpcWithProjLocked(Projectile projectile, NPC npc, ref NPC.HitModifiers modifiers)
	{
		if (!HitCallLock) { Terraria.ModLoader.CombinedHooks.ModifyHitNPCWithProj(projectile, npc, ref modifiers); return; }
		bool taken = false;
		try { Enter(WorldLock, ref taken); Terraria.ModLoader.CombinedHooks.ModifyHitNPCWithProj(projectile, npc, ref modifiers); }
		finally { if (taken) Monitor.Exit(WorldLock); }
	}

	public static void OnHitNpcWithProjLocked(Projectile projectile, NPC npc, in NPC.HitInfo hit, int damageDone)
	{
		if (!HitCallLock) { Terraria.ModLoader.CombinedHooks.OnHitNPCWithProj(projectile, npc, in hit, damageDone); return; }
		bool taken = false;
		try { Enter(WorldLock, ref taken); Terraria.ModLoader.CombinedHooks.OnHitNPCWithProj(projectile, npc, in hit, damageDone); }
		finally { if (taken) Monitor.Exit(WorldLock); }
	}

	// Which core this is, for the mod's "is the core on" line (read by reflection: DingDongCore.CoreRuntime.Build).
	public static readonly string Build = "own11-ram";

	// Network game (13.11): the end of the free creature slot search (NPC.GetAvailableNPCSlot, rule r8.netlimit).
	// Single player uses all 600 slots; a client or a server keeps the ordinary 200, so that no creature with a slot
	// number of 200 or more ever exists in a network game and no message carries one to an ordinary tModLoader,
	// whose arrays hold 201 creatures. Every other place of the limit stays at 600 and only sees empty slots there.
	public const int NpcLimit = 600, OrdinaryNpcLimit = 200;
	public static int NpcSlotEnd() => Main.netMode == 0 ? NpcLimit : OrdinaryNpcLimit;

	public static void Enter(object gate, ref bool taken)
	{
		bool island = CorePhases.InIsland;
		if (island) CorePhases.CountLock();
		Monitor.TryEnter(gate, ref taken);
		if (taken) return;
		// somebody holds the lock: the time until it is ours is the time island code loses to the lock
		long t0 = island ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
		if (!Program.IsMainThread) Monitor.Enter(gate, ref taken);
		else
		{
			var spin = new SpinWait();
			long waitStart = Environment.TickCount64; bool reported = false;
			while (!taken)
			{
				if (!reported && Environment.TickCount64 - waitStart > 5000)
				{
					reported = true;
					try { Terraria.ModLoader.Logging.PublicLogger.Warn("DINGDONG_CORE_LOCK_WAIT|thread=" + Environment.CurrentManagedThreadId + "|gate=" + (ReferenceEquals(gate, WorldLock) ? "world-liquid" : "other") + "|ms=" + (Environment.TickCount64 - waitStart)); } catch (Exception) { }
				}
				PumpMainThread();
				spin.SpinOnce(-1);   // never Sleep(1) on the main thread
				Monitor.TryEnter(gate, ref taken);
			}
		}
		if (island) CorePhases.AddLockWait(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
	}

	// Stage 2 of the conveyor ladder (12.11): the death of a projectile (Projectile.Kill) inside an island without the
	// common lock. What a death does to the rest of the world - new projectiles, items, tiles, hits, network - still
	// goes through its own locked entry points; only the death itself (the mods' kill hooks, dust, gores, "active =
	// false") no longer queues behind everything else. Off by default until it has passed its gates:
	// DINGDONG_CORE_KILLFREE=1 switches it on, the bench question "k" switches it while the game runs.
	public static volatile bool KillLockFree = Environment.GetEnvironmentVariable("DINGDONG_CORE_KILLFREE") == "1";
	public static readonly bool KillLockFreeConfigured = KillLockFree;
	public static void EnterKill(object gate, ref bool taken)
	{
		if (KillLockFree && CorePhases.InIsland) return;
		Enter(gate, ref taken);
	}

	// Dust: inside a parallel island every thread creates dust in slots of its own (CorePhases.DustFirst/DustStep),
	// so the lock is not needed there; everywhere else the creation is locked as before.
	public static void EnterUnlessIsland(object gate, ref bool taken)
	{
		if (CorePhases.InIsland) return;
		Enter(gate, ref taken);
	}

	// World file compatibility with the ordinary game (rollback): the ordinary game reads the creature records of a
	// world file into Main.npc one after another without a bound check, and its array has 200 usable slots. With a
	// higher limit the world save must still never write more than 200 such records.
	public const int SavedNpcLimit = 200;
	private static int savedNpcs, unsavedNpcs;

	public static void BeginNpcSave() { savedNpcs = 0; unsavedNpcs = 0; }

	public static bool AllowSavedNpc()
	{
		if (savedNpcs < SavedNpcLimit) { savedNpcs++; return true; }
		if (unsavedNpcs++ == 0)
		{
			try { Terraria.ModLoader.Logging.PublicLogger.Warn("DINGDONG_CORE|npcsave|limit=" + SavedNpcLimit + "|creature records above the limit are not written to the world file (the ordinary game cannot read more)"); }
			catch { }
		}
		return false;
	}

	// How many sounds worker threads handed over to the main thread (diagnostics).
	public static int DeferredSounds;

	// Sound is played by the main thread only. A worker thread hands the request over and gets "no sound" back.
	public static SlotId DeferSound(ref SoundStyle style, Vector2? position, SoundUpdateCallback updateCallback)
	{
		if (Main.dedServ) return SlotId.Invalid;   // a dedicated server plays nothing
		SoundStyle copy = style;
		// stage S: a looped sound started by the tick itself must give its handle back, or nobody could ever stop it;
		// the tick waits for the main thread here (the main thread serves its queue at every gate)
		// The same for a tracked sound (SoundEngine.PlayTrackedSound marks its request with PauseBehavior.StopWhenGamePaused):
		// its caller uses the handle at once. Run stress-own7-long, 12.11: Player.UpdateBiomes starts the blizzard
		// ambience this way and sets the volume of the sound it gets by the handle; with "no sound" back that was a
		// NullReferenceException, the game's own catch switched the blizzard sound off for the session and the core
		// took the exception for a race and switched the simulation thread off.
		if ((copy.IsLooped || copy.PauseBehavior == PauseBehavior.StopWhenGamePaused) && CoreSim.OnSimTick && !CorePhases.InIsland)
		{
			SlotId made = SlotId.Invalid;
			Main.RunOnMainThread(() => { made = SoundEngine.PlaySound(in copy, position, updateCallback); }).Wait();
			return made;
		}
		Interlocked.Increment(ref DeferredSounds);
		Main.QueueMainThreadAction(() => SoundEngine.PlaySound(in copy, position, updateCallback));
		return SlotId.Invalid;
	}

	public static SoundEffectInstance DeferLegacySound(int type, int x, int y, int style, float volumeScale, float pitchOffset)
	{
		if (Main.dedServ) return null;
		Interlocked.Increment(ref DeferredSounds);
		Main.QueueMainThreadAction(() => LegacyPlaySound(type, x, y, style, volumeScale, pitchOffset));
		return null;
	}

	[CoreLink("Terraria.Audio.SoundEngine::PlaySound(System.Int32,System.Int32,System.Int32,System.Int32,System.Single,System.Single)")]
	private static SoundEffectInstance LegacyPlaySound(int type, int x, int y, int style, float volumeScale, float pitchOffset) => throw new NotSupportedException();
}
