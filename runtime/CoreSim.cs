using System;
using System.Diagnostics;
using System.Threading;
using Terraria;
using Terraria.ModLoader;

namespace DingDongCore;

// Stage S "simulation thread" (12.11): the world tick (Main.DoUpdateInWorld) runs on a thread of its own while the
// main thread draws the previous state. The main thread keeps the window, the graphics device, the input and
// everything Main.DoUpdate does in front of the world tick.
//
// One frame on the main thread:
//   Main.DoUpdate ... input, chat, menus, interface update, weather, sound   (the simulation thread stands)
//   RunWorldTick  ... short sync point, then the tick is handed to the simulation thread and this call returns
//   Main.DoDraw   ... the world is drawn while the tick runs. Gates: a kind of entity is drawn only when the tick
//                     has finished the phase of that kind (players first: nothing is drawn before the players are
//                     done, because Player.Update switches zoom and mouse coordinates and the camera follows the
//                     player)
//   DrawInterface ... waits for the tick to end: the interface changes the game (inventory, crafting, chests)
// So a frame costs max(world tick, world draw) + interface + the front part of the update, not their sum.
//
// Safety net: an exception of the kinds a data race produces (collection modified, null, index, key), thrown on
// the main or the simulation thread while a tick is in flight, switches this mode off until the end of the session;
// the log names where it happened. The catch blocks of the game's draw code, which switch an entity off after an
// exception, leave the entity alone in a frame that was drawn beside a running tick.
//
// Switches (environment): DINGDONG_CORE_SIM=1 switches the mode on (default: off);
// DINGDONG_CORE_SIM_TOLERATE=N lets N such exceptions pass before the mode goes off (measurement only).
public static class CoreSim
{
	// On by default only in a copy built with the rule r7.sim.default (it rewrites BuiltInOn to return true);
	// DINGDONG_CORE_SIM=1 / =0 says it explicitly either way.
	public static bool BuiltInOn() => false;
	public static readonly bool Configured = ReadConfigured();
	private static bool ReadConfigured()
	{
		string v = Environment.GetEnvironmentVariable("DINGDONG_CORE_SIM");
		return v == "1" || v != "0" && BuiltInOn();
	}
	private static readonly int tolerate = ReadInt("DINGDONG_CORE_SIM_TOLERATE");
	private static volatile bool on = Configured;
	private static volatile bool faulted;
	private static int faults;
	private static volatile string faultText;   // waits for the main thread to write it to the log

	private static Thread thread;
	private static readonly SemaphoreSlim go = new SemaphoreSlim(0);
	private static volatile bool running;       // a tick is in flight on the simulation thread
	private static volatile int progress;       // the last phase mark the running tick has passed
	private static volatile bool windowFrame;   // something was drawn beside a running tick since the last sync point
	private static Main tickMain; private static Stopwatch tickWatch;
	private static volatile Exception tickError;
	[ThreadStatic] private static bool simThread;
	[ThreadStatic] private static bool inHandler;
	private static bool hooked;

	// Where the simulation thread stands still: from the end of a tick to the launch of the next one. Stamps taken by
	// the main thread along its frame; sums per statistics window (timer ticks):
	//   StopWorld      the tick has ended, the main thread is still drawing the world and has not asked for it yet
	//   StopHook       the last hook of the tick (PostUpdateEverything of the mods), run by the main thread
	//   StopInterface  the interface is drawn
	//   StopDrawTail   from the end of the interface to the end of the game's draw
	//   StopPresent    from the end of the draw to the start of the next update: the frame goes to the screen, events
	//   StopFront      the front part of the update (input, interface update, weather, sound) up to the launch
	public static long StopWorld, StopHook, StopInterface, StopDrawTail, StopPresent, StopFront, StopTicks;
	private static long tickEndStamp, joinStamp, hookStamp, interfaceStamp, drawEndStamp, updateStamp;
	private static bool stopOpen;   // main thread only: the tick of this frame has been joined, the stamps below belong to it

