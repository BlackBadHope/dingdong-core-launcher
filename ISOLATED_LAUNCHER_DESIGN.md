# DingDong Core Engine: Isolated Patch-Only ×10 Engine Launcher Design

**Status:** Required ×10 (`28000×7200`) Core Engine Architecture (Hardened Public Design)  
**Scope:** Enables the required engine-level memory and threading rules (`SparseWorldMap`, `TileData<T>.SetLength` reuse, streaming `TagIO`/`WorldIO`, parallel phase scheduling) for ×10 (`28000×7200`) continental worlds **without ever mutating the Steam `tModLoader` directory and without redistributing a single byte of Re-Logic or third-party proprietary binaries**.

---

## 1. Core Architectural Guarantees

| Guarantee | Mechanism |
|---|---|
| **0 Re-Logic bytes redistributed** | Distribution contains only DingDong-authored source/patcher binaries (`DingDongCore`), declarative `rules.json`, and `DingDongCore.Runtime` IL payload. The user's locally installed, Steam-entitled `tModLoader.dll` is read locally at patch time. |
| **0 Steam directory mutation** | `CoreBuild.Build` enforces `!(SamePath(outDir, steamDir) \|\| IsUnder(outDir, steamDir) \|\| IsUnder(steamDir, outDir))` and opens the Steam `tModLoader.dll` read-only (`InMemory = true, ReadWrite = false`), re-verifying its SHA-256 and UTC timestamp post-build. |
| **Exact pin & structural self-check** | Build aborts unless input `tModLoader.dll` matches pinned `informationalVersion`, `bytes`, and `sha256`, and `IlDiff.Compare` confirms 0 unexpected and 0 missing IL changes outside enabled rules. |
| **HTTPS-only verified supply chain** | Launcher fetches manifests and patch kits exclusively over TLS 1.2+/HTTPS (GitHub Releases) and verifies SHA-256 checksums (+ detached signature) before executing any step. |
| **Zero-risk instant rollback** | Because Steam's `tModLoader` folder is untouched, your vanilla Steam `tModLoader` installation remains completely clean for non-DingDong play. Uninstalling DingDong Core Engine is a single directory delete. |

---

## 2. Isolated Directory Layout (Cross-Platform)

DingDong Core Engine writes **exclusively** inside a user-scoped application data root — never inside `steamapps/common/tModLoader` and never requiring Administrator/root elevation:

- **Windows:**
  ```text
  %LOCALAPPDATA%\DingDongEngine\
    manifest\
      release-manifest.json          # Signed HTTPS release index + SHA-256 hashes
      rules.json                     # Pinned tML hash + enabled rule switches
    tool\
      DingDongCore.dll               # Patcher CLI + Mono.Cecil rules
      DingDongCore.Runtime.dll       # Merged runtime helpers (CoreRam, SparseWorldMapStorage, CorePhases, CoreSessionSafety)
    profiles\
      <tml-version>-<short-sha>\     # Isolated launchable profile per stock tML build
        tModLoader.dll               # Locally generated patched copy (never redistributed)
        tModLoader.deps.json
        tModLoader.runtimeconfig.json
        Libraries -> <steamDir>/Libraries   # Symbolic link via .NET 8 Directory.CreateSymbolicLink
        Content   -> <steamDir>/Content     # Symbolic link via .NET 8 Directory.CreateSymbolicLink
        core-manifest.json           # Input/output hashes, applied rules, IlDiff summary
        core-diff.txt                # Complete structural IL audit log
    logs\
      launcher.log
  ```

- **Linux / Steam Deck:**
  - Root: `${XDG_DATA_HOME:-$HOME/.local/share}/DingDongEngine/`
  - Steam `tModLoader` auto-discovery order:
    1. `$STEAM_TML_DIR` (explicit override)
    2. `$HOME/.local/share/Steam/steamapps/common/tModLoader`
    3. `$HOME/.steam/steam/steamapps/common/tModLoader`
    4. `$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam/steamapps/common/tModLoader` (Flatpak)
  - Note on symlinks: Linux/macOS support `Directory.CreateSymbolicLink` natively without special privileges. On Windows 10/11 without Developer Mode, if `Directory.CreateSymbolicLink` throws `UnauthorizedAccessException`/`IOException`, the launcher falls back cleanly to passing `--content`/`DOTNET_ADDITIONAL_DEPS` or copying only small JSON/config metadata while documenting Developer Mode enablement — **never invoking `cmd.exe /c mklink`**.

- **macOS:**
  - Root: `$HOME/Library/Application Support/DingDongEngine/`
  - Default Steam tML path: `$HOME/Library/Application Support/Steam/steamapps/common/tModLoader`

