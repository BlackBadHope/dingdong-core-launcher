// DingDongCore: makes a rewritten COPY of tModLoader.dll in a separate launch folder.
// The Steam folder is only read. Rollback = start the ordinary game.
//
//   DingDongCore info    <tModLoader.dll>
//   DingDongCore build   --steam <tModLoader dir> --out <launch dir> --rules <rules.json> [--launchable]
//   DingDongCore diff    <a.dll> <b.dll> [--out report.txt]
//   DingDongCore il      <dll> <Type::Method> [paramCount]
//   DingDongCore members <dll> <Type>
//   DingDongCore compare <sumsA.log> <sumsB.log> [--strict-rng] [--out report.json]
//   DingDongCore jitcheck --core <launch dir> --steam <tModLoader dir>
using System.Text;

namespace DingDongCore;

public static class Program
{
	public const string ToolVersion = "0.5.0-R5";

	static int Main(string[] args)
	{
		Console.OutputEncoding = Encoding.UTF8;
		if (args.Length == 0) { Console.Error.WriteLine("usage: info | build | diff | il | members | compare"); return 64; }
		try
		{
			switch (args[0])
			{
				case "info": return CoreBuild.Info(args[1]);
				case "build": return CoreBuild.Build(Opt(args, "--steam"), Opt(args, "--out"), Opt(args, "--rules"), args.Contains("--launchable"));
				case "diff": return IlDiff.Run(args[1], args[2], Opt(args, "--out"));
				case "il": return IlDump.Method(args[1], args[2], args.Length > 3 ? int.Parse(args[3]) : -1);
				case "members": return IlDump.Members(args[1], args[2]);
				case "compare": return SumCompare.Run(args[1], args[2], args.Contains("--strict-rng"), Opt(args, "--out"));
				case "jitcheck": return JitCheck.Run(Opt(args, "--core"), Opt(args, "--steam"));
				case "lockbench": return LockBench.Run();
				case "callers": return IlDump.Callers(args[1], args[2]);
				case "sitelines": return IlDump.SiteLines(args[1], args[2]);
				case "fielduse": return IlDump.FieldUse(args[1], args[2]);
				case "patchlimits": return PatchLimits.Run(Opt(args, "--in"), Opt(args, "--out"), Opt(args, "--steam"), Opt(args, "--rules-old"), Opt(args, "--rules-new"));
				case "limitaudit": return LimitAudit.Run(Opt(args, "--dll"), Opt(args, "--rules"), Opt(args, "--out"), Opt(args, "--mods"), Opt(args, "--known"));
				case "devcensus": return ModCensus.Run(Opt(args, "--mods"), Opt(args, "--out"), args.Contains("--draw") ? Opt(args, "--draw") : null);
				case "ramcensus": return RamCensus.Run(Opt(args, "--mods"), Opt(args, "--out"));
				case "ramtest": return RamTest.Run(Opt(args, "--core"), Opt(args, "--steam"));
				default: Console.Error.WriteLine("unknown command " + args[0]); return 64;
			}
		}
		catch (CoreException ex) { Console.Error.WriteLine("REFUSED: " + ex.Message); return 2; }
	}

	static string Opt(string[] args, string name)
	{
		int i = Array.IndexOf(args, name);
		return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
	}
}

public sealed class CoreException : Exception { public CoreException(string message) : base(message) { } }