	public static void StampInterfaceEnd() { if (stopOpen && interfaceStamp == 0) interfaceStamp = Stopwatch.GetTimestamp(); }
	public static void StampDrawEnd() { if (stopOpen && drawEndStamp == 0) drawEndStamp = Stopwatch.GetTimestamp(); }
	public static void StampUpdate() { if (stopOpen && updateStamp == 0) updateStamp = Stopwatch.GetTimestamp(); }
	private static void CloseStop(long launch)
	{
		if (!stopOpen) return;
		stopOpen = false;
		long end = Volatile.Read(ref tickEndStamp);
		if (pipeFrame)
		{
			if (end != 0 && joinStamp != 0 && hookStamp != 0) { StopWorld += Math.Max(0, joinStamp - end); StopHook += hookStamp - joinStamp; StopFront += launch - hookStamp; StopTicks++; }
			joinStamp = hookStamp = interfaceStamp = drawEndStamp = updateStamp = 0;
			return;
		}
		if (end != 0 && joinStamp != 0 && hookStamp != 0 && interfaceStamp != 0 && drawEndStamp != 0 && updateStamp != 0)
		{
			StopWorld += Math.Max(0, joinStamp - end); StopHook += hookStamp - joinStamp; StopInterface += interfaceStamp - hookStamp;
			StopDrawTail += drawEndStamp - interfaceStamp; StopPresent += updateStamp - drawEndStamp; StopFront += launch - updateStamp; StopTicks++;
		}
		joinStamp = hookStamp = interfaceStamp = drawEndStamp = updateStamp = 0;
	}

	// counters of the statistics window (timer ticks), read and reset by CorePhases
	public static long Ticks, GateWait, JoinWait, SyncTime, InlineTicks;
	public static long TickTime;               // wall time of the world tick itself, on whichever thread it ran
	public static int Faults => faults;
	public static int Baseline;                 // the same kinds of exceptions on the main thread with no tick in flight

	public static bool OnSimTick => simThread;
	public static bool Running => running;

	// For mods, by reflection (12.11): the room check of the housing (WorldGen.StartRoomCheck -> RoomNeeds / ScoreRoom ->
	// roomX1..roomY2, canSpawn, numRoomTiles) keeps its result in static fields. The core runs the game's own entries
	// (QuickFindHome, SpawnTownNPC, MoveTownNPC, Player.CheckSpawn_Internal; rule r4.lock.housing) one at a time; a mod
	// that calls StartRoomCheck itself and then reads those fields takes the same lock around the whole sequence:
	//     EnterHousing(); try { ... } finally { ExitHousing(); }
	// The same object as the creation lock, reentrant. Use the two methods rather than Monitor on the object: on the
	// main thread the wait keeps serving what worker threads ask the main thread for (a plain Monitor.Enter there can
	// stand forever against a worker that holds the lock and waits for a texture).
	public static object HousingLock => CoreRuntime.WorldLock;
	public static void EnterHousing() { bool taken = false; CoreRuntime.Enter(CoreRuntime.WorldLock, ref taken); }
	public static void ExitHousing() => Monitor.Exit(CoreRuntime.WorldLock);
	// true exactly when the next world tick goes to the simulation thread: the switch is on (it can change while the
	// game runs), the mode has not fallen back after a fault, and the parallel mode as a whole has not been rolled back.
	// Read by the mod through reflection (it keeps its own catch-up ticks off while this is true).
	public static bool On => on && !faulted && CoreScheduler.Active && !Main.dedServ;
	public static bool Faulted => faulted;

	private static int ReadInt(string name) => int.TryParse(Environment.GetEnvironmentVariable(name), out int v) ? v : 0;

	// bench: on or off while the game runs; null = as configured
	public static void BenchSet(int state) => on = state < 0 ? Configured : state > 0;

	[CoreLink("Terraria.Main::DoUpdateInWorld/1")]
	private static void WorldTick(Main main, Stopwatch sw) => throw new NotSupportedException();

	[CoreLink("Terraria.ModLoader.ModContent::TransferCompletedAssets/0")]
	private static void TransferModAssets() => throw new NotSupportedException();

