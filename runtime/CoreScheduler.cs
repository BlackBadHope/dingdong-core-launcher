using System;
using System.Threading;
using Terraria;
using Terraria.ModLoader;

namespace DingDongCore;

// Tick scheduler of the Ding Dong core (stage R3): a fixed pool of worker threads, one job at a time, the calling
// (main) thread takes part. Every item of a job runs exactly once, on some thread.
//
// Self-rollback: an exception that escapes an item, or a worker that does not finish within the watchdog time,
// switches the parallel mode off until the end of the session and writes one line to the log. Sequential mode is
// the ordinary game code.
//
// Where the worker threads run (12.11). A processor with fast and slow cores, two logical processors per fast core,
// and a second game process on the same machine (dedicated server + client) make "one worker per logical
// processor" a bad plan: workers share a physical core in pairs, an island waits for the worker on a slow core,
// and the main thread of the other process is pushed to the slow cores. So every worker is tied to one logical
// processor, in this order of use:
//     1. fast physical cores, one worker each (the first one or two fast cores are left to main threads);
//     2. slow cores;
//     3. the second logical processor of the fast cores.
// How many of them work is ActiveWorkers; the default is "all of 1 and 2" - one worker per physical core. A machine with more fast cores gets
// more workers by the same rule. A dedicated server takes the slow cores (its main thread keeps a fast one) and
// its client the fast ones, so the two do not stand on each other.
//
// Switches (environment):
//   DINGDONG_CORE_PARALLEL=0   everything sequential
//   DINGDONG_CORE_THREADS=N    use at most N threads, main included
//   DINGDONG_CORE_AFFINITY=0   do not plan by cores (one worker per logical processor, as before)
//   DINGDONG_CORE_AFFINITY=1   tie every worker and the main thread to their processors. Not the default: every run
//                              up to 12.11 18:30 was made untied (the tying code did not work), so the measured
//                              behaviour is "number of workers by the rule, placement by Windows"
//   DINGDONG_CORE_SWEEP=a,b,c  measurement: change the number of working workers on every statistics line
//   DINGDONG_CORE_MAINPRIO=0   leave the main thread's priority alone
// The number of workers, the process settings and the tying can also be changed while the game runs (CoreBench).
public static class CoreScheduler
{
	private sealed class Job
	{
		public Action<int> Item;
		public int Count, Batch, Solo, Cursor, Done, ErrorItem = -1;
		public volatile bool Abandoned;
		public object Error;
	}

	public static readonly bool Enabled = Environment.GetEnvironmentVariable("DINGDONG_CORE_PARALLEL") != "0";
	public static readonly bool Tie = Environment.GetEnvironmentVariable("DINGDONG_CORE_AFFINITY") != "0";         // plan the workers by the processor's cores
	private static readonly bool tieConfigured = Environment.GetEnvironmentVariable("DINGDONG_CORE_AFFINITY") == "1";
	private static volatile bool tieThreads = tieConfigured;   // really tie every thread to its processor
	private static volatile int tieEpoch = 1;                  // changes when tying is switched; every thread applies it to itself
	[ThreadStatic] private static int tieApplied;
	private static volatile bool everTied;
	private static int defaultActive = -1, benchActive = -1;
	public static bool TieThreads => tieThreads;
	public static volatile bool RolledBack;
	public static int Workers;                     // worker threads that exist
	public static volatile int ActiveWorkers;      // worker threads that are given work (the first ones in the order above)
	public static long ParallelJobs, ParallelItems, MainItems;
	public static long MainWait;                  // timer ticks the main thread spent waiting for workers to finish (reset by the statistics line)
	public static string Plan = "";

