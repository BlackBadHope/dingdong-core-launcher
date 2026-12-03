# DingDong Core Engine & Isolated Patcher (`Track B`)

**Optional, patch-only, 100% open-source (MIT) Mono.Cecil engine patcher for ×10 Continental Worlds, RAM optimization, and multi-threaded phase scheduling on tModLoader (`2026.10.3.1+`).**

> **Looking to just play?** For 90% of players who want 1-click installation on standard Steam tModLoader with zero extra tools, use **Track A** instead:
> **[BlackBadHope/dingdong-continental-overhaul](https://github.com/BlackBadHope/dingdong-continental-overhaul)**

---

## What Is DingDong Core?

**DingDong Core** (`Track B`) is an optional power-user engine patch kit and runtime support library designed for ultra-large continental worlds (`×4` to `×10`) and heavy modpacks on 16 GB+ machines:

- **Zero Re-Logic Bytes Distributed:** This repository contains **only** original, MIT-licensed C# source code (`tool/`, `runtime/`) and declarative patch rules (`rules.json`). No Terraria, tModLoader, FNA, or Re-Logic binaries (`.dll`, `.exe`, `.tmod`, `.xnb`) are ever included or redistributed. Patching runs locally against your own Steam-installed `tModLoader.dll`.
- **Strictly Isolated From Steam:** The patcher enforces path isolation (`CoreBuild.cs`) and reads Steam's `tModLoader.dll` strictly read-only, writing patched launchable profiles exclusively to a user-scoped directory (`%LOCALAPPDATA%\DingDongEngine\` on Windows, `~/.local/share/DingDongEngine/` on Linux/Steam Deck, `~/Library/Application Support/DingDongEngine/` on macOS). Your Steam `tModLoader` installation is never modified.
- **Cross-Platform Hardened (Windows / Linux / Steam Deck / macOS):**
  - Native .NET 8 `Directory.CreateSymbolicLink` (zero `cmd.exe` shell calls or command injection surface).
  - Windows-only Win32 calls (`kernel32.dll!TerminateProcess`) guarded behind `OperatingSystem.IsWindows()`, with managed `Process.Kill()` / `Environment.FailFast()` fallback on Linux/macOS.
- **Fail-Safe Allowlist for Unknown Mods:** Multi-threaded projectile/NPC update phases (`runtime/CorePhases.cs`) enforce an audited mod allowlist. Any unknown/unaudited mod added by a player is automatically routed to the safe sequential lane instead of risking concurrent collection corruption.
- **Engine Memory & Threading Optimizations:**
  - `SparseWorldMapStorage`: Chunked 128×128 (64 KiB SOH) sparse backing store for `WorldMap`, eliminating Large Object Heap (LOH) fragmentation.
  - `TileData<T>.SetLength` in-place reuse & peak-overlap elimination on world reload/switch.
  - Streaming `TagIO`/`WorldIO` & parallel phase scheduling rules (`rules.json`).

---

## Architecture & Upstream Specifications

- **[ISOLATED_LAUNCHER_DESIGN.md](./ISOLATED_LAUNCHER_DESIGN.md)** — Full isolated profile directory layout, HTTPS verification flow, pin-check fallback to Track A on Steam updates, and rollback/uninstall contract.
- **[UPSTREAM_TML_PR_SPEC.md](./UPSTREAM_TML_PR_SPEC.md)** — Cleanroom upstream pull-request specifications for `tModLoader/tModLoader` (`SparseWorldMapStorage`, `TileData<T>.SetLength` reuse, and streaming `TagIO` proposals).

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

### Что такое DingDong Core (`Track B`)?

**DingDong Core** — это опциональный открытый (MIT) движковый патчер на базе `Mono.Cecil` для гигантских континентальных миров (`×4`–`×10`), оптимизации ОЗУ и многопоточного планирования фаз в **tModLoader (`2026.10.3.1+`)**.

> **Хотите просто играть без лишних шагов?** Для 90% игроков рекомендуется **Track A** — установка в 1 клик поверх обычного Steam tModLoader:
> **[BlackBadHope/dingdong-continental-overhaul](https://github.com/BlackBadHope/dingdong-continental-overhaul)**

### Ключевые гарантии безопасности
- **Ноль байт кода Re-Logic:** в репозитории только исходный код патчера (`tool/`), рантайма (`runtime/`) и правила (`rules.json`). Никаких `.dll`, `.exe`, `.tmod` или `.xnb` из Terraria/tModLoader. Патчинг выполняется локально над вашей собственной лицензионной копией из Steam.
- **Полная изоляция от папки Steam:** папка Steam `tModLoader` открывается строго на чтение и никогда не изменяется. Профили создаются исключительно в пользовательской директории (`%LOCALAPPDATA%\DingDongEngine\` на Windows, `~/.local/share/DingDongEngine/` на Linux/Steam Deck). Для отката достаточно просто запустить tModLoader из Steam.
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