	// Called by Main.DoUpdate in place of DoUpdateInWorld (rule r7.sim.tick).
	public static void RunWorldTick(Main main, Stopwatch sw)
	{
		if (running) Join();
		ReportFault();
		if (!On || Main.gameMenu || !Program.IsMainThread)
		{
			InlineTicks++;
			long i0 = Stopwatch.GetTimestamp();
			try { WorldTick(main, sw); }
			finally { TickTime += Stopwatch.GetTimestamp() - i0; }
			return;
		}
		long t0 = Stopwatch.GetTimestamp();
		if (!hooked) Hook();
		CorePhases.SyncPoint();
		PumpDevice();
		windowFrame = false;
		tickMain = main; tickWatch = sw; progress = -1; running = true; Ticks++;
		long launch = Stopwatch.GetTimestamp();
		Volatile.Write(ref launchStampDiag, launch);
		SyncTime += launch - t0;
		CloseStop(launch);
		go.Release();
	}

	private static void Hook()
	{
		hooked = true;
		try { AppDomain.CurrentDomain.FirstChanceException += (sender, e) => OnException(e.Exception); } catch (Exception) { }
		// the game's main thread has a large stack; deep recursion (tile framing, liquids) must fit here as well
		thread = new Thread(Loop, 16 * 1024 * 1024) { IsBackground = true, Name = "DingDong Core Simulation" };
		try { thread.Priority = ThreadPriority.AboveNormal; } catch (Exception) { }
		thread.Start();
		try { Logging.PublicLogger.Info("DINGDONG_CORE|sim=on|tolerate=" + tolerate); } catch (Exception) { }
	}

	private static void Loop()
	{
		simThread = true;
		try { CoreRuntime.InitThreadBuffers(); } catch (Exception e) { tickError = e; }
		while (true)
		{
			go.Wait();
			long s0 = Stopwatch.GetTimestamp();
			try { CorePhases.SimTickStart(); WorldTick(tickMain, tickWatch); }
			catch (Exception e) { tickError = e; }
			finally
			{
				try { CorePhases.SimTickEnd(); } catch (Exception) { }
				Volatile.Write(ref tickEndStamp, Stopwatch.GetTimestamp());
				TickTime += Stopwatch.GetTimestamp() - s0;
				progress = int.MaxValue; running = false;
			}
		}
	}

	// The last hook of the world tick, PostUpdateEverything of every mod (rule r7.sim.posthook sends the call here).
	// Mods keep there what belongs to the main thread - texture work, their own "am I on the main thread" checks
	// (first S run, 12.11 20:24: the SOTS tile scan of our own mod threw on every tick). So the simulation thread
	// skips it and the main thread runs it when it joins the tick, before the interface is drawn.
	private static volatile bool hookPending;
	public static long HookTime;
	public static void PostUpdateEverythingHook()
	{
		if (simThread) { hookPending = true; return; }
		SystemLoader.PostUpdateEverything();
	}
	private static void RunPendingHook()
	{
		if (!hookPending) return;
		hookPending = false;
		long t0 = Stopwatch.GetTimestamp();
		try { SystemLoader.PostUpdateEverything(); }
		finally { HookTime += Stopwatch.GetTimestamp() - t0; }
	}

	// the simulation thread has passed a phase mark of the tick (CorePhases.Mark)
	public static void Passed(int mark) => progress = mark;

	// ---- stage 3: the next tick starts before the interface of this frame is drawn ---------------------------------
	// With stage S alone the simulation thread stands still from the end of a tick until the main thread has run the
	// last hook, drawn the interface, sent the frame to the screen and done the front part of the next update -
	// about 4.5 ms per tick. Here the order of the main thread's frame changes:
	//     draw the world beside tick k (as before) ... the game's DoDraw returns without drawing the interface
	//     join tick k, run its last hook
	//     front part of the next update and launch of tick k + 1          (the update is run ahead of its turn)
	//     wait until tick k + 1 has finished its players
	//     draw the interface, the frame goes to the screen                (beside tick k + 1)
	// so the simulation thread only waits for the hook and the front part. When the game then calls its update in the
	// usual place, that call is skipped - the update has already run.
	// The interface changes the game when the player uses it (inventory, chests, shops, crafting, settings, map,
	// chat). In all those states the old order is kept: the interface is drawn while the simulation thread stands.
	// Only the plain screen of play - bars, hotbar, buffs, minimap - is drawn beside the running tick.
	// Off unless DINGDONG_CORE_PIPE=1 (or the bench question "p"); needs stage S.
	public static readonly bool PipeConfigured = Environment.GetEnvironmentVariable("DINGDONG_CORE_PIPE") == "1";
	private static volatile bool pipe = PipeConfigured;
	public static void BenchPipe(int state) => pipe = state < 0 ? PipeConfigured : state > 0;
	public static long PipeFrames, PipeFallbacks;
	private static bool interfaceDeferred, drawingDeferred, preRan, pipeFrame;
	private static Main deferredMain; private static Microsoft.Xna.Framework.GameTime deferredTime, preRunTime;
	private static long lastUpdateStamp; private static TimeSpan lastTotal;