	private static SemaphoreSlim[] wakes;
	private static int[] processorOf;              // logical processor of worker k (index k - 1), or -1
	private static readonly int[] holding = NewHolding();   // first item of the batch thread k works on (-1 = none), far apart
	private static int[] NewHolding() { var a = new int[(Environment.ProcessorCount + 2) * 16]; for (int i = 0; i < a.Length; i++) a[i] = -1; return a; }
	private static string Holding()
	{
		var text = new System.Text.StringBuilder();
		for (int k = 0; k < Environment.ProcessorCount + 2; k++) if (holding[k * 16] >= 0) text.Append(text.Length > 0 ? "," : "").Append("thread").Append(k).Append(":item").Append(holding[k * 16]);
		return text.Length == 0 ? "nothing" : text.ToString();
	}
	private static readonly object startGate = new object();
	private static volatile Job current;
	private static volatile bool started;
	[ThreadStatic] private static bool worker;
	[ThreadStatic] private static int slot;        // 0 = the thread that starts jobs (main), 1..Workers = worker threads
	private static int tied;
	public static int Slot => slot;
	public static bool Started => started;
	// a conveyor thread gets a slot of its own behind the workers (per-thread lists and dust stripes are indexed by it)
	public static void SetConveyorSlot(int index) => slot = Workers + 1 + index;
	public static int Threads => ActiveWorkers + 1;
	public static int Tied => tied;

	public static bool Active => Enabled && !RolledBack;
	public static bool OnWorker => worker;

	private static void Start()
	{
		lock (startGate)
		{
			if (started) return;
			bool server = Main.dedServ, client = Main.netMode == 1;
			int[] order; int byDefault;
			if (Tie && CoreTopology.Known && CoreTopology.FastFirst.Length >= 2)
			{
				int[] fast = CoreTopology.FastFirst, second = CoreTopology.FastSecond, slow = CoreTopology.Slow;
				// fast cores left to main threads: one in single player, two when a server and a client share the machine
				int keep = server || client ? Math.Min(2, fast.Length - 1) : 1;
				var list = new System.Collections.Generic.List<int>();
				if (server && slow.Length >= 2)
				{
					// dedicated server: workers on the slow cores, the fast cores stay with the client and the main threads
					list.AddRange(slow);
					byDefault = slow.Length;
				}
				else
				{
					for (int k = keep; k < fast.Length; k++) list.Add(fast[k]);
					byDefault = list.Count;
					// One worker per physical core, the slow cores included (sweep of 12.11: they shorten the parallel part a
					// little and do no harm). The second logical processors of the fast cores are in the list but do not
					// work by default; DINGDONG_CORE_THREADS asks for them.
					if (!client) { list.AddRange(slow); byDefault = list.Count; }   // the client leaves the slow cores to the server
					for (int k = keep; k < second.Length; k++) list.Add(second[k]);
				}
				order = list.ToArray();
				Plan = "tie=" + (tieThreads ? "on" : "off") + "|fastCores=" + fast.Length + "|slowCores=" + slow.Length + "|kept=" + keep + "|order=" + string.Join(",", order);
			}
			else
			{
				order = new int[Math.Max(0, Environment.ProcessorCount - 1)];
				for (int k = 0; k < order.Length; k++) order[k] = -1;
				byDefault = server ? Math.Max(1, Environment.ProcessorCount / 4 - 1) : client ? Math.Max(1, Environment.ProcessorCount / 2 - 1) : order.Length;
				Plan = "untied";
			}
			if (int.TryParse(Environment.GetEnvironmentVariable("DINGDONG_CORE_THREADS"), out int asked) && asked > 0) byDefault = Math.Min(order.Length, asked - 1);
			Workers = order.Length;
			processorOf = order;
			wakes = new SemaphoreSlim[Workers + 1];
			for (int k = 1; k <= Workers; k++) wakes[k] = new SemaphoreSlim(0);
			for (int k = 1; k <= Workers; k++)
			{
				int number = k;
				var t = new Thread(() => WorkerLoop(number)) { IsBackground = true, Name = "DingDong Core Worker " + k };
				t.Start();
			}
			defaultActive = Math.Max(0, Math.Min(Workers, byDefault));
			ActiveWorkers = benchActive >= 0 ? Math.Min(Workers, benchActive) : defaultActive;
			started = true;
			Logging.PublicLogger.Info("DINGDONG_CORE|scheduler=on|workers=" + Workers + "|active=" + ActiveWorkers + "|processors=" + Environment.ProcessorCount
				+ "|server=" + server + "|netMode=" + Main.netMode + "|" + Plan);
		}
	}

