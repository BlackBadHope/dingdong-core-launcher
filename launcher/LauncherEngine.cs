using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DingDongCore;

namespace DingDongLauncher;

public enum EngineMode
{
	CorePatched,
	SafeFallback
}

public sealed record PreparedEngine(
	EngineMode Mode,
	string EngineDir,
	string DotnetExePath,
	string TmlDllPath,
	string SteamTmlVersion,
	string SteamTmlSha256,
	bool ReusedCache,
	double BuildSeconds);

public sealed record KitInfo(
	string KitDir,
	string RulesPath,
	string PinnedVersion,
	string PinnedSha256,
	long PinnedBytes,
	List<string> RequiredWorkshopIds,
	List<string> EnabledModNames,
	List<string> ModConfigFiles);

public static class LauncherEngine
{
	public const string LauncherVersion = "0.2.0";
	public const string ModPackName = "DingDong-Continental-Overhaul";
	public const string ReleasesUrl = "https://github.com/BlackBadHope/dingdong-core-launcher/releases";
	public const string CollectionSteamUrl = "steam://url/CommunityFilePage/3849932230";
	public const string CollectionWebUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=3849932230";

	public static string GetDefaultEngineRoot() =>
		Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DingDongEngine");

	public static KitInfo ExtractEmbeddedKit(string engineRoot)
	{
		string kitDir = Path.Combine(engineRoot, "kit", LauncherVersion);
		Directory.CreateDirectory(kitDir);

		Assembly asm = typeof(LauncherEngine).Assembly;
		string[] resNames = asm.GetManifestResourceNames();
		var modConfigFiles = new List<string>();

		foreach (string name in resNames)
		{
			if (!name.StartsWith("Kit/", StringComparison.Ordinal))
				continue;

			string rel = name["Kit/".Length..].Replace('/', Path.DirectorySeparatorChar);
			string dest = Path.Combine(kitDir, rel);
			string? parent = Path.GetDirectoryName(dest);
			if (!string.IsNullOrEmpty(parent))
				Directory.CreateDirectory(parent);

			using Stream src = asm.GetManifestResourceStream(name)
				?? throw new InvalidOperationException("Missing embedded resource: " + name);
			using var ms = new MemoryStream();
			src.CopyTo(ms);
			byte[] data = ms.ToArray();

			bool needWrite = true;
			if (File.Exists(dest) && new FileInfo(dest).Length == data.Length)
			{
				byte[] existingHash = SHA256.HashData(File.ReadAllBytes(dest));
				byte[] newHash = SHA256.HashData(data);
				if (existingHash.SequenceEqual(newHash))
					needWrite = false;
			}
			if (needWrite)
				File.WriteAllBytes(dest, data);

			if (name.StartsWith("Kit/modpack/ModConfigs/", StringComparison.Ordinal))
				modConfigFiles.Add(dest);
		}

		string rulesPath = Path.Combine(kitDir, "rules.json");
		var rulesNode = JsonNode.Parse(File.ReadAllText(rulesPath))!;
		var pin = rulesNode["pin"]!;
		string pinnedVer = (string)pin["tModLoader"]!;
		string pinnedSha = (string)pin["sha256"]!;
		long pinnedBytes = (long)pin["bytes"]!;

		string installPath = Path.Combine(kitDir, "modpack", "install.txt");
		var ids = File.ReadAllLines(installPath)
			.Select(l => l.Trim())
			.Where(l => l.Length > 0 && l.All(char.IsDigit))
			.Distinct(StringComparer.Ordinal)
			.ToList();

		string enabledPath = Path.Combine(kitDir, "modpack", "enabled.json");
		var enabledNames = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(enabledPath)) ?? new List<string>();

