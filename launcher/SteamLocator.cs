using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DingDongLauncher;

public sealed record SteamLocation(string SteamRoot, string LibraryRoot, string TmlDir, string WorkshopDir);

public sealed record ModScanResult(
	int TotalRequired,
	int InstalledCount,
	bool DingDongInstalled,
	List<string> MissingIds);

public static class SteamLocator
{
	public const string TmlAppId = "1281930";
	public const string DingDongWorkshopId = "3849929136";
	public const string CollectionWorkshopId = "3849932230";

	public static string GetTmlDocumentsDir() =>
		Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "Terraria", "tModLoader");

	public static SteamLocation? Discover(string? explicitTmlDir = null)
	{
		if (!string.IsNullOrWhiteSpace(explicitTmlDir))
		{
			string full = Path.GetFullPath(explicitTmlDir);
			if (IsValidTmlDir(full))
			{
				string libRoot = InferLibraryRoot(full);
				return new SteamLocation(
					FindSteamRoot() ?? libRoot,
					libRoot,
					full,
					Path.Combine(libRoot, "steamapps", "workshop", "content", TmlAppId));
			}
		}

		string? steamRoot = FindSteamRoot();
		if (steamRoot != null)
		{
			string vdf = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
			var libs = ParseLibraryFolders(vdf, steamRoot);

			// First pass: prefer the library explicitly listing app 1281930.
			foreach (var (path, hasTmlApp) in libs.OrderByDescending(l => l.hasTmlApp))
			{
				string tml = Path.Combine(path, "steamapps", "common", "tModLoader");
				if (IsValidTmlDir(tml))
				{
					return new SteamLocation(
						steamRoot,
						path,
						tml,
						Path.Combine(path, "steamapps", "workshop", "content", TmlAppId));
				}
			}
		}

		// Last-resort standard drive probe
		foreach (string drive in new[] { "C", "D", "E", "F" })
		{
			foreach (string rel in new[] { @"Program Files (x86)\Steam", @"Steam", @"SteamLibrary", @"Games\SteamLibrary" })
			{
				string lib = Path.Combine(drive + @":\", rel);
				string tml = Path.Combine(lib, "steamapps", "common", "tModLoader");
				if (IsValidTmlDir(tml))
				{
					return new SteamLocation(
						steamRoot ?? lib,
						lib,
						tml,
						Path.Combine(lib, "steamapps", "workshop", "content", TmlAppId));
				}
			}
		}

		return null;
	}

	public static bool IsValidTmlDir(string? dir) =>
		!string.IsNullOrWhiteSpace(dir) &&
		File.Exists(Path.Combine(dir, "tModLoader.dll"));

	public static string? FindSteamRoot()
	{
		try
		{
			using var hkcu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
			if (hkcu?.GetValue("SteamPath") is string p1 && !string.IsNullOrWhiteSpace(p1))
			{
				string norm = p1.Replace('/', '\\').TrimEnd('\\');
				if (Directory.Exists(norm)) return norm;
			}
		}
		catch { }

		try
		{
			using var hklm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
			if (hklm?.GetValue("InstallPath") is string p2 && !string.IsNullOrWhiteSpace(p2))
			{
				string norm = p2.Replace('/', '\\').TrimEnd('\\');
				if (Directory.Exists(norm)) return norm;
			}
		}
		catch { }

		string def = @"C:\Program Files (x86)\Steam";
		return Directory.Exists(def) ? def : null;
	}

	public static List<(string path, bool hasTmlApp)> ParseLibraryFolders(string vdfPath, string fallbackSteamRoot)
	{
		var result = new List<(string path, bool hasTmlApp)>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		if (File.Exists(vdfPath))
		{
			string[] lines = File.ReadAllLines(vdfPath);
			string? curPath = null;
			bool curHasTml = false;
			int depth = 0;
			bool inApps = false;

			var pathRe = new Regex("^\\s*\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase);
			var appRe = new Regex("^\\s*\"" + TmlAppId + "\"\\s+\"", RegexOptions.IgnoreCase);

			void Flush()
			{
				if (!string.IsNullOrWhiteSpace(curPath))
				{
					string unescaped = curPath.Replace(@"\\", @"\").Replace('/', '\\').TrimEnd('\\');
					if (seen.Add(unescaped))
						result.Add((unescaped, curHasTml));
				}
				curPath = null;
				curHasTml = false;
				inApps = false;
			}

			foreach (string raw in lines)
			{
				string line = raw.Trim();
				if (line == "{")
				{
					depth++;
					continue;
				}
				if (line == "}")
				{
					if (inApps && depth == 3) inApps = false;
					if (depth == 2) Flush();
					depth = Math.Max(0, depth - 1);
					continue;
				}
				if (depth == 2)
				{
					var m = pathRe.Match(line);
					if (m.Success) curPath = m.Groups[1].Value;
					else if (line.Equals("\"apps\"", StringComparison.OrdinalIgnoreCase)) inApps = true;
				}
				else if (depth == 3 && inApps)
				{
					if (appRe.IsMatch(line)) curHasTml = true;
				}
			}
			Flush();
		}

		if (seen.Add(fallbackSteamRoot))
			result.Add((fallbackSteamRoot, false));

		return result;
	}

	public static ModScanResult ScanInstalledMods(
		string? workshopDir,
		string tmlDocsDir,
		IReadOnlyList<string> requiredIds,
		IReadOnlyList<string> enabledModNames)
	{
		var installedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		// 1. Collect non-empty .tmod internal names from local Documents/My Games/Terraria/tModLoader/Mods
		string localModsDir = Path.Combine(tmlDocsDir, "Mods");
		if (Directory.Exists(localModsDir))
		{
			foreach (string f in Directory.EnumerateFiles(localModsDir, "*.tmod", SearchOption.TopDirectoryOnly))
			{
				try
				{
					if (new FileInfo(f).Length > 0)
						installedNames.Add(Path.GetFileNameWithoutExtension(f));
				}
				catch { }
			}
		}

		// 2. Collect non-empty .tmod internal names from Workshop 1281930/<id> (all version subfolders)
		var wsFoundIds = new HashSet<string>(StringComparer.Ordinal);
		if (!string.IsNullOrWhiteSpace(workshopDir) && Directory.Exists(workshopDir))
		{
			foreach (string id in requiredIds)
			{
				string modDir = Path.Combine(workshopDir, id);
				if (!Directory.Exists(modDir)) continue;
				try
				{
					bool any = false;
					foreach (string f in Directory.EnumerateFiles(modDir, "*.tmod", SearchOption.AllDirectories))
					{
						if (new FileInfo(f).Length > 0)
						{
							installedNames.Add(Path.GetFileNameWithoutExtension(f));
							any = true;
						}
					}
					if (any) wsFoundIds.Add(id);
				}
				catch { }
			}
		}

		// Exact element-wise union over the 72 enabled mod names (0 double-counting, 0 third-party mod pollution).
		int total = enabledModNames.Count > 0 ? enabledModNames.Count : requiredIds.Count;
		int installedCount;
		var missing = new List<string>();

		if (enabledModNames.Count > 0)
		{
			installedCount = 0;
			foreach (string name in enabledModNames)
			{
				if (installedNames.Contains(name))
					installedCount++;
				else
					missing.Add(name);
			}
		}
		else
		{
			installedCount = wsFoundIds.Count;
			foreach (string id in requiredIds)
				if (!wsFoundIds.Contains(id)) missing.Add(id);
		}

		bool dingDongInstalled = installedNames.Contains("DingDongBiomeHomes") || wsFoundIds.Contains(DingDongWorkshopId);
		return new ModScanResult(total, installedCount, dingDongInstalled, missing);
	}

	private static string InferLibraryRoot(string tmlDir)
	{
		var di = new DirectoryInfo(tmlDir);
		if (di.Parent?.Name.Equals("common", StringComparison.OrdinalIgnoreCase) == true &&
		    di.Parent.Parent?.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase) == true &&
		    di.Parent.Parent.Parent != null)
		{
			return di.Parent.Parent.Parent.FullName;
		}
		return di.Parent?.FullName ?? tmlDir;
	}
}