	// The game process as a whole (12.11): Windows may run a process whose window is not in front slower - on the slow
	// cores, in a power-saving mode, with a coarse timer. A game that is being played needs none of that. Called once
	// from the main thread at its first tick:
	//   - the main thread is tied to one fast physical core (the first one; the dedicated server takes the second, so
	//     that a server and a client on one machine do not share it); the workers never use these cores;
	//   - power throttling of this process is switched off (execution speed and timer resolution);
	//   - the priority class of the process becomes "above normal".
	// All three are settings of this process only. DINGDONG_CORE_FOREGROUND=0 leaves everything as Windows decides.
	public static readonly bool Foreground = Environment.GetEnvironmentVariable("DINGDONG_CORE_FOREGROUND") != "0";
	public static string ProcessPlan = "";

	public static void PlaceProcess()
	{
		if (!Foreground) { ProcessPlan = "foreground=off"; return; }
		ApplyTie();
		SetForeground(true);
		try { Logging.PublicLogger.Info("DINGDONG_CORE|process|" + ProcessPlan); } catch (Exception) { }
	}

	// Process settings on or off while the game runs (bench question 6). Off = what Windows gives a process by itself.
	public static void SetForeground(bool on)
	{
		bool throttle = false, priority = false;
		try { throttle = CoreTopology.PowerThrottling(!on); } catch (Exception) { }
		try
		{
#pragma warning disable CA1416
			System.Diagnostics.Process.GetCurrentProcess().PriorityClass = on ? System.Diagnostics.ProcessPriorityClass.AboveNormal : System.Diagnostics.ProcessPriorityClass.Normal;
#pragma warning restore CA1416
			priority = true;
		}
		catch (Exception) { }
		try { if (!worker && Environment.GetEnvironmentVariable("DINGDONG_CORE_MAINPRIO") != "0") Thread.CurrentThread.Priority = on ? ThreadPriority.AboveNormal : ThreadPriority.Normal; } catch (Exception) { }
		ProcessPlan = on ? "foreground=on|mainTied=" + tieThreads + "|noPowerThrottling=" + throttle + "|priorityAboveNormal=" + priority : "foreground=off";
	}

	public static void SetActive(int workers) => ActiveWorkers = Math.Max(0, Math.Min(Workers, workers));

	// Bench question 5: this many workers (negative = the default of the rule). Works before the pool exists, too.
	public static void BenchWorkers(int workers)
	{
		benchActive = workers;
		if (started) ActiveWorkers = workers >= 0 ? Math.Min(Workers, workers) : defaultActive;
	}

	// Tying on or off while running: every thread ties (or frees) itself the next time it gets work.
	public static void BenchTie(bool on, bool configured)
	{
		if (configured) on = tieConfigured;
		if (tieThreads == on) return;
		tieThreads = on; tieEpoch++;
	}

	// The calling thread ties itself to its processor (worker k: processor k of the plan; the main thread: the first
	// fast core, the second one on a dedicated server) or, when tying is off, frees itself again.
	private static void ApplyTie()
	{
		tieApplied = tieEpoch;
		if (!Tie || !CoreTopology.Known || CoreTopology.FastFirst.Length < 2) return;
		bool on = tieThreads;
		if (!on && !everTied) return;
		try
		{
			int all = Math.Min(62, Environment.ProcessorCount);
			long mask = (1L << all) - 1;
			if (on)
			{
				if (slot == 0 && !Program.IsMainThread) return;   // the simulation thread (stage S) stays free
				if (slot == 0)
				{
					int core = Main.dedServ ? 1 : 0;
					mask = 1L << CoreTopology.FastFirst[core];
					if (CoreTopology.FastSecond.Length > core && CoreTopology.FastSecond[core] >= 0) mask |= 1L << CoreTopology.FastSecond[core];
				}
				else
				{
					int p = processorOf[slot - 1];
					if (p < 0 || p > 62) return;
					mask = 1L << p;
				}
				Thread.BeginThreadAffinity();
			}
			if (CoreTopology.TieCurrentThread(mask) && on) { everTied = true; Interlocked.Increment(ref tied); }
		}
		catch (Exception) { }
	}

