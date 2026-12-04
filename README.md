# DingDong Core Engine — Required ×10 (`28000×7200`) Continental Engine for DingDong: Continental Overhaul

> **Steam Workshop Mod:** [https://steamcommunity.com/sharedfiles/filedetails/?id=3849929136](https://steamcommunity.com/sharedfiles/filedetails/?id=3849929136) (`ID: 3849929136`)
> **1-Click 72-Mod Steam Collection (Subscribe to All):** [https://steamcommunity.com/sharedfiles/filedetails/?id=3849932230](https://steamcommunity.com/sharedfiles/filedetails/?id=3849932230) (`ID: 3849932230`)


**Required, patch-only, 100% open-source (MIT) Mono.Cecil engine patcher & runtime library powering ×10 (`28000×7200`) Continental Worlds, RAM optimization, and multi-threaded phase scheduling on tModLoader (`2026.10.3.1+`).**

> **Modpack Repository:** Install the 72-mod content pack from **[BlackBadHope/dingdong-continental-overhaul](https://github.com/BlackBadHope/dingdong-continental-overhaul)** and run it with **DingDong Core Engine** (this repository).

---

## The ×10-Only Mod Doctrine

- **All DingDong worlds are ×10 (`28000×7200`) and ONLY ×10.** There is no smaller world mode. Every biome, continent, dungeon, and progression arc in **DingDong: Continental Overhaul** is engineered exclusively for `28000×7200` continental scale.
- **DingDong Core Engine is MANDATORY for all DingDong playthroughs.** Running the full 72-mod **DingDong: Continental Overhaul** on `28000×7200` worlds requires engine-level memory and threading primitives (`SparseWorldMap`, `TileData<T>.SetLength` in-place reuse, streaming `streaming save`/`WorldIO`, and multi-threaded tick phase scheduling) that stock tModLoader does not yet ship upstream.
- **Why Is DingDong Core Engine Hosted Separately From Steam Workshop?**
  - **Steam Workshop & Re-Logic Legal Compliance — it is a mandatory core engine dependency, never a secondary add-on.**
  - Steam Workshop mods cannot distribute engine binaries or patch `tModLoader.dll`. To maintain 100% compliance with Re-Logic and Steam rules, **DingDong Core Engine** is published here as a standalone, MIT-licensed, patch-only source tool distributing **0 Re-Logic bytes**, running in an isolated `%LOCALAPPDATA%\DingDongEngine\` copy so Steam updates never overwrite your engine profile and your Steam `tModLoader` directory is never modified.

---

## Core Engine Guarantees & Capabilities

- **Zero Re-Logic Bytes Distributed:** This repository contains **only** original, MIT-licensed C# source code (`tool/`, `runtime/`) and declarative patch rules (`rules.json`). No Terraria, tModLoader, FNA, or Re-Logic binaries (`.dll`, `.exe`, `.tmod`, `.xnb`) are ever included or redistributed. Patching runs locally against your own Steam-installed `tModLoader.dll`.
- **Strictly Isolated From Steam:** The patcher enforces path isolation (`CoreBuild.cs`) and reads Steam's `tModLoader.dll` strictly read-only, writing patched launchable profiles exclusively to a user-scoped directory (`%LOCALAPPDATA%\DingDongEngine\` on Windows, `~/.local/share/DingDongEngine/` on Linux/Steam Deck, `~/Library/Application Support/DingDongEngine/` on macOS). Your Steam `tModLoader` installation is never modified.
- **Cross-Platform Hardened (Windows / Linux / Steam Deck / macOS):**
  - Native .NET 8 `Directory.CreateSymbolicLink` (zero `cmd.exe` shell calls or command injection surface).
  - Windows-only Win32 calls (`kernel32.dll!TerminateProcess`) guarded behind `OperatingSystem.IsWindows()`, with managed `Process.Kill()` / `Environment.FailFast()` fallback on Linux/macOS.
- **Fail-Safe Allowlist for Unknown Mods:** Multi-threaded projectile/NPC update phases (`runtime/CorePhases.cs`) enforce an audited mod allowlist. Any unknown/unaudited mod added by a player is automatically routed to the safe sequential lane instead of risking concurrent collection corruption.
- **Engine Memory & Threading Optimizations for ×10 (`28000×7200`):**
  - `SparseWorldMapStorage`: Chunked 128×128 (64 KiB SOH) sparse backing store for `WorldMap`, eliminating Large Object Heap (LOH) fragmentation.
  - `TileData<T>.SetLength` in-place reuse & peak-overlap elimination on world reload/switch.
  - Streaming `streaming save`/`WorldIO` & parallel phase scheduling rules (`rules.json`).

---

## Architecture & Upstream Specifications

- **[ISOLATED_LAUNCHER_DESIGN.md](./ISOLATED_LAUNCHER_DESIGN.md)** — Full isolated profile directory layout, HTTPS verification flow, pin-check safety on Steam updates, and rollback/uninstall contract.
- **[UPSTREAM_TML_PR_SPEC.md](./UPSTREAM_TML_PR_SPEC.md)** — Cleanroom upstream pull-request specifications for `tModLoader/tModLoader` (`SparseWorldMapStorage`, `TileData<T>.SetLength` reuse, and streaming `streaming save` proposals).

---

## Build Instructions

### Prerequisites
- [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- A local Steam installation of **tModLoader** (`2026.10.3.1+`)

### 1. Build the Runtime Payload (`DingDongCore.Runtime`)
Pass the path to your local Steam `tModLoader` directory via `-p:TmlDir` (or set the `TMODLOADER_DIR` environment variable):

```bash
dotnet build runtime/DingDongCore.Runtime.csproj -c Release -p:TmlDir="<path-to-tModLoader>"
```

Example on Windows:
```powershell
dotnet build runtime/DingDongCore.Runtime.csproj -c Release -p:TmlDir="C:\Program Files (x86)\Steam\steamapps\common\tModLoader"
```

### 2. Build the Patcher CLI (`DingDongCore`)
```bash
dotnet build tool/DingDongCore.csproj -c Release
```

### 3. Build an Isolated Patched Profile (Local Only)
```bash
dotnet tool/bin/Release/net8.0/DingDongCore.dll build \
  --steam "<path-to-tModLoader>" \
  --out "%LOCALAPPDATA%\DingDongEngine\profiles\local" \
  --rules rules.json \
  --launchable
```

> **Note:** `DingDongCore` refuses to write anywhere inside your Steam `tModLoader` folder and verifies `IlDiff.Compare` reports `0 unexpected, 0 missing` IL changes before keeping the output.

---

## License

Licensed under the [MIT License](./LICENSE).
Terraria and tModLoader are trademarks/property of Re-Logic and the tModLoader team; this project is an independent open-source tool and is not affiliated with Re-Logic.

---

## Русский (RU)

### Что такое DingDong Core Engine?

**DingDong Core Engine** — это **обязательный** открытый (MIT) движковый патчер и рантайм на базе `Mono.Cecil` для запуска полной 72-модовой сборки **DingDong: Continental Overhaul** в континентальных мирах **×10 (`28000×7200`)** на **tModLoader (`2026.10.3.1+`)**.

> **Репозиторий модпака:** установите 72-модовую сборку из **[BlackBadHope/dingdong-continental-overhaul](https://github.com/BlackBadHope/dingdong-continental-overhaul)** и запускайте её через **DingDong Core Engine** (этот репозиторий).

### Доктрина «Только ×10»
- **Все миры DingDong имеют размер ×10 (`28000×7200`) и ТОЛЬКО ×10.** Никаких уменьшенных режимов мира не существует.
- **DingDong Core Engine — обязательное ядро движка, а не дополнительная надстройка.** Для стабильной работы 72 модов на карте `28000×7200` требуются `SparseWorldMap`, переиспользование `TileData<T>`, потоковый `streaming save` и многопоточный тик.
- **Почему движок вынесен в отдельный репозиторий GitHub, а не в Steam Workshop?** Исключительно ради соблюдения правил Steam Workshop и лицензии Re-Logic: это открытый (MIT) патчер с **0 байт кода Re-Logic**, работающий в изолированной копии `%LOCALAPPDATA%\DingDongEngine\`, чтобы обновления Steam никогда его не перезаписывали и не затрагивали оригинальную папку `tModLoader`.

### Ключевые гарантии безопасности
- **Ноль байт кода Re-Logic:** в репозитории только исходный код патчера (`tool/`), рантайма (`runtime/`) и правила (`rules.json`). Никаких `.dll`, `.exe`, `.tmod` или `.xnb` из Terraria/tModLoader. Патчинг выполняется локально над вашей собственной лицензионной копией из Steam.
- **Полная изоляция от папки Steam:** папка Steam `tModLoader` открывается строго на чтение и никогда не изменяется. Профили создаются исключительно в пользовательской директории (`%LOCALAPPDATA%\DingDongEngine\` на Windows, `~/.local/share/DingDongEngine/` на Linux/Steam Deck).
- **Кроссплатформенная защита (Windows / Linux / macOS):** нативные симлинки `.NET 8` без вызовов `cmd.exe`, а Win32-вызовы строго изолированы под `OperatingSystem.IsWindows()`.
- **Безопасный Allowlist для сторонних модов:** любые неизвестные/неаудированные моды автоматически отправляются в безопасную последовательную очередь (`CorePhases.cs`), исключая гонки данных.

### Сборка из исходников
Требуется **.NET 8.0 SDK** и установленный в Steam **tModLoader (`2026.10.3.1+`)**:

```bash
# 1. Сборка рантайма
dotnet build runtime/DingDongCore.Runtime.csproj -c Release -p:TmlDir="<путь-к-tModLoader>"

# 2. Сборка CLI-патчера
dotnet build tool/DingDongCore.csproj -c Release
```

Документация архитектуры и предложения в апстрим tModLoader:
- [ISOLATED_LAUNCHER_DESIGN.md](./ISOLATED_LAUNCHER_DESIGN.md)
- [UPSTREAM_TML_PR_SPEC.md](./UPSTREAM_TML_PR_SPEC.md)