	[CoreLink("Terraria.Main::DoUpdate/1")]
	private static void GameUpdate(Main main, ref Microsoft.Xna.Framework.GameTime gameTime) => throw new NotSupportedException();
	[CoreLink("Terraria.Main::DrawInterface/1")]
	private static void DrawInterfaceNow(Main main, Microsoft.Xna.Framework.GameTime gameTime) => throw new NotSupportedException();

	// the plain screen of play: nothing open that the player could change the game through
	private static bool PlainScreen()
	{
		if (Main.gameMenu || Main.gamePaused || Main.playerInventory || Main.mapFullscreen || Main.ingameOptionsWindow || Main.inFancyUI || Main.drawingPlayerChat
			|| Main.editSign || Main.editChest || Main.recBigList || !string.IsNullOrEmpty(Main.npcChatText)) return false;
		Player p = Main.LocalPlayer;
		return p != null && p.chest == -1 && p.talkNPC == -1 && p.sign == -1;
	}

	// first thing in Main.DrawInterface (rule r5.guard.sim.interface): true = not now, CoreSim draws it after DoDraw
	public static bool InterfaceGuard(Main main, Microsoft.Xna.Framework.GameTime gameTime)
	{
		if (drawingDeferred || !pipe || !hooked || simThread || !On || !Program.IsMainThread) return false;
		if (!running && !hookPending) return false;      // this frame has no tick of its own
		if (!PlainScreen()) { PipeFallbacks++; return false; }
		interfaceDeferred = true; deferredMain = main; deferredTime = gameTime;
		return true;
	}

	// right behind the game's DoDraw call, outside every mod detour of DoDraw (rule r6.mark.afterdodraw)
	public static void FinishFrame()
	{
		if (!interfaceDeferred) return;
		interfaceDeferred = false;
		pipeFrame = true;
		Join();                                            // tick k has ended, its last hook has run
		try
		{
			long now = Stopwatch.GetTimestamp();
			double elapsed = lastUpdateStamp == 0 ? 1.0 / 60 : (now - lastUpdateStamp) / (double)Stopwatch.Frequency;
			if (elapsed < 0) elapsed = 0; else if (elapsed > 0.25) elapsed = 0.25;
			lastUpdateStamp = now; lastTotal += TimeSpan.FromSeconds(elapsed);
			var time = new Microsoft.Xna.Framework.GameTime(lastTotal, TimeSpan.FromSeconds(elapsed));
			GameUpdate(deferredMain, ref time);              // front part of the next update; launches tick k + 1 when one is due
			preRunTime = time; preRan = true;
		}
		finally { pipeFrame = false; }
		Gate(3);                                           // the players of tick k + 1 are done before the interface reads them
		drawingDeferred = true;
		try { DrawInterfaceNow(deferredMain, deferredTime); }
		catch (Exception e) { try { TimeLogger.DrawException(e); } catch (Exception) { } }
		finally { drawingDeferred = false; }
		StampInterfaceEnd();
		PipeFrames++;
	}

	// Main.Update calls this instead of DoUpdate (rule r7.pipe.update): an update that has already been run ahead of
	// its turn is not run twice
	public static void UpdateFromGame(Main main, ref Microsoft.Xna.Framework.GameTime gameTime)
	{
		if (preRan) { preRan = false; gameTime = preRunTime; return; }
		lastUpdateStamp = Stopwatch.GetTimestamp(); lastTotal = gameTime.TotalGameTime;
		GameUpdate(main, ref gameTime);
	}