---

## 3. HTTPS Patch-Only Update & Verification Flow

1. **Fetch Release Manifest (HTTPS only):**
   - Reject any non-`https://` URI (`Uri.Scheme == Uri.UriSchemeHttps`).
   - Download `release-manifest.json` and detached signature (`release-manifest.json.sig`) from the pinned GitHub Release endpoint.
   - Verify signature against embedded public key before parsing URLs or hashes.
2. **Download & Verify Patch Kit:**
   - Download `DingDongCore` tool + `DingDongCore.Runtime` + `rules.json` into a staging temp folder under `%LOCALAPPDATA%\DingDongEngine\staging\`.
   - Compute SHA-256 of every downloaded artifact and compare constant-time against `release-manifest.json`. Abort and wipe staging on any mismatch.
   - Atomically move verified files into `tool/` and `manifest/`.
3. **Local Stock tML Pin Check & Local Build:**
   - Read `<steamDir>/tModLoader.dll` in read-only mode; compute SHA-256, byte size, and `FileVersionInfo.ProductVersion`.
   - **If Steam updated tModLoader ahead of `rules.json`:** Do **not** force-patch or corrupt anything. Display a clear bilingual notice:
     > *"Steam updated tModLoader to `<new-ver>`. DingDong Core Engine patch rules are pinned to `<pinned-ver>`. Refusing to force-patch an unverified build; wait for updated pinned rules before launching your ×10 DingDong world."*
   - **If pin matches and `profiles/<ver>-<sha>/core-manifest.json` already passes SHA-256 check:** Reuse cached profile immediately (zero rebuild latency).
   - **Otherwise:** Invoke `DingDongCore build --steam <steamDir> --out <profileDir> --rules <rules.json> --launchable`. `IlDiff.Compare` must report `0 unexpected, 0 missing` or the output binary is deleted automatically.
4. **Launch Isolated Runtime:**
   - Spawn `<steamDir>/dotnet/dotnet` (or `dotnet.exe` on Windows) with `WorkingDirectory = <profileDir>`, passing `tModLoader.dll` plus user arguments and 16 GB GC tuning env vars (`DOTNET_gcServer=0`, `DOTNET_GCConserveMemory=5`, `DOTNET_GCRetainVM=0`).
   - Shares the user's normal tModLoader `Mods/` and `ModConfigs/` (or explicit `-tmlsavedirectory` profile isolation flag).

---

## 4. Red-Team Security & Stability Hardening (Implemented in `runtime/` & `tool/`)

All three Red-Team core defects identified during the security & platform audit are resolved in `runtime/` and `tool/`:

1. **Cross-Platform Fatal Abort Guard (`runtime/CoreSessionSafety.cs`):**
   - `kernel32.dll!TerminateProcess` is strictly guarded behind `OperatingSystem.IsWindows()`.
   - On Linux / Steam Deck / macOS, `ExitWithoutCallbacks()` uses managed `Process.GetCurrentProcess().Kill()` with `Environment.FailFast(...)` fallback, preventing `DllNotFoundException` crashes on non-Windows platforms.
2. **Eliminated Shell Command Injection (`tool/CoreBuild.cs`):**
   - Replaced `ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")` with native .NET 8 `Directory.CreateSymbolicLink(link, target)`.
   - Zero shell interpolation, zero `cmd.exe` process spawn, safe against paths containing `&`, `|`, `^`, quotes, or spaces.
3. **Fail-Safe Sequential Lane for Unaudited Mods (`runtime/CorePhases.cs`):**
   - `EnsureTypeTables()` now enforces an explicit 77-mod census allowlist (`AuditedModsCsv`) in addition to `DirtyTypes.g.cs`.
   - Any `ModProjectile` or `ModNPC` from an unknown/unaudited mod (any mod added by a player outside the 77-mod census) is automatically marked dirty (`p[t] = true` / `n[t] = true`) and routed to the safe sequential lane, logging `DINGDONG_CORE_UNAUDITED_MODS_SEQUENTIAL` instead of risking concurrent collection corruption and `exit=70`.

---

## 5. Clean Rollback & Uninstall Contract

- **Return to Clean Steam tModLoader Immediately:** Launch tModLoader normally from Steam for non-DingDong playthroughs. Zero files inside `steamapps/common/tModLoader` were ever altered.
- **Keep old profile fallback:** Previous `<tml-version>-<short-sha>` directories remain untouched until pruned (keep last 2 profiles).
- **Complete Uninstall:** Delete `%LOCALAPPDATA%\DingDongEngine` (Windows) or `~/.local/share/DingDongEngine` (Linux/Steam Deck). No registry edits, no Steam file verification required, no world/character save side effects.
