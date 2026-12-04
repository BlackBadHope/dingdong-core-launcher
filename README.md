# DingDong ×10 Core Launcher (`v0.2.0`)

**2-Click Zero-CLI Launcher** and open-source isolated ×10 engine for **[DingDong: Continental Overhaul](https://steamcommunity.com/sharedfiles/filedetails/?id=3849929136)** (`tModLoader 1.4.4.9` / `2026.10.3.1`).

> **Zero Re-Logic bytes redistributed (100% MIT).** Your Steam `tModLoader` folder is **never modified**. Everything runs in `%LOCALAPPDATA%\DingDongEngine`, so launching ordinary tModLoader from Steam always stays untouched.

---

## Quick Start — 2 Clicks (Windows)

1. **Download [`DingDongLauncher-win-x64.zip`](https://github.com/BlackBadHope/dingdong-core-launcher/releases/latest)**, unzip, and run **`DingDongLauncher.exe`**.
   *(If Windows shows a blue "Windows protected your PC" pop-up on first run, click **More info → Run anyway** — 100% open-source, reproducible build via GitHub Actions.)*
2. Click **"1. Subscribe to 72 Mods in Steam"** → **"Subscribe to all"** → wait for **`72 / 72`** and click **"2. PLAY DINGDONG ×10"**.

No `.NET SDK`, no Steam Launch Options, no console commands, no admin rights, and no Developer Mode required!

### What `DingDongLauncher.exe` Does Automatically
- Auto-discovers Steam & `tModLoader` across any drive (`HKCU`/`HKLM` + `libraryfolders.vdf`).
- Creates safe NTFS Directory Junctions (no Admin / no Developer Mode) in `%LOCALAPPDATA%\DingDongEngine`.
- Patches your local `tModLoader 2026.10.3.1` copy in-process with all **58 ×10 engine rules** (`SparseWorldMap`, `TileData<T>` reuse, streaming `TagIO`/`WorldIO`, parallel phases, `CoreRam`) — with automatic **Safe Fallback** RAM optimization if Steam updates tModLoader to a newer version (`2026.11+`).
- Auto-stages the `DingDong-Continental-Overhaul` ModPack and all 6 tuned `ModConfigs/*.json` (preserving a one-time `.before-dingdong.bak` backup of your original `enabled.json`).
- Automatically applies optimal .NET 8 GC memory settings (`System.GC.ConserveMemory=5`, Workstation GC, `RetainVM=false`) and `steam_appid.txt` (`1281930`).
- Optionally creates a Desktop shortcut (`DingDong x10 Terraria.lnk`).

---

## Linux / Steam Deck (1-Click Script)

Download **`DingDong-Play-Linux.sh`** from the latest release, mark it executable (`chmod +x DingDong-Play-Linux.sh`), and run it (or add it as a Non-Steam Game on Steam Deck).
- Automatically finds Steam (including Flatpak), links `tModLoader` read-only into `~/.local/share/DingDongEngine`, enables the RAM-optimized GC profile (Safe Fallback), and launches with zero manual Steam Launch Options.

---

## Быстрый старт — 2 клика (Windows, RU)

1. **Скачайте [`DingDongLauncher-win-x64.zip`](https://github.com/BlackBadHope/dingdong-core-launcher/releases/latest)**, распакуйте и запустите **`DingDongLauncher.exe`** (при первом запуске Windows может показать синее окно «Защита ПК» — нажмите **Подробнее → Выполнить в любом случае**).
2. В окне лаунчера нажмите **«1. Подписаться на 72 мода в Steam»** → **«Подписаться на всё»** → дождитесь **`72 / 72`** и нажмите **«2. ИГРАТЬ В DINGDONG ×10»**.

Лаунчер сам найдёт Steam, включит все 72 мода, применит 6 конфигов (с бэкапом вашего `enabled.json`), ускорит движок ×10 в отдельной папке (не трогая папку Steam) и создаст ярлык на Рабочем столе.

---

## Building from Source (Developers)

```powershell
# CLI Core Patcher
dotnet build tool/DingDongCore.csproj -c Release

# Windows 1-Click Single-File GUI Launcher
dotnet publish launcher/DingDongLauncher.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

## Official Links
- **Steam Workshop Mod:** https://steamcommunity.com/sharedfiles/filedetails/?id=3849929136
- **1-Click 72-Mod Steam Collection:** https://steamcommunity.com/sharedfiles/filedetails/?id=3849932230
- **Visual Showcase & ModPack Repo:** https://blackbadhope.github.io/dingdong-continental-overhaul/

## License
MIT License — see [LICENSE](LICENSE).
