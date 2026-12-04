using System.Text.Json;
using System.Text.Json.Nodes;
using DingDongCore;

namespace DingDongLauncher;

public static class SelfTestRunner
{
	public static int Run(string targetDir, string? explicitTmlDir)
	{
		string root = Path.GetFullPath(targetDir);
		Directory.CreateDirectory(root);
		var checks = new Dictionary<string, object>();
		bool allPass = true;

		void Record(string name, bool pass, object detail)
		{
			checks[name] = new { pass, detail };
			if (!pass) allPass = false;
		}

		try
		{
			// 1. Steam discovery
			var steam = SteamLocator.Discover(explicitTmlDir);
			Record("steam_discovery", steam != null, steam == null
				? (object)"not found"
				: new { steam.SteamRoot, steam.LibraryRoot, steam.TmlDir, steam.WorkshopDir });
			if (steam == null)
				return WriteReport(root, false, checks);

			// 2. Embedded kit extraction
			var kit = LauncherEngine.ExtractEmbeddedKit(Path.Combine(root, "engine"));
			bool kitOk = File.Exists(kit.RulesPath) &&
			             kit.RequiredWorkshopIds.Count == 72 &&
			             kit.ModConfigFiles.Count == 6;
			Record("kit_extract", kitOk, new
			{
				kit.PinnedVersion,
				kit.PinnedSha256,
				requiredIds = kit.RequiredWorkshopIds.Count,
				modConfigs = kit.ModConfigFiles.Count
			});

			// 3. NTFS Junction roundtrip (create -> read file -> safe non-recursive delete -> Steam untouched)
			string jRoot = Path.Combine(root, "junction-test");
			Directory.CreateDirectory(jRoot);
			string jLink = Path.Combine(jRoot, "Content");
			string steamContent = Path.Combine(steam.TmlDir, "Content");
			string jMode = NtfsJunction.CreateOrReplace(jLink, steamContent, jRoot);
			bool isReparse = NtfsJunction.IsReparsePoint(jLink);
			int visibleEntries = Directory.EnumerateFileSystemEntries(jLink).Take(5).Count();
			NtfsJunction.SafeDelete(jLink, jRoot);
			bool deletedClean = !Directory.Exists(jLink) && Directory.Exists(steamContent) &&
			                    Directory.EnumerateFileSystemEntries(steamContent).Any();
			Record("junction_roundtrip", visibleEntries > 0 && deletedClean && (jMode == "junction" || jMode == "symlink"), new
			{
				mode = jMode,
				isReparse,
				visibleEntries,
				deletedClean
			});

			// 4. Core build in-process
			string steamDll = Path.Combine(steam.TmlDir, "tModLoader.dll");
			string steamShaBefore = CoreBuild.Sha256(steamDll);
			var engine = LauncherEngine.PrepareEngine(steam.TmlDir, Path.Combine(root, "engine"), kit);
			string steamShaAfter = CoreBuild.Sha256(steamDll);
			string rcText = File.ReadAllText(Path.Combine(engine.EngineDir, "tModLoader.runtimeconfig.json"));
			string appIdText = File.ReadAllText(Path.Combine(engine.EngineDir, "steam_appid.txt")).Trim();
			var psi = LauncherEngine.BuildLaunchProcessInfo(engine);
			bool coreOk = engine.Mode == EngineMode.CorePatched &&
			              steamShaBefore == steamShaAfter &&
			              rcText.Contains("System.GC.ConserveMemory") &&
			              appIdText == SteamLocator.TmlAppId &&
			              psi.Environment["DOTNET_GCConserveMemory"] == "5" &&
			              psi.Environment["DOTNET_gcServer"] == "0" &&
			              psi.Environment["DOTNET_GCRetainVM"] == "0" &&
			              File.Exists(engine.DotnetExePath);
			Record("core_build", coreOk, new
			{
				mode = engine.Mode.ToString(),
				engine.BuildSeconds,
				engine.ReusedCache,
				steamUntouched = steamShaBefore == steamShaAfter,
				steamAppId = appIdText,
				dotnetExists = File.Exists(engine.DotnetExePath)
			});

			// 5. Fallback simulation (future tML 2026.11+ mismatch)
			var fb = LauncherEngine.PrepareEngine(steam.TmlDir, Path.Combine(root, "engine"), kit, forceFallbackForTest: true);
			var fbRc = JsonNode.Parse(File.ReadAllText(Path.Combine(fb.EngineDir, "tModLoader.runtimeconfig.json")))!;
			int? conserve = (int?)fbRc["runtimeOptions"]?["configProperties"]?["System.GC.ConserveMemory"];
			bool fbOk = fb.Mode == EngineMode.SafeFallback && conserve == 5 && File.Exists(fb.TmlDllPath);
			Record("fallback_sim", fbOk, new { mode = fb.Mode.ToString(), conserveMemory = conserve, fb.BuildSeconds });

			// 6. ModPack staging & one-time backup preservation in isolated mock docs
			string mockDocs = Path.Combine(root, "docs_mock");
			Directory.CreateDirectory(Path.Combine(mockDocs, "Mods"));
			File.WriteAllText(Path.Combine(mockDocs, "Mods", "enabled.json"), "[\"UserOriginalMod\"]");
			LauncherEngine.StageModPack(mockDocs, kit, soloMode: false);
			bool bakPreserved = File.ReadAllText(Path.Combine(mockDocs, "Mods", "enabled.json.before-dingdong.bak")).Contains("UserOriginalMod");
			int stagedConfigs = Directory.GetFiles(Path.Combine(mockDocs, "ModConfigs"), "*.json").Length;
			bool mpOk = bakPreserved && stagedConfigs == 6 &&
			            File.Exists(Path.Combine(mockDocs, "Mods", "ModPacks", LauncherEngine.ModPackName, "enabled.json"));
			Record("modpack_stage", mpOk, new { bakPreserved, stagedConfigs });

			// 7. Mod counter against live Workshop + Docs/Mods
			var scan = SteamLocator.ScanInstalledMods(steam.WorkshopDir, SteamLocator.GetTmlDocumentsDir(), kit.RequiredWorkshopIds, kit.EnabledModNames);
			Record("mod_counter", scan.TotalRequired == 72 && scan.DingDongInstalled && scan.InstalledCount >= 71, new
			{
				scan.InstalledCount,
				scan.TotalRequired,
				scan.DingDongInstalled,
				missingCount = scan.MissingIds.Count
			});

			// 8. COM IShellLinkW Desktop shortcut creation
			string lnk = Path.Combine(root, "DingDong x10 Terraria.lnk");
			string exeSelf = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "DingDongLauncher.exe");
			DesktopShortcut.Create(lnk, exeSelf, root, "DingDong x10 Terraria Launcher");
			long lnkBytes = File.Exists(lnk) ? new FileInfo(lnk).Length : 0;
			Record("shortcut_com", lnkBytes > 100, new { lnkBytes });
		}
		catch (Exception ex)
		{
			Record("unhandled_exception", false, ex.ToString());
		}

		return WriteReport(root, allPass, checks);
	}

	private static int WriteReport(string root, bool allPass, Dictionary<string, object> checks)
	{
		var report = new
		{
			ok = allPass,
			launcherVersion = LauncherEngine.LauncherVersion,
			timestampUtc = DateTime.UtcNow.ToString("O"),
			checks
		};
		string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
		File.WriteAllText(Path.Combine(root, "self-test-report.json"), json);
		Console.WriteLine(json);
		return allPass ? 0 : 1;
	}
}
