#!/usr/bin/env bash
set -euo pipefail

GAME_DIR=""
NON_INTERACTIVE=0
REMOVE_SMAPI=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --game-dir)
      GAME_DIR="${2:-}"
      shift 2
      ;;
    --non-interactive)
      NON_INTERACTIVE=1
      shift
      ;;
    --remove-smapi)
      REMOVE_SMAPI=1
      shift
      ;;
    -h|--help)
      echo "Usage: ./uninstall.sh [--game-dir <path-to-Stardew-Valley>] [--non-interactive] [--remove-smapi]"
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      exit 2
      ;;
  esac
done

echo "=========================================="
echo "  Game Sidekick - Stardew Valley Uninstaller"
echo "=========================================="

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

find_stardew_dir() {
  local candidates=(
    "$HOME/Library/Application Support/Steam/steamapps/common/Stardew Valley/Contents/MacOS"
    "$HOME/.local/share/Steam/steamapps/common/Stardew Valley"
    "$HOME/.steam/steam/steamapps/common/Stardew Valley"
    "$HOME/.steam/root/steamapps/common/Stardew Valley"
    "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam/steamapps/common/Stardew Valley"
    "$HOME/GOG Games/Stardew Valley/game"
    "/Applications/Stardew Valley.app/Contents/MacOS"
  )
  local c
  for c in "${candidates[@]}"; do
    if [[ -f "$c/Stardew Valley.dll" ]]; then
      printf '%s\n' "$c"
      return 0
    fi
  done
  return 1
}

if [[ -z "$GAME_DIR" ]]; then
  if detected="$(find_stardew_dir)"; then
    GAME_DIR="$detected"
    if [[ "$NON_INTERACTIVE" -eq 0 ]]; then
      echo "自动检测到星露谷目录：$GAME_DIR"
      read -r -p "直接回车卸载该目录中的 AI 伙伴插件，或粘贴你的星露谷目录路径: " confirm
      if [[ -n "${confirm// /}" ]]; then
        GAME_DIR="${confirm%\"}"
        GAME_DIR="${GAME_DIR#\"}"
      fi
    fi
  elif [[ "$NON_INTERACTIVE" -eq 0 ]]; then
    read -r -p "请输入你的星露谷安装目录（包含 Stardew Valley.dll）: " GAME_DIR
    GAME_DIR="${GAME_DIR%\"}"
    GAME_DIR="${GAME_DIR#\"}"
  fi
fi

if [[ -z "$GAME_DIR" || ! -f "$GAME_DIR/Stardew Valley.dll" ]]; then
  echo "[错误] 目录无效，未找到 Stardew Valley.dll：$GAME_DIR" >&2
  exit 1
fi

if [[ "$NON_INTERACTIVE" -eq 0 ]]; then
  echo ""
  echo "即将删除以下内容（不会触碰你的星露谷存档！）："
  echo "  - $GAME_DIR/Mods/Together"
  echo "  - $GAME_DIR/Mods/AgentBridge"
  echo "  - $HOME/.game-sidekick/stardew-valley.json"
  read -r -p "确认卸载请输入 Y 并回车（直接回车取消）: " go
  if [[ "$go" != "Y" && "$go" != "y" ]]; then
    echo "已取消卸载。"
    exit 0
  fi
fi

rm -rf "$GAME_DIR/Mods/Together" "$GAME_DIR/Mods/AgentBridge" "$HOME/.game-sidekick/stardew-valley.json"
echo "已移除 Game Sidekick 插件与本地连接文件。"

SMAPI_ZIP="$SCRIPT_DIR/smapi/smapi-installer.zip"
if [[ "$NON_INTERACTIVE" -eq 0 && -f "$SMAPI_ZIP" && ( -f "$GAME_DIR/StardewModdingAPI" || -f "$GAME_DIR/StardewModdingAPI.dll" ) ]]; then
  read -r -p "是否同时卸载 SMAPI？（如果你还玩其他 Mod 请直接回车保留；输入 Y 同时卸载 SMAPI）: " ans
  if [[ "$ans" == "Y" || "$ans" == "y" ]]; then REMOVE_SMAPI=1; fi
fi

if [[ "$REMOVE_SMAPI" -eq 1 && -f "$SMAPI_ZIP" ]] && command -v unzip >/dev/null 2>&1; then
  TMP_DIR="$(mktemp -d)"
  trap 'rm -rf "$TMP_DIR"' EXIT
  unzip -q "$SMAPI_ZIP" -d "$TMP_DIR"
  OS_SUB="linux"
  [[ "$(uname -s)" == "Darwin" ]] && OS_SUB="macOS"
  INST="$(find "$TMP_DIR" -path "*/internal/$OS_SUB/SMAPI.Installer" -type f | head -n 1 || true)"
  if [[ -n "$INST" ]]; then
    chmod +x "$INST" || true
    "$INST" --uninstall --no-prompt --game-path "$GAME_DIR" || true
  fi
elif [[ "$REMOVE_SMAPI" -eq 1 && ! -f "$SMAPI_ZIP" ]]; then
  echo "[提示] 精简版未附带 SMAPI 安装器，请运行官方 SMAPI 安装器并选择 Uninstall。"
fi

echo ""
echo "卸载完成！你的星露谷本体与所有存档均完好无损。"
