using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DingDongCore;

// DingDongCore ramcensus --mods <folder with .tmod> --out <report.txt>
// Scans all .tmod assemblies for compatibility with DingDong S75 engine RAM rules:
//  1) Terraria.Map.WorldMap::_tiles (direct IL field ref, string literal "_tiles", WorldMap detours/calls)
//  2) All ITileData struct implementations across the modpack (fields + approximate byte size)
//  3) Hooks/calls on WorldFile, WorldIO, TagIO, FileUtilities.WriteTagCompound, MapHelper, MapIO
//  4) References to MessageBuffer.readBuffer/writeBuffer, NetMessage.buffer, Netplay.Initialize/OnConnectionAccepted
//  5) References to Main.mapTarget / Main.checkMap / Main.InitMap / TmodFile.CacheFiles
static class RamCensus
{
	public static int Run(string modsDir, string outPath)
	{
		if (string.IsNullOrEmpty(modsDir)) throw new CoreException("ramcensus needs --mods <dir>");
		var sb = new StringBuilder();
		var worldMapTilesRefs = new List<string>();
		var tilesLiteralRefs = new List<string>();
		var worldMapHooks = new List<string>();
		var tileDataTypes = new List<string>();
		var ioHooks = new List<string>();
		var netBufRefs = new List<string>();
		var mapTargetRefs = new List<string>();
		int modCount = 0, dllCount = 0;

		foreach (string path in Directory.EnumerateFiles(modsDir, "*.tmod").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
		{
			modCount++;
			byte[] dll; string mod;
			try { dll = ModCensus.ReadModDll(path, out mod); }
			catch (Exception e) { sb.AppendLine($"[ERR] {Path.GetFileName(path)}: {e.Message}"); continue; }
			if (dll == null) continue;
			dllCount++;

			using var module = ModuleDefinition.ReadModule(new MemoryStream(dll));
			foreach (var t in module.GetTypes())
			{
				// Check ITileData implementations
				if (t.Interfaces.Any(i => i.InterfaceType.FullName == "Terraria.ITileData"))
				{
					string fields = string.Join(", ", t.Fields.Where(f => !f.IsStatic).Select(f => f.FieldType.Name + " " + f.Name));
					tileDataTypes.Add($"{mod} | {t.FullName} | fields=[{fields}] | packing={t.PackingSize} classSize={t.ClassSize}");
				}

				foreach (var m in t.Methods)
				{
					if (!m.HasBody) continue;
					string mKey = $"{mod} | {t.FullName}::{m.Name}";
					bool mentionsWorldMap = false;
					bool hasTilesLiteral = false;
					foreach (var ins in m.Body.Instructions)
					{
						if (ins.Operand is FieldReference fr)
						{
							string dt = fr.DeclaringType.FullName;
							if (dt == "Terraria.Map.WorldMap" && fr.Name == "_tiles")
								worldMapTilesRefs.Add($"{mKey} -> {ins.OpCode.Name} {fr.FullName}");
							if (dt == "Terraria.Map.WorldMap") mentionsWorldMap = true;
							if (dt == "Terraria.MessageBuffer" && (fr.Name is "readBuffer" or "writeBuffer" or "reader" or "writer" or "readerStream" or "writerStream"))
								netBufRefs.Add($"{mKey} -> {ins.OpCode.Name} {fr.FullName}");
							if (dt == "Terraria.NetMessage" && fr.Name == "buffer")
								netBufRefs.Add($"{mKey} -> {ins.OpCode.Name} {fr.FullName}");
							if (dt == "Terraria.Main" && fr.Name == "mapTarget")
								mapTargetRefs.Add($"{mKey} -> {ins.OpCode.Name} {fr.FullName}");
						}
						else if (ins.Operand is TypeReference tr)
						{
							if (tr.FullName == "Terraria.Map.WorldMap") mentionsWorldMap = true;
						}
						else if (ins.Operand is MethodReference mr)
						{
							string dt = mr.DeclaringType.FullName;
							string dn = mr.DeclaringType.Name;
							if (dt == "Terraria.Map.WorldMap") mentionsWorldMap = true;
							if ((dn.StartsWith("On_WorldMap", StringComparison.Ordinal) || dn.StartsWith("IL_WorldMap", StringComparison.Ordinal)) && mr.Name.StartsWith("add_", StringComparison.Ordinal))
								worldMapHooks.Add($"{mKey} -> {dn}::{mr.Name}");
							if ((dn.StartsWith("On_", StringComparison.Ordinal) || dn.StartsWith("IL_", StringComparison.Ordinal)) && mr.Name.StartsWith("add_", StringComparison.Ordinal))
							{
								if (dn.Contains("WorldFile") || dn.Contains("WorldIO") || dn.Contains("TagIO") || dn.Contains("FileUtilities") || dn.Contains("MapHelper") || dn.Contains("MapIO") || dn.Contains("Netplay") || dn.Contains("MessageBuffer"))
									ioHooks.Add($"{mKey} -> {dn}::{mr.Name}");
							}
							if (dt == "Terraria.Main" && mr.Name is "checkMap" or "InitMap" or "DrawToMap_Section")
								mapTargetRefs.Add($"{mKey} -> {ins.OpCode.Name} {mr.FullName}");
						}
						else if (ins.Operand is string s)
						{
							if (s == "_tiles") hasTilesLiteral = true;
							if (s == "InternalSaveWorld" || s == "WriteTagCompound" || s == "FromStream" || s == "InternalSaveMap" || s == "WriteModFile")
								ioHooks.Add($"{mKey} -> ldstr \"{s}\"");
						}
					}
					if (hasTilesLiteral)
						tilesLiteralRefs.Add($"{mKey} (mentionsWorldMap={mentionsWorldMap})");
				}
			}
		}

		sb.AppendLine($"=== RAM CENSUS ({modCount} .tmod files, {dllCount} assemblies) ===");
		AppendSection(sb, "1. Direct IL WorldMap::_tiles field refs", worldMapTilesRefs);
		AppendSection(sb, "2. String literal \"_tiles\" (possible reflection)", tilesLiteralRefs);
		AppendSection(sb, "3. On_WorldMap / IL_WorldMap hooks", worldMapHooks);
		AppendSection(sb, "4. Mod ITileData structs", tileDataTypes);
		AppendSection(sb, "5. WorldFile/WorldIO/TagIO/MapHelper/Netplay/MessageBuffer hooks & string refs", ioHooks);
		AppendSection(sb, "6. MessageBuffer / NetMessage.buffer field refs", netBufRefs);
		AppendSection(sb, "7. Main.mapTarget / checkMap / InitMap / DrawToMap_Section refs", mapTargetRefs);

		string text = sb.ToString();
		if (!string.IsNullOrEmpty(outPath))
		{
			Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));
			File.WriteAllText(outPath, text, new UTF8Encoding(true));
		}
		Console.Write(text);
		return 0;
	}

	static void AppendSection(StringBuilder sb, string title, List<string> items)
	{
		sb.AppendLine();
		sb.AppendLine($"--- {title} ({items.Count}) ---");
		foreach (string s in items.Distinct().OrderBy(x => x, StringComparer.Ordinal))
			sb.AppendLine("  " + s);
	}
}
