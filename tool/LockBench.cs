using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace DingDongCore;

// Price of the R2 protection in one thread: an uncontended Monitor.Enter/Exit pair in the shape the lock rule emits
// (try / finally with a `taken` flag), against the same loop without the lock. Five rounds, best of each.
static class LockBench
{
	static readonly object Gate = new object();
	static int sink;

	[MethodImpl(MethodImplOptions.NoInlining)]
	static int Plain(int x) { sink += x; return sink; }

	[MethodImpl(MethodImplOptions.NoInlining)]
	static int Locked(int x)
	{
		bool taken = false;
		try { Monitor.Enter(Gate, ref taken); sink += x; return sink; }
		finally { if (taken) Monitor.Exit(Gate); }
	}

	public static int Run()
	{
		const int n = 50_000_000;
		double bestPlain = double.MaxValue, bestLocked = double.MaxValue;
		for (int round = 0; round < 6; round++)
		{
			var sw = Stopwatch.StartNew(); for (int i = 0; i < n; i++) Plain(i); sw.Stop();
			if (round > 0) bestPlain = Math.Min(bestPlain, sw.Elapsed.TotalMilliseconds * 1e6 / n);
			sw.Restart(); for (int i = 0; i < n; i++) Locked(i); sw.Stop();
			if (round > 0) bestLocked = Math.Min(bestLocked, sw.Elapsed.TotalMilliseconds * 1e6 / n);
		}
		Console.WriteLine($"lockbench: plain call {bestPlain:0.00} ns, locked call {bestLocked:0.00} ns, price of the lock {bestLocked - bestPlain:0.00} ns per call (one thread, no contention, {Environment.ProcessorCount} logical processors)");
		return 0;
	}
}