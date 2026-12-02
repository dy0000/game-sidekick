#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
echo "Starting Game Sidekick WebUI at http://127.0.0.1:6199 ..."

if command -v python3 >/dev/null 2>&1; then
  exec python3 "$SCRIPT_DIR/server.py" --port 6199 --open "$@"
elif command -v python >/dev/null 2>&1; then
  exec python "$SCRIPT_DIR/server.py" --port 6199 --open "$@"
else
  echo "[错误] 未检测到 Python 3，请先安装 Python 3 后再运行。" >&2
  exit 1
fi
