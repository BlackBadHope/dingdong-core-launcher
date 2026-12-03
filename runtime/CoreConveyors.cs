using System;
using System.Diagnostics;
using System.Threading;
using Terraria;
using Terraria.ModLoader;

namespace DingDongCore;

// Conveyors 3 and 4 of the ladder (12.11): two parts of the world tick that used to wait for their turn run on
// threads of their own, at the same time as the chain "creatures -> projectiles":
//     items   every item's own update (the three steps that write other entities stay with the tick's thread)
//     world   the game's own world update (WorldGen.UpdateWorld_Inner): random tile updates, liquids, wiring timers,
//             tile entities. The mods' PreUpdateWorld / PostUpdateWorld hooks do NOT go there: Pre runs on the tick's
//             thread right before the launch, Post at the join.
// Both start when the tick has finished its players (items are picked up by the players' phase; the mods' world
// code works with the player) and are joined where the ordinary tick has them: the item loop and the UpdateWorld
// call. The tick is shorter by the time of the two parts; the order "after the players" stays, the order against
// creatures and projectiles is given up - which is what makes them conveyors.
//
// What keeps them apart from the rest of the tick is what already keeps islands apart: creation of entities, tile
// changes, hits and network sends go through the locked entry points, scratch state is per thread, dust has slots
// per thread, light and sound are handed over. A conveyor thread counts as island code.
//
// Each conveyor has its own switch, off by default: DINGDONG_CORE_CONVEYOR_ITEMS=1, DINGDONG_CORE_CONVEYOR_WORLD=1
// (bench questions "ci", "cw", "c"). An exception or a watchdog timeout switches that conveyor off for the session;
// its part then runs in the tick again, exactly as before.
public static class CoreConveyors
{
	public const int Items = 0, World = 1, Count = 2;
	private static readonly string[] names = { "items", "world" };
	private static readonly bool[] configured =
	{
		Environment.GetEnvironmentVariable("DINGDONG_CORE_CONVEYOR_ITEMS") == "1",
		Environment.GetEnvironmentVariable("DINGDONG_CORE_CONVEYOR_WORLD") == "1",
	};
	private static readonly bool[] on = { configured[0], configured[1] };
	private static readonly bool[] off = new bool[Count];
	private static readonly Thread[] threads = new Thread[Count];
	private static readonly SemaphoreSlim[] go = { new SemaphoreSlim(0), new SemaphoreSlim(0) };
	private static readonly Action[] work = new Action[Count];
	private static readonly Exception[] error = new Exception[Count];
	private static int inFlight;                          // bit k: conveyor k has work that is not finished (Interlocked / Volatile)
	private static int launched;                          // bit k: conveyor k was started in this tick and not joined yet
	[ThreadStatic] private static bool conveyorThread;

	// counters of the statistics window (timer ticks / counts)
	public static readonly long[] WorkTime = new long[Count], JoinWait = new long[Count], Runs = new long[Count];

	public static bool OnConveyor => conveyorThread;
	public static bool Busy(int index) => (Volatile.Read(ref inFlight) & (1 << index)) != 0;
	public static bool Launched(int index) => (Volatile.Read(ref launched) & (1 << index)) != 0;
	public static bool On(int index) => on[index] && !off[index];

	// bench: state < 0 = as configured
	public static void Bench(int index, int state) => on[index] = state < 0 ? configured[index] : state > 0;

	// the tick's thread, right behind the players' phase (CorePhases.Mark(3))
	public static void StartTick()
	{
		if (Volatile.Read(ref launched) != 0 || Volatile.Read(ref inFlight) != 0) JoinAll();     // left over from a tick that ended early
		if (!CoreScheduler.Active || !CoreScheduler.Started || Main.gameMenu) return;
		// The world first: the mods' PreUpdateWorld hooks run here, on the tick's thread, while nothing else of the tick
		// is going on (12.11: ten world systems of the Ding Dong mod share 58 static fields with creature and projectile
		// hooks; other mods were not examined). Only the game's own world update goes to the conveyor.
		if (on[World] && !off[World] && Main.netMode != 1 && !WorldGen.gen)
		{
			SystemLoader.PreUpdateWorld();
			Launch(World, WorldInner);
		}
		if (on[Items] && !off[Items] && CorePhases.ItemConveyorPrepare()) Launch(Items, CorePhases.ItemConveyorWork);
	}

	// WorldGen.UpdateWorld() is "if (gen) return; SystemLoader.PreUpdateWorld(); UpdateWorld_Inner(); SystemLoader.PostUpdateWorld();"
	[CoreLink("Terraria.WorldGen::UpdateWorld_Inner/0")]
	private static void WorldInner() => throw new NotSupportedException();

