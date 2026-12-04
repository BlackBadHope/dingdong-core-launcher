#!/usr/bin/env bash
# DingDong x10 — 1-Click Linux / Steam Deck Launcher (RAM-Optimized Isolated Profile)
# Zero manual Steam Launch Options, zero edits to Steam's tModLoader directory.
# Note: Applies the isolated GC RAM profile (SafeFallback) + ModPack configs automatically.
#       Full 58-rule IL core patching is built into Windows DingDongLauncher.exe or via `dotnet run --project tool`.
set -euo pipefail

APP_ID="1281930"
ENGINE_ROOT="${XDG_DATA_HOME:-$HOME/.local/share}/DingDongEngine/profile"
DOCS_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/Terraria/tModLoader"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

find_steam_tml() {
  if [[ -n "${STEAM_TML_DIR:-}" && -f "$STEAM_TML_DIR/tModLoader.dll" ]]; then
    echo "$STEAM_TML_DIR"; return 0
  fi
  local candidates=(
    "$HOME/.local/share/Steam"
    "$HOME/.steam/steam"
    "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam"
  )
  for base in "${candidates[@]}"; do
    if [[ -f "$base/steamapps/common/tModLoader/tModLoader.dll" ]]; then
      echo "$base/steamapps/common/tModLoader"; return 0
    fi
    local vdf="$base/steamapps/libraryfolders.vdf"
    if [[ -f "$vdf" ]]; then
      while IFS= read -r lib; do
        lib="${lib//\\\\//}"
        if [[ -f "$lib/steamapps/common/tModLoader/tModLoader.dll" ]]; then
          echo "$lib/steamapps/common/tModLoader"; return 0
        fi
      done < <(grep -oE '"path"[[:space:]]+"[^"]+"' "$vdf" | sed -E 's/.*"path"[[:space:]]+"([^"]+)"/\1/')
    fi
  done
  return 1
}

TML_DIR="$(find_steam_tml || true)"
if [[ -z "$TML_DIR" ]]; then
  echo "[DingDong x10] Could not find Steam tModLoader. Set STEAM_TML_DIR=/path/to/tModLoader and re-run." >&2
  exit 1
fi

echo "[DingDong x10] Found Steam tModLoader: $TML_DIR"
mkdir -p "$ENGINE_ROOT"

# Symlink heavy read-only folders without touching Steam
for sub in Libraries Content dotnet LaunchUtils; do
  if [[ -d "$TML_DIR/$sub" ]]; then
    ln -sfn "$TML_DIR/$sub" "$ENGINE_ROOT/$sub"
  fi
done

# Copy tModLoader + inject GC runtimeConfig automatically
cp -f "$TML_DIR/tModLoader.dll" "$ENGINE_ROOT/tModLoader.dll"
for f in tModLoader.deps.json tModLoader.runtimeconfig.json tModLoader.runtimeconfig.dev.json; do
  [[ -f "$TML_DIR/$f" ]] && cp -f "$TML_DIR/$f" "$ENGINE_ROOT/$f"
done
printf '%s\n' "$APP_ID" > "$ENGINE_ROOT/steam_appid.txt"

if command -v python3 >/dev/null 2>&1 && [[ -f "$ENGINE_ROOT/tModLoader.runtimeconfig.json" ]]; then
  python3 - "$ENGINE_ROOT/tModLoader.runtimeconfig.json" <<'PY'
import json, sys
p = sys.argv[1]
d = json.load(open(p, encoding="utf-8"))
props = d.setdefault("runtimeOptions", {}).setdefault("configProperties", {})
props["System.GC.Server"] = False
props["System.GC.Concurrent"] = True
props["System.GC.ConserveMemory"] = 5
props["System.GC.RetainVM"] = False
json.dump(d, open(p, "w", encoding="utf-8"), indent=2)
PY
fi

# Stage ModPack configs if bundled alongside script
if [[ -d "$SCRIPT_DIR/modpack" ]]; then
  mkdir -p "$DOCS_DIR/Mods/ModPacks/DingDong-Continental-Overhaul/ModConfigs" "$DOCS_DIR/ModConfigs"
  cp -f "$SCRIPT_DIR/modpack/install.txt" "$DOCS_DIR/Mods/ModPacks/DingDong-Continental-Overhaul/"
  cp -f "$SCRIPT_DIR/modpack/enabled.json" "$DOCS_DIR/Mods/ModPacks/DingDong-Continental-Overhaul/"
  if [[ -f "$DOCS_DIR/Mods/enabled.json" && ! -f "$DOCS_DIR/Mods/enabled.json.before-dingdong.bak" ]]; then
    cp -f "$DOCS_DIR/Mods/enabled.json" "$DOCS_DIR/Mods/enabled.json.before-dingdong.bak"
  fi
  cp -f "$SCRIPT_DIR/modpack/enabled.json" "$DOCS_DIR/Mods/enabled.json"
  for cfg in "$SCRIPT_DIR"/modpack/ModConfigs/*.json; do
    base="$(basename "$cfg")"
    cp -f "$cfg" "$DOCS_DIR/Mods/ModPacks/DingDong-Continental-Overhaul/ModConfigs/$base"
    if [[ -f "$DOCS_DIR/ModConfigs/$base" && ! -f "$DOCS_DIR/ModConfigs/$base.before-dingdong.bak" ]]; then
      cp -f "$DOCS_DIR/ModConfigs/$base" "$DOCS_DIR/ModConfigs/$base.before-dingdong.bak"
    fi
    cp -f "$cfg" "$DOCS_DIR/ModConfigs/$base"
  done
fi

DOTNET_BIN="$ENGINE_ROOT/dotnet/dotnet"
[[ ! -x "$DOTNET_BIN" ]] && DOTNET_BIN="dotnet"

echo "[DingDong x10] Launching isolated tModLoader x10..."
cd "$ENGINE_ROOT"
exec env \
  DOTNET_gcServer=0 \
  DOTNET_GCConserveMemory=5 \
  DOTNET_GCRetainVM=0 \
  SteamAppId="$APP_ID" \
  SteamGameId="$APP_ID" \
  "$DOTNET_BIN" "$ENGINE_ROOT/tModLoader.dll" "$@"