	// ---- the main thread waits ------------------------------------------------------------------------------------
	// What only the main thread can do for others while it waits: queued main-thread actions (deferred sound, what
	// mods queue) and textures that finish loading there. Without this a tick that needs a texture would wait for a
	// main thread that waits for the tick.
	private static void PumpDevice()
	{
		try { CoreRuntime.PumpMainThread(); } catch (Exception) { }
	}

	// main thread only. Always (12.11 20:00, run stress-s1-b3): a worker inside an island that asks for a texture not
	// loaded yet waits until the main thread finishes the load; a main thread that only waits for the worker never does.
	public static void TransferAssets()
	{
		try { Main.Assets?.TransferCompletedAssets(); TransferModAssets(); } catch (Exception) { }
	}

	private static void Join()
	{
		if (running)
		{
			long t0 = Stopwatch.GetTimestamp();
			var spin = new SpinWait();
			while (running) { PumpDevice(); spin.SpinOnce(-1); }
			JoinWait += Stopwatch.GetTimestamp() - t0;
		}
		Exception e = tickError;
		bool first = hookPending && !stopOpen;
		if (first) { stopOpen = true; joinStamp = Stopwatch.GetTimestamp(); }
		if (e == null) RunPendingHook(); else hookPending = false;
		if (first) hookStamp = Stopwatch.GetTimestamp();
		if (e != null)
		{
			// what the tick threw is thrown again here, on the thread the game expects it on
			tickError = null;
			Fault("tick-fatal", e.GetType().Name + ": " + e.Message, e.StackTrace);
			System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw();
		}
	}

	private static void Gate(int mark)
	{
		if (!running || simThread) return;
		windowFrame = true;
		if (progress >= mark) return;
		if (Monitor.IsEntered(CoreRuntime.WorldLock)) return;
		long t0 = Stopwatch.GetTimestamp();
		var spin = new SpinWait();
		while (running && progress < mark) { PumpDevice(); spin.SpinOnce(-1); }
		GateWait += Stopwatch.GetTimestamp() - t0;
	}

	// Creatures are drawn under the lock that creates them (gate run stress-own3-500, 12.11 21:01: the SOTS detour of
	// Main.DrawNPCs asked a creature for its mod data while a later phase of the tick was still building that creature
	// - IndexOutOfRange, the rest of that draw section was skipped for one frame). A creature is created and set up
	// under the common lock; while the main thread draws creatures beside a running tick it holds that lock, so it
	// never sees a half-built one. Rule r7.swap.npcdraw sends the game's DrawNPCs calls here (mod detours of DrawNPCs
	// run inside). DINGDONG_CORE_SIM_NPCLOCK=0 switches the lock off.
	private static readonly bool npcDrawLock = Environment.GetEnvironmentVariable("DINGDONG_CORE_SIM_NPCLOCK") != "0";
	public static long NpcDrawLocks;

	[CoreLink("Terraria.Main::DrawNPCs/1")]
	private static void DrawNpcsNow(Main main, bool behindTiles) => throw new NotSupportedException();

	public static void DrawNpcsLocked(Main main, bool behindTiles)
	{
		if (!npcDrawLock || !running || simThread || !Program.IsMainThread) { DrawNpcsNow(main, behindTiles); return; }
		Gate(7);                                           // the creature phase first - never wait for it with the lock in hand
		bool taken = false;
		try
		{
			CoreRuntime.Enter(CoreRuntime.WorldLock, ref taken);
			NpcDrawLocks++;
			DrawNpcsNow(main, behindTiles);
		}
		finally { if (taken) Monitor.Exit(CoreRuntime.WorldLock); }
	}

	// marks: 2k in front of hook k of the tick, 2k + 1 behind it (see CorePhases.partNames)
	public static void GatePlayers() => Gate(3);       // behind PostUpdatePlayers
	public static void GateNpcs() => Gate(7);          // behind PostUpdateNPCs
	public static void GateGores() => Gate(11);
	public static void GateProjectiles() => Gate(15);
	public static void GateItems() => Gate(19);
	public static void GateDusts() => Gate(23);
	public static void GateTick() { if (!drawingDeferred && !simThread && Program.IsMainThread) { if (running) windowFrame = true; Join(); } }