	private static void Launch(int index, Action what)
	{
		if (threads[index] == null)
		{
			int number = index;
			threads[index] = new Thread(() => Loop(number), 16 * 1024 * 1024) { IsBackground = true, Name = "DingDong Core Conveyor " + names[index] };
			try { threads[index].Priority = ThreadPriority.AboveNormal; } catch (Exception) { }
			threads[index].Start();
			try { Logging.PublicLogger.Info("DINGDONG_CORE|conveyor=" + names[index] + "|started"); } catch (Exception) { }
		}
		work[index] = what;
		Interlocked.Or(ref inFlight, 1 << index);
		Interlocked.Or(ref launched, 1 << index);
		go[index].Release();
	}

	private static void Loop(int index)
	{
		conveyorThread = true;
		CoreScheduler.SetConveyorSlot(index);
		try { CoreRuntime.InitThreadBuffers(); } catch (Exception e) { error[index] = e; }
		while (true)
		{
			go[index].Wait();
			long t0 = Stopwatch.GetTimestamp();
			CorePhases.SetIsland(true);
			try { work[index]?.Invoke(); }
			catch (Exception e) { error[index] = e; }
			finally
			{
				CorePhases.SetIsland(false);
				WorkTime[index] += Stopwatch.GetTimestamp() - t0; Runs[index]++;
				Interlocked.And(ref inFlight, ~(1 << index));
			}
		}
	}

	// The tick's thread at the place where the ordinary tick does this part. Returns true when the conveyor did the
	// work (the caller then skips its own); false when the conveyor was not started in this tick.
	public static bool Join(int index)
	{
		int bit = 1 << index;
		if ((Volatile.Read(ref launched) & bit) == 0) return false;
		long t0 = Stopwatch.GetTimestamp();
		long begun = Environment.TickCount64; bool warned = false, abandoned = false;
		var spin = new SpinWait();
		while ((Volatile.Read(ref inFlight) & bit) != 0)
		{
			CoreRuntime.PumpMainThread();
			spin.SpinOnce(-1);
			if (!warned && Environment.TickCount64 - begun > 10000)
			{
				warned = true;
				try { Logging.PublicLogger.Warn("DINGDONG_CORE_ROLLBACK|phase=conveyor." + names[index] + "|watchdog, the conveyor did not finish in 10 s"); } catch (Exception) { }
			}
			if (warned && Environment.TickCount64 - begun > 12000) { abandoned = true; break; }
		}
		JoinWait[index] += Stopwatch.GetTimestamp() - t0;
		Interlocked.And(ref launched, ~bit);
		if (abandoned)
		{
			off[index] = true;
			try { Logging.PublicLogger.Warn("DINGDONG_CORE_ROLLBACK|phase=conveyor." + names[index] + "|the tick stopped waiting; this part runs in the tick again until the end of the session"); } catch (Exception) { }
			return true;       // the work may still be going on; doing it twice would be worse than doing it once late
		}
		Exception e = error[index];
		if (e != null)
		{
			error[index] = null; off[index] = true;
			try { Logging.PublicLogger.Warn("DINGDONG_CORE_ROLLBACK|phase=conveyor." + names[index] + "|this part runs in the tick again until the end of the session|" + e.ToString().Replace('\r', ' ').Replace('\n', ' ')); } catch (Exception) { }
			if (!Main.ignoreErrors) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw();
		}
		return true;
	}

	public static void JoinAll()
	{
		for (int k = 0; k < Count; k++) { try { Join(k); } catch (Exception) { } }
	}

	// in place of the two WorldGen.UpdateWorld() calls of the world tick (rule r7.conv.world)
	public static void WorldSite()
	{
		if (Join(World))
		{
			CorePhases.FlushConveyorLights();
			SystemLoader.PostUpdateWorld();      // the mods' hooks stay at the sequential point of the tick, in their order after the world update
			return;
		}
		WorldGen.UpdateWorld();
	}

	public static string Stats(long windowTicks)
	{
		double k = 1000.0 / Stopwatch.Frequency / Math.Max(1, windowTicks);
		var inv = System.Globalization.CultureInfo.InvariantCulture;
		var text = new System.Text.StringBuilder();
		for (int i = 0; i < Count; i++)
		{
			long runs = Interlocked.Exchange(ref Runs[i], 0);
			double w = Interlocked.Exchange(ref WorkTime[i], 0) * k, j = Interlocked.Exchange(ref JoinWait[i], 0) * k;
			text.Append("/conv").Append(i == Items ? "Items" : "World").Append(':').Append(runs).Append('x').Append(w.ToString("F2", inv)).Append("w").Append(j.ToString("F2", inv)).Append("j")
				.Append(off[i] ? "off" : "");
		}
		return text.ToString();
	}
}
