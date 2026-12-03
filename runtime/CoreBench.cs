using System;

namespace DingDongCore;

// Decision benchmark (12.11): the test probe compares two ways of running inside one game session, in alternating
// 20-second segments. It finds this type by name and calls it through reflection - the contract is in the shared
// note bench-engine-interface.md:
//     bool Apply(string question, string arm)   arm "A" = as configured, "B" = the question's change;
//                                               Apply("reset", "A") comes before every segment
//     void ResetSegment()                       after the warm-up of a segment: counters start from zero
//     string ReadSegment()                      at the end of a segment: serialMs=..;parallelWallMs=..;offMainShare=..;parts=..
// Questions of the core:
//     3   parallel projectiles off            4   parallel creatures off
//     5 / 5a  five workers (the fast cores)   5b  all workers (slow cores and second logical processors too)
//     5c  two workers                         5t  threads tied to their processors
//     6   process settings off (power throttling and priority as Windows decides)
//     i   parallel items off
//     ci  conveyor 3: items on a thread of their own      cw  conveyor 4: the world update on a thread of its own
//     c   both conveyors
//     p   stage 3: the next tick starts before the interface of the frame is drawn (needs stage S)
//     k   projectile death without the common lock (arm A: under the lock)
//     s   stage S: arm A = tick and draw one after the other, arm B = the tick on the simulation thread
// Nothing here is used by the game itself; without a probe the type is never touched.
public static class CoreBench
{
	public const string Version = "bench2";

	// The probe forwards the questions 3, 4, 5 and 6 only. DINGDONG_CORE_BENCH_MAP=5:s,6:5b gives a forwarded number
	// another question of the list above for one run (the row of the segment still carries the number; the map is in
	// the log line DINGDONG_CORE|bench|map=...).
	private static readonly string map = Environment.GetEnvironmentVariable("DINGDONG_CORE_BENCH_MAP") ?? "";
	private static bool mapLogged;
	private static string Mapped(string question)
	{
		if (!mapLogged) { mapLogged = true; try { Terraria.ModLoader.Logging.PublicLogger.Info("DINGDONG_CORE|bench|version=" + Version + "|map=" + map); } catch (Exception) { } }
		foreach (string pair in map.Split(','))
		{
			int at = pair.IndexOf(':');
			if (at > 0 && pair.Substring(0, at).Trim() == question) return pair.Substring(at + 1).Trim();
		}
		return question;
	}

	public static bool Apply(string question, string arm)
	{
		try
		{
			bool b = arm == "B";
			switch (Mapped(question))
			{
				case "reset":
					CorePhases.BenchProjOff = false; CorePhases.BenchNpcOff = false; CorePhases.BenchItemsOff = false;
					CoreScheduler.BenchWorkers(-1); CoreScheduler.BenchTie(false, true);
					CoreScheduler.SetForeground(CoreScheduler.Foreground); CoreSim.BenchSet(-1);
					CoreRuntime.KillLockFree = CoreRuntime.KillLockFreeConfigured; CoreSim.BenchPipe(-1);
					CoreRuntime.HitCallLock = CoreRuntime.HitCallLockConfigured; CoreRuntime.CallerLocks = CoreRuntime.CallerLocksConfigured;
					CoreConveyors.Bench(CoreConveyors.Items, -1); CoreConveyors.Bench(CoreConveyors.World, -1);
					return true;
				case "3": CorePhases.BenchProjOff = b; return true;
				case "4": CorePhases.BenchNpcOff = b; return true;
				case "i": CorePhases.BenchItemsOff = b; return true;   // parallel items off
				case "ci": CoreConveyors.Bench(CoreConveyors.Items, b ? 1 : 0); return true;   // conveyor 3: items on a thread of their own
				case "cw": CoreConveyors.Bench(CoreConveyors.World, b ? 1 : 0); return true;   // conveyor 4: the world update on a thread of its own
				case "c": CoreConveyors.Bench(CoreConveyors.Items, b ? 1 : 0); CoreConveyors.Bench(CoreConveyors.World, b ? 1 : 0); return true;
				case "p": CoreSim.BenchPipe(b ? 1 : 0); return true;   // stage 3: the next tick starts before the interface is drawn
				case "hc": CoreRuntime.CallerLocks = b; return true;   // A: the other detoured locked methods lock inside only, B: their callers take the lock
				case "h": CoreRuntime.HitCallLock = b; return true;    // A: the hit lock inside the bodies only, B: taken by the callers (mod detours inside)
				case "k": CoreRuntime.KillLockFree = b; return true;   // A: projectile death under the common lock, B: without it
				case "5": case "5a": if (b) CoreScheduler.BenchWorkers(5); return true;
				case "5b": if (b) CoreScheduler.BenchWorkers(1000); return true;
				case "5c": if (b) CoreScheduler.BenchWorkers(2); return true;
				case "5t": if (b) CoreScheduler.BenchTie(true, false); return true;
				case "6": if (b) CoreScheduler.SetForeground(false); return true;
				case "s": CoreSim.BenchSet(b ? 1 : 0); return true;   // A: tick and draw one after the other, B: stage S
				default: return false;
			}
		}
		catch (Exception) { return false; }
	}

	public static void ResetSegment() { try { CorePhases.BenchReset(); } catch (Exception) { } }

	public static string ReadSegment()
	{
		try { return CorePhases.BenchRead(); }
		catch (Exception) { return "serialMs=-;parallelWallMs=-;offMainShare=-;parts=-"; }
	}
}