	// ---- the safety net -------------------------------------------------------------------------------------------
	private static void OnException(Exception e)
	{
		if (CoreSessionSafety.IsCollectionCorruption(e)) CoreSessionSafety.Abort("shared-collection-corruption", e);
		if (inHandler) return;
		if (!(e is InvalidOperationException || e is NullReferenceException || e is IndexOutOfRangeException
			|| e is System.Collections.Generic.KeyNotFoundException || e is ArgumentOutOfRangeException)) return;
		bool device;
		try { device = Program.IsMainThread; } catch (Exception) { return; }
		if (!device && !simThread) return;      // worker threads: the phases have their own rollback
		if (device && e is IndexOutOfRangeException) DrawFaultProbe();
		if (!running) { if (device) Baseline++; return; }
		inHandler = true;
		try
		{
			string stack = Environment.StackTrace;
			if (CaughtByTheGame(stack)) { KnownCaught++; return; }
			Fault(device ? "draw" : "tick", e.GetType().Name + ": " + e.Message, stack);
		}
		catch (Exception) { }
		finally { inHandler = false; }
	}

	// Diagnostics (12.11): the draw hook of a mod (SOTS PreDrawNPCs) asks every active creature for its mod data and now
	// and then finds a creature without them - three times out of four when no tick was in flight. One line per case,
	// at most eight per session, says what the world looked like at that instant: was a tick running and how far, how
	// long ago it was launched and ended, was the creation lock held by another thread, and which active creatures
	// have a shorter array of mod data than the others.
	private static int drawFaultLines;
	private static long launchStampDiag;
	private static void DrawFaultProbe()
	{
		if (drawFaultLines >= 8 || inHandler) return;
		inHandler = true;
		try
		{
			string stack = Environment.StackTrace;
			if (stack.IndexOf("DrawNPCs", StringComparison.Ordinal) < 0) return;
			drawFaultLines++;
			long now = Stopwatch.GetTimestamp();
			bool run = running; int prog = progress;
			long launched = Volatile.Read(ref launchStampDiag), ended = Volatile.Read(ref tickEndStamp);
			bool lockFree = false;
			try { lockFree = Monitor.TryEnter(CoreRuntime.WorldLock, 0); } finally { if (lockFree) Monitor.Exit(CoreRuntime.WorldLock); }
			bool lockMine = Monitor.IsEntered(CoreRuntime.WorldLock);
			int active = 0, most = 0;
			for (int i = 0; i < Main.maxNPCs; i++) { NPC n = Main.npc[i]; if (n == null || !n.active) continue; active++; int len = n.EntityGlobals.Length; if (len > most) most = len; }
			var odd = new System.Text.StringBuilder(); int odds = 0;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				NPC n = Main.npc[i]; if (n == null || !n.active) continue;
				int len = n.EntityGlobals.Length; if (len == most) continue;
				if (odds++ < 6) odd.Append(i).Append(":type=").Append(n.type).Append(",whoAmI=").Append(n.whoAmI).Append(",life=").Append(n.life).Append(",globals=").Append(len).Append(' ');
			}
			var inv = System.Globalization.CultureInfo.InvariantCulture;
			double k = 1000.0 / Stopwatch.Frequency;
			Logging.PublicLogger.Warn("DINGDONG_CORE_DRAWFAULT|n=" + drawFaultLines + "|running=" + run + "|progress=" + prog + "|on=" + On + "|hookPending=" + hookPending + "|tick=" + Ticks
				+ "|msSinceLaunch=" + (launched == 0 ? -1 : (now - launched) * k).ToString("F2", inv) + "|msSinceTickEnd=" + (ended == 0 ? -1 : (now - ended) * k).ToString("F2", inv)
				+ "|lockFreeNow=" + lockFree + "|lockHeldByThisThread=" + lockMine + "|runningAfterScan=" + running + "|active=" + active + "|globalsMost=" + most + "|odd=" + odds + "|" + odd.ToString().TrimEnd()
				+ "|" + Shorten(stack, 6).Replace('|', ' '));
		}
		catch (Exception) { }
		finally { inHandler = false; }
	}

	// Places where the ordinary game expects an exception and catches it itself ("try { ... } catch { disabled = true; }").
	// An exception thrown there is not a sign of a race and does not end stage S. The nearest game frame decides.
	//   Player.UpdateBiomes   the blizzard picture and the blizzard sound, each in a try/catch of its own
	public static int KnownCaught;
	private static bool CaughtByTheGame(string stack)
	{
		foreach (string raw in stack.Split('\n'))
		{
			string line = raw.Trim();
			if (line.Length == 0 || line.Contains("DingDongCore.CoreSim") || line.Contains("System.") || line.Contains("FirstChance")) continue;
			return line.Contains("Terraria.Player::UpdateBiomes") || line.Contains("Terraria.Player.UpdateBiomes");
		}
		return false;
	}

	// faults by place: "side, kind of exception, nearest frames" -> how many times
	private static readonly System.Collections.Generic.Dictionary<string, int> faultSites = new System.Collections.Generic.Dictionary<string, int>();

	private static void Fault(string side, string what, string stack)
	{
		int n = Interlocked.Increment(ref faults);
		if (n > tolerate) faulted = true;
		string place = side + " " + what.Replace('\r', ' ').Replace('\n', ' ').Replace('|', ' ').Replace(';', ' ') + " @ " + Shorten(stack, 3).Replace('|', ' ').Replace(';', ' ');
		bool fresh;
		lock (faultSites)
		{
			fresh = !faultSites.TryGetValue(place, out int seen);
			if (fresh && faultSites.Count >= 200) return;
			faultSites[place] = seen + 1;
		}
		// a new place is written to the log once, with a longer chain of calls
		if (fresh || faulted) faultText = "side=" + side + "|fault=" + n + "|off=" + faulted + "|" + what.Replace('\r', ' ').Replace('\n', ' ') + "|" + Shorten(stack, 10);
	}

	// "count x place; ..." of everything seen so far, most frequent first
	public static string FaultSummary()
	{
		try
		{
			string[] keys; int[] counts;
			lock (faultSites)
			{
				if (faultSites.Count == 0) return "";
				keys = new string[faultSites.Count]; counts = new int[faultSites.Count];
				int k = 0;
				foreach (var kv in faultSites) { keys[k] = kv.Key; counts[k] = -kv.Value; k++; }
			}
			Array.Sort(counts, keys);
			var text = new System.Text.StringBuilder("total=" + faults + "|places=" + keys.Length);
			for (int k = 0; k < keys.Length && k < 25; k++) text.Append('|').Append(-counts[k]).Append(" x ").Append(keys[k].Length > 330 ? keys[k].Substring(0, 330) : keys[k]);
			return text.ToString();
		}
		catch (Exception) { return ""; }
	}

	// the frames of the game and the mods nearest to the throw, on one line
	private static string Shorten(string stack, int frames)
	{
		if (string.IsNullOrEmpty(stack)) return "";
		var text = new System.Text.StringBuilder();
		int kept = 0;
		foreach (string raw in stack.Split('\n'))
		{
			string line = raw.Trim();
			if (line.Length == 0 || line.Contains("DingDongCore.CoreSim") || line.Contains("System.Environment") || line.Contains("FirstChance")) continue;
			int cut = line.IndexOf(" in ", StringComparison.Ordinal);
			if (cut > 0) line = line.Substring(0, cut);
			text.Append(kept > 0 ? " < " : "").Append(line.StartsWith("at ", StringComparison.Ordinal) ? line.Substring(3) : line);
			if (++kept >= frames) break;
		}
		return text.ToString();
	}

	private static void ReportFault()
	{
		string text = faultText;
		if (text == null) return;
		faultText = null;
		try { Logging.PublicLogger.Warn("DINGDONG_CORE_ROLLBACK|phase=sim|" + (faulted ? "tick and draw run one after the other until the end of the session" : "tolerated") + "|" + text); }
		catch (Exception) { }
	}

	// The game's draw code switches an entity off when drawing it throws (rule r7.sim.drawcatch sends that write
	// here). Beside a running tick the exception may be the race's, not the entity's: the entity stays.
	public static void DrawCatchSetActive(Entity entity, bool value)
	{
		if (windowFrame && hooked) return;
		entity.active = value;
	}
}
