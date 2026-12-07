#!/usr/bin/env bash
set -euo pipefail

game_dir=""
non_interactive=0
remove_connection=0
conn_file="$HOME/.game-sidekick/dont-starve-together.json"

while (( $# )); do
  case "$1" in
    --game-dir)
      if [[ -z "${2:-}" || "$2" == --* ]]; then echo "--game-dir requires a path" >&2; exit 2; fi
      game_dir="$2"; shift 2 ;;
    --non-interactive) non_interactive=1; shift ;;
    --remove-connection) remove_connection=1; shift ;;
    -h|--help)
      echo "Usage: bash uninstall.sh [--game-dir <path-to-DST>] [--non-interactive] [--remove-connection]"
      exit 0 ;;
    *) echo "Unknown option: $1" >&2; exit 2 ;;
  esac
done

find_dst_dir() {
  local recorded="" runtime candidate
  if [[ -f "$conn_file" ]]; then
    for runtime in python3 python; do
      if command -v "$runtime" >/dev/null 2>&1; then
        recorded="$("$runtime" -c 'import json, sys; print(json.load(open(sys.argv[1], encoding="utf-8-sig")).get("game_dir", ""))' "$conn_file" 2>/dev/null)" || recorded=""
        break
      fi
    done
  fi
  for candidate in "$recorded" \
    "$HOME/Library/Application Support/Steam/steamapps/common/Don't Starve Together/dontstarve_steam.app/Contents" \
    "$HOME/.local/share/Steam/steamapps/common/Don't Starve Together" \
    "$HOME/.steam/steam/steamapps/common/Don't Starve Together" \
    "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam/steamapps/common/Don't Starve Together"; do
    if [[ -n "$candidate" && -d "$candidate/mods" ]]; then
      printf '%s\n' "$candidate"
      return
    fi
  done
}

if [[ -z "$game_dir" ]]; then
  game_dir="$(find_dst_dir)"
  if (( ! non_interactive )); then
    if [[ -n "$game_dir" ]]; then echo "自动检测到饥荒联机版目录：$game_dir"; fi
    read -r -p "输入饥荒联机版安装目录，或按回车使用检测到的目录: " answer
    if [[ -n "$answer" ]]; then game_dir="${answer//\"/}"; fi
  fi
fi

if [[ -z "$game_dir" || ! -d "$game_dir/mods" || -L "$game_dir/mods" ]]; then
  echo "目录无效，未找到普通 mods 文件夹：$game_dir" >&2
  exit 1
fi
target="$(cd -P -- "$game_dir/mods" && pwd)/game-sidekick-dst"
if [[ -L "$target" || ( -e "$target" && ! -d "$target" ) ]]; then
  echo "卸载目标不是安装目录下的普通文件夹：$target" >&2
  exit 1
fi

if (( ! non_interactive )); then
  echo "即将卸载：$target"
  read -r -p "确认卸载请输入 Y（直接回车取消）: " answer
  if [[ "$answer" != [yY] ]]; then exit 0; fi
  if (( ! remove_connection )) && [[ -f "$conn_file" ]]; then
    read -r -p "同时删除本地控制台连接配置？输入 Y 删除（默认保留）: " answer
    if [[ "$answer" == [yY] ]]; then remove_connection=1; fi
  fi
fi

if [[ -d "$target" ]]; then
  rm -rf -- "$target"
  echo "已移除模组：$target"
else
  echo "未找到已安装的模组：$target"
fi
if (( remove_connection )) && [[ -f "$conn_file" ]]; then
  rm -f -- "$conn_file"
  echo "已移除连接配置：$conn_file"
fi