		return new KitInfo(kitDir, rulesPath, pinnedVer, pinnedSha, pinnedBytes, ids, enabledNames, modConfigFiles);
	}

	public static bool MatchesPinnedTml(string steamTmlDir, KitInfo kit, out string actualSha, out string actualVer)
	{
		string dll = Path.Combine(steamTmlDir, "tModLoader.dll");
		actualSha = CoreBuild.Sha256(dll);
		actualVer = CoreBuild.InformationalVersion(dll);
		long bytes = new FileInfo(dll).Length;
		return string.Equals(actualSha, kit.PinnedSha256, StringComparison.OrdinalIgnoreCase) &&
		       bytes == kit.PinnedBytes;
	}

	public static PreparedEngine PrepareEngine(
		string steamTmlDir,
		string engineRoot,
		KitInfo kit,
		bool forceFallbackForTest = false,
		Action<string>? onProgress = null)
	{
		var sw = Stopwatch.StartNew();
		string steamDll = Path.Combine(steamTmlDir, "tModLoader.dll");
		string actualSha;
		string actualVer;
		bool pinMatch;
		if (forceFallbackForTest)
		{
			actualSha = CoreBuild.Sha256(steamDll);
			actualVer = CoreBuild.InformationalVersion(steamDll);
			pinMatch = false;
		}
		else
		{
			pinMatch = MatchesPinnedTml(steamTmlDir, kit, out actualSha, out actualVer);
		}

		string profileDir = Path.Combine(engineRoot, forceFallbackForTest ? "profile-fallback" : "profile");
		Directory.CreateDirectory(profileDir);
		string stampPath = Path.Combine(profileDir, "build_stamp.json");
		string desiredMode = pinMatch ? "core" : "fallback";

		// Check fast cache reuse (< 0.5s startup)
		if (File.Exists(stampPath) && File.Exists(Path.Combine(profileDir, "tModLoader.dll")))
		{
			try
			{
				var stamp = JsonNode.Parse(File.ReadAllText(stampPath));
				if (string.Equals((string?)stamp?["steamSha256"], actualSha, StringComparison.OrdinalIgnoreCase) &&
				    string.Equals((string?)stamp?["launcherVersion"], LauncherVersion, StringComparison.Ordinal) &&
				    string.Equals((string?)stamp?["mode"], desiredMode, StringComparison.Ordinal) &&
				    string.Equals((string?)stamp?["steamDir"], Path.GetFullPath(steamTmlDir), StringComparison.OrdinalIgnoreCase))
				{
					EnsureJunctionsAndRuntimeFiles(steamTmlDir, profileDir, writeRuntimeConfig: !pinMatch);
					return new PreparedEngine(
						pinMatch ? EngineMode.CorePatched : EngineMode.SafeFallback,
						profileDir,
						ResolveDotnetExe(profileDir, steamTmlDir),
						Path.Combine(profileDir, "tModLoader.dll"),
						actualVer,
						actualSha,
						ReusedCache: true,
						BuildSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2));
				}
			}
			catch { }
		}

		// P0-3: Clean stale root files in profileDir before rebuilding or switching CorePatched <-> SafeFallback
		// (strictly regular files in profile root — never traverses Junction folders!).
		CleanProfileRootFiles(profileDir);

		if (pinMatch)
		{
			onProgress?.Invoke("Building isolated x10 Core Engine (58 rules)...");
			CoreBuild.Build(steamTmlDir, profileDir, kit.RulesPath, launchable: true);
		}
		else
		{
			onProgress?.Invoke("Preparing Safe Fallback isolated profile with RAM optimization...");
			File.Copy(steamDll, Path.Combine(profileDir, "tModLoader.dll"), overwrite: true);
			foreach (string f in new[] { "tModLoader.pdb", "tModLoader.deps.json", "tModLoader.runtimeconfig.json", "tModLoader.runtimeconfig.dev.json" })
			{
				string src = Path.Combine(steamTmlDir, f);
				if (File.Exists(src))
					File.Copy(src, Path.Combine(profileDir, f), overwrite: true);
			}
			EnsureJunctionsAndRuntimeFiles(steamTmlDir, profileDir, writeRuntimeConfig: true);
		}

		var stampObj = new
		{
			launcherVersion = LauncherVersion,
			mode = desiredMode,
			steamDir = Path.GetFullPath(steamTmlDir),
			steamSha256 = actualSha,
			steamVersion = actualVer,
			preparedUtc = DateTime.UtcNow.ToString("O")
		};
		File.WriteAllText(stampPath, JsonSerializer.Serialize(stampObj, new JsonSerializerOptions { WriteIndented = true }));

		return new PreparedEngine(
			pinMatch ? EngineMode.CorePatched : EngineMode.SafeFallback,
			profileDir,
			ResolveDotnetExe(profileDir, steamTmlDir),
			Path.Combine(profileDir, "tModLoader.dll"),
			actualVer,
			actualSha,
			ReusedCache: false,
			BuildSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2));
	}

	private static void CleanProfileRootFiles(string profileDir)
	{
		if (!Directory.Exists(profileDir)) return;
		foreach (string file in Directory.GetFiles(profileDir))
		{
			File.Delete(file);
		}
	}

	private static void EnsureJunctionsAndRuntimeFiles(string steamTmlDir, string profileDir, bool writeRuntimeConfig)
	{
		foreach (string dirName in new[] { "Libraries", "Content", "dotnet", "LaunchUtils" })
		{
			string target = Path.Combine(steamTmlDir, dirName);
			if (!Directory.Exists(target)) continue;
			NtfsJunction.CreateOrReplace(Path.Combine(profileDir, dirName), target, profileDir);
		}

		File.WriteAllText(Path.Combine(profileDir, "steam_appid.txt"), SteamLocator.TmlAppId);

		if (writeRuntimeConfig)
		{
			string rcPath = Path.Combine(profileDir, "tModLoader.runtimeconfig.json");
			if (File.Exists(rcPath))
			{
				var rcRoot = JsonNode.Parse(File.ReadAllText(rcPath))!;
				if (rcRoot["runtimeOptions"]?["configProperties"] is JsonObject props)
				{
					props["System.GC.Server"] = false;
					props["System.GC.Concurrent"] = true;
					props["System.GC.ConserveMemory"] = 5;
					props["System.GC.RetainVM"] = false;
					File.WriteAllText(rcPath, rcRoot.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
				}
			}
		}
	}

	private static string ResolveDotnetExe(string profileDir, string steamTmlDir)
	{
		string exeName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
		string inProfile = Path.Combine(profileDir, "dotnet", exeName);
		if (File.Exists(inProfile)) return inProfile;
		string inSteam = Path.Combine(steamTmlDir, "dotnet", exeName);
		if (File.Exists(inSteam)) return inSteam;
		return exeName;
	}

	public static void StageModPack(string tmlDocsDir, KitInfo kit, bool soloMode)
	{
		string modsDir = Path.Combine(tmlDocsDir, "Mods");
		string modPackRoot = Path.Combine(modsDir, "ModPacks", ModPackName);
		string modPackConfigs = Path.Combine(modPackRoot, "ModConfigs");
		string liveConfigsDir = Path.Combine(tmlDocsDir, "ModConfigs");

		Directory.CreateDirectory(modsDir);
		Directory.CreateDirectory(modPackConfigs);
		Directory.CreateDirectory(liveConfigsDir);

		string kitModpack = Path.Combine(kit.KitDir, "modpack");
		File.Copy(Path.Combine(kitModpack, "install.txt"), Path.Combine(modPackRoot, "install.txt"), overwrite: true);
		File.Copy(Path.Combine(kitModpack, "enabled.json"), Path.Combine(modPackRoot, "enabled.json"), overwrite: true);

		// One-time backup of player's original Mods/enabled.json
		string liveEnabled = Path.Combine(modsDir, "enabled.json");
		string liveEnabledBak = liveEnabled + ".before-dingdong.bak";
		if (File.Exists(liveEnabled) && !File.Exists(liveEnabledBak))
			File.Copy(liveEnabled, liveEnabledBak, overwrite: false);

		if (soloMode)
		{
			File.WriteAllText(liveEnabled, "[\n  \"DingDongBiomeHomes\"\n]\n", new UTF8Encoding(false));
		}
		else
		{
			File.Copy(Path.Combine(kitModpack, "enabled.json"), liveEnabled, overwrite: true);
		}

		// Copy 6 ModConfigs into both ModPack folder and live ModConfigs with one-time backup
		foreach (string cfg in kit.ModConfigFiles)
		{
			string fileName = Path.GetFileName(cfg);
			File.Copy(cfg, Path.Combine(modPackConfigs, fileName), overwrite: true);

			string liveDest = Path.Combine(liveConfigsDir, fileName);
			string liveBak = liveDest + ".before-dingdong.bak";
			if (File.Exists(liveDest) && !File.Exists(liveBak))
				File.Copy(liveDest, liveBak, overwrite: false);
			File.Copy(cfg, liveDest, overwrite: true);
		}
	}

	public static ProcessStartInfo BuildLaunchProcessInfo(PreparedEngine engine)
	{
		var psi = new ProcessStartInfo
		{
			FileName = engine.DotnetExePath,
			WorkingDirectory = engine.EngineDir,
			UseShellExecute = false,
			CreateNoWindow = true
		};
		// Use ArgumentList (safe against spaces and Cyrillic in Windows user profile paths)
		psi.ArgumentList.Add("tModLoader.dll");
		psi.Environment["DOTNET_gcServer"] = "0";
		psi.Environment["DOTNET_GCConserveMemory"] = "5";
		psi.Environment["DOTNET_GCRetainVM"] = "0";
		psi.Environment["SteamAppId"] = SteamLocator.TmlAppId;
		psi.Environment["SteamGameId"] = SteamLocator.TmlAppId;
		return psi;
	}

	public static bool IsSteamRunning()
	{
		try { return Process.GetProcessesByName("steam").Length > 0; }
		catch { return false; }
	}

	public static void OpenUrl(string url)
	{
		Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
	}
}
