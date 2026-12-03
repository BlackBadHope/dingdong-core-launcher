using System;
using System.Diagnostics;
using System.Threading;
using System.Runtime.InteropServices;
using Terraria.ModLoader;

namespace DingDongCore;

// A collection whose invariants were destroyed cannot be repaired by changing
// lanes. Do not let the game's ignoreErrors catches turn this into a live save.
public static class CoreSessionSafety
{
	private static int aborting;
	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool TerminateProcess(IntPtr process, uint exitCode);
	private static void ExitWithoutCallbacks()
	{
		if (OperatingSystem.IsWindows())
		{
			TerminateProcess(new IntPtr(-1), 70);
		}
		else
		{
			try { Process.GetCurrentProcess().Kill(); } catch (Exception) { }
			Environment.FailFast("DINGDONG_CORE_SESSION_ABORT|exit=70|save=False|restartRequired=True");
		}
	}
	private static void ExitAfterGrace() { Thread.Sleep(1000); ExitWithoutCallbacks(); }
	public static bool IsCollectionCorruption(Exception error)
	{
		return error is InvalidOperationException && error.Message != null
			&& (error.Message.IndexOf("non-concurrent collections", StringComparison.OrdinalIgnoreCase) >= 0
				|| error.Message.IndexOf("concurrent update", StringComparison.OrdinalIgnoreCase) >= 0
				|| error.StackTrace != null && error.StackTrace.IndexOf("ThrowInvalidOperationException_ConcurrentOperationsNotSupported", StringComparison.Ordinal) >= 0);
	}

	public static void Abort(string reason, Exception error)
	{
		if (Interlocked.Exchange(ref aborting, 1) == 0)
		{
			// ProcessExit handlers may wait for the very game lock that failed.
			// Bound even the fatal logger; do not run shutdown/save callbacks.
			new Thread(ExitAfterGrace) { IsBackground = true, Name = "DingDong safety exit" }.Start();
			try { Logging.PublicLogger.Fatal("DINGDONG_CORE_SESSION_ABORT|exit=70|save=False|restartRequired=True|" + reason + "|" + error); } catch (Exception) { }
		}
		// No Thread.Abort, no abandoned worker followed by new ticks, no save or
		// world-unload callbacks on damaged state. No crash dump is requested.
		ExitWithoutCallbacks();
	}
}