	private static void WorkerLoop(int number)
	{
		worker = true;
		slot = number;
		ApplyTie();
		try { CoreRuntime.InitThreadBuffers(); }
		catch (Exception e) { Rollback("worker start", e); }
		while (true)
		{
			wakes[number].Wait();
			if (tieApplied != tieEpoch) ApplyTie();
			Job j = current;
			if (j != null) Work(j, false);
		}
	}

	private static void Work(Job j, bool main)
	{
		while (true)
		{
			// the first Solo items (the large islands) are taken one at a time, the rest in batches
			int step = Volatile.Read(ref j.Cursor) < j.Solo ? 1 : j.Batch;
			int from = Interlocked.Add(ref j.Cursor, step) - step;
			if (from >= j.Count) return;
			int to = Math.Min(j.Count, from + step);
			int mine = slot < Environment.ProcessorCount + 2 ? slot * 16 : 0;
			holding[mine] = from;
			for (int i = from; i < to; i++)
			{
				try { j.Item(i); }
				catch (Exception e)
				{
					if (CoreSessionSafety.IsCollectionCorruption(e)) CoreSessionSafety.Abort("worker-collection-corruption", e);
					if (Interlocked.CompareExchange(ref j.Error, e, null) == null) j.ErrorItem = i;
				}
			}
			holding[mine] = -1;
			Interlocked.Add(ref j.Done, to - from);
			if (main) MainItems += to - from;
		}
	}

	// Runs item(0) .. item(count-1), each exactly once. Returns true when worker threads took part.
	public static bool For(int count, int batch, Action<int> item, string what) => For(count, batch, 0, item, what);

	public static bool For(int count, int batch, int solo, Action<int> item, string what)
	{
		if (count <= 0) return false;
		if (batch < 1) batch = 1;
		if (!Active || worker || CoreConveyors.OnConveyor || count <= batch) { for (int i = 0; i < count; i++) item(i); return false; }
		if (!started) Start();
		int active = ActiveWorkers;
		if (active == 0) { for (int i = 0; i < count; i++) item(i); return false; }

		if (tieApplied != tieEpoch) ApplyTie();
		var j = new Job { Item = item, Count = count, Batch = batch, Solo = Math.Min(solo, count) };
		current = j;
		int helpers = Math.Min(active, j.Solo + (count - j.Solo + batch - 1) / batch - 1);
		for (int k = 1; k <= helpers; k++) wakes[k].Release();
		Work(j, true);

		// workers may still be inside their last batch; meanwhile serve what they hand to the main thread.
		// Never Sleep here: a millisecond of sleep is a quarter of the whole phase.
		long waitFrom = System.Diagnostics.Stopwatch.GetTimestamp();
		var spin = new SpinWait();
		long begun = Environment.TickCount64; bool warned = false;
		while (Volatile.Read(ref j.Done) < count)
		{
			CoreRuntime.PumpMainThread();
			spin.SpinOnce(-1);
			if (!warned && Environment.TickCount64 - begun > 10000)
			{
				warned = true;
				Rollback(what + ": watchdog, a worker did not finish in 10 s|items=" + count + "|done=" + Volatile.Read(ref j.Done) + "|held=" + Holding(), null);
			}
			// A worker that is still alive must never overlap the next tick.
			// Stop this process without saving instead of abandoning its writes.
			if (warned && Environment.TickCount64 - begun > 12000)
				CoreSessionSafety.Abort("worker-timeout|phase=" + what + "|done=" + Volatile.Read(ref j.Done) + "/" + count, null);
		}
		MainWait += System.Diagnostics.Stopwatch.GetTimestamp() - waitFrom;
		current = null;
		ParallelJobs++; ParallelItems += count;
		if (j.Error != null) Rollback(what + ": exception in item " + j.ErrorItem, j.Error as Exception);
		return true;
	}

	public static void Rollback(string what, Exception error)
	{
		if (RolledBack) return;
		RolledBack = true;
		try { Logging.PublicLogger.Warn("DINGDONG_CORE_ROLLBACK|parallel mode is off until the end of the session|" + what + "|" + (error == null ? "" : error.ToString().Replace('\r', ' ').Replace('\n', ' '))); }
		catch (Exception) { }
	}
}
