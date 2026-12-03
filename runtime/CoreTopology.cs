using System;
using System.Runtime.InteropServices;

namespace DingDongCore;

// What the processor is made of (Windows): which logical processors belong to the fast physical cores, which are
// the second logical processor of such a core, and which belong to the slower cores. Read once from
// GetLogicalProcessorInformationEx(RelationProcessorCore); a core's EfficiencyClass is highest for the fastest
// cores. On a processor with one kind of core everything is "fast". Anything unexpected leaves Known = false and the
// scheduler falls back to untied workers.
public static class CoreTopology
{
	public static readonly bool Known;
	public static readonly int[] FastFirst = new int[0];   // first logical processor of every fast physical core
	public static readonly int[] FastSecond = new int[0];  // second logical processor of the same cores, same order (-1 when a core has none)
	public static readonly int[] Slow = new int[0];        // logical processors of the slower cores

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref int length);

	[DllImport("kernel32.dll")]
	private static extern int GetCurrentProcessorNumber();

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool SetProcessInformation(IntPtr process, int informationClass, IntPtr information, int size);

	[DllImport("kernel32.dll")]
	private static extern IntPtr GetCurrentThread();

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern UIntPtr SetThreadAffinityMask(IntPtr thread, UIntPtr mask);

	// Ties the calling thread to the logical processors of the mask; false when Windows refused.
	public static bool TieCurrentThread(long mask)
	{
		if (mask == 0 || !OperatingSystem.IsWindows()) return false;
		try { return SetThreadAffinityMask(GetCurrentThread(), (UIntPtr)(ulong)mask) != UIntPtr.Zero; }
		catch (Exception) { return false; }
	}

	private static readonly bool[] slowTable = new bool[64];

	// true when the calling thread is on one of the slower cores right now
	public static bool OnSlowNow()
	{
		if (!Known || Slow.Length == 0) return false;
		try { int c = GetCurrentProcessorNumber(); return c >= 0 && c < 64 && slowTable[c]; }
		catch (Exception) { return false; }
	}

	// Tells Windows not to treat this process as one that may run slower or with a coarse timer when its window is
	// not in front: PROCESS_POWER_THROTTLING_STATE { Version = 1, ControlMask = EXECUTION_SPEED | IGNORE_TIMER_RESOLUTION,
	// StateMask = 0 }. A setting of this process only, gone when the process ends.
	public static bool NoPowerThrottling() => PowerThrottling(false);

	// managed = true hands the decision back to Windows (ControlMask = 0), false switches throttling off for this process
	public static bool PowerThrottling(bool managed)
	{
		if (!OperatingSystem.IsWindows()) return false;
		IntPtr state = IntPtr.Zero;
		try
		{
			state = Marshal.AllocHGlobal(12);
			Marshal.WriteInt32(state, 0, 1); Marshal.WriteInt32(state, 4, managed ? 0 : 0x1 | 0x4); Marshal.WriteInt32(state, 8, 0);
			return SetProcessInformation(System.Diagnostics.Process.GetCurrentProcess().Handle, 4, state, 12);
		}
		catch (Exception) { return false; }
		finally { if (state != IntPtr.Zero) Marshal.FreeHGlobal(state); }
	}

	static CoreTopology()
	{
		try
		{
			if (!OperatingSystem.IsWindows()) return;
			int length = 0;
			GetLogicalProcessorInformationEx(0, IntPtr.Zero, ref length);
			if (length <= 0 || length > 1 << 20) return;
			IntPtr buffer = Marshal.AllocHGlobal(length);
			try
			{
				if (!GetLogicalProcessorInformationEx(0, buffer, ref length)) return;
				// SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX: Relationship (4), Size (4), then PROCESSOR_RELATIONSHIP:
				// Flags (1), EfficiencyClass (1), Reserved (20), GroupCount (2), GROUP_AFFINITY { Mask (8), Group (2), ... }
				int cores = 0, best = 0;
				for (int at = 0; at + 48 <= length;)
				{
					int size = Marshal.ReadInt32(buffer, at + 4);
					if (size <= 0) break;
					if (Marshal.ReadInt32(buffer, at) == 0 && Marshal.ReadInt16(buffer, at + 40) == 0) { cores++; best = Math.Max(best, Marshal.ReadByte(buffer, at + 9)); }
					at += size;
				}
				if (cores == 0) return;
				int[] first = new int[cores], second = new int[cores], slow = new int[64];
				int fastN = 0, slowN = 0;
				for (int at = 0; at + 48 <= length;)
				{
					int size = Marshal.ReadInt32(buffer, at + 4);
					if (size <= 0) break;
					if (Marshal.ReadInt32(buffer, at) == 0 && Marshal.ReadInt16(buffer, at + 40) == 0)
					{
						long mask = Marshal.ReadInt64(buffer, at + 32);
						bool fast = Marshal.ReadByte(buffer, at + 9) == best;
						int found = 0;
						for (int bit = 0; bit < 63; bit++)
						{
							if ((mask & (1L << bit)) == 0) continue;
							if (!fast) { if (slowN < slow.Length) slow[slowN++] = bit; }
							else if (found == 0) { first[fastN] = bit; second[fastN] = -1; }
							else if (found == 1) second[fastN] = bit;
							found++;
						}
						if (fast && found > 0) fastN++;
					}
					at += size;
				}
				if (fastN == 0) return;
				// second logical processors: only the real ones, keeping the order of the cores
				int secondN = 0;
				for (int k = 0; k < fastN; k++) if (second[k] >= 0) secondN++;
				FastFirst = new int[fastN]; Array.Copy(first, FastFirst, fastN);
				FastSecond = new int[secondN == fastN ? fastN : 0];
				if (FastSecond.Length > 0) Array.Copy(second, FastSecond, fastN);
				Slow = new int[slowN]; Array.Copy(slow, Slow, slowN);
				for (int k = 0; k < slowN; k++) slowTable[slow[k]] = true;
				Known = true;
			}
			finally { Marshal.FreeHGlobal(buffer); }
		}
		catch (Exception) { Known = false; }
	}
}
