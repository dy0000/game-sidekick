#!/usr/bin/env bash
set -euo pipefail

GAME_DIR=""
NON_INTERACTIVE=0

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
    -h|--help)
      echo "Usage: ./install.sh [--game-dir <path-to-Stardew-Valley>] [--non-interactive]"
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      exit 2
      ;;
  esac
done

echo "=========================================="
echo "  Game Sidekick - Stardew Valley Installer"
echo "=========================================="

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
MODS_SRC="$SCRIPT_DIR/Mods"

if [[ ! -f "$MODS_SRC/Together/Together.dll" ]]; then
  echo "[错误] 未找到已编译的 Mods/Together/Together.dll。" >&2
  echo "请从 GitHub Releases 下载预编译即玩包，或先运行 scripts/build-release.ps1 编译。" >&2
  exit 1
fi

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
      read -r -p "直接回车使用该目录，或粘贴你的星露谷目录路径: " confirm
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

if [[ ! -f "$GAME_DIR/StardewModdingAPI" && ! -f "$GAME_DIR/StardewModdingAPI.dll" ]]; then
  SMAPI_ZIP="$SCRIPT_DIR/smapi/smapi-installer.zip"
  if [[ -f "$SMAPI_ZIP" ]] && command -v unzip >/dev/null 2>&1; then
    echo "检测到尚未安装 SMAPI，正在自动安装随包内置的官方 SMAPI..."
    TMP_SMAPI="$(mktemp -d)"
    trap 'rm -rf "$TMP_SMAPI"' EXIT
    unzip -q "$SMAPI_ZIP" -d "$TMP_SMAPI"
    OS_SUB="linux"
    [[ "$(uname -s)" == "Darwin" ]] && OS_SUB="macOS"
    INST="$(find "$TMP_SMAPI" -path "*/internal/$OS_SUB/SMAPI.Installer" -type f | head -n 1 || true)"
    if [[ -n "$INST" ]]; then
      chmod +x "$INST" || true
      "$INST" --install --no-prompt --game-path "$GAME_DIR" || echo "[警告] 自动安装 SMAPI 失败，请手动解压 smapi/smapi-installer.zip 安装。"
    fi
  else
    echo "[提示] 检测到尚未安装 SMAPI 4.5.2+！请先前往 https://smapi.io 安装 SMAPI。"
  fi
else
  echo "已检测到 SMAPI，跳过重复安装。"
fi

TARGET_MODS="$GAME_DIR/Mods"
mkdir -p "$TARGET_MODS"

# 1. Install Together (preserve existing config.json, .env, and data/ on upgrade)
DST_TOGETHER="$TARGET_MODS/Together"
mkdir -p "$DST_TOGETHER"
for item in "$MODS_SRC/Together"/* "$MODS_SRC/Together"/.[!.]*; do
  [[ -e "$item" ]] || continue
  base="$(basename "$item")"
  dest="$DST_TOGETHER/$base"
  if [[ ( "$base" == "config.json" || "$base" == ".env" ) && -e "$dest" ]]; then
    echo "保留已有配置：$dest"
  else
    cp -R "$item" "$dest"
  fi
done

# 2. Install AgentBridge & write ~/.game-sidekick/stardew-valley.json
if [[ -f "$MODS_SRC/AgentBridge/AgentBridge.dll" ]]; then
  DST_BRIDGE="$TARGET_MODS/AgentBridge"
  mkdir -p "$DST_BRIDGE"
  cp "$MODS_SRC/AgentBridge/AgentBridge.dll" "$DST_BRIDGE/AgentBridge.dll"
  cp "$MODS_SRC/AgentBridge/manifest.json" "$DST_BRIDGE/manifest.json"
  BRIDGE_CFG="$DST_BRIDGE/config.json"

  PY_BIN=""
  if command -v python3 >/dev/null 2>&1; then
    PY_BIN="python3"
  elif command -v python >/dev/null 2>&1; then
    PY_BIN="python"
  fi

  if [[ -n "$PY_BIN" ]]; then
    "$PY_BIN" - "$BRIDGE_CFG" "$GAME_DIR" <<'PYEOF'
import json, secrets, sys
from pathlib import Path

cfg_path = Path(sys.argv[1])
game_dir = sys.argv[2]
port = 18765
token = ""
if cfg_path.is_file():
    try:
        existing = json.loads(cfg_path.read_text(encoding="utf-8-sig"))
        if existing.get("Port"):
            port = int(existing["Port"])
        if isinstance(existing.get("Token"), str) and len(existing["Token"]) >= 24:
            token = existing["Token"]
    except Exception:
        pass
if not token:
    token = secrets.token_hex(16)
    cfg_path.write_text(json.dumps({
        "Port": port,
        "Token": token,
        "EnableLab": False,
        "Backend": "squad",
        "Windowed": False,
        "Muted": False,
    }, indent=2) + "\n", encoding="utf-8")

meta_dir = Path.home() / ".game-sidekick"
meta_dir.mkdir(parents=True, exist_ok=True)
conn_file = meta_dir / "stardew-valley.json"
conn_file.write_text(json.dumps({
    "protocol": "coop-bridge/v1",
    "game_id": "stardew-valley",
    "url": f"http://127.0.0.1:{port}/",
    "token": token,
    "game_dir": game_dir,
}, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
print(f"已生成 AI 自动发现连接文件：{conn_file}")
PYEOF
  else
    echo "[提示] 未检测到 python3，跳过自动生成 AgentBridge Token 与连接文件（可稍后安装 Python 3 后重跑）。"
  fi
fi

# 3. Optional API key wizard
ENV_PATH="$DST_TOGETHER/.env"
if [[ ! -f "$ENV_PATH" && "$NON_INTERACTIVE" -eq 0 ]]; then
  echo ""
  echo "【可选】配置大模型 API Key（支持 DeepSeek / OpenAI / 本地 Ollama 等 OpenAI 兼容接口）"
  echo "直接回车跳过也可以玩：AI 帮手会自动用内置本地规则干活、存箱、钓鱼和睡觉！"
  read -r -p "请输入 DEEPSEEK_API_KEY（可留空跳过）: " api_key
  if [[ -n "${api_key// /}" ]]; then
    read -r -p "API Base URL（直接回车默认 https://api.deepseek.com）: " base_url
    base_url="${base_url:-https://api.deepseek.com}"
    printf 'DEEPSEEK_API_KEY=%s\nDEEPSEEK_BASE_URL=%s\n' "$api_key" "$base_url" > "$ENV_PATH"
    chmod 600 "$ENV_PATH" || true
    echo "已写入 $ENV_PATH"
  fi
fi

echo ""
echo "安装完成！"
echo "1. 通过 SMAPI 启动，选「合作 -> 主持」进入有小屋的联机农场：伙伴会自动后台进房，默认自主照料农场与活动（按 F8 可单独开启「跟随陪玩」开关）。"
echo "2. 在游戏中按 F8 可管理权限、预算、聊天，或一键再召唤第 2 位 AI 伙伴。"
echo "3. 运行 ./start-webui.sh 可在浏览器可视化捏性格、选模型、配语音连麦。"
